using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace KingdomStackServer.Api.Publishing;

// The published-assets canonical payload (#155, with #166 and #169): the C# twin of Studio's
// apps/studio/src/models/publishedAssets/manifest.ts at editor commit 1c4ecde. For the same references both must
// produce the same bytes, the same SHA-256 and the same problems in the same order; the shared vector is
// schemas/published-assets/golden-v1.json (copied byte for byte to tools/PlacementHttp/published-assets) and the
// differential cases generated from manifest.ts are checked by `PlacementHttp --published-assets`.
//
// Canonical form: fixed key order, no whitespace, integers only, images sorted by (library, id) and variants by key,
// sounds by id with roles sorted, all by UTF-16 code units. Duplicates merge; a duplicate that disagrees is an error.
// The payload names the world but not the revision. In catalog mode the immutable version row that names AssetsHash
// binds it to a revision; in legacy S3 mode the envelope {schema, worldId, revision, assetsHash} does.
//
// Pure and unwired: no route, registration, storage or publish change uses this yet.

/// <summary>A focus in hundredths. Present-but-null in the input reads as NaN, which no check accepts.</summary>
public sealed record AssetFocus(double X, double Y);

/// <summary>An image variant reference as received. Numbers stay doubles so non-integers are refused, as in TypeScript.</summary>
public sealed record AssetVariant(string? Key, string? Fit, AssetFocus? Focus, double W, double H, string? Type, double Bytes, string? BytesHash);

public sealed record AssetImage(string? Library, string? Id, string? ContentHash, IReadOnlyList<AssetVariant> Variants);

public sealed record AssetSound(string? Id, string? ContentHash, string? Type, double Bytes, string? BytesHash, double DecodedBytes, double DurationMs, IReadOnlyList<string?> Roles);

public sealed record CanonicalVariant(string Key, string Fit, int? FocusX, int? FocusY, int W, int H, string Type, long Bytes, string BytesHash);

public sealed record CanonicalImage(string Library, string Id, string ContentHash, IReadOnlyList<CanonicalVariant> Variants);

public sealed record CanonicalSound(string Id, string ContentHash, string Type, long Bytes, string BytesHash, long DecodedBytes, long DurationMs, IReadOnlyList<string> Roles);

/// <summary>
/// The canonical text and hash, or every problem. <see cref="Images"/> and <see cref="Sounds"/> are the merged valid
/// references, sorted, even when there are problems, so limits can be reported in the same refusal.
/// </summary>
public sealed record AssetsPayload(string? Text, string? AssetsHash, IReadOnlyList<string> Problems, IReadOnlyList<CanonicalImage> Images, IReadOnlyList<CanonicalSound> Sounds);

/// <summary>The legacy-mode envelope. Schema is a double so a non-integer or other schema is refused, not coerced.</summary>
public sealed record AssetsEnvelope(double Schema, string? WorldId, string? Revision, string? AssetsHash);

public static partial class PublishedAssets
{
    public const int PayloadSchema = 1;
    /// <summary>The most a payload can be when read back. The limits keep real payloads far below it.</summary>
    public const int MaxPayloadBytes = 256 * 1024;

    public static readonly IReadOnlyList<string> SoundRoles = ["effect-cue", "story-screen-cue", "story-screen-music"];
    private static readonly IReadOnlyList<string> NoRoles = Array.Empty<string>();

    [GeneratedRegex(@"^[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex HashPattern();
    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,80}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
    [GeneratedRegex(@"^image/(webp|png|jpeg)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ImageType();
    [GeneratedRegex(@"^audio/(mpeg|ogg|wav|mp4)\z", RegexOptions.CultureInvariant)]
    private static partial Regex SoundType();

    public static bool IsHash(string? value) => value is not null && HashPattern().IsMatch(value);
    public static bool IsId(string? value) => value is not null && IdPattern().IsMatch(value);

    private static bool Int(double value, double lo, double hi) =>
        double.IsFinite(value) && Math.Floor(value) == value && value >= lo && value <= hi;

    private static string Num(double value) => ((long)value).ToString(CultureInfo.InvariantCulture);

    private static string Hundredths(int n) => $"{n / 100}.{(n % 100).ToString("00", CultureInfo.InvariantCulture)}";

    /// <summary>The only key a variant may carry, built from its own fields; null when they can't make one.</summary>
    private static string? ExpectedVariantKey(string contentHash, AssetVariant v)
    {
        if (!Int(v.W, 1, 8192) || !Int(v.H, 1, 8192)) return null;
        var size = $"{Num(v.W)}x{Num(v.H)}";
        if (v.Fit == "contain") return v.Focus is null ? $"v1:{contentHash}:contain:centred:{size}" : null;
        if (v.Fit != "cover" || v.Focus is null) return null;
        if (!Int(v.Focus.X, 0, 100) || !Int(v.Focus.Y, 0, 100)) return null;
        return $"v1:{contentHash}:cover:{Hundredths((int)v.Focus.X)},{Hundredths((int)v.Focus.Y)}:{size}";
    }

    private static CanonicalVariant Canonical(AssetVariant v) => new(
        v.Key!, v.Fit!, v.Focus is null ? null : (int)v.Focus.X, v.Focus is null ? null : (int)v.Focus.Y,
        (int)v.W, (int)v.H, v.Type!, (long)v.Bytes, v.BytesHash!);

    /// <summary>Builds the canonical payload from (possibly repeated, unordered) references. Every problem is listed.</summary>
    public static AssetsPayload Build(string? worldId, IEnumerable<AssetImage> images, IEnumerable<AssetSound> sounds)
    {
        var problems = new List<string>();
        if (!IsId(worldId)) problems.Add("worldId must be 1-80 of A-Z a-z 0-9 . _ -");

        var imageMap = new Dictionary<string, (AssetImage Image, Dictionary<string, CanonicalVariant> Variants)>(StringComparer.Ordinal);
        foreach (var image in images)
        {
            var label = $"image {Text(image.Library)}:{Text(image.Id)}";
            if (image.Library is not ("curated" or "creator") || !IsId(image.Id) || !IsHash(image.ContentHash))
            {
                problems.Add($"{label}: bad library, id or contentHash");
                continue;
            }
            var k = image.Library + "\u0000" + image.Id;
            if (!imageMap.TryGetValue(k, out var entry))
                imageMap[k] = entry = (image, new Dictionary<string, CanonicalVariant>(StringComparer.Ordinal));
            else if (entry.Image.ContentHash != image.ContentHash)
            {
                problems.Add($"{label}: listed with two content hashes");
                continue;
            }
            foreach (var v in image.Variants)
            {
                var ok = v.Key is not null && v.Key == ExpectedVariantKey(image.ContentHash!, v)
                    && Int(v.Bytes, 1, 64 * 1024 * 1024) && IsHash(v.BytesHash) && v.Type is not null && ImageType().IsMatch(v.Type);
                if (!ok)
                {
                    var key = Text(v.Key);
                    problems.Add($"{label}: bad variant {(key.Length > 120 ? key[..120] : key)}");
                    continue;
                }
                var canonical = Canonical(v);
                if (entry.Variants.TryGetValue(v.Key!, out var seen))
                {
                    if (seen != canonical) problems.Add($"{label}: variant {v.Key} listed with different bytes");
                }
                else entry.Variants[v.Key!] = canonical;
            }
        }

        var soundMap = new Dictionary<string, (CanonicalSound Sound, List<string> Roles)>(StringComparer.Ordinal);
        foreach (var s in sounds)
        {
            var ok = IsId(s.Id) && IsHash(s.ContentHash) && IsHash(s.BytesHash) && s.Type is not null && SoundType().IsMatch(s.Type)
                && Int(s.Bytes, 1, 64 * 1024 * 1024) && Int(s.DecodedBytes, 1, 1024 * 1024 * 1024) && Int(s.DurationMs, 1, 3_600_000)
                && s.Roles.Count > 0 && s.Roles.All(role => role is not null && SoundRoles.Contains(role));
            if (!ok)
            {
                problems.Add($"sound {Text(s.Id)}: bad fields");
                continue;
            }
            // Roles are merged separately; the shared empty list keeps record equality to the byte fields.
            var sound = new CanonicalSound(s.Id!, s.ContentHash!, s.Type!, (long)s.Bytes, s.BytesHash!, (long)s.DecodedBytes, (long)s.DurationMs, NoRoles);
            if (!soundMap.TryGetValue(s.Id!, out var seen))
                soundMap[s.Id!] = (sound, s.Roles.Select(role => role!).Distinct(StringComparer.Ordinal).ToList());
            else if (seen.Sound != sound)
                problems.Add($"sound {s.Id}: listed with different bytes");
            else
                foreach (var role in s.Roles)
                    if (!seen.Roles.Contains(role!)) seen.Roles.Add(role!);
        }

        var imagesOut = imageMap.Values
            .OrderBy(e => e.Image.Library, StringComparer.Ordinal).ThenBy(e => e.Image.Id, StringComparer.Ordinal)
            .Select(e => new CanonicalImage(e.Image.Library!, e.Image.Id!, e.Image.ContentHash!,
                e.Variants.Values.OrderBy(v => v.Key, StringComparer.Ordinal).ToList()))
            .ToList();
        var soundsOut = soundMap.Values
            .OrderBy(e => e.Sound.Id, StringComparer.Ordinal)
            .Select(e => e.Sound with { Roles = e.Roles.OrderBy(r => r, StringComparer.Ordinal).ToList() })
            .ToList();
        if (problems.Count > 0) return new AssetsPayload(null, null, problems, imagesOut, soundsOut);
        var text = Write(worldId!, imagesOut, soundsOut);
        return new AssetsPayload(text, Sha256Hex(Encoding.UTF8.GetBytes(text)), problems, imagesOut, soundsOut);
    }

    /// <summary>What JavaScript's String() gives for these values: missing is "undefined".</summary>
    private static string Text(string? value) => value ?? "undefined";

    private static string Write(string worldId, IReadOnlyList<CanonicalImage> images, IReadOnlyList<CanonicalSound> sounds)
    {
        var b = new StringBuilder(256);
        b.Append("{\"schema\":1,\"worldId\":").Append(Quote(worldId)).Append(",\"images\":[");
        for (var i = 0; i < images.Count; i++)
        {
            var image = images[i];
            if (i > 0) b.Append(',');
            b.Append("{\"library\":").Append(Quote(image.Library)).Append(",\"id\":").Append(Quote(image.Id))
                .Append(",\"contentHash\":").Append(Quote(image.ContentHash)).Append(",\"variants\":[");
            for (var j = 0; j < image.Variants.Count; j++)
            {
                var v = image.Variants[j];
                if (j > 0) b.Append(',');
                b.Append("{\"key\":").Append(Quote(v.Key)).Append(",\"fit\":").Append(Quote(v.Fit));
                if (v.FocusX is { } x && v.FocusY is { } y) b.Append(",\"focus\":{\"x\":").Append(x).Append(",\"y\":").Append(y).Append('}');
                b.Append(",\"w\":").Append(v.W).Append(",\"h\":").Append(v.H).Append(",\"type\":").Append(Quote(v.Type))
                    .Append(",\"bytes\":").Append(v.Bytes).Append(",\"bytesHash\":").Append(Quote(v.BytesHash)).Append('}');
            }
            b.Append("]}");
        }
        b.Append("],\"sounds\":[");
        for (var i = 0; i < sounds.Count; i++)
        {
            var s = sounds[i];
            if (i > 0) b.Append(',');
            b.Append("{\"id\":").Append(Quote(s.Id)).Append(",\"contentHash\":").Append(Quote(s.ContentHash))
                .Append(",\"type\":").Append(Quote(s.Type)).Append(",\"bytes\":").Append(s.Bytes)
                .Append(",\"bytesHash\":").Append(Quote(s.BytesHash)).Append(",\"decodedBytes\":").Append(s.DecodedBytes)
                .Append(",\"durationMs\":").Append(s.DurationMs).Append(",\"roles\":[")
                .AppendJoin(',', s.Roles.Select(Quote)).Append("]}");
        }
        return b.Append("]}").ToString();
    }

    /// <summary>A JSON string the way JSON.stringify writes it (only quote, backslash, controls and lone surrogates escaped).</summary>
    private static string Quote(string value)
    {
        var b = new StringBuilder(value.Length + 2).Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '"': b.Append("\\\""); break;
                case '\\': b.Append("\\\\"); break;
                case '\b': b.Append("\\b"); break;
                case '\f': b.Append("\\f"); break;
                case '\n': b.Append("\\n"); break;
                case '\r': b.Append("\\r"); break;
                case '\t': b.Append("\\t"); break;
                default:
                    var lone = char.IsHighSurrogate(c) ? i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])
                        : char.IsLowSurrogate(c) && (i == 0 || !char.IsHighSurrogate(value[i - 1]));
                    if (c < 0x20 || lone) b.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else b.Append(c);
                    break;
            }
        }
        return b.Append('"').ToString();
    }

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>A world with no assets has no payload and no assetsHash, so existing worlds keep their version hash.</summary>
    public static bool HasAssets(IReadOnlyCollection<CanonicalImage> images, IReadOnlyCollection<CanonicalSound> sounds) =>
        images.Count > 0 || sounds.Count > 0;

    // --- Reading references from JSON (the shape Studio and the fixture use)

    /// <summary>
    /// Builds from raw, untrusted JSON. Shapes the typed reader would silently treat as empty (images, sounds or variants
    /// that are not lists) are problems here, listed before the payload's own problems; nothing throws.
    /// </summary>
    public static AssetsPayload BuildFromJson(JsonNode? worldId, JsonNode? images, JsonNode? sounds)
    {
        var shape = ShapeProblems(images, sounds);
        var built = Build(Str(worldId), ReadImages(images), ReadSounds(sounds));
        return shape.Count == 0 ? built : built with { Text = null, AssetsHash = null, Problems = [.. shape, .. built.Problems] };
    }

    public static IReadOnlyList<string> ShapeProblems(JsonNode? images, JsonNode? sounds)
    {
        var problems = new List<string>();
        if (images is not JsonArray imageList) problems.Add("images is not a list");
        else
            for (var i = 0; i < imageList.Count; i++)
            {
                if (imageList[i] is not JsonObject image) problems.Add($"image {i}: not an object");
                else if (image["variants"] is not JsonArray) problems.Add($"image {i}: variants is not a list");
            }
        if (sounds is not JsonArray soundList) problems.Add("sounds is not a list");
        else
            for (var i = 0; i < soundList.Count; i++)
            {
                if (soundList[i] is not JsonObject sound) problems.Add($"sound {i}: not an object");
                else if (sound["roles"] is not JsonArray) problems.Add($"sound {i}: roles is not a list");
            }
        return problems;
    }

    public static IReadOnlyList<AssetImage> ReadImages(JsonNode? array) =>
        Items(array).Select(node => new AssetImage(Str(node, "library"), Str(node, "id"), Str(node, "contentHash"),
            Items(Prop(node, "variants")).Select(v => new AssetVariant(Str(v, "key"), Str(v, "fit"), Focus(v), Dbl(v, "w"), Dbl(v, "h"),
                Str(v, "type"), Dbl(v, "bytes"), Str(v, "bytesHash"))).ToList())).ToList();

    public static IReadOnlyList<AssetSound> ReadSounds(JsonNode? array) =>
        Items(array).Select(node => new AssetSound(Str(node, "id"), Str(node, "contentHash"), Str(node, "type"), Dbl(node, "bytes"),
            Str(node, "bytesHash"), Dbl(node, "decodedBytes"), Dbl(node, "durationMs"), Strings(Prop(node, "roles")))).ToList();

    public static AssetsEnvelope ReadEnvelope(JsonNode? node) =>
        new(Dbl(node, "schema"), Str(node, "worldId"), Str(node, "revision"), Str(node, "assetsHash"));

    internal static IEnumerable<JsonNode?> Items(JsonNode? node) => node is JsonArray array ? array : [];

    internal static IReadOnlyList<string?> Strings(JsonNode? node) => Items(node).Select(item => Str(item)).ToList();

    internal static string? Str(JsonNode? node, string? property = null)
    {
        var value = property is null ? node : node is JsonObject o ? o[property] : null;
        return value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
    }

    internal static double Dbl(JsonNode? node, string property) =>
        node is JsonObject o && o[property] is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? v.GetValue<double>() : double.NaN;

    internal static bool Has(JsonNode? node, string property) => node is JsonObject o && o.ContainsKey(property);

    private static AssetFocus? Focus(JsonNode? variant) =>
        !Has(variant, "focus") ? null : new AssetFocus(Dbl(Prop(variant, "focus"), "x"), Dbl(Prop(variant, "focus"), "y"));

    internal static JsonNode? Prop(JsonNode? node, string property) => node is JsonObject o ? o[property] : null;

    // --- Envelope and verification

    /// <summary>
    /// Legacy S3 mode: the reader's check that an envelope, the payload it points at, and the revision it is served for
    /// agree. <paramref name="payloadHash"/> is SHA-256 of the payload bytes; <paramref name="definitionAssetsHash"/> is
    /// the value the revision's world definition pins. Same messages and order as envelopeProblems in manifest.ts.
    /// </summary>
    public static IReadOnlyList<string> EnvelopeProblems(AssetsEnvelope envelope, string worldId, string revision, string payloadHash, string? definitionAssetsHash)
    {
        var problems = new List<string>();
        if (envelope.Schema != 1) problems.Add("unknown envelope schema");
        if (envelope.WorldId != worldId) problems.Add("envelope is for another world");
        if (envelope.Revision != revision) problems.Add("envelope is for another revision");
        if (envelope.AssetsHash != payloadHash) problems.Add("payload doesn't match the envelope");
        if (definitionAssetsHash != envelope.AssetsHash) problems.Add("revision doesn't pin this payload");
        return problems;
    }

    /// <summary>
    /// Catalog mode: checks the payload bytes against the world and the hash. There is no revision in the payload; the
    /// caller checks that the immutable version row it read for the revision names <paramref name="expectedHash"/>.
    /// The bytes must hash to it and be exactly the canonical text of their own content for this world.
    /// </summary>
    public static IReadOnlyList<string> Verify(ReadOnlySpan<byte> bytes, string worldId, string? expectedHash)
    {
        if (!IsHash(expectedHash)) return ["the revision names no valid assetsHash"];
        if (bytes.Length > MaxPayloadBytes) return ["payload is too large"];
        if (Sha256Hex(bytes) != expectedHash) return ["payload doesn't match the revision's assetsHash"];
        string text;
        JsonNode? root;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
            root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (Exception e) when (e is JsonException or DecoderFallbackException)
        {
            return ["payload is not canonical"];
        }
        if (root is not JsonObject) return ["payload is not canonical"];
        var problems = new List<string>();
        if (Dbl(root, "schema") != PayloadSchema) problems.Add("unknown payload schema");
        if (Str(root, "worldId") != worldId) problems.Add("payload is for another world");
        if (problems.Count > 0) return problems;
        var rebuilt = BuildFromJson(root["worldId"], root["images"], root["sounds"]);
        return rebuilt.Text == text ? [] : ["payload is not canonical"];
    }

    /// <summary>Legacy S3 mode: the envelope checks, then (when they pass) the payload's own content checks.</summary>
    public static IReadOnlyList<string> VerifyEnvelope(ReadOnlySpan<byte> bytes, AssetsEnvelope envelope, string worldId, string revision, string? definitionAssetsHash)
    {
        var problems = EnvelopeProblems(envelope, worldId, revision, Sha256Hex(bytes), definitionAssetsHash);
        return problems.Count > 0 ? problems : Verify(bytes, worldId, envelope.AssetsHash);
    }

    // --- Publish limits (PUBLISH_LIMITS in manifest.ts; Morgan and Hazel confirm the numbers)

    public static class Limits
    {
        public const int MaxSounds = 64;
        public const int MaxVariants = 64;
        public const long MaxTotalBytes = 32 * 1024 * 1024;
        public const long MaxSoundBytes = 4 * 1024 * 1024;
        public const long MaxSoundMs = 10 * 60 * 1000;
        public const long MaxEffectCueMs = 5000;
        public const long MaxSoundDecodedBytes = 64 * 1024 * 1024;
        public const long MaxVariantBytes = 2 * 1024 * 1024;
        public const int StoryScreenW = 1600;
        public const int StoryScreenH = 900;
    }

    /// <summary>JavaScript's Math.round for the non-negative sizes here.</summary>
    private static long Round(double value) => (long)Math.Floor(value + 0.5);

    /// <summary>Every limit problem in one list, from the sizes recorded in the payload. Same messages and order as checkPublishLimits.</summary>
    public static IReadOnlyList<string> CheckPublishLimits(IReadOnlyList<CanonicalImage> images, IReadOnlyList<CanonicalSound> sounds)
    {
        var problems = new List<string>();
        var variants = images.SelectMany(image => image.Variants.Select(variant => (image, variant))).ToList();
        if (sounds.Count > Limits.MaxSounds)
            problems.Add($"A world can publish at most {Limits.MaxSounds} sounds; this has {sounds.Count}.");
        if (variants.Count > Limits.MaxVariants)
            problems.Add($"A world can publish at most {Limits.MaxVariants} pictures; this has {variants.Count}.");
        var total = variants.Sum(v => v.variant.Bytes) + sounds.Sum(s => s.Bytes);
        if (total > Limits.MaxTotalBytes)
            problems.Add($"The published copies take {Round(total / 1024.0 / 1024.0)} MB; the most allowed is {Limits.MaxTotalBytes / 1024 / 1024} MB.");
        foreach (var sound in sounds)
        {
            if (sound.Bytes > Limits.MaxSoundBytes)
                problems.Add($"The sound {sound.Id} is {Round(sound.Bytes / 1024.0)} KB; the most allowed is {Limits.MaxSoundBytes / 1024 / 1024} MB.");
            if (sound.DurationMs > Limits.MaxSoundMs)
                problems.Add($"The sound {sound.Id} is longer than {Limits.MaxSoundMs / 60000} minutes.");
            if (sound.DecodedBytes > Limits.MaxSoundDecodedBytes)
                problems.Add($"The sound {sound.Id} would take {Round(sound.DecodedBytes / 1024.0 / 1024.0)} MB once decoded; the most allowed is {Limits.MaxSoundDecodedBytes / 1024 / 1024} MB.");
            if (sound.Roles.Count == 0)
                problems.Add($"The sound {sound.Id} isn't used for anything.");
            if (sound.Roles is ["effect-cue"] && sound.DurationMs > Limits.MaxEffectCueMs)
                problems.Add($"The effect sound {sound.Id} is longer than {Limits.MaxEffectCueMs / 1000} seconds.");
        }
        foreach (var (image, variant) in variants)
        {
            if (variant.Bytes > Limits.MaxVariantBytes)
                problems.Add($"The picture {image.Id} ({variant.Key}) is {Round(variant.Bytes / 1024.0)} KB; the most allowed is {Limits.MaxVariantBytes / 1024 / 1024} MB.");
            if (variant.W != Limits.StoryScreenW || variant.H != Limits.StoryScreenH)
                problems.Add($"The picture {image.Id} is {variant.W}×{variant.H}; Story Screens use {Limits.StoryScreenW}×{Limits.StoryScreenH}.");
        }
        return problems;
    }
}
