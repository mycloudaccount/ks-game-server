using System.Text.Json;

namespace LegacyExtract;

public sealed class Progress
{
    public string DevDigest { get; set; } = "";
    public string Generation { get; set; } = "";
    public int PrefixIndex { get; set; }
    public string? Token { get; set; }
    /// <summary>Token that produced the last stored page, and the exact items it returned. Re-checked on resume.</summary>
    public string? LastPageToken { get; set; }
    public List<string> LastPageSignature { get; set; } = [];
    public List<string> SeenTokens { get; set; } = [];
    public string? LastKey { get; set; }
    public List<Entry> Entries { get; set; } = [];
    public List<Finding> Findings { get; set; } = [];
    public Dictionary<string, string> NormalizedIds { get; set; } = [];
    public long Bytes { get; set; }
    public int MetadataRows { get; set; }
    public int Heads { get; set; }
    public int Pages { get; set; }
    public int Restarts { get; set; }
    public double ElapsedSeconds { get; set; }
    /// <summary>Every listed row counts toward the object cap, including unclassifiable ones.</summary>
    public int Listed { get; set; }
    /// <summary>Unclassifiable rows (key|size|etag|version). Re-checked on the second pass so a new one cannot hide.</summary>
    public List<string> Unclassified { get; set; } = [];
}

public interface IProgressStore
{
    Progress? Load();
    void Save(Progress progress);
}

public sealed class MemoryProgressStore : IProgressStore
{
    private string? _json;
    public Progress? Load() => _json is null ? null : JsonSerializer.Deserialize<Progress>(_json);
    public void Save(Progress progress) => _json = JsonSerializer.Serialize(progress);
}

public sealed class FileProgressStore(string path) : IProgressStore
{
    public Progress? Load() => File.Exists(path) ? JsonSerializer.Deserialize<Progress>(File.ReadAllText(path)) : null;
    public void Save(Progress progress)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(progress));
        File.Move(temp, path, overwrite: true);
    }
}

public sealed class SystemClock : IClock
{
    private readonly System.Diagnostics.Stopwatch _watch = System.Diagnostics.Stopwatch.StartNew();
    public TimeSpan Elapsed => _watch.Elapsed;
}

public static class Inventory
{
    public const int PageSize = 64;
    public const int MaxRestarts = 1;

    public static void ValidateManifest(DevManifest dev, IExtractSource data, IExtractSource? chunks)
    {
        if (!dev.SignedOff) throw new ExtractRefusal("manifest.unsigned", "The dev manifest is not signed off.");
        if (string.IsNullOrWhiteSpace(dev.Account) || string.IsNullOrWhiteSpace(dev.Region)
            || string.IsNullOrWhiteSpace(dev.Bucket) || string.IsNullOrWhiteSpace(dev.SourceGeneration))
            throw new ExtractRefusal("manifest.incomplete", "Account, region, bucket and source generation are required.");
        if (dev.PrefixAllowlist.Count == 0) throw new ExtractRefusal("manifest.noPrefixes", "At least one allowed prefix is required.");
        foreach (var prefix in dev.PrefixAllowlist)
        {
            if (!prefix.EndsWith('/') || !Keys.Roots.Any(root => prefix.StartsWith(root, StringComparison.Ordinal)))
                throw new ExtractRefusal("manifest.badPrefix", $"Prefix '{prefix}' is not an approved legacy root.");
        }
        if (dev.PrefixAllowlist.Distinct(StringComparer.Ordinal).Count() != dev.PrefixAllowlist.Count)
            throw new ExtractRefusal("manifest.duplicatePrefix", "Prefixes must be unique.");
        foreach (var inner in dev.PrefixAllowlist)
            foreach (var outer in dev.PrefixAllowlist)
                if (inner != outer && inner.StartsWith(outer, StringComparison.Ordinal))
                    throw new ExtractRefusal("manifest.overlappingPrefix", $"Prefix '{inner}' is inside '{outer}', so its rows would be listed twice.");
        if (dev.Caps.Heads <= 0 || dev.Caps.Objects <= 0 || dev.Caps.MetadataRows <= 0 || dev.Caps.Bytes <= 0 || dev.Caps.TimeSeconds <= 0)
            throw new ExtractRefusal("manifest.badCaps", "Every cap must be positive.");
        Match(dev.Account, dev.Region, dev.Bucket, data.Identity, "data");
        var wantsChunks = dev.PrefixAllowlist.Any(p => p.StartsWith(Keys.ChunksRoot, StringComparison.Ordinal));
        if (wantsChunks)
        {
            if (string.IsNullOrWhiteSpace(dev.ChunksBucket) || chunks is null)
                throw new ExtractRefusal("manifest.noChunksBucket", "A chunks prefix needs a chunks bucket.");
            Match(dev.Account, dev.Region, dev.ChunksBucket, chunks.Identity, "chunks");
        }
    }

    private static void Match(string account, string region, string bucket, Identity actual, string role)
    {
        if (actual.Account != account || actual.Region != region || actual.Bucket != bucket)
            throw new ExtractRefusal("identity.mismatch", $"The {role} source is not the manifest's account, region and bucket.");
    }

    /// <param name="stopAfterPages">Test hook: simulate an interruption after this many pages in this run.</param>
    public static async Task<Manifest> RunAsync(
        DevManifest dev, IExtractSource data, IExtractSource? chunks, IProgressStore store, IClock clock,
        ChunkReference? chunkReference, CancellationToken ct = default, int? stopAfterPages = null)
    {
        ValidateManifest(dev, data, chunks);
        var devDigest = dev.Digest();
        var progress = store.Load();
        Budget budget;
        if (progress is null)
        {
            progress = new Progress { DevDigest = devDigest, Generation = dev.SourceGeneration };
            budget = new Budget(clock, dev.Caps.TimeSeconds);
            store.Save(progress);
        }
        else
        {
            if (progress.DevDigest != devDigest || progress.Generation != dev.SourceGeneration)
                throw new ExtractRefusal("resume.differentManifest", "Saved progress belongs to a different manifest.");
            progress.Restarts++;
            if (progress.Restarts > MaxRestarts) throw new ExtractRefusal("caps.restarts", "More than one restart in this run.");
            budget = new Budget(clock, dev.Caps.TimeSeconds, progress.ElapsedSeconds);
            await RecheckLastPageAsync(dev, data, chunks, progress, budget, ct);
            budget.Check();
            store.Save(progress);
        }

        var thisRunPages = 0;
        while (progress.PrefixIndex < dev.PrefixAllowlist.Count)
        {
            var prefix = dev.PrefixAllowlist[progress.PrefixIndex];
            var source = SourceFor(prefix, data, chunks);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                budget.Check();
                var token = progress.Token;
                var page = await budget.RunAsync(t => source.ListAsync(prefix, token, PageSize, t), ct);
                if (page.Items.Count > PageSize) throw new ExtractRefusal("page.tooLarge", "The source returned more than the page size.");
                foreach (var item in page.Items)
                {
                    if (!item.Key.StartsWith(prefix, StringComparison.Ordinal))
                        throw new ExtractRefusal("page.outsidePrefix", $"'{item.Key}' is outside '{prefix}'.");
                    if (progress.LastKey is not null && string.CompareOrdinal(item.Key, progress.LastKey) <= 0)
                        throw new ExtractRefusal("page.notAscending", "Keys repeated or went backwards, so the cursor cannot be trusted.");
                    progress.LastKey = item.Key;
                    budget.Check();
                    await AddAsync(dev, source, SourceName(prefix), item, progress, budget, ct);
                }
                progress.LastPageToken = token;
                progress.LastPageSignature = page.Items.Select(Signature).ToList();
                progress.Pages++;
                thisRunPages++;
                if (page.Next is not null)
                {
                    if (progress.SeenTokens.Contains(page.Next) || page.Next == token)
                        throw new ExtractRefusal("cursor.loop", "The source repeated a continuation token.");
                    progress.SeenTokens.Add(page.Next);
                }
                progress.Token = page.Next;
                if (page.Next is null)
                {
                    progress.PrefixIndex++;
                    progress.SeenTokens = [];
                    progress.LastKey = null;
                    progress.LastPageToken = null;
                    progress.LastPageSignature = [];
                }
                progress.ElapsedSeconds = budget.Used;
                store.Save(progress);
                if (stopAfterPages is { } stop && thisRunPages >= stop) throw new OperationCanceledException("Simulated interruption.");
                if (page.Next is null) break;
            }
        }

        await SecondPassAsync(dev, data, chunks, progress, budget, ct);
        var entries = progress.Entries.OrderBy(e => e.Source, StringComparer.Ordinal).ThenBy(e => e.Key, StringComparer.Ordinal).ToList();
        var findings = new List<Finding>(progress.Findings);
        findings.AddRange(await Verifier.VerifyAsync(entries, CheckedReader(data, chunks, budget), chunkReference, dev.AllowedScopes, ct));
        var sorted = Manifest.SortFindings(findings);
        budget.Check();
        return new Manifest(dev.SourceGeneration, devDigest, entries, sorted, Manifest.ComputeDigest(dev.SourceGeneration, devDigest, entries, sorted));
    }

    private static string Signature(ObjectInfo i) => $"{i.Key}|{i.Size}|{i.ETag}|{i.VersionId}";

    private static IExtractSource SourceFor(string prefix, IExtractSource data, IExtractSource? chunks) =>
        prefix.StartsWith(Keys.ChunksRoot, StringComparison.Ordinal) ? chunks! : data;

    private static string SourceName(string prefix) => prefix.StartsWith(Keys.ChunksRoot, StringComparison.Ordinal) ? "chunks" : "data";

    /// <summary>A reader that spends the shared time budget and refuses any re-read that differs from the frozen entry.</summary>
    public static Func<Entry, CancellationToken, Task<ObjectData?>> CheckedReader(IExtractSource data, IExtractSource? chunks, Budget budget) =>
        async (entry, ct) =>
        {
            budget.Check();
            var read = await budget.RunAsync(t => (entry.Source == "chunks" ? chunks! : data).ReadAsync(entry.Key, t), ct)
                ?? throw new ExtractRefusal("drift.verify", $"'{entry.Key}' disappeared before it could be verified.");
            if (entry.Mismatch(read) is { } why)
                throw new ExtractRefusal("drift.verify", $"'{entry.Key}' changed ({why}) since the first pass.");
            return read;
        };

    private static async Task AddAsync(DevManifest dev, IExtractSource source, string sourceName, ObjectInfo item, Progress progress, Budget budget, CancellationToken ct)
    {
        // Every listed row, classified or not, spends the object and byte caps.
        if (progress.Listed + 1 > dev.Caps.Objects) throw new ExtractRefusal("caps.objects", "The object cap was exceeded.");
        if (progress.Bytes + item.Size > dev.Caps.Bytes) throw new ExtractRefusal("caps.bytes", "The byte cap was exceeded.");
        progress.Listed++;

        var classified = Keys.Classify(item.Key);
        if (classified.Problem is not null)
        {
            progress.Bytes += item.Size;
            progress.Unclassified.Add($"{sourceName}|{Signature(item)}");
            progress.Findings.Add(new("error", classified.Problem, item.Key, "Unclassifiable key. Stop for review."));
            return;
        }
        var data = await budget.RunAsync(t => source.ReadAsync(item.Key, t), ct) ?? throw new ExtractRefusal("object.vanished", $"'{item.Key}' was listed but cannot be read.");
        if (data.Info.ETag != item.ETag || data.Info.VersionId != item.VersionId)
            throw new ExtractRefusal("etag.changed", $"'{item.Key}' changed while it was being read.");
        if (data.Bytes.LongLength != item.Size) throw new ExtractRefusal("size.changed", $"'{item.Key}' size differs from its listing.");
        var rows = 1 + data.Metadata.Count;
        if (progress.MetadataRows + rows > dev.Caps.MetadataRows) throw new ExtractRefusal("caps.metadata", "The metadata row cap was exceeded.");
        if (classified.Kind == Kind.WorldHead && progress.Heads + 1 > dev.Caps.Heads) throw new ExtractRefusal("caps.heads", "The published head cap was exceeded.");

        var normalized = $"{sourceName}|{classified.Kind}|{classified.Scope}|{Keys.NormalizeId(classified.Id ?? "")}|{classified.Part}";
        if (classified.Kind is not (Kind.Upload or Kind.Chunk) && progress.NormalizedIds.TryGetValue(normalized, out var other))
        {
            progress.Findings.Add(new("error", "id.duplicateNormalized", item.Key, $"Normalizes to the same ID as '{other}'."));
        }
        else
        {
            progress.NormalizedIds[normalized] = item.Key;
        }

        progress.Bytes += item.Size;
        progress.MetadataRows += rows;
        if (classified.Kind == Kind.WorldHead) progress.Heads++;
        progress.Entries.Add(new Entry(
            sourceName, item.Key, item.Size, item.ETag, item.VersionId, Hashing.Sha256(data.Bytes), data.ContentType,
            new SortedDictionary<string, string>(data.Metadata.ToDictionary(p => p.Key, p => p.Value), StringComparer.Ordinal),
            classified.Kind, classified.Scope, classified.Id, classified.Part));
    }

    private static async Task RecheckLastPageAsync(DevManifest dev, IExtractSource data, IExtractSource? chunks, Progress progress, Budget budget, CancellationToken ct)
    {
        if (progress.LastPageSignature.Count == 0 || progress.PrefixIndex >= dev.PrefixAllowlist.Count) return;
        var prefix = dev.PrefixAllowlist[progress.PrefixIndex];
        var page = await budget.RunAsync(t => SourceFor(prefix, data, chunks).ListAsync(prefix, progress.LastPageToken, PageSize, t), ct);
        if (!page.Items.Select(Signature).SequenceEqual(progress.LastPageSignature))
            throw new ExtractRefusal("resume.drift", "The last verified page changed since the interruption.");
    }

    /// <summary>
    /// Lists everything again. Any row that is new, duplicated, out of order, outside its prefix, unclassifiable-but-unrecorded,
    /// or different in size, ETag, version, bytes, content type or metadata ends the run. Spends the same time budget.
    /// </summary>
    /// <summary>A fresh listing of every approved prefix must match the frozen entries exactly. Used by staging.</summary>
    internal static Task RelistAsync(DevManifest dev, IExtractSource data, IExtractSource? chunks, IReadOnlyList<Entry> entries, Budget budget, CancellationToken ct) =>
        SecondPassAsync(dev, data, chunks, new Progress { Entries = entries.ToList() }, budget, ct);

    private static async Task SecondPassAsync(DevManifest dev, IExtractSource data, IExtractSource? chunks, Progress progress, Budget budget, CancellationToken ct)
    {
        var expected = progress.Entries.ToDictionary(e => e.Source + "|" + e.Key, e => e);
        var expectedUnclassified = progress.Unclassified.ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var seenUnclassified = new HashSet<string>(StringComparer.Ordinal);
        var listed = 0;
        foreach (var prefix in dev.PrefixAllowlist)
        {
            var source = SourceFor(prefix, data, chunks);
            var sourceName = SourceName(prefix);
            string? token = null, last = null;
            var tokens = new HashSet<string>();
            do
            {
                budget.Check();
                var page = await budget.RunAsync(t => source.ListAsync(prefix, token, PageSize, t), ct);
                if (page.Items.Count > PageSize) throw new ExtractRefusal("page.tooLarge", "The source returned more than the page size.");
                foreach (var item in page.Items)
                {
                    budget.Check();
                    if (!item.Key.StartsWith(prefix, StringComparison.Ordinal))
                        throw new ExtractRefusal("page.outsidePrefix", $"'{item.Key}' is outside '{prefix}'.");
                    if (last is not null && string.CompareOrdinal(item.Key, last) <= 0)
                        throw new ExtractRefusal("page.notAscending", "Second-pass keys repeated or went backwards.");
                    last = item.Key;
                    if (++listed > dev.Caps.Objects) throw new ExtractRefusal("caps.objects", "The second pass listed more rows than the object cap.");
                    var id = sourceName + "|" + item.Key;
                    if (Keys.Classify(item.Key).Problem is not null)
                    {
                        var row = $"{sourceName}|{Signature(item)}";
                        if (!expectedUnclassified.Contains(row)) throw new ExtractRefusal("drift.secondPass", $"Unclassifiable key '{item.Key}' appeared or changed after the first pass.");
                        if (!seenUnclassified.Add(row)) throw new ExtractRefusal("drift.secondPass", $"'{item.Key}' was listed twice.");
                        continue;
                    }
                    if (!expected.TryGetValue(id, out var entry))
                        throw new ExtractRefusal("drift.secondPass", $"'{item.Key}' appeared after the first pass.");
                    if (!seen.Add(id)) throw new ExtractRefusal("drift.secondPass", $"'{item.Key}' was listed twice.");
                    if (entry.ETag != item.ETag || entry.Size != item.Size || entry.VersionId != item.VersionId)
                        throw new ExtractRefusal("drift.secondPass", $"'{item.Key}' changed after the first pass.");
                    var read = await budget.RunAsync(t => source.ReadAsync(item.Key, t), ct);
                    if (read is null) throw new ExtractRefusal("drift.secondPass", $"'{item.Key}' disappeared after the first pass.");
                    if (entry.Mismatch(read) is { } why) throw new ExtractRefusal("drift.secondPass", $"'{item.Key}' changed ({why}) after the first pass.");
                }
                token = page.Next;
                if (token is not null && !tokens.Add(token)) throw new ExtractRefusal("cursor.loop", "The source repeated a continuation token.");
            }
            while (token is not null);
        }
        var missing = expected.Keys.FirstOrDefault(k => !seen.Contains(k)) ?? expectedUnclassified.FirstOrDefault(k => !seenUnclassified.Contains(k));
        if (missing is not null) throw new ExtractRefusal("drift.secondPass", $"'{missing}' disappeared after the first pass.");
    }
}
