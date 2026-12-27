using Amazon.S3;
using KingdomStackServer.Api.Storage;

namespace KingdomStackServer.Api.Publishing;

// #155 deployment preparation (Hazel, #71 review item 2): the curated library read from its released, read-only S3
// prefix instead of local roots, prepared offline and OFF by default. The release (tools/PlacementHttp CuratedRelease)
// copies the pinned files once, write-once, under a versioned prefix (curated/v1/) together with the catalog. The API
// is pinned to one immutable release: the prefix and the catalog's SHA-256 are configuration, and the catalog object
// must hash to it, so a changed or replaced release is refused rather than served. Every file must match its own pin
// too. The pinned files (about 19 MB) are loaded once per instance, asynchronously, before the first publish or
// preview; the registry's synchronous reads then never wait on storage. A transient storage failure answers 503; a
// missing or changed file refuses only the media that names it. The API's role can only read this prefix.
internal static class CuratedComposition
{
    internal const string Section = "CuratedMedia";

    internal static bool IsEnabled(IConfiguration configuration) => configuration.GetSection(Section).GetValue("Enabled", false);

    internal static void AddCuratedMedia(this WebApplicationBuilder builder)
    {
        var section = builder.Configuration.GetSection(Section);
        if (!section.GetValue("Enabled", false)) return;
        var bucket = section["Bucket"];
        var prefix = section["Prefix"];
        var catalogSha = section["CatalogSha256"];
        if (string.IsNullOrWhiteSpace(bucket) || string.IsNullOrWhiteSpace(prefix) || catalogSha is null || !PublishedAssets.IsHash(catalogSha))
            throw new InvalidOperationException("CuratedMedia:Bucket, CuratedMedia:Prefix and CuratedMedia:CatalogSha256 are required when CuratedMedia:Enabled is true.");
        if (!S3CuratedFiles.IsReleasePrefix(prefix)) throw new InvalidOperationException("CuratedMedia:Prefix must be a versioned release prefix such as curated/v1/.");
        builder.Services.AddSingleton(sp => new S3CuratedFiles(new S3BlobStore(sp.GetRequiredService<IAmazonS3>(), bucket, null), prefix, catalogSha));
        builder.Services.AddSingleton<IAuthoritativeMedia>(sp => sp.GetRequiredService<S3CuratedFiles>().Media);
        builder.Services.AddHostedService<CuratedRequirement>();
    }

    /// <summary>The curated release is only read by the verified registry; enabled without it, startup refuses.</summary>
    private sealed class CuratedRequirement(WorldRegistry registry, IAuthoritativeMedia media) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) =>
            registry.Verified?.Media == media ? Task.CompletedTask
                : throw new InvalidOperationException("CuratedMedia:Enabled needs the verified catalog registry (PublishingCatalog:Enabled) to use it; refusing to start.");

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

/// <summary>
/// One immutable curated release in S3: {prefix}curated-media-v1.json (hashing to the configured pin), and
/// {prefix}images/{file} and {prefix}sounds/{file}, each matching its catalog pin. Loaded once, kept in memory.
/// </summary>
internal sealed class S3CuratedFiles : ICuratedFiles
{
    internal const string CatalogName = "curated-media-v1.json";
    /// <summary>The whole pinned pack must fit this (the v1 pack is about 19 MB).</summary>
    internal const long MaxPackBytes = 64L * 1024 * 1024;
    private const int MaxCatalogBytes = 256 * 1024;

    private readonly IBlobStore store;
    private readonly string prefix;
    private readonly string catalogSha;
    private readonly SemaphoreSlim loading = new(1, 1);
    private readonly Dictionary<string, byte[]> loaded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> refused = new(StringComparer.Ordinal);
    private volatile bool complete;
    private volatile CuratedMedia? inner;
    private CuratedCatalog? catalog;

    internal S3CuratedFiles(IBlobStore store, string prefix, string catalogSha)
    {
        this.store = store;
        this.prefix = prefix;
        this.catalogSha = catalogSha;
        Media = new Released(this);
    }

    internal static bool IsReleasePrefix(string prefix) => System.Text.RegularExpressions.Regex.IsMatch(prefix, @"^[a-z0-9-]+(/[a-z0-9-]+)*/v[0-9]+/\z");

    /// <summary>Storage reads made, for the checks.</summary>
    internal int Reads;

    /// <summary>
    /// The registry's media source over this release. Its catalog is read on the first preload; before that every
    /// lookup refuses (the publish and preview endpoints preload before the registry reads).
    /// </summary>
    internal IAuthoritativeMedia Media { get; }

    /// <summary>The library once the catalog is loaded, for the checks.</summary>
    internal CuratedMedia? Library => inner;

    internal CuratedCatalog? Catalog => catalog;

    private sealed class Released(S3CuratedFiles files) : IAuthoritativeMedia, ICuratedPreload
    {
        public CuratedImage? Image(string library, string id) => files.inner?.Image(library, id);
        public CuratedSound? Sound(string id) => files.inner?.Sound(id);
        public byte[]? Rendition(CuratedImage image, string key) => files.inner?.Rendition(image, key);
        public Task PreloadAsync(CancellationToken ct) => files.PreloadAsync(ct);
    }

    private static string Name(string kind, CuratedEntry entry) => $"{kind}/{entry.File}";

    public (byte[]? Bytes, string? Problem) Read(string kind, CuratedEntry entry, int maxBytes)
    {
        lock (loaded)
        {
            if (loaded.TryGetValue(Name(kind, entry), out var bytes)) return bytes.Length <= maxBytes ? (bytes, null) : (null, $"{entry.Id}: {entry.File} is larger than {maxBytes} bytes");
            if (refused.TryGetValue(Name(kind, entry), out var why)) return (null, why);
        }
        return (null, $"{entry.Id}: {entry.File} is not loaded from the release");
    }

    /// <summary>Loads the pinned catalog and every pinned file not yet loaded. Transient failures throw (503, retried next time).</summary>
    internal async Task PreloadAsync(CancellationToken ct)
    {
        if (complete) return;
        await loading.WaitAsync(ct);
        try
        {
            if (complete) return;
            if (catalog is null)
            {
                var text = await ReadAsync(prefix + CatalogName, MaxCatalogBytes, ct)
                    ?? throw new InvalidDataException($"The curated release {prefix} has no catalog.");
                if (PublishedAssets.Sha256Hex(text) != catalogSha)
                    throw new InvalidDataException($"The curated release {prefix} catalog doesn't match its configured pin.");
                var parsed = CuratedCatalog.Parse(System.Text.Encoding.UTF8.GetString(text));
                catalog = parsed;
            }
            long total = 0;
            foreach (var (kind, entry) in catalog.Images.Select(e => ("images", e)).Concat(catalog.Sounds.Select(e => ("sounds", e))))
            {
                var name = Name(kind, entry);
                lock (loaded) if (loaded.ContainsKey(name) || refused.ContainsKey(name)) { total += loaded.GetValueOrDefault(name)?.Length ?? 0; continue; }
                var properties = await Call(() => store.GetPropertiesAsync(prefix + name, ct));
                string? problem = null;
                byte[]? bytes = null;
                if (properties is null) problem = $"{entry.Id}: {entry.File} is missing from the release";
                else if (properties.ContentLength > CuratedMedia.MaxFileBytes) problem = $"{entry.Id}: {entry.File} is larger than {CuratedMedia.MaxFileBytes} bytes";
                else if (total + properties.ContentLength > MaxPackBytes) throw new InvalidDataException($"The curated release is larger than {MaxPackBytes} bytes.");
                else
                {
                    bytes = await ReadAsync(prefix + name, CuratedMedia.MaxFileBytes, ct);
                    if (bytes is null) problem = $"{entry.Id}: {entry.File} is missing from the release";
                    else if (PublishedAssets.Sha256Hex(bytes) != entry.Sha256) { problem = $"{entry.Id}: {entry.File} doesn't match its pinned SHA-256"; bytes = null; }
                }
                lock (loaded)
                {
                    if (bytes is not null) { loaded[name] = bytes; total += bytes.Length; }
                    else refused[name] = problem!;
                }
            }
            inner ??= new CuratedMedia(catalog, this);
            complete = true;
        }
        finally { loading.Release(); }
    }

    private async Task<T> Call<T>(Func<Task<T>> call)
    {
        Interlocked.Increment(ref Reads);
        try { return await call(); }
        catch (Exception e) when (e is AmazonS3Exception or HttpRequestException or IOException or TaskCanceledException && e is not CatalogTransient)
        {
            throw new CatalogTransient("The curated release can't be read right now.", e);
        }
    }

    private Task<byte[]?> ReadAsync(string key, int max, CancellationToken ct) => Call(async () =>
    {
        var blob = await store.OpenReadAsync(key, ct);
        if (blob is null) return null;
        await using var content = blob.Content;
        return await CuratedMedia.ReadBoundedAsync(content, max, ct);
    });
}
