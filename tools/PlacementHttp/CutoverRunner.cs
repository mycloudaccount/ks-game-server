using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon.DynamoDBv2.Model;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
// #155 (#71 review): the real-store import runner for the dev catalog cutover, an OFFLINE ARTIFACT. Nothing here has
// been run against AWS; the suites run it only on isolated in-memory stores (--cutover-checks). Its AWS adapters are in
// CutoverAws.cs and are only reached through the --cutover command with an operator's own credentials.
//
//   plan (default)  read only: scope, identity, inventory, import findings, catalog and flag state, the phrase
//   apply           with --confirm "<phrase>": fence every legacy writer (the API function's reserved concurrency to
//                   0, then a drain longer than its timeout), snapshot every legacy store, back it up create-only and
//                   verified to the backup bucket, bootstrap the routing row create-only, import (idempotent), verify,
//                   re-list (any drift refuses), record the cutover, set the SSM flag, force new instances, unfence.
//                   Any failure before the flag is set releases the fence with the flag untouched (legacy continues).
//   rollback-check  read only: every accepted catalog change after the recorded cutover
//   rollback        with --confirm "<phrase>": fenced, refused while any post-cutover change exists (those saves and
//                   publishes would be hidden: keep the catalog authoritative); otherwise flag false, new instances.
//   release         lifts a fence a crashed run left engaged
// Scope: the dev account, region, data bucket and the dev stack's own resources only; prod names are refused before
// anything is read. It never deletes anything, anywhere.
internal sealed record CutoverTarget(string Account, string Region, string DataBucket, string ChunksBucket, string Table, string BodiesBucket, string BackupBucket, string FunctionName)
{
    internal const string DevAccount = "897154406373", DevRegion = "us-east-1", DevBucket = "kingdom-stack-dev-897154406373";
    internal const string FlagName = "/kingdom-stack/dev/config/PublishingCatalog/Enabled";
    internal string Phrase => $"cut over {DataBucket} to {Table}";
    internal string RollbackPhrase => $"roll back {DataBucket} from {Table}";

    /// <summary>Why this target isn't the dev stack, or nothing.</summary>
    internal IReadOnlyList<string> ScopeProblems()
    {
        var problems = new List<string>();
        if (Account != DevAccount) problems.Add($"account {Account} is not the dev account");
        if (Region != DevRegion) problems.Add($"region {Region} is not {DevRegion}");
        if (DataBucket != DevBucket) problems.Add($"data bucket {DataBucket} is not {DevBucket}");
        foreach (var (what, name) in new[] { ("chunks bucket", ChunksBucket), ("bodies bucket", BodiesBucket), ("backup bucket", BackupBucket) })
            if (!name.StartsWith("kingdomstackapidev-", StringComparison.Ordinal)) problems.Add($"{what} {name} is not a dev stack resource");
        foreach (var (what, name) in new[] { ("table", Table), ("function", FunctionName) })
            if (!name.StartsWith("KingdomStackApiDev-", StringComparison.Ordinal)) problems.Add($"{what} {name} is not a dev stack resource");
        foreach (var name in new[] { DataBucket, ChunksBucket, Table, BodiesBucket, BackupBucket, FunctionName })
            if (name.Contains("prod", StringComparison.OrdinalIgnoreCase)) problems.Add($"{name} names prod");
        if (BackupBucket == DataBucket || BackupBucket == ChunksBucket || BackupBucket == BodiesBucket) problems.Add("the backup bucket must be its own bucket");
        return problems;
    }
}

/// <summary>Who is calling. The API's and the worker's roles may never run a cutover.</summary>
internal interface ICutoverIdentity { Task<(string Account, string Arn)> WhoAsync(CancellationToken ct); }

/// <summary>Stops every legacy writer (all API instances, warm ones included) and forces new instances.</summary>
internal interface IWriterFence
{
    Task EngageAsync(CancellationToken ct);
    Task RecycleAsync(string reason, CancellationToken ct);
    Task ReleaseAsync(CancellationToken ct);
    Task<bool> EngagedAsync(CancellationToken ct);
}

internal interface IFlagStore
{
    Task<string?> GetAsync(string name, CancellationToken ct);
    Task PutAsync(string name, string value, CancellationToken ct);
}

/// <summary>A legacy store: its blob store root and the key prefix that holds the user data in it.</summary>
internal sealed record LegacyStore(string Name, IBlobStore Store, string Prefix);

internal sealed record CutoverReport(string Command, bool Ok, IReadOnlyList<string> Lines);

internal sealed class CutoverRunner(CutoverTarget target, ICutoverIdentity identity, IWriterFence fence, IFlagStore flags, IReadOnlyList<LegacyStore> legacy,
    IBlobStore backup, ICatalogTransport transport, IPrivateBodies bodies, Func<CancellationToken, Task<IReadOnlyList<string>>> rowKeys, string? physicalTable = null)
{
    internal const int MaxObjects = 50_000;
    internal const long MaxBytes = 2L * 1024 * 1024 * 1024;
    private const string Generation = "placement-v1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly List<string> lines = [];
    private void Say(string line) => lines.Add(line);

    internal sealed record Entry(string Store, string Key, long Size, string Sha256, string? ContentType, DateTimeOffset Created, DateTimeOffset Modified, Dictionary<string, string> Metadata);
    internal sealed record Manifest(string Bucket, IReadOnlyList<Entry> Entries)
    {
        internal string Digest() => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Bucket, Entries = Entries.OrderBy(e => e.Store, StringComparer.Ordinal).ThenBy(e => e.Key, StringComparer.Ordinal).Select(e => new { e.Store, e.Key, e.Size, e.Sha256 }) })));
    }
    internal sealed record CutoverRecord(string RunId, string ManifestSha256, string Generation, long SeqAfterImport, DateTimeOffset At, string Phrase);

    /// <summary>The table the transport addresses: the target's (the local stand-in has its own fixed name).</summary>
    private string Table => physicalTable ?? target.Table;
    private CatalogOptions Options => new() { Table = Table };
    private AsyncCatalog Catalog => new(transport, Options);

    private async Task<bool> InScope(CancellationToken ct)
    {
        var problems = target.ScopeProblems().ToList();
        if (problems.Count == 0)
        {
            var (account, arn) = await identity.WhoAsync(ct);
            if (account != target.Account) problems.Add($"the caller is in account {account}");
            if (Regex.IsMatch(arn, "ApiServiceRole|CreatorMediaWorker|CreatorMediaSweep")) problems.Add($"the caller {arn} is a function's role; use an operator role");
            else Say($"caller: {arn}");
        }
        foreach (var p in problems) Say("REFUSED: " + p);
        return problems.Count == 0;
    }

    // ---- inventory ----

    private async Task<(Manifest Manifest, Dictionary<(string, string), byte[]> Bytes)> InventoryAsync(CancellationToken ct)
    {
        var entries = new List<Entry>();
        var bytes = new Dictionary<(string, string), byte[]>();
        long total = 0;
        foreach (var store in legacy)
        {
            var names = new List<string>();
            await foreach (var item in store.Store.ListAllAsync(store.Prefix, includeMetadata: false)) names.Add(item.Name);
            foreach (var name in names.Order(StringComparer.Ordinal))
            {
                if (entries.Count >= MaxObjects) throw new InvalidOperationException($"more than {MaxObjects} legacy objects; refusing");
                var blob = await store.Store.DownloadAsync(name, ct) ?? throw new InvalidOperationException($"{store.Name}/{name} vanished while listing");
                var data = blob.Content.ToArray();
                if ((total += data.Length) > MaxBytes) throw new InvalidOperationException($"more than {MaxBytes} legacy bytes; refusing");
                entries.Add(new Entry(store.Name, name, data.Length, Convert.ToHexStringLower(SHA256.HashData(data)), blob.Properties.ContentType,
                    blob.Properties.CreatedOn, blob.Properties.LastModified, new(blob.Properties.Metadata, StringComparer.OrdinalIgnoreCase)));
                bytes[(store.Name, name)] = data;
            }
        }
        return (new Manifest(target.DataBucket, entries), bytes);
    }

    // ---- what the import reads, from the frozen snapshot only ----

    private static readonly Regex SaveKey = new("users/(?<scope>[^/]+)/saves/(?<path>.+)$");
    private static readonly Regex StampKey = new("users/(?<scope>[^/]+)/stack-stamps/(?<id>[^/]+)/(?<file>.+)$");
    private static readonly Regex CharacterKey = new("users/(?<scope>[^/]+)/characters/(?<id>[^/]+)/(?<file>.+)$");
    private static readonly Regex EffectKey = new("users/(?<scope>[^/]+)/(?<type>landing-impacts|foot-trails)/(?<id>[^/]+)\\.json$");
    private static readonly Func<string, byte[], DescribedBundle> Describe = KingdomStackServer.Api.AzureBlobProxyService.DescribeLegacyBundle;

    internal sealed record Legacy(List<LegacySave> Saves, List<LegacyBundle> Bundles, LegacyWorlds Worlds, List<string> Unclassified);

    private static Legacy Classify(Manifest manifest, Dictionary<(string, string), byte[]> bytes)
    {
        var saves = new List<LegacySave>();
        var unclassified = new List<string>();
        var parts = new Dictionary<(string Kind, string Owner, string Id), (byte[]? Document, ImportTimes? Times, Dictionary<string, (byte[], string)> Files)>();
        var published = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var versions = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var links = new List<(string, string, byte[])>();
        foreach (var e in manifest.Entries)
        {
            var data = bytes[(e.Store, e.Key)];
            var times = new ImportTimes(e.Created, e.Modified);
            string? Meta(string key) => e.Metadata.GetValueOrDefault(key);
            void Part(string kind, Match m, string file)
            {
                var key = (kind, m.Groups["scope"].Value, m.Groups["id"].Value);
                if (!parts.TryGetValue(key, out var part)) part = (null, null, new Dictionary<string, (byte[], string)>());
                if (file == "definition.json") part = (data, times, part.Files);
                else part.Files[file] = (data, e.ContentType ?? "application/octet-stream");
                parts[key] = part;
            }
            Match match;
            switch (e.Store)
            {
                case "games" when (match = SaveKey.Match(e.Key)).Success:
                    saves.Add(new LegacySave(match.Groups["scope"].Value, new GameWrite(match.Groups["path"].Value, data, e.ContentType ?? "application/json",
                        Meta("gameid"), Meta("name"), Meta("format"), Meta("schema"), int.TryParse(Meta("schemaversion"), out var v) ? v : null), times));
                    break;
                case "stamps" when (match = StampKey.Match(e.Key)).Success: Part("stamp", match, match.Groups["file"].Value); break;
                case "characters" when (match = CharacterKey.Match(e.Key)).Success: Part("character", match, match.Groups["file"].Value); break;
                case "effects" when (match = EffectKey.Match(e.Key)).Success:
                    Part(match.Groups["type"].Value == "landing-impacts" ? "effect-landingImpact" : "effect-footTrail", match, "definition.json"); break;
                case "worlds" when Regex.Match(e.Key, "(^|/)published/(?<id>[^/]+)\\.json$") is { Success: true } p: published[p.Groups["id"].Value] = data; break;
                case "worlds" when Regex.Match(e.Key, "(^|/)versions/(?<h>[0-9a-f]{16})\\.json$") is { Success: true } h: versions[h.Groups["h"].Value] = data; break;
                case "worlds" when Regex.Match(e.Key, "(^|/)games/(?<o>[^/]+)/(?<g>[^/]+)\\.json$") is { Success: true } g: links.Add((g.Groups["o"].Value, g.Groups["g"].Value, data)); break;
                case "preferences" or "chunks": break; // backed up and drift-checked, never imported
                default: unclassified.Add($"{e.Store}/{e.Key}"); break;
            }
        }
        var bundles = new List<LegacyBundle>();
        foreach (var ((kind, owner, id), part) in parts)
        {
            if (part.Document is null) { unclassified.Add($"{kind} {owner}/{id} has no definition"); continue; }
            bundles.Add(new LegacyBundle(owner, kind, id, part.Document, part.Files, part.Times!));
        }
        return new Legacy(saves, bundles, new LegacyWorlds(published, versions, links), unclassified);
    }

    private IReadOnlyList<string> Findings(Legacy legacy) =>
        [.. legacy.Unclassified.Select(u => "unclassified: " + u),
         .. CatalogImport.Check(legacy.Saves, legacy.Bundles, Describe).Select(f => $"{f.Code} {f.Owner} {f.Kind} {f.Subject}: {f.Message}"),
         .. WorldImport.Check(legacy.Worlds).Select(f => $"{f.Code} {f.Subject}: {f.Message}")];

    // ---- commands ----

    internal async Task<CutoverReport> PlanAsync(CancellationToken ct)
    {
        if (!await InScope(ct)) return new("plan", false, lines);
        var (manifest, bytes) = await InventoryAsync(ct);
        var legacyData = Classify(manifest, bytes);
        Say($"legacy: {manifest.Entries.Count} objects ({string.Join(", ", manifest.Entries.GroupBy(e => e.Store).Select(g => $"{g.Key} {g.Count()}"))}); {legacyData.Saves.Count} saves, {legacyData.Bundles.Count} bundles, {legacyData.Worlds.Published.Count} worlds");
        var findings = Findings(legacyData);
        foreach (var f in findings) Say("FINDING " + f);
        var route = await transport.GetAsync(CatalogWrite.Epoch, ct);
        Say($"catalog route: {route ?? "absent (the apply bootstraps it)"}; flag {CutoverTarget.FlagName} = {await flags.GetAsync(CutoverTarget.FlagName, ct) ?? "unset"}; fence engaged: {await fence.EngagedAsync(ct)}");
        Say($"to apply, confirm exactly: \"{target.Phrase}\"");
        return new("plan", findings.Count == 0, lines);
    }

    internal async Task<CutoverReport> ApplyAsync(string? confirm, CancellationToken ct)
    {
        if (!await InScope(ct)) return new("apply", false, lines);
        if (confirm != target.Phrase) { Say($"REFUSED: the confirmation must be exactly \"{target.Phrase}\""); return new("apply", false, lines); }
        var flagSet = false;
        await fence.EngageAsync(ct);
        Say("fence engaged: no legacy writer runs");
        try
        {
            var (manifest, bytes) = await InventoryAsync(ct);
            var runId = manifest.Digest()[..16];
            Say($"snapshot {runId}: {manifest.Entries.Count} objects");
            var legacyData = Classify(manifest, bytes);
            if (Findings(legacyData) is { Count: > 0 } findings) { foreach (var f in findings) Say("FINDING " + f); throw new InvalidOperationException("blocking findings"); }
            await BackupAsync(runId, manifest, bytes, ct);
            await BootstrapAsync(ct);
            var catalog = Catalog;
            var objects = new CatalogPlacementObjects(catalog, transport, bodies);
            var sources = new CatalogSources(catalog, bodies);
            var worlds = WorldImport.Apply(legacyData.Worlds, objects);
            var imported = await CatalogImport.ApplyAsync(sources, legacyData.Saves, legacyData.Bundles, Describe, ct);
            Say($"import: worlds {worlds.Committed} committed, {worlds.AlreadyPresent} already there; saves and bundles {imported.Imported} imported, {imported.AlreadyPresent} already there");
            var keys = (await rowKeys(ct)).Select(k => Regex.Replace(k, $"^{Generation}/", "")).ToList();
            var problems = WorldImport.Verify(legacyData.Worlds, objects, keys).Concat(await CatalogImport.VerifyAsync(sources, legacyData.Saves, legacyData.Bundles, Describe, ct)).ToList();
            if (problems.Count > 0) { foreach (var p in problems) Say($"VERIFY {p.Code} {p.Subject}"); throw new InvalidOperationException("verification failed"); }
            Say("verified: every imported row and body reads back, no extra row");
            var (after, _) = await InventoryAsync(ct);
            if (after.Digest() != manifest.Digest()) throw new InvalidOperationException("the legacy stores changed during the cutover (a writer wasn't fenced)");
            Say("no drift: the legacy stores are exactly the snapshot");
            var seq = long.Parse(await transport.GetAsync(AsyncCatalog.Phys(Generation, AsyncCatalog.SeqKey), ct) ?? "0");
            var record = new CutoverRecord(runId, manifest.Digest(), Generation, seq, DateTimeOffset.UtcNow, target.Phrase);
            await PutOnceAsync($"cutover/{runId}/record-{seq}.json", JsonSerializer.SerializeToUtf8Bytes(record, Json), ct);
            await flags.PutAsync(CutoverTarget.FlagName, "true", ct);
            flagSet = true;
            await fence.RecycleAsync($"cutover {runId}", ct);
            Say($"cutover recorded at catalog sequence {seq}; {CutoverTarget.FlagName} = true; every instance is new");
            return new("apply", true, lines);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Say("STOPPED: " + e.Message);
            if (flagSet)
            {
                await flags.PutAsync(CutoverTarget.FlagName, "false", ct);
                await fence.RecycleAsync("cutover undone", ct);
                Say($"{CutoverTarget.FlagName} set back to false");
            }
            else Say("the flag was never set: legacy mode continues; catalog rows imported so far stay inactive and a re-run resumes");
            return new("apply", false, lines);
        }
        finally
        {
            await fence.ReleaseAsync(ct);
            Say("fence released");
        }
    }

    private async Task PutOnceAsync(string key, byte[] data, CancellationToken ct)
    {
        try { await backup.UploadAsync(key, new MemoryStream(data), new BlobWriteOptions("application/json", null, BlobWriteCondition.IfNotExists), ct); }
        catch (BlobConditionFailedException)
        {
            var existing = await backup.DownloadAsync(key, ct);
            if (existing is null || !existing.Content.ToArray().AsSpan().SequenceEqual(data)) throw new InvalidOperationException($"{key} already holds something else");
        }
    }

    /// <summary>Every snapshot object, create-only under cutover/{run}/objects/, each verified, then the manifest last.</summary>
    private async Task BackupAsync(string runId, Manifest manifest, Dictionary<(string, string), byte[]> bytes, CancellationToken ct)
    {
        int written = 0, present = 0;
        foreach (var e in manifest.Entries)
        {
            var key = $"cutover/{runId}/objects/{e.Store}/{e.Key}";
            var data = bytes[(e.Store, e.Key)];
            try { await backup.UploadAsync(key, new MemoryStream(data), new BlobWriteOptions(e.ContentType ?? "application/octet-stream", null, BlobWriteCondition.IfNotExists), ct); written++; }
            catch (BlobConditionFailedException) { present++; }
            var copy = await backup.DownloadAsync(key, ct);
            if (copy is null || Convert.ToHexStringLower(SHA256.HashData(copy.Content.ToArray())) != e.Sha256) throw new InvalidOperationException($"the backup of {e.Store}/{e.Key} doesn't match it");
        }
        await PutOnceAsync($"cutover/{runId}/manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest, Json), ct);
        Say($"backup: {written} copied, {present} already there, all {manifest.Entries.Count} verified by SHA-256; manifest cutover/{runId}/manifest.json ({manifest.Digest()})");
    }

    /// <summary>The routing row, created only if absent; an existing row must be exactly the expected one.</summary>
    private async Task BootstrapAsync(CancellationToken ct)
    {
        var route = await transport.GetAsync(CatalogWrite.Epoch, ct);
        if (route is null)
        {
            var request = new TransactWriteItemsRequest
            {
                TransactItems = [new() { Put = new Put
                {
                    TableName = Table, Item = new() { ["pk"] = new() { S = CatalogWrite.Epoch }, ["sk"] = new() { S = DynamoRequests.NoSort }, ["body"] = new() { S = CatalogWrite.Schema } },
                    ConditionExpression = "attribute_not_exists(#pk)", ExpressionAttributeNames = new() { ["#pk"] = "pk" },
                } }],
            };
            await transport.WriteAsync(request, ct);
            route = await transport.GetAsync(CatalogWrite.Epoch, ct);
        }
        if (route != CatalogWrite.Schema) throw new InvalidOperationException($"the routing row is {route}, not {CatalogWrite.Schema}");
        Say($"routing row: {route}");
    }

    private async Task<(CutoverRecord? Record, IReadOnlyList<ChangeEntry> After)> PostCutoverAsync(CancellationToken ct)
    {
        CutoverRecord? record = null;
        await foreach (var item in backup.ListAllAsync("cutover/", includeMetadata: false))
            if (Regex.IsMatch(item.Name, "^cutover/[0-9a-f]{16}/record-[0-9]+\\.json$") && await backup.DownloadAsync(item.Name, ct) is { } blob
                && JsonSerializer.Deserialize<CutoverRecord>(blob.Content.ToArray(), Json) is { } r && (record is null || r.At > record.At))
                record = r;
        if (record is null) return (null, []);
        var entries = await Catalog.ReplayAsync(record.Generation, record.SeqAfterImport, 100_000, ct);
        return (record, entries.Where(e => !e.Aborted).ToList());
    }

    internal async Task<CutoverReport> RollbackCheckAsync(CancellationToken ct)
    {
        if (!await InScope(ct)) return new("rollback-check", false, lines);
        var (record, after) = await PostCutoverAsync(ct);
        if (record is null) { Say("no cutover is recorded"); return new("rollback-check", false, lines); }
        Say($"cutover {record.RunId} at sequence {record.SeqAfterImport}; {after.Count} accepted changes since");
        foreach (var e in after) Say($"  #{e.Seq} {e.OperationId}: {string.Join(", ", e.Ops.Select(o => o.Key).Where(k => !k.StartsWith("receipt/", StringComparison.Ordinal)))}");
        var safe = after.Count == 0;
        Say(safe ? "rollback is safe: nothing was accepted after the cutover" : "rollback is BLOCKED: these saves and publishes exist only in the catalog and would be hidden; keep the catalog authoritative (fix forward)");
        return new("rollback-check", safe, lines);
    }

    internal async Task<CutoverReport> RollbackAsync(string? confirm, CancellationToken ct)
    {
        if (!await InScope(ct)) return new("rollback", false, lines);
        if (confirm != target.RollbackPhrase) { Say($"REFUSED: the confirmation must be exactly \"{target.RollbackPhrase}\""); return new("rollback", false, lines); }
        await fence.EngageAsync(ct);
        try
        {
            // Fenced, so nothing new can be accepted between the check and the flag.
            var (record, after) = await PostCutoverAsync(ct);
            if (record is null || after.Count > 0)
            {
                Say(record is null ? "REFUSED: no cutover is recorded" : $"REFUSED: {after.Count} changes were accepted after the cutover; rolling back would hide them. Keep the catalog authoritative.");
                return new("rollback", false, lines);
            }
            await flags.PutAsync(CutoverTarget.FlagName, "false", ct);
            await fence.RecycleAsync($"rollback {record.RunId}", ct);
            Say($"{CutoverTarget.FlagName} = false; every instance is new; legacy data was never changed (backup cutover/{record.RunId}/)");
            return new("rollback", true, lines);
        }
        finally
        {
            await fence.ReleaseAsync(ct);
            Say("fence released");
        }
    }

    internal async Task<CutoverReport> ReleaseAsync(CancellationToken ct)
    {
        if (!await InScope(ct)) return new("release", false, lines);
        await fence.ReleaseAsync(ct);
        Say("fence released");
        return new("release", true, lines);
    }
}
