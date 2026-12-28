using System.Text.Json;
using KingdomStack.World;

namespace KingdomStackServer.Api.Publishing;

// #155 world import for the cache/import gate: legacy published worlds (the S3 worlds bucket written by WorldRegistry
// in ordinary mode) become isolated-registry rows, so the same player URLs keep serving the same bytes after the switch.
// Every version ever published is imported (chunk URLs name versions, so history must keep resolving); heads keep
// their published record exactly; game links keep their world. Nothing is chosen silently: unreadable or mismatched
// versions, heads without their version, and ambiguous or contradictory links are blocking findings. The chunk cache
// bucket is never read, written or purged by the import. Internal and unwired: no startup path, route or registration.

/// <summary>The legacy worlds bucket, read verbatim: published/{world}.json, versions/{hash}.json, games/{owner}/{game}.json.</summary>
internal sealed record LegacyWorlds(
    IReadOnlyDictionary<string, byte[]> Published,
    IReadOnlyDictionary<string, byte[]> Versions,
    IReadOnlyList<(string Owner, string Game, byte[] Link)> Links);

internal sealed record WorldImportReport(int Committed, int AlreadyPresent, IReadOnlyList<ImportFinding> Notes);

internal static class WorldImport
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>At most this many versions per world, so one world's import fits one catalog transaction.</summary>
    internal const int MaxVersionsPerWorld = 90;
    internal const int MaxObjects = 8192;
    internal const long MaxBytes = 128L * 1024 * 1024;

    private sealed record LegacyLink(string WorldId);

    private sealed record Plan(
        string World,
        List<(string Hash, WorldDefinition Definition)> Versions,
        PublishedWorld? Head,
        (string Owner, string Game)? Link);

    private static T? Parse<T>(byte[] bytes) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(bytes, Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>Blocking findings (sorted), the per-world plan, and informational notes.</summary>
    private static (List<ImportFinding> Findings, List<Plan> Plans, List<ImportFinding> Notes) Analyse(LegacyWorlds legacy)
    {
        var findings = new List<ImportFinding>();
        var notes = new List<ImportFinding>();
        var versions = new Dictionary<string, WorldDefinition>(StringComparer.Ordinal);
        foreach (var (hash, bytes) in legacy.Versions)
        {
            var definition = Parse<WorldDefinition>(bytes);
            if (definition is null || definition.Scenes is null) findings.Add(new("world.badVersion", "", "version", hash, "The version file is unreadable."));
            else if (definition.VersionHash != hash) findings.Add(new("world.badVersion", "", "version", hash, $"The definition hashes to {definition.VersionHash}."));
            else versions[hash] = definition;
        }
        var heads = new Dictionary<string, PublishedWorld>(StringComparer.Ordinal);
        foreach (var (world, bytes) in legacy.Published)
        {
            var head = Parse<PublishedWorld>(bytes);
            if (head is null || head.WorldId != world) { findings.Add(new("world.badHead", "", "head", world, "The published record is unreadable or names another world.")); continue; }
            if (!versions.TryGetValue(head.Version, out var definition)) { findings.Add(new("world.missingVersion", head.OwnerKey, "head", world, $"Version {head.Version} is not in the bucket.")); continue; }
            if (definition.Id != world) { findings.Add(new("world.headMismatch", head.OwnerKey, "head", world, $"Version {head.Version} is world '{definition.Id}'.")); continue; }
            heads[world] = head;
        }
        // Bounded input: the frozen manifest's caps across versions, heads and links.
        if (legacy.Versions.Count + legacy.Published.Count + legacy.Links.Count > MaxObjects
            || legacy.Versions.Values.Concat(legacy.Published.Values).Concat(legacy.Links.Select(l => l.Link)).Sum(b => (long)b.Length) > MaxBytes)
            return ([new("import.caps", "", "worlds", "input", $"Over {MaxObjects} objects or {MaxBytes} bytes.")], [], []);
        foreach (var key in legacy.Links.GroupBy(l => (l.Owner, l.Game)).Where(g => g.Count() > 1))
            findings.Add(new("world.duplicateLinkKey", key.Key.Owner, "link", key.Key.Game, $"{key.Count()} links exist for this owner and game."));
        var links = new Dictionary<string, (string Owner, string Game)>(StringComparer.Ordinal);
        foreach (var group in legacy.Links.Select(l => (l.Owner, l.Game, Target: Parse<LegacyLink>(l.Link)?.WorldId)).GroupBy(l => l.Target ?? ""))
        {
            if (group.Key == "") { foreach (var l in group) findings.Add(new("world.badLink", l.Owner, "link", l.Game, "The game link is unreadable.")); continue; }
            if (group.Count() > 1) { findings.Add(new("world.ambiguousLink", "", "link", group.Key, $"{group.Count()} games link to this world.")); continue; }
            var link = group.Single();
            if (heads.TryGetValue(group.Key, out var head) && (head.OwnerKey != link.Owner || head.GameId != link.Game))
            { findings.Add(new("world.linkMismatch", link.Owner, "link", link.Game, $"The world '{group.Key}' was published by another owner or game.")); continue; }
            if (!heads.ContainsKey(group.Key) && !versions.Values.Any(v => v.Id == group.Key))
            { findings.Add(new("world.orphanLink", link.Owner, "link", link.Game, $"No version of world '{group.Key}' exists.")); continue; }
            links[group.Key] = (link.Owner, link.Game);
        }
        var plans = new List<Plan>();
        foreach (var world in versions.Values.Select(v => v.Id).Concat(heads.Keys).Distinct(StringComparer.Ordinal).OrderBy(w => w, StringComparer.Ordinal))
        {
            var own = versions.Where(v => v.Value.Id == world).OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => (v.Key, v.Value)).ToList();
            if (own.Count > MaxVersionsPerWorld) { findings.Add(new("world.tooManyVersions", "", "world", world, $"{own.Count} versions; at most {MaxVersionsPerWorld} import in one transaction.")); continue; }
            heads.TryGetValue(world, out var head);
            (string, string)? link = links.TryGetValue(world, out var l) ? l : null;
            if (head != null && link == null) notes.Add(new("world.headWithoutLink", head.OwnerKey, "head", world, "Published without a game link; a republish would create a new world."));
            if (head == null && link == null) notes.Add(new("world.historyOnly", "", "world", world, "Versions only (unpublished, no link); imported so their chunk URLs keep resolving."));
            plans.Add(new Plan(world, own, head, link));
        }
        return (findings.OrderBy(f => f.Code, StringComparer.Ordinal).ThenBy(f => f.Subject, StringComparer.Ordinal).ToList(), plans, notes);
    }

    internal static IReadOnlyList<ImportFinding> Check(LegacyWorlds legacy) => Analyse(legacy).Findings;

    private static string VersionKey(string hash) => "version/" + hash;
    private static string HeadKey(string world) => "head/" + world;
    private static string LinkKey(string owner, string game) => "game/" + PublicationIndex.Id(owner, "game", game);

    private static CommittedVersion Committed(WorldDefinition definition, string hash, IPlacementObjects store, out byte[] artifact)
    {
        var key = $"{PlacementPlan.Version}/{ChunkJson.FormatVersion}/{definition.CanonicalDigest()}";
        artifact = new PlacementSession.Revision(definition, hash, key, default).Freeze();
        return new CommittedVersion(definition.Id, key, new BlobRef(System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(artifact)), artifact.Length));
    }

    /// <summary>
    /// Imports every world (its versions, head and link) in one transaction per world. Refuses while there are findings.
    /// A re-run after an interruption skips worlds already imported identically and continues; a different row at an
    /// imported key stops it with import.conflict. Heads keep the legacy published record byte-for-byte in meaning.
    /// </summary>
    internal static WorldImportReport Apply(LegacyWorlds legacy, IPlacementObjects store)
    {
        var (findings, plans, notes) = Analyse(legacy);
        if (findings.Count > 0) throw new ImportBlocked(findings);
        int committed = 0, present = 0;
        foreach (var plan in plans)
        {
            var expected = Expected(plan, store, stage: true);
            var state = store.Snapshot([CatalogWrite.Epoch, .. expected.Keys]);
            bool Matches(string key, string body, string value) => key.StartsWith("version/", StringComparison.Ordinal) ? SameVersion(body, value) : SameRow(body, value);
            var same = expected.All(e => state.Body(e.Key) is { } body && Matches(e.Key, body, e.Value));
            if (same) { present++; continue; }
            var conflict = expected.FirstOrDefault(e => state.Body(e.Key) is { } body && !Matches(e.Key, body, e.Value));
            if (conflict.Key != null) throw new ImportBlocked([new("import.conflict", plan.Link?.Owner ?? "", "world", plan.World, $"The registry already holds a different row at {conflict.Key}.")]);
            var write = state.Write();
            foreach (var (key, value) in expected)
                if (state.Body(key) is null) write.Add(key, null, value);
            write.Preflight();
            if (!store.Commit(write)) throw new PublicationConflict();
            committed++;
        }
        return new WorldImportReport(committed, present, notes);
    }

    /// <summary>
    /// Every imported row read back: versions (artifact digest and the world it thaws to), heads, links. Also lists
    /// registry rows under version/, head/ and game/ that the legacy bucket does not account for. Empty means reconciled.
    /// </summary>
    /// <param name="rowKeys">Every row key of the registry generation (a complete enumeration is required, so extra rows are always found).</param>
    internal static IReadOnlyList<ImportFinding> Verify(LegacyWorlds legacy, IPlacementObjects store, IEnumerable<string> rowKeys)
    {
        var (findings, plans, _) = Analyse(legacy);
        if (findings.Count > 0) return findings;
        var problems = new List<ImportFinding>();
        var accounted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plan in plans)
        {
            var expected = Expected(plan, store, stage: false);
            var state = store.Snapshot([CatalogWrite.Epoch, .. expected.Keys]);
            foreach (var (key, value) in expected)
            {
                accounted.Add(key);
                var body = state.Body(key);
                var same = body != null && (key.StartsWith("version/", StringComparison.Ordinal) ? SameVersion(body, value) : SameRow(body, value));
                if (!same) problems.Add(new("verify.world", plan.Link?.Owner ?? "", "world", plan.World, $"Row {key} is missing or differs."));
            }
            foreach (var (hash, definition) in plan.Versions)
            {
                var row = state.Get<CommittedVersion>(VersionKey(hash));
                if (row is null) continue;
                try
                {
                    var bytes = store.Fetch(row.Artifact, 32 * 1024 * 1024);
                    Committed(definition, hash, store, out var expectedArtifact);
                    if (!string.Equals(System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), row.Artifact.Digest, StringComparison.OrdinalIgnoreCase)
                        || !bytes.AsSpan().SequenceEqual(expectedArtifact))
                        problems.Add(new("verify.version", "", "version", hash, "The stored artifact's bytes differ from its digest or from the frozen legacy definition."));
                    var restored = PlacementSession.Revision.Thaw(bytes, row.World, row.Key, hash);
                    if (!restored.Describe((world, _) => world.CanonicalDigest() == definition.CanonicalDigest()))
                        problems.Add(new("verify.version", "", "version", hash, "The artifact thaws to another definition."));
                }
                catch (Exception e) when (e is InvalidDataException or KeyNotFoundException or JsonException)
                {
                    problems.Add(new("verify.version", "", "version", hash, "The artifact cannot be read back: " + e.Message));
                }
            }
        }
        // When the caller can list the registry's rows: anything under the imported prefixes that the bucket doesn't explain.
        foreach (var key in rowKeys.Where(k => (k.StartsWith("version/", StringComparison.Ordinal) || k.StartsWith("head/", StringComparison.Ordinal)
                     || k.StartsWith("game/", StringComparison.Ordinal)) && !accounted.Contains(k)).OrderBy(k => k, StringComparer.Ordinal))
            problems.Add(new("verify.extraRow", "", "row", key, "The registry holds a row the legacy bucket does not account for."));
        return problems;
    }

    private static Dictionary<string, string> Expected(Plan plan, IPlacementObjects store, bool stage)
    {
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (hash, definition) in plan.Versions)
        {
            var row = Committed(definition, hash, store, out var artifact);
            if (stage)
            {
                var staged = store.Stage(artifact);
                if (!string.Equals(staged.Digest, row.Artifact.Digest, StringComparison.OrdinalIgnoreCase) || staged.Length != row.Artifact.Length)
                    throw new InvalidDataException("The staged artifact differs from its digest.");
                row = row with { Artifact = staged };
            }

            rows[VersionKey(hash)] = JsonSerializer.Serialize(row);
        }
        var owner = plan.Head?.OwnerKey ?? plan.Link?.Owner;
        var game = plan.Head?.GameId ?? plan.Link?.Game;
        if (owner != null && game != null && (plan.Head != null || plan.Link != null))
            rows[HeadKey(plan.World)] = JsonSerializer.Serialize(new HeadRow(HeadRevision(plan), owner, game, plan.Head));
        if (plan.Link is { } link) rows[LinkKey(link.Owner, link.Game)] = JsonSerializer.Serialize(new WorldLink(link.Owner, link.Game, plan.World));
        return rows;
    }


    /// <summary>A deterministic head revision, so a re-run writes the same row and verification can compare it.</summary>
    private static string HeadRevision(Plan plan) =>
        PublicationIndex.Id(plan.World, "import-head", plan.Head?.Version ?? "unpublished")[..32].ToLowerInvariant();

    private static bool SameRow(string stored, string expected) => stored == expected;

    /// <summary>A version row matches on world, publication key and artifact length; the artifact itself is checked by thawing it.</summary>
    private static bool SameVersion(string stored, string expected)
    {
        var a = JsonSerializer.Deserialize<CommittedVersion>(stored);
        var b = JsonSerializer.Deserialize<CommittedVersion>(expected);
        return a != null && b != null && a.World == b.World && a.Key == b.Key && a.Artifact.Length == b.Artifact.Length;
    }
}
