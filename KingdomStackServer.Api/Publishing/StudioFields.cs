using System.Text.Json;
using KingdomStackServer.Api.Storage;

namespace KingdomStackServer.Api.Publishing;

// #155 (#153 8137802119, rollback protection): an older Studio has no model for Effects or Story Screens, so when it
// reopens and saves a world that uses them, its save leaves them out. A current Studio says which fields it knows
// with X-Ks-Studio-Fields (effects-v1, story-screens-v1). A save from a client that doesn't declare a field must keep
// every value of that field the stored world has, exactly (#153 8138260466): the Effects object, the opening, each
// screen by its id and each marker's screen by its scene id, list and marker id. Dropping or changing any one of them
// is refused (409 studio-fields), even when another is kept; where identity is ambiguous (missing or duplicate ids,
// an unexpected shape) the values are compared by position or as a whole, so any change is refused. A client that
// declares the field may change or remove it on purpose. Worlds without these fields save exactly as before. The
// check runs against the exact stored revision the write replaces (the catalog's compare-and-swap, or the legacy
// object's ETag), so a concurrent save can't slip between the check and the write.
internal static class StudioFields
{
    internal const string Header = "X-Ks-Studio-Fields";
    internal const string Outcome = "studio-fields";

    private static JsonElement? Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? v : null;

    private static string? Id(JsonElement e) => Prop(e, "id") is { ValueKind: JsonValueKind.String } id ? id.GetString() : null;

    /// <summary>
    /// Keys for the items of an array: each item's id when every item has a string id and no id repeats, otherwise
    /// its position (ambiguous identity, so any reorder or substitution is a change).
    /// </summary>
    private static IEnumerable<(string Key, JsonElement Item)> Keyed(JsonElement items, string prefix)
    {
        var list = items.EnumerateArray().ToList();
        var ids = list.Select(Id).ToList();
        var stable = ids.All(id => id is not null) && ids.Distinct(StringComparer.Ordinal).Count() == ids.Count;
        return list.Select((item, i) => (stable ? $"{prefix}/id:{ids[i]}" : $"{prefix}/#{i}", item));
    }

    private static IEnumerable<(string, JsonElement)> EffectsValues(JsonElement save)
    {
        if (Prop(save, "game") is { } g && Prop(g, "effects") is { } effects) yield return ("effects", effects);
    }

    private static IEnumerable<(string, JsonElement)> ScreenValues(JsonElement save)
    {
        if (Prop(save, "game") is { } game)
        {
            if (Prop(game, "opening") is { } opening) yield return ("opening", opening);
            if (Prop(game, "cutaways") is { } cutaways)
            {
                if (cutaways.ValueKind != JsonValueKind.Array) yield return ("cutaways", cutaways); // unexpected shape: as a whole
                else foreach (var entry in Keyed(cutaways, "cutaways")) yield return entry;
            }
        }
        if (Prop(save, "scenes") is not { } scenes) yield break;
        if (scenes.ValueKind != JsonValueKind.Array) { yield return ("scenes", scenes); yield break; } // unexpected shape: as a whole
        foreach (var (sceneKey, scene) in Keyed(Project(scenes), "scene"))
        {
            if ((Prop(scene, "scene") is { } body ? Prop(body, "generation") : null) is not { } generation) continue;
            if (Prop(generation, "start") is { } start && Prop(start, "cutaway") is { } startScreen) yield return ($"{sceneKey}/start", startScreen);
            foreach (var name in new[] { "checkpoints", "arrivals", "exits" })
            {
                if (Prop(generation, name) is not { } markers) continue;
                if (markers.ValueKind != JsonValueKind.Array) { yield return ($"{sceneKey}/{name}", markers); continue; } // as a whole
                foreach (var (markerKey, marker) in Keyed(markers, $"{sceneKey}/{name}"))
                    if (Prop(marker, "cutaway") is { } screen) yield return (markerKey, screen);
            }
        }
    }

    /// <summary>Scenes keyed by their document id: lift document.id to id so <see cref="Keyed"/> can use it.</summary>
    private static JsonElement Project(JsonElement scenes)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartArray();
            foreach (var scene in scenes.EnumerateArray())
            {
                w.WriteStartObject();
                if (Prop(scene, "document") is { } d && Prop(d, "id") is { ValueKind: JsonValueKind.String } id) w.WriteString("id", id.GetString());
                if (Prop(scene, "scene") is { } body) { w.WritePropertyName("scene"); body.WriteTo(w); }
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        using var doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    /// <summary>What each declared field protects: a name for the message and the field's values by stable key.</summary>
    private static readonly (string Token, string What, Func<JsonElement, IEnumerable<(string Key, JsonElement Value)>> Values)[] Fields =
    [
        ("effects-v1", "Effects", EffectsValues),
        ("story-screens-v1", "Story Screens", ScreenValues),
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
    /// Whether <paramref name="after"/> keeps every stored value of the field: each key the prior has must be in the
    /// next save with an equal value (JSON equality: property order and number spelling don't matter). Additions are
    /// kept. A key that appears twice in the prior is ambiguous and must match as a whole list.
    /// </summary>
    private static bool Keeps(IEnumerable<(string Key, JsonElement Value)> before, IEnumerable<(string Key, JsonElement Value)>? after)
    {
        var prior = before.ToLookup(e => e.Key, e => e.Value, StringComparer.Ordinal);
        if (prior.Count == 0) return true;
        if (after is null) return false;
        var next = after.ToLookup(e => e.Key, e => e.Value, StringComparer.Ordinal);
        foreach (var group in prior)
        {
            var was = group.ToList();
            var now = next[group.Key].ToList();
            if (was.Count != now.Count || was.Where((v, i) => !JsonElement.DeepEquals(v, now[i])).Any()) return false;
        }
        return true;
    }

    /// <summary>
    /// The refusal message when writing <paramref name="next"/> over <paramref name="prior"/> would remove or change a
    /// stored value of a field the client doesn't declare, or null. A prior that isn't JSON (an upload) protects nothing;
    /// a next body that isn't JSON keeps nothing.
    /// </summary>
    internal static string? Refusal(byte[]? prior, byte[] next, string? header)
    {
        if (Parse(prior) is not { } before) return null;
        var declared = Declared(header);
        var after = Parse(next);
        var lost = Fields.Where(f => !declared.Contains(f.Token) && !Keeps(f.Values(before), after is { } a ? f.Values(a) : null)).Select(f => f.What).ToList();
        return lost.Count == 0 ? null
            : $"This world uses {string.Join(" and ", lost)}, which this version of Studio can't keep: saving would remove or change them. Reload Studio to get the current version, then save again.";
    }

    /// <summary>
    /// A legacy (object store) save at a save path from a client that doesn't declare every field: read the stored
    /// object, refuse a save that would drop or change a field, and write only if the object is still the one read
    /// (its ETag, or absent). A client that declares every field writes exactly as before.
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
