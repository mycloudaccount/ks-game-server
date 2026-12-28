using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon.DynamoDBv2.Model;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
// #155 (#71 review): the real-store import runner for the dev catalog cutover, an OFFLINE ARTIFACT. Nothing here has
// been run against AWS; the suites run it only on isolated in-memory stores (--cutover-checks). Its AWS adapters are in
// CutoverAws.cs and are reached only through the --cutover command, as the dev stack's cutover operator role.
//
//   plan (default)  read only: scope, caller, journal, flags, quiescence, inventory, findings, the phrase
//   apply           with --confirm "<phrase>". Refused if the catalog is already active, if an earlier run is
//                   unfinished, or if anything else is not quiet. Then, journaling each phase durably (cutover/journal.json
//                   in the backup bucket, compare-and-swap) BEFORE acting on it:
//                     fencing   the original reserved concurrency and the previous flag recorded
//                     fenced    reserved concurrency 0 confirmed by reading it back, then a drain past the API timeout
//                               snapshot (bounded before any read), create-only verified backup, create-only bootstrap,
//                               idempotent import and verify, a re-list with sizes, types, metadata and ETags (any drift
//                               refuses), the cutover record
//                     flag      the SSM flag written and read back
//                     recycled  a configuration update confirmed, so every later invocation is a new instance
//                     released  the original concurrency restored exactly (unreserved, or any value including 0) and
//                               read back
//                   A definite failure before the flag is written stops safely: the flag is read back as unchanged,
//                   the concurrency restored and read back, phase released. Anything ambiguous (cancellation, a flag
//                   or configuration write whose outcome is unknown, a read-back that fails or differs, a restore that
//                   fails) HOLDS: the fence stays on and the journal says why. Only `recover` continues from there.
//   recover         with --confirm "recover <run>": reads the journal and the real state and either finishes (the
//                   flag is the target: recycle, restore), stops safely (the flag is the previous value: restore), or
//                   holds again. It never guesses.
//   rollback-check  read only: every accepted catalog change after the recorded cutover
//   rollback        with --confirm "<phrase>": the same journaled, fenced sequence towards false, refused while any
//                   post-cutover change exists (those saves and publishes would be hidden: keep the catalog authoritative)
// Scope: the exact resources the dev stack outputs (CloudFormation), the dev account and region, and the stack's own
// operator role as the caller; anything else is refused before anything is read. It never deletes anything.
internal sealed record CutoverTarget(string Account, string Region, string DataBucket, string ChunksBucket, string Table, string BodiesBucket, string BackupBucket,
    string FunctionName, string OperatorRoleArn, string? WorkerQueueUrl = null, string? PlanRoleArn = null, string? CutoverCiRoleArn = null)
{
    internal const string DevAccount = "897154406373", DevRegion = "us-east-1", DevBucket = "kingdom-stack-dev-897154406373", DevStack = "KingdomStackApiDev";
    internal const string ConfigPath = "/kingdom-stack/dev/config";
    internal const string FlagName = ConfigPath + "/PublishingCatalog/Enabled";
    internal static readonly string[] MediaFlags = [ConfigPath + "/CuratedMedia/Enabled", ConfigPath + "/CreatorLibrary/Enabled"];
    internal string Phrase => $"cut over {DataBucket} to {Table}";
    internal string RollbackPhrase => $"roll back {DataBucket} from {Table}";

    /// <summary>
    /// The target from the dev stack's own CloudFormation outputs. Any name the operator also gives must equal them:
    /// nothing is matched by prefix alone.
    /// </summary>
    internal static (CutoverTarget? Target, IReadOnlyList<string> Problems) FromOutputs(IReadOnlyDictionary<string, string> outputs, string account, string region,
        IReadOnlyDictionary<string, string?> given)
    {
        var problems = new List<string>();
        string Output(string key) { if (outputs.TryGetValue(key, out var v) && v.Length > 0) return v; problems.Add($"the {DevStack} stack has no {key} output"); return ""; }
        var target = new CutoverTarget(account, region, DevBucket, Output("ChunksBucketName"), Output("CatalogTableName"), Output("CatalogBodiesBucketName"),
            Output("CutoverBackupBucketName"), Output("FunctionName"), Output("CutoverOperatorRoleArn"), outputs.GetValueOrDefault("WorkerQueueUrl"),
            // #155 stage 2 (#153 8160452763): the workflow's read-only role, accepted for `plan` only.
            outputs.GetValueOrDefault("Stage2PlanRoleArn"),
            // #155 stage 3 (#153 8166494004): the workflow's role with the operator's exact policy, accepted like the operator.
            outputs.GetValueOrDefault("Stage3CutoverRoleArn"));
        foreach (var (option, value) in given)
        {
            if (value is null) continue;
            var expected = option switch
            {
                "--chunks-bucket" => target.ChunksBucket, "--table" => target.Table, "--bodies-bucket" => target.BodiesBucket,
                "--backup-bucket" => target.BackupBucket, "--function" => target.FunctionName, _ => null,
            };
            if (expected != value) problems.Add($"{option} {value} is not the {DevStack} stack's ({expected})");
        }
        problems.AddRange(target.ScopeProblems());
        return (problems.Count == 0 ? target : null, problems);
    }

    /// <summary>Defence in depth on top of the exact outputs: dev account, region and names; nothing that names prod.</summary>
    internal IReadOnlyList<string> ScopeProblems()
    {
        var problems = new List<string>();
        if (Account != DevAccount) problems.Add($"account {Account} is not the dev account");
        if (Region != DevRegion) problems.Add($"region {Region} is not {DevRegion}");
        if (DataBucket != DevBucket) problems.Add($"data bucket {DataBucket} is not {DevBucket}");
        foreach (var (what, name) in new[] { ("chunks bucket", ChunksBucket), ("bodies bucket", BodiesBucket), ("backup bucket", BackupBucket) })
            if (!name.StartsWith("kingdomstackapidev-", StringComparison.Ordinal)) problems.Add($"{what} {name} is not a dev stack resource");
        foreach (var (what, name) in new[] { ("table", Table), ("function", FunctionName) })
            if (!name.StartsWith(DevStack + "-", StringComparison.Ordinal)) problems.Add($"{what} {name} is not a dev stack resource");
        if (!Regex.IsMatch(OperatorRoleArn, $"^arn:aws:iam::{DevAccount}:role/{DevStack}-[A-Za-z0-9+=,.@_-]+$")) problems.Add($"operator role {OperatorRoleArn} is not the dev stack's");
        if (PlanRoleArn is not null && (!Regex.IsMatch(PlanRoleArn, $"^arn:aws:iam::{DevAccount}:role/{DevStack}-[A-Za-z0-9+=,.@_-]+$") || PlanRoleArn.Contains("prod", StringComparison.OrdinalIgnoreCase) || PlanRoleArn == OperatorRoleArn))
            problems.Add($"plan role {PlanRoleArn} is not the dev stack's");
        if (CutoverCiRoleArn is not null && (!Regex.IsMatch(CutoverCiRoleArn, $"^arn:aws:iam::{DevAccount}:role/{DevStack}-[A-Za-z0-9+=,.@_-]+$") || CutoverCiRoleArn.Contains("prod", StringComparison.OrdinalIgnoreCase)
            || CutoverCiRoleArn == OperatorRoleArn || CutoverCiRoleArn == PlanRoleArn))
            problems.Add($"stage 3 role {CutoverCiRoleArn} is not the dev stack's");
        foreach (var name in new[] { DataBucket, ChunksBucket, Table, BodiesBucket, BackupBucket, FunctionName, OperatorRoleArn })
            if (name.Contains("prod", StringComparison.OrdinalIgnoreCase)) problems.Add($"{name} names prod");
        if (new[] { DataBucket, ChunksBucket, BodiesBucket }.Contains(BackupBucket)) problems.Add("the backup bucket must be its own bucket");
        return problems;
    }

    /// <summary>The operator role's name: the caller must be a session of exactly this role.</summary>
    internal string OperatorRoleName => OperatorRoleArn[(OperatorRoleArn.LastIndexOf('/') + 1)..];
    internal string? PlanRoleName => PlanRoleArn is null ? null : PlanRoleArn[(PlanRoleArn.LastIndexOf('/') + 1)..];
    internal string? CutoverCiRoleName => CutoverCiRoleArn is null ? null : CutoverCiRoleArn[(CutoverCiRoleArn.LastIndexOf('/') + 1)..];
}

/// <summary>Who is calling.</summary>
internal interface ICutoverIdentity { Task<(string Account, string Arn)> WhoAsync(CancellationToken ct); }

/// <summary>
/// The legacy writer's fence: the API function's reserved concurrency (null: unreserved) and its configuration.
/// Every call either returns having taken effect or throws; a throw is treated as an unknown outcome.
/// </summary>
internal interface IWriterFence
{
    Task<int?> ReadConcurrencyAsync(CancellationToken ct);
    Task SetConcurrencyAsync(int? value, CancellationToken ct);
    /// <summary>Waits longer than the function's timeout, so nothing that started before the fence is still running.</summary>
    Task DrainAsync(CancellationToken ct);
    /// <summary>A configuration update that changes only the description; returns once Lambda reports it Successful.</summary>
    Task RecycleAsync(string reason, CancellationToken ct);
}

internal interface IFlagStore
{
    Task<string?> GetAsync(string name, CancellationToken ct);
    Task PutAsync(string name, string value, CancellationToken ct);
}

/// <summary>Anything else that could write while the cutover runs: why it isn't quiet, or nothing.</summary>
internal interface IQuiesceCheck { Task<IReadOnlyList<string>> ProblemsAsync(CancellationToken ct); }

/// <summary>A legacy store: its blob store root and the key prefix that holds the user data in it.</summary>
internal sealed record LegacyStore(string Name, IBlobStore Store, string Prefix);

/// <summary>Done: finished as asked. Stopped: nothing changed (released). Held: fenced, needs `recover`. Refused: never started.</summary>
internal enum CutoverOutcome { Done, Stopped, Held, Refused }

internal sealed record CutoverReport(string Command, CutoverOutcome Outcome, IReadOnlyList<string> Lines)
{
    internal bool Ok => Outcome == CutoverOutcome.Done;
}

/// <summary>The durable record of a run, written before each step it describes.</summary>
internal sealed record CutoverJournal(string Operation, string RunId, string Phase, int? OriginalConcurrency, string? PreviousFlag, string TargetFlag,
    string? Reason, DateTimeOffset At, IReadOnlyList<string> History)
{
    internal bool Finished => Phase == "released";
}

/// <summary>An unknown outcome: the run holds with the fence on.</summary>
internal sealed class HoldException(string reason) : Exception(reason);

internal sealed class CutoverRunner(CutoverTarget target, ICutoverIdentity identity, IWriterFence fence, IFlagStore flags, IQuiesceCheck quiet, IReadOnlyList<LegacyStore> legacy,
    IBlobStore backup, ICatalogTransport transport, IPrivateBodies bodies, Func<CancellationToken, Task<IReadOnlyList<string>>> rowKeys, string? physicalTable = null)
{
    internal const int MaxObjects = 50_000;
    internal const long MaxBytes = 2L * 1024 * 1024 * 1024;
    internal const long MaxObjectBytes = 64L * 1024 * 1024;
    internal const string JournalKey = "cutover/journal.json";
    private const string Generation = "placement-v1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly List<string> lines = [];
    private string? journalETag;
    private CutoverJournal? journal;
    private void Say(string line) => lines.Add(line);
    /// <summary>
    /// For a public log (the stage 2 workflow): a finding names an owner's scope key and their subject, so only its
    /// code is kept. Every other line names only this stack's own resources, counts and the phrase.
    /// </summary>
    internal static string Redact(string line)
    {
        if (line.StartsWith("FINDING ", StringComparison.Ordinal)) return $"FINDING {line["FINDING ".Length..].Split(' ', ':')[0]} (details redacted)";
        // Verification problems and rollback-check's change listing name owners' keys: keep the code and the sequence only.
        if (line.StartsWith("VERIFY ", StringComparison.Ordinal)) return $"VERIFY {line["VERIFY ".Length..].Split(' ')[0]} (details redacted)";
        if (Regex.Match(line, @"^  #(\d+) ") is { Success: true } change) return $"  #{change.Groups[1].Value} (keys redacted)";
        // Anything else (a hold's reason, a legacy key) never shows an owner's scope.
        return Regex.Replace(line, @"users/[^/\s""]+", "users/<redacted>");
    }

    /// <summary>The table the transport addresses: the target's (the local stand-in has its own fixed name).</summary>
    private string Table => physicalTable ?? target.Table;
    private CatalogOptions Options => new() { Table = Table };
    private AsyncCatalog Catalog => new(transport, Options);

    internal sealed record Entry(string Store, string Key, long Size, string Sha256, string? ContentType, string? ETag, DateTimeOffset Created, DateTimeOffset Modified, SortedDictionary<string, string> Metadata);
    internal sealed record Manifest(string Bucket, IReadOnlyList<Entry> Entries)
    {
        /// <summary>Over every entry's store, key, size, SHA-256, type, ETag and metadata: what the drift check compares.</summary>
        internal string Digest() => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Bucket,
            Entries = Entries.OrderBy(e => e.Store, StringComparer.Ordinal).ThenBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => new { e.Store, e.Key, e.Size, e.Sha256, e.ContentType, e.ETag, Metadata = e.Metadata.ToList() }),
        })));
    }
    internal sealed record CutoverRecord(string RunId, string ManifestSha256, string Generation, long SeqAfterImport, DateTimeOffset At, string Phrase);

    // ---- scope ----

    /// <param name="readOnly">The plan: the stage 2 workflow's read-only role may run it too; every other command needs the operator.</param>
    private async Task<bool> InScope(CancellationToken ct, bool readOnly = false)
    {
        var problems = target.ScopeProblems().ToList();
        if (problems.Count == 0)
        {
            var (account, arn) = await identity.WhoAsync(ct);
            bool SessionOf(string? role) => role is not null && arn.StartsWith($"arn:aws:sts::{target.Account}:assumed-role/{role}/", StringComparison.Ordinal);
            if (account != target.Account) problems.Add($"the caller is in account {account}");
            if (!SessionOf(target.OperatorRoleName) && !SessionOf(target.CutoverCiRoleName) && !(readOnly && SessionOf(target.PlanRoleName)))
                problems.Add($"the caller {arn} is not a session of the stack's operator role {target.OperatorRoleName}{(readOnly && target.PlanRoleName is { } p ? $" or its read-only plan role {p}" : "")}");
            else Say($"caller: {arn}");
        }
        foreach (var p in problems) Say("REFUSED: " + p);
        return problems.Count == 0;
    }

    // ---- the journal ----

    private async Task<CutoverJournal?> ReadJournalAsync(CancellationToken ct)
    {
        var blob = await backup.DownloadAsync(JournalKey, ct);
        journalETag = blob?.Properties.ETag;
        return journal = blob is null ? null : JsonSerializer.Deserialize<CutoverJournal>(blob.Content.ToArray(), Json);
    }

    /// <summary>Writes the next phase by compare-and-swap; a lost swap (another run) holds.</summary>
    private async Task JournalAsync(string phase, string? reason, CancellationToken ct, CutoverJournal? start = null)
    {
        var current = start ?? journal ?? throw new InvalidOperationException("no journal");
        var next = current with { Phase = phase, Reason = reason, At = DateTimeOffset.UtcNow, History = [.. current.History, $"{DateTimeOffset.UtcNow:O} {phase}{(reason is null ? "" : ": " + reason)}"] };
        var data = JsonSerializer.SerializeToUtf8Bytes(next, Json);
        var options = journalETag is null
            ? new BlobWriteOptions("application/json", null, BlobWriteCondition.IfNotExists)
            : new BlobWriteOptions("application/json", null, BlobWriteCondition.IfMatch, journalETag);
        try { journalETag = (await backup.UploadAsync(JournalKey, new MemoryStream(data), options, ct)).ETag; }
        catch (BlobConditionFailedException) { throw new HoldException("the journal was changed by another run"); }
        journal = next;
        Say($"journal: {phase}{(reason is null ? "" : $" ({reason})")}");
    }

    // ---- inventory, bounded before any read ----

    private async Task<(Manifest Manifest, Dictionary<(string, string), byte[]> Bytes)> InventoryAsync(CancellationToken ct)
    {
        var listed = new List<(LegacyStore Store, StoredBlobItem Item)>();
        long declared = 0;
        foreach (var store in legacy)
            await foreach (var item in store.Store.ListAllAsync(store.Prefix, includeMetadata: true))
            {
                if (listed.Count >= MaxObjects) throw new InvalidOperationException($"more than {MaxObjects} legacy objects; refusing");
                if (item.ContentLength is not { } size || size < 0 || size > MaxObjectBytes) throw new InvalidOperationException($"{store.Name}/{item.Name} has no size or is over {MaxObjectBytes} bytes; refusing");
                if ((declared += size) > MaxBytes) throw new InvalidOperationException($"more than {MaxBytes} legacy bytes; refusing");
                listed.Add((store, item));
            }
        var entries = new List<Entry>();
        var bytes = new Dictionary<(string, string), byte[]>();
        foreach (var (store, item) in listed.OrderBy(l => l.Store.Name, StringComparer.Ordinal).ThenBy(l => l.Item.Name, StringComparer.Ordinal))
        {
            var blob = await store.Store.OpenReadAsync(item.Name, ct) ?? throw new InvalidOperationException($"{store.Name}/{item.Name} vanished while listing");
            byte[]? data;
            await using (var content = blob.Content) data = await CuratedMedia.ReadBoundedAsync(content, (int)item.ContentLength!.Value, ct);
            if (data is null || data.Length != item.ContentLength) throw new InvalidOperationException($"{store.Name}/{item.Name} isn't the size it was listed with");
            entries.Add(new Entry(store.Name, item.Name, data.Length, Convert.ToHexStringLower(SHA256.HashData(data)), blob.Properties.ContentType, blob.Properties.ETag,
                blob.Properties.CreatedOn, blob.Properties.LastModified, new(blob.Properties.Metadata.ToDictionary(p => p.Key.ToLowerInvariant(), p => p.Value), StringComparer.Ordinal)));
            bytes[(store.Name, item.Name)] = data;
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
        if (!await InScope(ct, readOnly: true)) return new("plan", CutoverOutcome.Refused, lines);
        var ready = true;
        if (await ReadJournalAsync(ct) is { Finished: false } open) { Say($"an earlier {open.Operation} {open.RunId} is unfinished at {open.Phase}: run recover"); ready = false; }
        var flag = await flags.GetAsync(CutoverTarget.FlagName, ct);
        if (flag == "true") { Say("the catalog is already active"); ready = false; }
        foreach (var p in await quiet.ProblemsAsync(ct)) { Say("NOT QUIET: " + p); ready = false; }
        var (manifest, bytes) = await InventoryAsync(ct);
        var legacyData = Classify(manifest, bytes);
        Say($"legacy: {manifest.Entries.Count} objects ({string.Join(", ", manifest.Entries.GroupBy(e => e.Store).Select(g => $"{g.Key} {g.Count()}"))}); {legacyData.Saves.Count} saves, {legacyData.Bundles.Count} bundles, {legacyData.Worlds.Published.Count} worlds");
        foreach (var f in Findings(legacyData)) { Say("FINDING " + f); ready = false; }
        Say($"catalog route: {await transport.GetAsync(CatalogWrite.Epoch, ct) ?? "absent (the apply bootstraps it)"}; flag {CutoverTarget.FlagName} = {flag ?? "unset"}; reserved concurrency: {(await fence.ReadConcurrencyAsync(ct))?.ToString() ?? "unreserved"}");
        Say($"to apply, confirm exactly: \"{target.Phrase}\"");
        return new("plan", ready ? CutoverOutcome.Done : CutoverOutcome.Refused, lines);
    }

    /// <summary>Refusals that need no change: scope, phrase, an unfinished run, the flag's current value, quiescence.</summary>
    private async Task<(bool Ok, string? Previous)> PreflightAsync(string confirm, string phrase, string requiredPrevious, CancellationToken ct)
    {
        if (!await InScope(ct)) return (false, null);
        if (confirm != phrase) { Say($"REFUSED: the confirmation must be exactly \"{phrase}\""); return (false, null); }
        if (await ReadJournalAsync(ct) is { Finished: false } open) { Say($"REFUSED: an earlier {open.Operation} {open.RunId} is unfinished at {open.Phase}; run recover"); return (false, null); }
        // A finished journal is only replaced (compare-and-swap on its ETag), never continued.
        journal = null;
        var previous = await flags.GetAsync(CutoverTarget.FlagName, ct);
        if ((previous ?? "false") != requiredPrevious) { Say($"REFUSED: {CutoverTarget.FlagName} is {previous ?? "unset"}, not {requiredPrevious}"); return (false, null); }
        if (await quiet.ProblemsAsync(ct) is { Count: > 0 } noisy) { foreach (var p in noisy) Say("REFUSED: not quiet: " + p); return (false, null); }
        return (true, previous);
    }

    /// <summary>Records the original state, then fences and confirms it. Returns the journal's run id.</summary>
    private async Task FenceAsync(string operation, string runId, string? previous, string targetFlag, CancellationToken ct)
    {
        var original = await fence.ReadConcurrencyAsync(ct);
        await JournalAsync("fencing", null, ct, new CutoverJournal(operation, runId, "", original, previous, targetFlag, null, DateTimeOffset.UtcNow, []));
        try { await fence.SetConcurrencyAsync(0, ct); }
        catch (Exception e) when (e is not HoldException) { throw new HoldException($"setting the reserved concurrency to 0 failed ({e.GetType().Name}); its state is unknown"); }
        if (await fence.ReadConcurrencyAsync(ct) != 0) throw new HoldException("the reserved concurrency doesn't read back as 0");
        await JournalAsync("fenced", null, ct);
        await fence.DrainAsync(ct);
        Say($"fenced: reserved concurrency 0 (was {original?.ToString() ?? "unreserved"}), drained");
    }

    /// <summary>Before any flag write: the flag must still be the previous value; then the exact original concurrency.</summary>
    private async Task StopSafelyAsync(string reason, CancellationToken ct)
    {
        string? now;
        try { now = await flags.GetAsync(CutoverTarget.FlagName, ct); }
        catch (Exception e) { throw new HoldException($"stopping ({reason}), the flag couldn't be read ({e.GetType().Name})"); }
        if (now != journal!.PreviousFlag) throw new HoldException($"stopping ({reason}), the flag reads {now ?? "unset"}, not the previous {journal.PreviousFlag ?? "unset"}");
        await RestoreAsync(reason, ct);
    }

    /// <summary>The original reserved concurrency restored exactly and read back, then the journal released.</summary>
    private async Task RestoreAsync(string? reason, CancellationToken ct)
    {
        var original = journal!.OriginalConcurrency;
        // Journaled first: a stale or concurrent run loses the compare-and-swap here and changes nothing.
        await JournalAsync("releasing", reason, ct);
        try { await fence.SetConcurrencyAsync(original, ct); }
        catch (Exception e) { throw new HoldException($"restoring the reserved concurrency failed ({e.GetType().Name})"); }
        if (await fence.ReadConcurrencyAsync(ct) != original) throw new HoldException("the reserved concurrency doesn't read back as the original");
        await JournalAsync("released", reason, ct);
        Say($"fence released: reserved concurrency {original?.ToString() ?? "unreserved"} again");
    }

    /// <summary>Writes the target flag and reads it back; a write that fails is resolved by reading, never assumed.</summary>
    private async Task SetFlagAsync(CancellationToken ct)
    {
        await JournalAsync("flag", null, ct);
        Exception? failed = null;
        try { await flags.PutAsync(CutoverTarget.FlagName, journal!.TargetFlag, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { failed = e; }
        string? now;
        try { now = await flags.GetAsync(CutoverTarget.FlagName, ct); }
        catch (Exception e) { throw new HoldException($"the flag write's outcome is unknown ({failed?.GetType().Name ?? "written"}, read-back {e.GetType().Name})"); }
        if (now == journal!.TargetFlag) { Say($"{CutoverTarget.FlagName} = {now} (read back)"); return; }
        if (failed is not null && now == journal.PreviousFlag) throw new StopException($"the flag write failed ({failed.GetType().Name}) and the flag is unchanged");
        throw new HoldException($"the flag reads {now ?? "unset"} after the write");
    }

    private sealed class StopException(string reason) : Exception(reason);

    private async Task FinishAsync(CancellationToken ct)
    {
        try { await fence.RecycleAsync($"{journal!.Operation} {journal.RunId}", ct); }
        catch (Exception e) when (e is not OperationCanceledException) { throw new HoldException($"the configuration update isn't confirmed ({e.GetType().Name})"); }
        await JournalAsync("recycled", null, ct);
        Say("configuration updated: every later invocation is a new instance");
        await RestoreAsync(null, ct);
    }

    /// <summary>Runs the fenced part; maps every way out to done, stopped (released, nothing changed) or held.</summary>
    private async Task<CutoverOutcome> FencedAsync(Func<Task> fenceStep, Func<Task<bool>> work, CancellationToken ct)
    {
        try
        {
            await fenceStep();
            if (!await work()) { await StopSafelyAsync("refused under the fence", ct); return CutoverOutcome.Stopped; }
            await SetFlagAsync(ct);
            await FinishAsync(ct);
            return CutoverOutcome.Done;
        }
        catch (HoldException hold) { return await HoldAsync(hold.Message); }
        catch (OperationCanceledException) { return await HoldAsync("cancelled"); }
        catch (Exception e)
        {
            Say("STOPPED: " + e.Message);
            if (journal is null) { Say("nothing was fenced: the journal was never written"); return CutoverOutcome.Stopped; }
            if (journal.Phase is "fencing") return await HoldAsync($"stopped while fencing ({e.GetType().Name})");
            try { await StopSafelyAsync(e is StopException ? e.Message : $"stopped: {e.Message}", CancellationToken.None); return CutoverOutcome.Stopped; }
            catch (HoldException hold) { return await HoldAsync(hold.Message); }
        }
    }

    private async Task<CutoverOutcome> HoldAsync(string reason)
    {
        Say($"HELD: {reason}. The fence stays on; run recover with --confirm \"recover {journal?.RunId}\".");
        try { if (journal is not null) await JournalAsync(journal.Phase, "held: " + reason, CancellationToken.None); }
        catch (Exception e) { Say($"the journal couldn't record the hold ({e.GetType().Name}); it still shows {journal?.Phase}"); }
        return CutoverOutcome.Held;
    }

    internal async Task<CutoverReport> ApplyAsync(string? confirm, CancellationToken ct)
    {
        var (ok, previous) = await PreflightAsync(confirm ?? "", target.Phrase, "false", ct);
        if (!ok) return new("apply", CutoverOutcome.Refused, lines);
        var (pre, _) = await InventoryAsync(ct);
        var runId = pre.Digest()[..16];
        var outcome = await FencedAsync(() => FenceAsync("apply", runId, previous, "true", ct), async () =>
        {
            var (manifest, bytes) = await InventoryAsync(ct);
            Say($"snapshot {manifest.Digest()[..16]}: {manifest.Entries.Count} objects");
            var legacyData = Classify(manifest, bytes);
            if (Findings(legacyData) is { Count: > 0 } findings) { foreach (var f in findings) Say("FINDING " + f); return false; }
            var backupId = manifest.Digest()[..16];
            await BackupAsync(backupId, manifest, bytes, ct);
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
            if (await fence.ReadConcurrencyAsync(ct) != 0) throw new HoldException("the fence is no longer on");
            var (after, _) = await InventoryAsync(ct);
            if (after.Digest() != manifest.Digest()) throw new InvalidOperationException("the legacy stores changed during the cutover (a writer wasn't fenced)");
            Say("no drift: sizes, content, types, metadata and ETags are exactly the snapshot's");
            var seq = long.Parse(await transport.GetAsync(AsyncCatalog.Phys(Generation, AsyncCatalog.SeqKey), ct) ?? "0");
            await RecordAsync(new CutoverRecord(backupId, manifest.Digest(), Generation, seq, DateTimeOffset.UtcNow, target.Phrase), ct);
            Say($"cutover recorded at catalog sequence {seq}");
            return true;
        }, ct);
        return new("apply", outcome, lines);
    }

    internal async Task<CutoverReport> RollbackAsync(string? confirm, CancellationToken ct)
    {
        var (ok, previous) = await PreflightAsync(confirm ?? "", target.RollbackPhrase, "true", ct);
        if (!ok) return new("rollback", CutoverOutcome.Refused, lines);
        var (record, _) = await PostCutoverAsync(ct);
        if (record is null) { Say("REFUSED: no cutover is recorded"); return new("rollback", CutoverOutcome.Refused, lines); }
        var outcome = await FencedAsync(() => FenceAsync("rollback", record.RunId, previous, "false", ct), async () =>
        {
            // Fenced, so nothing new can be accepted between this check and the flag.
            var (_, after) = await PostCutoverAsync(ct);
            if (after.Count > 0) { Say($"REFUSED: {after.Count} changes were accepted after the cutover; rolling back would hide them. Keep the catalog authoritative."); return false; }
            return true;
        }, ct);
        return new("rollback", outcome, lines);
    }

    /// <summary>Continues a held or crashed run from what the journal and the real state say; never guesses.</summary>
    internal async Task<CutoverReport> RecoverAsync(string? confirm, CancellationToken ct)
    {
        if (!await InScope(ct)) return new("recover", CutoverOutcome.Refused, lines);
        if (await ReadJournalAsync(ct) is not { Finished: false } open) { Say("nothing to recover"); return new("recover", CutoverOutcome.Refused, lines); }
        if (confirm != $"recover {open.RunId}") { Say($"REFUSED: the confirmation must be exactly \"recover {open.RunId}\""); return new("recover", CutoverOutcome.Refused, lines); }
        Say($"recovering {open.Operation} {open.RunId} from {open.Phase}{(open.Reason is null ? "" : $" ({open.Reason})")}");
        try
        {
            var concurrency = await fence.ReadConcurrencyAsync(ct);
            var flag = await flags.GetAsync(CutoverTarget.FlagName, ct);
            Say($"real state: reserved concurrency {concurrency?.ToString() ?? "unreserved"}, flag {flag ?? "unset"}");
            if (open.Phase == "fencing" && concurrency == open.OriginalConcurrency && open.OriginalConcurrency != 0)
            {
                if (flag != open.PreviousFlag) throw new HoldException($"never fenced, but the flag reads {flag ?? "unset"}");
                await JournalAsync("released", "never fenced", ct);
                return new("recover", CutoverOutcome.Stopped, lines);
            }
            if (open.Phase == "releasing" && concurrency == open.OriginalConcurrency)
            {
                await JournalAsync("released", "recovered: the restore had happened", ct);
                return new("recover", flag == open.TargetFlag ? CutoverOutcome.Done : CutoverOutcome.Stopped, lines);
            }
            if (concurrency != 0) throw new HoldException($"the fence isn't on (reserved concurrency {concurrency?.ToString() ?? "unreserved"}) and the run didn't finish; check by hand");
            if (flag == open.TargetFlag && open.Phase is "flag" or "recycled" or "releasing")
            {
                // The flag is the target, and it is only written after the import verified and the cutover was recorded.
                var recycled = open.History.Any(h => h.EndsWith(" recycled", StringComparison.Ordinal));
                if (!recycled) await FinishAsync(ct); else await RestoreAsync(null, ct);
                return new("recover", CutoverOutcome.Done, lines);
            }
            if (flag == open.PreviousFlag)
            {
                await RestoreAsync("recovered: nothing changed", ct);
                return new("recover", CutoverOutcome.Stopped, lines);
            }
            throw new HoldException($"the flag reads {flag ?? "unset"}, which is neither the previous nor the target value at phase {open.Phase}");
        }
        catch (HoldException hold) { return new("recover", await HoldAsync(hold.Message), lines); }
        catch (Exception e) when (e is not OperationCanceledException) { return new("recover", await HoldAsync($"recover couldn't read the real state ({e.GetType().Name})"), lines); }
    }

    /// <summary>The cutover record, create-only; a resumed run finds the same record (all but its time) and keeps it.</summary>
    private async Task RecordAsync(CutoverRecord record, CancellationToken ct)
    {
        var key = $"cutover/{record.RunId}/record-{record.SeqAfterImport}.json";
        try { await backup.UploadAsync(key, new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(record, Json)), new BlobWriteOptions("application/json", null, BlobWriteCondition.IfNotExists), ct); }
        catch (BlobConditionFailedException)
        {
            var existing = await backup.DownloadAsync(key, ct) is { } blob ? JsonSerializer.Deserialize<CutoverRecord>(blob.Content.ToArray(), Json) : null;
            if (existing is null || existing with { At = record.At } != record) throw new InvalidOperationException($"{key} already holds a different record");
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
            try { await backup.UploadAsync(key, new MemoryStream(data), new BlobWriteOptions(e.ContentType ?? "application/octet-stream", e.Metadata, BlobWriteCondition.IfNotExists), ct); written++; }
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
        if (!await InScope(ct)) return new("rollback-check", CutoverOutcome.Refused, lines);
        var (record, after) = await PostCutoverAsync(ct);
        if (record is null) { Say("no cutover is recorded"); return new("rollback-check", CutoverOutcome.Refused, lines); }
        Say($"cutover {record.RunId} at sequence {record.SeqAfterImport}; {after.Count} accepted changes since");
        foreach (var e in after) Say($"  #{e.Seq} {e.OperationId}: {string.Join(", ", e.Ops.Select(o => o.Key).Where(k => !k.StartsWith("receipt/", StringComparison.Ordinal)))}");
        var safe = after.Count == 0;
        Say(safe ? "rollback is safe: nothing was accepted after the cutover" : "rollback is BLOCKED: these saves and publishes exist only in the catalog and would be hidden; keep the catalog authoritative (fix forward)");
        return new("rollback-check", safe ? CutoverOutcome.Done : CutoverOutcome.Refused, lines);
    }
}
