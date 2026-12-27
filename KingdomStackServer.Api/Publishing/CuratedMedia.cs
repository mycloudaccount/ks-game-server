using System.Security.Cryptography;
using System.Text.Json;

namespace KingdomStackServer.Api.Publishing;

// #155 batch 11: the curated library as a real authoritative media source. A pinned catalog names each picture and
// sound by id, its file and the SHA-256 of that file; the bytes come from local content roots (the #156 environment
// art and the ks-content sound library). A file that is missing, too large or doesn't match its pin is not in the
// library. Pictures are decoded and their one 1600x900 variant rendered on the server (CuratedRenditions); sounds
// are measured on the server from their own MP3 frame headers (Mp3Measure). Nothing here trusts a client, and the
// production composition doesn't create it, so publishing media there still fails closed.

/// <summary>One catalog entry: an id, its file relative to its root, and the file's pinned SHA-256.</summary>
internal sealed record CuratedEntry(string Id, string File, string Sha256);

/// <summary>The pinned curated catalog (curated-media-v1.json).</summary>
internal sealed record CuratedCatalog(IReadOnlyList<CuratedEntry> Images, IReadOnlyList<CuratedEntry> Sounds)
{
    private static readonly System.Text.RegularExpressions.Regex File = new(@"^[a-z0-9_-]+(/[a-z0-9_-]+)*\.(png|mp3)\z");

    /// <summary>Reads and checks the catalog: unique ids that satisfy the payload's id rules, safe relative paths, hashes.</summary>
    internal static CuratedCatalog Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.GetProperty("schema").GetInt32() != 1) throw new InvalidDataException("curated catalog: unknown schema");
        List<CuratedEntry> Read(string name, System.Text.RegularExpressions.Regex id, string extension)
        {
            var list = new List<CuratedEntry>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in root.GetProperty(name).EnumerateArray())
            {
                var entry = new CuratedEntry(e.GetProperty("id").GetString()!, e.GetProperty("file").GetString()!, e.GetProperty("sha256").GetString()!);
                if (!id.IsMatch(entry.Id) || !ids.Add(entry.Id)) throw new InvalidDataException($"curated catalog: bad or repeated id {entry.Id}");
                if (!File.IsMatch(entry.File) || !entry.File.EndsWith(extension, StringComparison.Ordinal)) throw new InvalidDataException($"curated catalog: bad file {entry.File}");
                if (!PublishedAssets.IsHash(entry.Sha256)) throw new InvalidDataException($"curated catalog: bad hash for {entry.Id}");
                list.Add(entry);
            }
            return list;
        }
        return new CuratedCatalog(Read("images", new(@"^[a-z0-9][a-z0-9-]{2,63}\z"), ".png"), Read("sounds", new(@"^[A-Za-z0-9._-]{1,80}\z"), ".mp3"));
    }
}

/// <summary>
/// Where the curated library's pinned files come from: local roots (the checks and local hosts) or the released,
/// read-only S3 prefix (S3CuratedFiles). Kind is "images" or "sounds". A file is returned only whole and bounded; the
/// library checks its pinned SHA-256 on every read, whatever the source.
/// </summary>
internal interface ICuratedFiles
{
    (byte[]? Bytes, string? Problem) Read(string kind, CuratedEntry entry, int maxBytes);
}

/// <summary>Implemented by a media source whose files must be loaded before the registry's synchronous prepare.</summary>
internal interface ICuratedPreload
{
    Task PreloadAsync(CancellationToken ct);
}

/// <summary>The pinned files under two local roots.</summary>
internal sealed class LocalCuratedFiles(string imagesRoot, string soundsRoot) : ICuratedFiles
{
    public (byte[]? Bytes, string? Problem) Read(string kind, CuratedEntry entry, int maxBytes)
    {
        var root = kind == "images" ? imagesRoot : soundsRoot;
        var path = Path.GetFullPath(Path.Combine(root, entry.File));
        if (!path.StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return (null, $"{entry.Id}: the file is outside its root");
        byte[]? bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            bytes = CuratedMedia.ReadBounded(stream, maxBytes);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        { return (null, $"{entry.Id}: {entry.File} is missing"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return (null, $"{entry.Id}: {entry.File} can't be read ({e.GetType().Name})"); }
        return bytes is null ? (null, $"{entry.Id}: {entry.File} is larger than {maxBytes} bytes") : (bytes, null);
    }
}

/// <summary>The curated library, checked against the pinned catalog on every read, from local roots or the S3 release.</summary>
internal sealed class CuratedMedia : IAuthoritativeMedia
{
    private readonly ICuratedFiles files;

    internal CuratedMedia(CuratedCatalog catalog, string imagesRoot, string soundsRoot) : this(catalog, new LocalCuratedFiles(imagesRoot, soundsRoot)) { }

    internal CuratedMedia(CuratedCatalog catalog, ICuratedFiles files)
    {
        this.files = files;
        images = catalog.Images.ToDictionary(e => e.Id, StringComparer.Ordinal);
        sounds = catalog.Sounds.ToDictionary(e => e.Id, StringComparer.Ordinal);
    }

    /// <summary>The largest curated file read: a source picture or a sound (the publish limit for sounds is 4 MB).</summary>
    internal const int MaxFileBytes = 16 * 1024 * 1024;

    /// <summary>At most this many variants render at once, across concurrent publishes; others wait their turn.</summary>
    internal const int MaxConcurrentRenders = 2;

    /// <summary>How long a publish waits for a render slot before the variant is refused as busy.</summary>
    internal static readonly TimeSpan RenderWait = TimeSpan.FromSeconds(30);

    /// <summary>The rendered variants kept, by variant key: at most this many bytes, least recently used out first.</summary>
    internal const long MaxCachedBytes = 64L * 1024 * 1024;

    private readonly Dictionary<string, CuratedEntry> images;
    private readonly Dictionary<string, CuratedEntry> sounds;
    private readonly SemaphoreSlim renderSlots = new(MaxConcurrentRenders, MaxConcurrentRenders);
    // One render per key at a time: concurrent publishes of the same framing share it.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<byte[]?>> inFlight = new(StringComparer.Ordinal);
    private readonly object cacheLock = new();
    private readonly LinkedList<(string Key, byte[] Bytes)> cacheOrder = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, byte[] Bytes)>> cache = new(StringComparer.Ordinal);
    private long cachedBytes;
    private int rendering, renders, peakRendering;
    private readonly AsyncLocal<string?> lastProblem = new();

    /// <summary>Why the last refused read in this flow was refused, for the checks and the host log. Never shown to a client.</summary>
    internal string? LastProblem { get => lastProblem.Value; private set => lastProblem.Value = value; }

    /// <summary>Renders performed, the most at once, and the cache's size: for the checks.</summary>
    internal (int Renders, int PeakConcurrent, int CachedVariants, long CachedBytes) Stats
    {
        get { lock (cacheLock) return (Volatile.Read(ref renders), Volatile.Read(ref peakRendering), cache.Count, cachedBytes); }
    }

    /// <summary>Reads at most `max` bytes; null when the stream holds more. The length is what is read, not what the file says.</summary>
    internal static byte[]? ReadBounded(Stream stream, int max)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + n > max) return null;
            buffer.Write(chunk, 0, n);
        }
        return buffer.ToArray();
    }

    /// <summary>Reads at most `max` bytes asynchronously; null when the stream holds more.</summary>
    internal static async Task<byte[]?> ReadBoundedAsync(Stream stream, int max, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > max) return null;
            buffer.Write(chunk, 0, n);
        }
        return buffer.ToArray();
    }

    private byte[]? ReadPinned(string kind, CuratedEntry entry)
    {
        var (bytes, problem) = files.Read(kind, entry, MaxFileBytes);
        if (bytes is null) { LastProblem = problem ?? $"{entry.Id}: {entry.File} can't be read"; return null; }
        if (PublishedAssets.Sha256Hex(bytes) != entry.Sha256) { LastProblem = $"{entry.Id}: {entry.File} doesn't match its pinned SHA-256"; return null; }
        return bytes;
    }

    public CuratedImage? Image(string library, string id)
    {
        if (library != "curated" || !images.TryGetValue(id, out var entry)) return null;
        if (ReadPinned("images", entry) is null) return null;
        // The source hash is the pinned file hash; variants are rendered on demand from the same verified bytes.
        return new CuratedImage("curated", id, entry.Sha256, new Dictionary<string, byte[]>());
    }

    public byte[]? Rendition(CuratedImage image, string key)
    {
        if (!images.TryGetValue(image.Id, out var entry) || entry.Sha256 != image.ContentHash) return null;
        if (CuratedRenditions.FramingOf(key, entry.Sha256) is not { } framing) { LastProblem = $"{image.Id}: {key} is not a variant key"; return null; }
        // The key names the pinned source hash and the framing, so a cached variant is exactly what a render would give.
        lock (cacheLock)
            if (cache.TryGetValue(key, out var node)) { cacheOrder.Remove(node); cacheOrder.AddFirst(node); return node.Value.Bytes; }
        var problem = (string?)null;
        var shared = inFlight.GetOrAdd(key, _ => new Lazy<byte[]?>(() => RenderOnce(image.Id, entry, framing, key, out problem), LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            var bytes = shared.Value;
            if (bytes is null) LastProblem = problem ?? $"{image.Id}: the variant could not be rendered";
            return bytes;
        }
        finally { inFlight.TryRemove(new KeyValuePair<string, Lazy<byte[]?>>(key, shared)); }
    }

    private byte[]? RenderOnce(string id, CuratedEntry entry, (string Fit, double? X, double? Y) framing, string key, out string? problem)
    {
        problem = null;
        if (!renderSlots.Wait(RenderWait)) { problem = $"{id}: the renderer is busy"; return null; }
        try
        {
            var now = Interlocked.Increment(ref rendering);
            for (var peak = Volatile.Read(ref peakRendering); now > peak; peak = Volatile.Read(ref peakRendering))
                if (Interlocked.CompareExchange(ref peakRendering, now, peak) == peak) break;
            // Read and verify again, so the pixels rendered are exactly the pinned file's.
            if (ReadPinned("images", entry) is not { } bytes) { problem = LastProblem; return null; }
            var (decoded, decodeProblem) = PngDecoder.Decode(bytes);
            if (decoded is null) { problem = $"{id}: {decodeProblem}"; return null; }
            var plan = CuratedRenditions.Plan(decoded.Width, decoded.Height, framing.Fit, framing.X, framing.Y);
            if (plan.MasterScaled) { problem = $"{id}: sources over {CuratedRenditions.MasterLongSide} pixels are not supported"; return null; }
            var jpeg = JpegEncoder.Encode(PublishedAssetsSources.OutW, PublishedAssetsSources.OutH, CuratedRenditions.Render(decoded, plan), CuratedRenditions.Quality);
            Interlocked.Increment(ref renders);
            lock (cacheLock)
            {
                if (!cache.ContainsKey(key))
                {
                    cache[key] = cacheOrder.AddFirst((key, jpeg));
                    cachedBytes += jpeg.Length;
                    while (cachedBytes > MaxCachedBytes && cacheOrder.Last is { } oldest)
                    {
                        cacheOrder.RemoveLast();
                        cache.Remove(oldest.Value.Key);
                        cachedBytes -= oldest.Value.Bytes.Length;
                    }
                }
            }
            return jpeg;
        }
        finally
        {
            Interlocked.Decrement(ref rendering);
            renderSlots.Release();
        }
    }

    public CuratedSound? Sound(string id)
    {
        if (!sounds.TryGetValue(id, out var entry) || ReadPinned("sounds", entry) is not { } bytes) return null;
        var (measured, problem) = Mp3Measure.Measure(bytes);
        if (measured is not { } m) { LastProblem = $"{id}: {problem}"; return null; }
        return new CuratedSound(id, entry.Sha256, bytes, m.Frames, m.SampleRate, m.Channels);
    }
}

/// <summary>
/// An MP3's decoded length from its frame headers, as a browser decodes it: MPEG-1, -2 or -2.5 Layer III, a constant
/// sample rate and channel count, every frame complete. A leading Xing/Info or VBRI tag frame carries no audio and is
/// not counted. An ID3v2 tag at the start and an ID3v1 or APEv2 tag at the end are skipped; anything else (free
/// format, another layer, a change of rate or channels, a truncated frame, garbage between frames) is refused.
/// </summary>
internal static class Mp3Measure
{
    private static readonly int[] RatesMpeg1 = [44100, 48000, 32000];
    private static readonly int[] BitratesV1L3 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] BitratesV2L3 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];

    internal sealed record Header(int Version, int SampleRate, int Channels, int Length, int SamplesPerFrame);

    /// <summary>Version 1 (MPEG-1), 2 (MPEG-2) or 25 (MPEG-2.5).</summary>
    internal static Header? ReadHeader(byte[] b, int at)
    {
        if (at + 4 > b.Length || b[at] != 0xff || (b[at + 1] & 0xe0) != 0xe0) return null;
        var version = (b[at + 1] >> 3) & 3;
        var layer = (b[at + 1] >> 1) & 3;
        var bitrateIndex = b[at + 2] >> 4;
        var rateIndex = (b[at + 2] >> 2) & 3;
        if (version == 1 || layer != 1 || bitrateIndex is 0 or 15 || rateIndex == 3) return null;
        var v = version switch { 3 => 1, 2 => 2, _ => 25 };
        var rate = RatesMpeg1[rateIndex] / (v == 1 ? 1 : v == 2 ? 2 : 4);
        var bitrate = (v == 1 ? BitratesV1L3 : BitratesV2L3)[bitrateIndex] * 1000;
        var padding = (b[at + 2] >> 1) & 1;
        var channels = (b[at + 3] >> 6) == 3 ? 1 : 2;
        var length = (v == 1 ? 144 : 72) * bitrate / rate + padding;
        return new Header(v, rate, channels, length, v == 1 ? 1152 : 576);
    }

    internal static ((long Frames, int SampleRate, int Channels)? Measured, string? Problem) Measure(byte[] b)
    {
        var at = 0;
        if (b.Length >= 10 && b[0] == 'I' && b[1] == 'D' && b[2] == '3')
        {
            if ((b[6] | b[7] | b[8] | b[9]) >= 0x80) return (null, "the ID3v2 size is not syncsafe");
            var size = (b[6] << 21) | (b[7] << 14) | (b[8] << 7) | b[9];
            at = 10 + size + ((b[5] & 0x10) != 0 ? 10 : 0);
        }
        var end = b.Length;
        if (end - at >= 128 && b[end - 128] == 'T' && b[end - 127] == 'A' && b[end - 126] == 'G') end -= 128;
        if (end - at >= 32 && System.Text.Encoding.ASCII.GetString(b, end - 32, 8) == "APETAGEX")
        {
            var size = BitConverter.ToInt32(b, end - 20);
            var hasHeader = (b[end - 9] & 0x80) != 0;
            end -= size + (hasHeader ? 32 : 0);
            if (end < at) return (null, "the APE tag is larger than the file");
        }
        Header? first = null;
        long frames = 0;
        var index = 0;
        while (at < end)
        {
            if (ReadHeader(b, at) is not { } header) return (null, $"no valid Layer III frame at byte {at}");
            if (at + header.Length > end) return (null, $"the frame at byte {at} is truncated");
            first ??= header;
            if (header.Version != first.Version || header.SampleRate != first.SampleRate || header.Channels != first.Channels)
                return (null, $"the frame at byte {at} changes the version, rate or channels");
            if (index == 0 && IsTagFrame(b, at, header)) { at += header.Length; index++; continue; }
            frames += header.SamplesPerFrame;
            at += header.Length;
            index++;
        }
        if (first is null || frames == 0) return (null, "there are no audio frames");
        return ((frames, first.SampleRate, first.Channels), null);
    }

    /// <summary>A Xing/Info tag after the side information, or a VBRI tag 32 bytes after the header.</summary>
    private static bool IsTagFrame(byte[] b, int at, Header header)
    {
        var side = header.Version == 1 ? (header.Channels == 1 ? 17 : 32) : (header.Channels == 1 ? 9 : 17);
        string Tag(int offset) => at + offset + 4 <= b.Length ? System.Text.Encoding.ASCII.GetString(b, at + offset, 4) : "";
        return Tag(4 + side) is "Xing" or "Info" || Tag(36) == "VBRI";
    }
}
