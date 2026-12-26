using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using KingdomStackServer.Api;
using KingdomStackServer.Api.Publishing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

// #155 legacy writer matrix (proposal item 3), network off. Every write entry point of the real API is driven over
// HTTP twice: once as ordinary start-up (control) and once with the isolated registry injected. All storage is an
// in-memory S3 fake with fake bucket names; the run aborts if any store would point anywhere else.
// Run: dotnet run -c Release --project tools/StartupProof -- --writers
internal static class WriterMatrix
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    internal sealed record Row(string Name, HttpMethod Method, string Path, Func<HttpContent?> Body, bool Fenced, bool MustReach = false);

    private static readonly Row[] Rows =
    [
        new("save game (canonical)", HttpMethod.Post, "/api/games", () => Json(new { gameId = "g1", name = "G", document = new { document = new { schema = "ks.game", version = 1, id = "g1", name = "G" } } }), true, true),
        new("raw game upload", HttpMethod.Post, "/api/assets/games", Upload, true, true),
        new("delete game", HttpMethod.Delete, "/api/games/g1", () => null, true, true),
        new("create stack stamp", HttpMethod.Post, "/api/assets/stack-stamps", () => Json(new { name = "S", definition = StampDefinition(), previewImageBase64 = Png }), true, true),
        new("update stack stamp", HttpMethod.Put, "/api/assets/stack-stamps/{stamp}", () => Json(new { name = "S2", eTag = StampETag, definition = StampDefinition(), previewImageBase64 = Png }), true, true),
        new("delete stack stamp", HttpMethod.Delete, "/api/assets/stack-stamps/{stamp}", () => null, true, true),
        new("create character", HttpMethod.Post, "/api/characters", () => Json(new { name = "C", definition = CharacterDefinition(), thumbnailImageBase64 = Png }), true, true),
        new("update character", HttpMethod.Put, "/api/characters/{char}", () => Json(new { name = "C2", eTag = CharacterETag, definition = CharacterDefinition(), thumbnailImageBase64 = Png }), true, true),
        new("character sprites", HttpMethod.Put, "/api/characters/{char}/sprites", () => Json(new { sheetImageBase64 = Png, manifest = new { frames = 1 } }), true, true),
        new("delete character", HttpMethod.Delete, "/api/characters/{char}", () => null, true, true),
        new("create foot trail", HttpMethod.Post, "/api/assets/particle-effects/foot-trails", () => Json(new { name = "E", effect = new { rate = 1 } }), false),
        new("create landing impact", HttpMethod.Post, "/api/assets/particle-effects/landing-impacts", () => Json(new { name = "L", effect = new { rate = 1 } }), false),
        new("delete foot trail", HttpMethod.Delete, "/api/assets/particle-effects/foot-trails/fx-fixed", () => null, false),
        new("save preferences", HttpMethod.Post, "/api/preferences", () => Json(new { preferences = new { theme = "dark" } }), false),
        new("delete preferences", HttpMethod.Delete, "/api/preferences", () => null, false),
        new("message read", HttpMethod.Post, "/api/client-messages/m1/read", () => Json(new { }), false),
        new("message dismiss", HttpMethod.Post, "/api/client-messages/m1/dismiss", () => Json(new { }), false),
        new("messages read-all", HttpMethod.Post, "/api/client-messages/read-all", () => Json(new { }), false),
        new("player memory", HttpMethod.Put, "/api/worlds/forgotten-kingdom/memory", () => Json(new { progress = new { } }), false),
        new("legacy publish", HttpMethod.Post, "/api/worlds/publish", () => Json(new { gameId = "g1" }), true),
        new("unpublish", HttpMethod.Delete, "/api/worlds/world-x", () => null, true),
        new("public chunk (built-in world)", HttpMethod.Get, "", () => null, false),
    ];

    // ETags of the seeded objects, read when an update body is built.
    private static string? StampETag, CharacterETag;

    private static object StampDefinition() => new
    {
        schemaVersion = 1,
        origin = new { dx = 0, dy = 0 },
        entries = new[] { new { entryId = "e1", entityType = "tile", entitySubtype = (string?)null, dx = 0, dy = 0, payload = new { tileId = "minecraft_stone" } } },
    };

    private static object CharacterDefinition() => new
    {
        selectedPackId = (string?)null,
        recipe = new { gender = "male", skinToneId = (string?)null, textureId = (string?)null, hairTextureId = (string?)null, beardTextureId = (string?)null, animationId = (string?)null, enabledAttachmentCategories = Array.Empty<string>(), selectedModelIds = new Dictionary<string, string?>() },
        attachmentPositionOffsets = new { },
        attachmentRotationOffsets = new { },
    };

    private static HttpContent Json(object value) => JsonContent.Create(value);

    private static HttpContent Upload()
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("{}"));
        file.Headers.ContentType = new("application/octet-stream");
        form.Add(file, "file", "raw.bin");
        form.Add(new StringContent("raw.bin"), "blobPath");
        return form;
    }

    // ---- storage classification ----

    internal static readonly Dictionary<string, string> Buckets = new()
    {
        ["AzureBlobProxy:StorageBaseUrl"] = "s3://fake-assets",
        ["AzureBlobProxy:UserGamesStorageBaseUrl"] = "s3://fake-games",
        ["AzureBlobProxy:UserPreferencesStorageBaseUrl"] = "s3://fake-prefs",
        ["AzureBlobProxy:ClientMessagesStorageBaseUrl"] = "s3://fake-messages",
        ["AzureBlobProxy:StackStampsStorageBaseUrl"] = "s3://fake-stamps",
        ["AzureBlobProxy:ParticleEffectsStorageBaseUrl"] = "s3://fake-effects",
        ["Worlds:BucketName"] = "fake-worlds",
        ["Chunks:BucketName"] = "fake-chunks",
    };

    /// <summary>The placement inputs and outputs the catalog must own: saves and uploads, stamps, characters and world rows.</summary>
    private static string? Input(string bucket, string key) => bucket switch
    {
        "fake-games" when key.Contains("/saves/", StringComparison.Ordinal) => "game save or upload",
        "fake-stamps" when key.StartsWith("stacks/users/", StringComparison.Ordinal) => "stack stamp",
        "fake-assets" when key.StartsWith("characters/users/", StringComparison.Ordinal) => "character",
        "fake-worlds" => "world row",
        _ => null,
    };

    private static string Area(string bucket, string key) => Input(bucket, key) ?? bucket switch
    {
        "fake-chunks" => "chunk cache",
        "fake-effects" => "particle effect",
        "fake-prefs" => key.Contains("/world-memory/", StringComparison.Ordinal) ? "player memory" : "preferences",
        "fake-messages" => "client messages",
        _ => bucket,
    };

    private static int checks;
    private static void Pass(string text) => Console.WriteLine($"PASS writers {++checks}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidOperationException("FAIL writers: " + text); }

    internal static async Task<int> Run()
    {
        var control = await Drive(injected: false);
        var fenced = await Drive(injected: true);

        Console.WriteLine("Matrix (control status / writes | injected status / writes):");
        foreach (var row in Rows)
        {
            var c = control[row.Name];
            var f = fenced[row.Name];
            Console.WriteLine($"  {(row.Fenced ? "fenced  " : "unfenced")} {row.Name,-30} {c.Status} {Describe(c.Writes)} | {f.Status} {Describe(f.Writes)}");
        }

        var proven = Rows.Where(r => r.Fenced && control[r.Name].Writes.Any(w => Input(w.Bucket, w.Key) != null)).Select(r => r.Name).ToList();
        var unproven = Rows.Where(r => r.MustReach && !proven.Contains(r.Name)).Select(r => $"{r.Name} ({control[r.Name].Status})").ToList();
        Require(unproven.Count == 0, "the control run writes a placement input for every fenced source writer, so the bodies are valid: missing " + string.Join(", ", unproven));
        Pass($"control (ordinary start-up): all {proven.Count} fenced source writers write placement inputs with these request bodies ({string.Join(", ", proven)})");

        var leaks = Rows.Where(r => r.Fenced && fenced[r.Name].Writes.Count > 0).Select(r => $"{r.Name}: {Describe(fenced[r.Name].Writes)}").ToList();
        Require(leaks.Count == 0, "fenced rows make no storage writes with the registry injected: " + string.Join("; ", leaks));
        Pass("injected registry: every fenced row (saves, raw uploads, game delete, stamps, characters, sprites, legacy publish, unpublish) makes zero storage writes");

        var inputs = Rows.SelectMany(r => fenced[r.Name].Writes.Where(w => Input(w.Bucket, w.Key) != null).Select(w => $"{r.Name}: {w.Bucket}/{w.Key}")).ToList();
        Require(inputs.Count == 0, "no row writes a placement input with the registry injected: " + string.Join("; ", inputs));
        Pass("injected registry: no endpoint, fenced or not, writes a save, upload, stamp, character or world row");

        var open = Rows.Where(r => !r.Fenced && fenced[r.Name].Writes.Count > 0)
            .Select(r => $"{r.Name} -> {string.Join(",", fenced[r.Name].Writes.Select(w => Area(w.Bucket, w.Key)).Distinct())}").ToList();
        Console.WriteLine("FINDING unfenced writers still active with the registry injected (outside placement inputs): " + (open.Count == 0 ? "none" : string.Join("; ", open)));
        Console.WriteLine($"WRITERS ALL PASS ({checks})");
        return 0;
    }

    private static string Describe(List<(string Op, string Bucket, string Key)> writes) =>
        writes.Count == 0 ? "-" : string.Join(",", writes.Select(w => $"{w.Op}:{Area(w.Bucket, w.Key)}").Distinct());

    private sealed record Outcome(int Status, List<(string Op, string Bucket, string Key)> Writes);

    private static async Task<Dictionary<string, Outcome>> Drive(bool injected)
    {
        var s3 = MemoryS3.Create();
        var state = (MemoryS3)(object)s3;
        await using var factory = new MatrixFactory(s3, injected);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // Safety: every store the API resolved must be one of the fake buckets.
        var options = factory.Services.GetRequiredService<IOptions<AzureBlobProxyOptions>>().Value;
        foreach (var url in new[] { options.StorageBaseUrl, options.UserGamesStorageBaseUrl, options.UserPreferencesStorageBaseUrl,
                     options.ClientMessagesStorageBaseUrl, options.StackStampsStorageBaseUrl, options.ParticleEffectsStorageBaseUrl })
            Require(url.StartsWith("s3://fake-", StringComparison.Ordinal), "every store is a fake bucket, got " + url);

        var chunk = $"/chunks/{KingdomStack.World.Worlds.All[0].VersionHash}/{KingdomStack.World.Worlds.All[0].Scenes[0].Id}/0.json";
        var (stamp, character) = await Seed(s3);
        var results = new Dictionary<string, Outcome>();
        foreach (var row in Rows)
        {
            state.Writes.Clear();
            var path = row.Path.Length == 0 ? chunk : row.Path.Replace("{stamp}", stamp).Replace("{char}", character);
            using var request = new HttpRequestMessage(row.Method, path) { Content = row.Body() };
            using var response = await client.SendAsync(request);
            results[row.Name] = new Outcome((int)response.StatusCode, state.Writes.ToList());
        }
        Require(state.UnknownCalls.Count == 0, "the S3 fake served every call: " + string.Join(", ", state.UnknownCalls.Distinct()));
        return results;
    }

    // An existing stamp and character, written by an ordinary host into the same fake storage, so update, sprite and
    // delete rows target real objects and only the fence can stop them.
    private static async Task<(string Stamp, string Character)> Seed(IAmazonS3 s3)
    {
        await using var seeder = new MatrixFactory(s3, injected: false);
        using var client = seeder.CreateClient();
        async Task<(string Id, string? ETag)> Create(string path, object body)
        {
            using var response = await client.PostAsJsonAsync(path, body);
            var text = await response.Content.ReadAsStringAsync();
            Require(response.IsSuccessStatusCode, $"seeding {path} succeeds: {(int)response.StatusCode} {text[..Math.Min(200, text.Length)]}");
            using var json = System.Text.Json.JsonDocument.Parse(text);
            string? id = null, etag = null;
            foreach (var p in json.RootElement.EnumerateObject())
            {
                if (p.Name.Equals("id", StringComparison.OrdinalIgnoreCase)) id = p.Value.GetString();
                if (p.Name.Equals("etag", StringComparison.OrdinalIgnoreCase)) etag = p.Value.GetString();
            }
            return (id ?? throw new InvalidOperationException("FAIL writers: seeding returned no id: " + text[..Math.Min(200, text.Length)]), etag);
        }
        var stamp = await Create("/api/assets/stack-stamps", new { name = "Seed stamp", definition = StampDefinition(), previewImageBase64 = Png });
        var character = await Create("/api/characters", new { name = "Seed character", definition = CharacterDefinition(), thumbnailImageBase64 = Png });
        StampETag = stamp.ETag;
        CharacterETag = character.ETag;
        return (stamp.Id, character.Id);
    }

    private sealed class MatrixFactory(IAmazonS3 s3, bool injected) : WebApplicationFactory<Program>
    {
        private ConditionalRegistry? registry;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.UseSetting("Identity:Mode", "Configured");
            builder.UseSetting("Identity:ScopeKey", "alice");
            foreach (var (key, value) in Buckets) builder.UseSetting(key, value);
            builder.ConfigureTestServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IAmazonS3) || d.ServiceType == typeof(WorldRegistry)).ToList()) services.Remove(d);
                services.AddSingleton(s3);
                services.AddSingleton(_ =>
                {
                    if (injected) registry = new ConditionalRegistry(new EmptyCatalog());
                    return new WorldRegistry(s3, Options.Create(new WorldRegistryOptions { BucketName = "fake-worlds" }), NullLogger<WorldRegistry>.Instance)
                    {
                        Verified = registry,
                    };
                });
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            registry?.Dispose();
        }
    }

    // An empty, writable catalog. Only used so the registry can be constructed; the fenced writers never reach it.
    private sealed class EmptyCatalog : IPlacementObjects
    {
        public DateTimeOffset Now => DateTimeOffset.UtcNow;
        public PublicationIndex Read() => new(key => key == CatalogWrite.Epoch ? CatalogWrite.Schema : null);
        public PublicationIndex Snapshot(string[] keys) => Read();
        public IReadOnlyList<PublishedWorld> ListPublished() => [];
        public byte[] Fetch(BlobRef reference, int maxBytes) => throw new KeyNotFoundException();
        public BlobRef Stage(byte[] data) => throw new InvalidOperationException("The writer matrix stages nothing.");
        public bool Commit(CatalogWrite write) => throw new InvalidOperationException("The writer matrix commits nothing.");
    }
}

// In-memory S3. Records every write; serves gets, metadata and listings from what was written.
public class MemoryS3 : DispatchProxy
{
    private sealed record Item(byte[] Bytes, string ETag, string? ContentType, Dictionary<string, string> Metadata, DateTime Modified);
    private readonly Dictionary<(string, string), Item> items = new();
    private int etags;
    internal readonly List<(string Op, string Bucket, string Key)> Writes = new();
    internal readonly List<string> UnknownCalls = new();

    internal static IAmazonS3 Create() => Create<IAmazonS3, MemoryS3>();

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var name = method!.Name;
        object? result;
        try { result = Handle(name, args ?? []); }
        catch (Exception e) when (method.ReturnType.IsGenericType && method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            return typeof(Task).GetMethod(nameof(Task.FromException), 1, [typeof(Exception)])!
                .MakeGenericMethod(method.ReturnType.GenericTypeArguments[0]).Invoke(null, [e]);
        }
        if (method.ReturnType.IsGenericType && method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(method.ReturnType.GenericTypeArguments[0]).Invoke(null, [result]);
        if (method.ReturnType == typeof(Task)) return Task.CompletedTask;
        return result;
    }

    private static AmazonS3Exception Missing() => new("Not found") { StatusCode = System.Net.HttpStatusCode.NotFound, ErrorCode = "NoSuchKey" };

    private object? Handle(string name, object?[] args)
    {
        lock (items)
        {
            switch (name)
            {
                case "PutObjectAsync" when args[0] is PutObjectRequest put:
                {
                    Writes.Add(("put", put.BucketName, put.Key));
                    var key = (put.BucketName, put.Key);
                    if (put.IfNoneMatch == "*" && items.ContainsKey(key)) throw new AmazonS3Exception("exists") { StatusCode = System.Net.HttpStatusCode.PreconditionFailed };
                    if (put.IfMatch is { } match && (!items.TryGetValue(key, out var current) || current.ETag != match))
                        throw new AmazonS3Exception("etag") { StatusCode = System.Net.HttpStatusCode.PreconditionFailed };
                    byte[] bytes;
                    if (put.InputStream is { } stream) { using var copy = new MemoryStream(); stream.CopyTo(copy); bytes = copy.ToArray(); }
                    else bytes = Encoding.UTF8.GetBytes(put.ContentBody ?? "");
                    var meta = put.Metadata.Keys.ToDictionary(k => k.Replace("x-amz-meta-", ""), k => put.Metadata[k]);
                    var etag = $"\"e{++etags}\"";
                    items[key] = new Item(bytes, etag, put.ContentType ?? put.Headers.ContentType, meta, DateTime.UtcNow);
                    return new PutObjectResponse { ETag = etag };
                }
                case "DeleteObjectAsync":
                {
                    var (bucket, key) = args[0] is DeleteObjectRequest d ? (d.BucketName, d.Key) : ((string)args[0]!, (string)args[1]!);
                    Writes.Add(("delete", bucket, key));
                    items.Remove((bucket, key));
                    return new DeleteObjectResponse();
                }
                case "CopyObjectAsync" when args[0] is CopyObjectRequest copy:
                    Writes.Add(("copy", copy.DestinationBucket, copy.DestinationKey));
                    if (!items.TryGetValue((copy.SourceBucket, copy.SourceKey), out var source)) throw Missing();
                    items[(copy.DestinationBucket, copy.DestinationKey)] = source;
                    return new CopyObjectResponse();
                case "DeleteObjectsAsync" when args[0] is DeleteObjectsRequest many:
                    foreach (var k in many.Objects) { Writes.Add(("delete", many.BucketName, k.Key)); items.Remove((many.BucketName, k.Key)); }
                    return new DeleteObjectsResponse();
                case "GetObjectAsync":
                {
                    var (bucket, key) = args[0] is GetObjectRequest g ? (g.BucketName, g.Key) : ((string)args[0]!, (string)args[1]!);
                    if (!items.TryGetValue((bucket, key), out var item)) throw Missing();
                    var response = new GetObjectResponse
                    {
                        BucketName = bucket, Key = key, ETag = item.ETag, ContentLength = item.Bytes.Length,
                        LastModified = item.Modified, ResponseStream = new MemoryStream(item.Bytes, writable: false),
                    };
                    response.Headers.ContentType = item.ContentType;
                    foreach (var (k, v) in item.Metadata) response.Metadata.Add(k, v);
                    return response;
                }
                case "GetObjectMetadataAsync":
                {
                    var (bucket, key) = args[0] is GetObjectMetadataRequest g ? (g.BucketName, g.Key) : ((string)args[0]!, (string)args[1]!);
                    if (!items.TryGetValue((bucket, key), out var item)) throw Missing();
                    var response = new GetObjectMetadataResponse { ETag = item.ETag, ContentLength = item.Bytes.Length, LastModified = item.Modified };
                    response.Headers.ContentType = item.ContentType;
                    foreach (var (k, v) in item.Metadata) response.Metadata.Add(k, v);
                    return response;
                }
                case "ListObjectsV2Async" when args[0] is ListObjectsV2Request list:
                {
                    var found = items.Where(p => p.Key.Item1 == list.BucketName && p.Key.Item2.StartsWith(list.Prefix ?? "", StringComparison.Ordinal))
                        .OrderBy(p => p.Key.Item2, StringComparer.Ordinal)
                        .Select(p => new S3Object { BucketName = list.BucketName, Key = p.Key.Item2, Size = p.Value.Bytes.Length, ETag = p.Value.ETag, LastModified = p.Value.Modified })
                        .ToList();
                    return new ListObjectsV2Response { S3Objects = found, KeyCount = found.Count, IsTruncated = false };
                }
                case "GetPreSignedURL" or "GetPreSignedURLAsync":
                    return "https://fake-presigned.invalid/object";
                default:
                    UnknownCalls.Add(name);
                    throw new NotSupportedException("MemoryS3 does not serve " + name);
            }
        }
    }
}
