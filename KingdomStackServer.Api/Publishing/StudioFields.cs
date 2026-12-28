using System.Text.Json;
using KingdomStackServer.Api.Storage;

namespace KingdomStackServer.Api.Publishing;

// #155 (#153 8137802119, rollback protection): an older Studio has no model for Effects or Story Screens, so when it
// reopens and saves a world that uses them, its save leaves them out. A current Studio says which fields it knows
// with X-Ks-Studio-Fields (effects-v1, story-screens-v1). A save that would remove a field the stored world has, from
// a client that doesn't declare knowing it, is refused (409 studio-fields) instead of silently dropping it. A client
// that declares the field may remove it on purpose. Worlds without these fields save exactly as before. The check
// runs against the exact stored revision the write replaces (the catalog's compare-and-swap, or the legacy object's
// ETag), so a concurrent save can't slip between the check and the write.
internal static class StudioFields
{
    internal const string Header = "X-Ks-Studio-Fields";
    internal const string Outcome = "studio-fields";

    private static JsonElement? Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? v : null;

    private static int MarkerScreens(JsonElement save)
    {
        var count = 0;
        if (Prop(save, "scenes") is not { ValueKind: JsonValueKind.Array } scenes) return 0;
        foreach (var scene in scenes.EnumerateArray())
        {
            if ((Prop(scene, "scene") is { } body ? Prop(body, "generation") : null) is not { } generation) continue;
            if (Prop(generation, "start") is { } start && Prop(start, "cutaway") is not null) count++;
            foreach (var list in new[] { "checkpoints", "arrivals", "exits" })
                if (Prop(generation, list) is { ValueKind: JsonValueKind.Array } markers)
                    foreach (var marker in markers.EnumerateArray())
                        if (Prop(marker, "cutaway") is not null) count++;
        }
        return count;
    }

    /// <summary>What each declared field protects: a name for the message and how many uses a save has.</summary>
    private static readonly (string Token, string What, Func<JsonElement, int> Uses)[] Fields =
    [
        ("effects-v1", "Effects", save => Prop(save, "game") is { } g && Prop(g, "effects") is not null ? 1 : 0),
        ("story-screens-v1", "Story Screens", save =>
            (Prop(save, "game") is { } g && Prop(g, "cutaways") is { ValueKind: JsonValueKind.Array } c ? c.GetArrayLength() : 0)
            + (Prop(save, "game") is { } o && Prop(o, "opening") is not null ? 1 : 0)
            + MarkerScreens(save)),
    ];

    internal static IReadOnlySet<string> Declared(string? header) =>
        (header ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(t => t.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether a client with this header declares every protected field (then nothing needs reading).</summary>
    internal static bool DeclaresAll(string? header) { var d = Declared(header); return Fields.All(f => d.Contains(f.Token)); }

    private static JsonElement? Parse(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return null;
        try { using var doc = JsonDocument.Parse(bytes); return doc.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The refusal message when writing <paramref name="next"/> over <paramref name="prior"/> would remove a field the
    /// client doesn't declare, or null. A prior that isn't JSON (an upload) protects nothing.
    /// </summary>
    internal static string? Refusal(byte[]? prior, byte[] next, string? header)
    {
        if (Parse(prior) is not { } before) return null;
        var declared = Declared(header);
        var after = Parse(next);
        var lost = Fields.Where(f => !declared.Contains(f.Token) && f.Uses(before) > 0 && (after is not { } a || f.Uses(a) == 0)).Select(f => f.What).ToList();
        return lost.Count == 0 ? null
            : $"This world uses {string.Join(" and ", lost)}, which this version of Studio can't keep: saving would remove them. Reload Studio to get the current version, then save again.";
    }

    /// <summary>
    /// A legacy (object store) save at a save path from a client that doesn't declare every field: read the stored
    /// object, refuse a save that would drop a field, and write only if the object is still the one read (its ETag,
    /// or absent). A client that declares every field writes exactly as before.
    /// </summary>
    internal static async Task<StoredBlobProperties> GuardedUploadAsync(IBlobStore store, string blobName, byte[] next, BlobWriteOptions options, string? header, CancellationToken ct)
    {
        if (DeclaresAll(header)) return await store.UploadAsync(blobName, new MemoryStream(next, writable: false), options, ct);
        var prior = await store.DownloadAsync(blobName, ct);
        if (Refusal(prior?.Content.ToArray(), next, header) is { } why) throw new CatalogRefused(Outcome, why);
        var conditional = prior is null
            ? options with { Condition = BlobWriteCondition.IfNotExists, IfMatchETag = null }
            : options with { Condition = BlobWriteCondition.IfMatch, IfMatchETag = prior.Properties.ETag };
        try { return await store.UploadAsync(blobName, new MemoryStream(next, writable: false), conditional, ct); }
        catch (BlobConditionFailedException) { throw new CatalogRefused(CatalogOutcomes.Stale, "The world changed while it was being saved. Reload it and save again."); }
    }
}
