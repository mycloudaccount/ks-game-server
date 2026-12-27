using System.Text.Json;

namespace KingdomStackServer.Api.Publishing;

// #155: where a published world's pictures and sounds come from, and how the server builds the published-assets
// payload from a save without trusting anything the client measured. The save names media by library and id (Story
// Screens' image, music and cue); the server resolves every reference against an authoritative media source, takes
// the bytes from there (never from the upload), reads each body's real type and header size, computes sizes and hashes
// itself, derives duration and decoded size from the source's own sample counts, and then builds the canonical
// payload and checks the publish limits. Creator media has no server-side library yet, so it fails closed.

/// <summary>A curated picture: its source hash and the authoritative rendition bytes, by variant key.</summary>
internal sealed record CuratedImage(string Library, string Id, string ContentHash, IReadOnlyDictionary<string, byte[]> Renditions);

/// <summary>
/// A curated sound: its bytes and the decoder-measured sample counts recorded with the content (frames at the file's
/// sample rate). Decoded size and duration are derived from these on the server, never taken from a client.
/// </summary>
internal sealed record CuratedSound(string Id, string ContentHash, byte[] Bytes, long Frames, int SampleRate, int Channels);

/// <summary>The server's own media. Null results mean the reference is not authorized for publishing.</summary>
internal interface IAuthoritativeMedia
{
    CuratedImage? Image(string library, string id);
    CuratedSound? Sound(string id);

    /// <summary>
    /// The bytes of one variant of a picture this source returned, by variant key, or null when it has none. A source
    /// with fixed renditions looks it up; the curated library renders it from the verified source.
    /// </summary>
    byte[]? Rendition(CuratedImage image, string key) => image.Renditions.TryGetValue(key, out var bytes) ? bytes : null;
}

/// <summary>
/// One creator picture's variant for a publish: the source master's hash, the variant key and its bytes. Resolved for
/// the publishing owner only, from the owner's private library, and only when the picture is ready and the screen's
/// exact framing has been prepared.
/// </summary>
internal sealed record CreatorVariant(string ContentHash, string Key, byte[] Bytes);

/// <summary>
/// The private creator libraries (#155 batch 12). Every call names the owner whose library is read; there is no
/// shared caller field, so one publish can never resolve another owner's picture. Null when the composition has none.
/// </summary>
internal interface ICreatorPictures
{
    (CreatorVariant? Variant, string? Problem) Resolve(string owner, string id, string? fit, double? focusX, double? focusY);

    /// <summary>
    /// Reads, before a publish or a preview, every creator picture variant the save names, verified, so that Resolve
    /// (inside the registry's synchronous prepare) never waits on storage. The endpoint holds the result in
    /// CreatorPreloadScope for the rest of the request.
    /// </summary>
    Task<object?> PreloadAsync(string owner, JsonElement save, CancellationToken ct);
}

/// <summary>The current request's creator preload (#155 batch 13). Set by the publish and preview endpoints only.</summary>
internal static class CreatorPreloadScope
{
    internal static readonly AsyncLocal<object?> Current = new();
}

/// <summary>
/// Holds creator pictures a save is about to reference, so a delete can't remove one between the save's check and its
/// write. Registered only where the creator library is composed.
/// </summary>
internal interface ICreatorReferenceFence
{
    /// <summary>A reservation token, or the problem when a referenced picture isn't in the owner's library.</summary>
    Task<(string? Token, string? Problem)> ReserveAsync(string owner, IReadOnlyCollection<string> ids, CancellationToken ct);
    Task ReleaseAsync(string owner, string token, CancellationToken ct);
}

/// <summary>Routes a composition adds on purpose. The production composition registers none.</summary>
internal interface IOptionalEndpoints
{
    IEndpointConventionBuilder Map(IEndpointRouteBuilder app);
}

/// <summary>A media reference as the save states it, with the role it plays.</summary>
internal sealed record MediaReference(string Kind, string Library, string Id, string? Fit, double? FocusX, double? FocusY, string? Role, string Where);

/// <summary>The built payload with the bodies to stage by SHA-256, or every problem.</summary>
internal sealed record BuiltAssets(string? Text, string? AssetsHash, IReadOnlyList<string> Problems, IReadOnlyDictionary<string, (byte[] Bytes, string Type)> Bodies)
{
    internal bool HasAssets => Text != null;
}

internal static class PublishedAssetsSources
{
    /// <summary>Story Screens render at one size (PUBLISH_LIMITS.storyScreenOut).</summary>
    internal const int OutW = PublishedAssets.Limits.StoryScreenW, OutH = PublishedAssets.Limits.StoryScreenH;

    /// <summary>The largest Web Audio context rate Explorer uses; decoded size is counted after resampling to it.</summary>
    internal const int ContextRate = 48_000;

    internal const int MaxReferences = 256;

    private static readonly System.Text.RegularExpressions.Regex ImageId = new("^[A-Za-z0-9_-]{1,64}\\z");
    private static readonly System.Text.RegularExpressions.Regex SoundId = new("^[A-Za-z0-9._-]{1,80}\\z");

    private static JsonElement? Prop(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    private static string? Text(JsonElement? element, string name) =>
        element is { } e && Prop(e, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    /// <summary>
    /// The media the save's published Story Screens use: the opening's and every attached screen's image, music and cue.
    /// Screens nobody attaches are not published, so their media is not pinned. Problems name each bad reference.
    /// </summary>
    internal static (List<MediaReference> References, List<string> Problems) StoryScreenMedia(JsonElement save)
    {
        var references = new List<MediaReference>();
        var problems = new List<string>();
        var game = Prop(save, "game");
        var screens = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (game is { } g && Prop(g, "cutaways") is { ValueKind: JsonValueKind.Array } list)
            foreach (var screen in list.EnumerateArray())
                if (Text(screen, "id") is { } id) screens.TryAdd(id, screen);
        var used = new SortedSet<string>(StringComparer.Ordinal);
        void Attach(JsonElement? attachment, string where)
        {
            if (attachment is not { ValueKind: JsonValueKind.Object } a) return;
            // A missing screen is reported once, by the Story Screens rules; here it just pins nothing.
            if (Text(a, "cutaway") is not { } id || !screens.ContainsKey(id)) return;
            used.Add(id);
        }
        Attach(game is { } gg ? Prop(gg, "opening") : null, "The opening");
        if (Prop(save, "scenes") is { ValueKind: JsonValueKind.Array } scenes)
            foreach (var scene in scenes.EnumerateArray())
            {
                var sceneId = Text(Prop(scene, "document"), "id") ?? "?";
                var generation = Prop(scene, "scene") is { } body ? Prop(body, "generation") : null;
                if (generation is not { } gen) continue;
                Attach(Prop(gen, "start") is { } start ? Prop(start, "cutaway") : null, $"The start of {sceneId}");
                foreach (var list2 in new[] { "checkpoints", "arrivals", "exits" })
                    if (Prop(gen, list2) is { ValueKind: JsonValueKind.Array } markers)
                        foreach (var marker in markers.EnumerateArray())
                            Attach(Prop(marker, "cutaway"), $"A marker in {sceneId}");
            }
        foreach (var id in used)
        {
            var screen = screens[id];
            if (Prop(screen, "image") is { ValueKind: JsonValueKind.Object } image)
            {
                var library = Text(image, "library") is "cutaways" ? "curated" : Text(image, "library");
                var focus = Prop(image, "focus");
                double? Coord(string axis) => focus is { } f && Prop(f, axis) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : null;
                references.Add(new MediaReference("image", library ?? "", Text(image, "id") ?? "", Text(image, "fit"), Coord("x"), Coord("y"), null, $"Story screen {id}"));
            }
            if (Text(Prop(screen, "music"), "id") is { } music) references.Add(new MediaReference("sound", "sounds", music, null, null, null, "story-screen-music", $"Story screen {id}"));
            if (Text(Prop(screen, "cue"), "id") is { } cue) references.Add(new MediaReference("sound", "sounds", cue, null, null, null, "story-screen-cue", $"Story screen {id}"));
        }
        // #169: the sounds of every effect cue a saved assignment names, pinned with the effect-cue role.
        if (game is { } ge && Prop(ge, "effects") is { ValueKind: JsonValueKind.Object } effects)
            foreach (var sound in PublishedEffects.SoundsOf(System.Text.Json.Nodes.JsonNode.Parse(effects.GetRawText())))
                references.Add(new MediaReference("sound", "sounds", sound, null, null, null, "effect-cue", "Effects"));
        return (references, problems);
    }

    /// <summary>
    /// Every creator picture any Story Screen of a save names (attached or not), for the save fence: a saved world
    /// that names a picture keeps it from being deleted.
    /// </summary>
    internal static SortedSet<string> CreatorImageIds(JsonElement save)
    {
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        if (Prop(save, "game") is { } game && Prop(game, "cutaways") is { ValueKind: JsonValueKind.Array } list)
            foreach (var screen in list.EnumerateArray())
                if (Prop(screen, "image") is { ValueKind: JsonValueKind.Object } image && Text(image, "library") == "creator" && Text(image, "id") is { } id)
                    ids.Add(id);
        return ids;
    }

    /// <summary>JavaScript's Math.round for the non-negative values here.</summary>
    private static int Round(double value) => (int)Math.Floor(value + 0.5);

    /// <summary>
    /// The variant key after the source hash for a use's framing: ":cover:x,y:WxH" (focus in hundredths, default the
    /// middle) or ":contain:centred:WxH". Null when the framing is not valid.
    /// </summary>
    internal static string? Framing(string? fitText, double? focusX, double? focusY, out int? fx, out int? fy)
    {
        (fx, fy) = (null, null);
        var fit = fitText ?? "cover";
        if (fit == "contain") return $":contain:centred:{OutW}x{OutH}";
        if (fit != "cover") return null;
        var (x, y) = (focusX ?? 0.5, focusY ?? 0.5);
        if (!double.IsFinite(x) || !double.IsFinite(y) || x is < 0 or > 1 || y is < 0 or > 1) return null;
        (fx, fy) = (Round(x * 100), Round(y * 100));
        return $":cover:{fx / 100}.{fx % 100:00},{fy / 100}.{fy % 100:00}:{OutW}x{OutH}";
    }

    internal static string? VariantFor(string? fit, JsonElement? focus)
    {
        double? Coord(string axis) => focus is { ValueKind: JsonValueKind.Object } f && f.TryGetProperty(axis, out var n) && n.ValueKind == JsonValueKind.Number ? n.GetDouble() : null;
        if (focus is { } f0 && f0.ValueKind != JsonValueKind.Object) return null;
        return Framing(fit, Coord("x"), Coord("y"), out _, out _);
    }

    /// <summary>
    /// Resolves every reference against the authoritative media, measures and hashes the bodies itself, and builds the
    /// canonical payload. Every problem is listed; nothing is built when there is one. No references gives no payload.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex CreatorId = new("^img-[a-z0-9]{8,32}\\z");

    internal static BuiltAssets Build(string worldId, IReadOnlyList<MediaReference> references, IReadOnlyList<string> referenceProblems, IAuthoritativeMedia? media,
        ICreatorPictures? creator = null, string? owner = null)
    {
        var problems = new List<string>(referenceProblems);
        var bodies = new Dictionary<string, (byte[], string)>(StringComparer.Ordinal);
        if (references.Count == 0 && problems.Count == 0) return new BuiltAssets(null, null, [], bodies);
        if (references.Count > MaxReferences) return new BuiltAssets(null, null, [$"A world can reference at most {MaxReferences} pictures and sounds; this has {references.Count}."], bodies);
        if (media is null) return new BuiltAssets(null, null, [.. problems, "Published pictures and sounds are not available in this composition."], bodies);
        var images = new List<AssetImage>();
        var sounds = new List<AssetSound>();
        foreach (var reference in references)
        {
            if (reference.Kind == "image")
            {
                if (reference.Library == "creator")
                {
                    if (creator is null || owner is null) { problems.Add($"{reference.Where}: creator pictures can't be published yet (no server-side creator library)."); continue; }
                    if (!CreatorId.IsMatch(reference.Id)) { problems.Add($"{reference.Where}: the picture reference is not valid."); continue; }
                    if (Framing(reference.Fit, reference.FocusX, reference.FocusY, out var cfx, out var cfy) is null)
                    { problems.Add($"{reference.Where}: the picture framing is not valid (cover with a focus between 0 and 1, or contain)."); continue; }
                    // The publishing owner's library only: another owner's picture is "not in your library", like a missing one.
                    var (variant, why) = creator.Resolve(owner, reference.Id, reference.Fit, reference.FocusX, reference.FocusY);
                    if (variant is null) { problems.Add($"{reference.Where}: {why ?? $"the picture {reference.Id} is not in your image library."}"); continue; }
                    var csniffed = MediaSniff.Image(variant.Bytes);
                    if (csniffed.Kind is not ("webp" or "png" or "jpeg") || csniffed.Animated || MediaSniff.Dimensions(variant.Bytes, csniffed.Kind) is not { } csize || csize.W != OutW || csize.H != OutH)
                    { problems.Add($"{reference.Where}: the prepared picture {reference.Id} is not a still {OutW}×{OutH} WebP, PNG or JPEG."); continue; }
                    var chash = PublishedAssets.Sha256Hex(variant.Bytes);
                    bodies[chash] = (variant.Bytes, "image/" + csniffed.Kind);
                    images.Add(new AssetImage("creator", reference.Id, variant.ContentHash,
                        [new AssetVariant(variant.Key, reference.Fit ?? "cover", cfx is null ? null : new AssetFocus(cfx.Value, cfy!.Value), OutW, OutH, "image/" + csniffed.Kind, variant.Bytes.Length, chash)]));
                    continue;
                }
                if (reference.Library != "curated" || !ImageId.IsMatch(reference.Id)) { problems.Add($"{reference.Where}: the picture reference is not valid."); continue; }
                if (media.Image(reference.Library, reference.Id) is not { } source) { problems.Add($"{reference.Where}: the picture {reference.Id} is not in the curated library."); continue; }
                var fit = reference.Fit ?? "cover";
                if (Framing(reference.Fit, reference.FocusX, reference.FocusY, out var fx, out var fy) is not { } framing)
                { problems.Add($"{reference.Where}: the picture framing is not valid (cover with a focus between 0 and 1, or contain)."); continue; }
                var key = $"v1:{source.ContentHash}{framing}";
                if (media.Rendition(source, key) is not { } bytes) { problems.Add($"{reference.Where}: the curated library has no {fit} rendition of {reference.Id} at this framing."); continue; }
                var sniffed = MediaSniff.Image(bytes);
                if (sniffed.Kind is not ("webp" or "png" or "jpeg") || sniffed.Animated || MediaSniff.Dimensions(bytes, sniffed.Kind) is not { } size || size.W != OutW || size.H != OutH)
                { problems.Add($"{reference.Where}: the curated rendition of {reference.Id} is not a still {OutW}×{OutH} WebP, PNG or JPEG."); continue; }
                var hash = PublishedAssets.Sha256Hex(bytes);
                bodies[hash] = (bytes, "image/" + sniffed.Kind);
                images.Add(new AssetImage("curated", reference.Id, source.ContentHash,
                    [new AssetVariant(key, fit, fx is null ? null : new AssetFocus(fx.Value, fy!.Value), OutW, OutH, "image/" + sniffed.Kind, bytes.Length, hash)]));
            }
            else
            {
                if (!SoundId.IsMatch(reference.Id) || media.Sound(reference.Id) is not { } sound) { problems.Add($"{reference.Where}: the sound {reference.Id} is not in the sound library."); continue; }
                if (MediaSniff.Sound(sound.Bytes) is not { } type) { problems.Add($"{reference.Where}: the sound {reference.Id} is not an MP3, Ogg, WAV or MP4 sound."); continue; }
                if (sound.Frames <= 0 || sound.SampleRate is < 8000 or > 192000 || sound.Channels is < 1 or > 8)
                { problems.Add($"{reference.Where}: the sound {reference.Id} has no usable measurement."); continue; }
                if (type == "audio/wav" && WavFrames(sound.Bytes) is { } wav && wav != (sound.Frames, sound.SampleRate, sound.Channels))
                { problems.Add($"{reference.Where}: the sound {reference.Id}'s recorded measurement does not match its WAV header."); continue; }
                var durationMs = sound.Frames * 1000 / sound.SampleRate;
                var resampled = (sound.Frames * ContextRate + sound.SampleRate - 1) / sound.SampleRate;
                var decoded = Math.Max(sound.Frames, resampled) * sound.Channels * 4;
                var hash = PublishedAssets.Sha256Hex(sound.Bytes);
                bodies[hash] = (sound.Bytes, type);
                sounds.Add(new AssetSound(reference.Id, sound.ContentHash, type, sound.Bytes.Length, hash, decoded, Math.Max(1, durationMs), [reference.Role]));
            }
        }
        var payload = PublishedAssets.Build(worldId, images, sounds);
        problems.AddRange(payload.Problems);
        problems.AddRange(PublishedAssets.CheckPublishLimits(payload.Images, payload.Sounds));
        if (problems.Count > 0) return new BuiltAssets(null, null, problems, new Dictionary<string, (byte[], string)>());
        var listed = payload.Images.SelectMany(i => i.Variants.Select(v => v.BytesHash)).Concat(payload.Sounds.Select(s => s.BytesHash)).ToHashSet(StringComparer.Ordinal);
        return new BuiltAssets(payload.Text, payload.AssetsHash, [], bodies.Where(b => listed.Contains(b.Key)).ToDictionary(b => b.Key, b => b.Value, StringComparer.Ordinal));
    }

    /// <summary>(frames, rate, channels) from a PCM WAV header, or null when it isn't one this check can read.</summary>
    internal static (long Frames, int Rate, int Channels)? WavFrames(byte[] b)
    {
        if (b.Length < 12) return null;
        int rate = 0, channels = 0, bits = 0;
        long at = 12;
        while (at + 8 <= b.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(b, (int)at, 4);
            var size = BitConverter.ToUInt32(b, (int)at + 4);
            if (id == "fmt " && at + 24 <= b.Length)
            {
                channels = BitConverter.ToUInt16(b, (int)at + 10);
                rate = (int)BitConverter.ToUInt32(b, (int)at + 12);
                bits = BitConverter.ToUInt16(b, (int)at + 22);
            }
            else if (id == "data")
                return channels > 0 && bits >= 8 && rate > 0 && at + 8 + size <= b.Length ? (size / (channels * (bits / 8)), rate, channels) : null;
            at += 8 + size + (size & 1);
        }
        return null;
    }
}

/// <summary>The immutable published-assets row: the payload and every body it lists, by SHA-256.</summary>
internal sealed record AssetsRow(string World, BlobRef Payload, IReadOnlyDictionary<string, AssetBody> Bodies);

internal sealed record AssetBody(BlobRef Blob, string Type);
