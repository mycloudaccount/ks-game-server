// Run with dotnet run --project tools/MemoryProbe. No cloud credentials or external stores.
using System.Net.Http.Json;
using System.Text.Json;
using KingdomStackServer.Api;
using KingdomStackServer.Api.Chunks;
using KingdomStackServer.Api.Storage;
using Microsoft.AspNetCore.DataProtection;

var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
var protection = new EphemeralDataProtectionProvider();
builder.Services.AddSingleton<IDataProtectionProvider>(protection);
builder.Services.AddSingleton<IUserContextProvider, TestPlayer>();
builder.Services.AddHttpContextAccessor();
var store = new TestStore();
await using var app = builder.Build();
app.Urls.Add("http://127.0.0.1:0");
app.MapGroup("/api/worlds").MapPlayerMemory((_, owner, world) => (store, owner + "/" + world));
await app.StartAsync();
var origin = app.Urls.Single();
if (args.Contains("--serve"))
{
    Console.WriteLine(origin);
    await Console.In.ReadLineAsync();
    return;
}

using var http = new HttpClient { BaseAddress = new Uri(origin + "/api/worlds/") };
const string full = """{"facts":[],"talked":{"keeper":1},"checkpoints":{"meadow":21},"place":{"scene":"meadow","x":27,"y":5}}""";
const string position = """{"scene":"meadow","x":35,"y":5}""";
static string Header(HttpResponseMessage response, string name) => response.Headers.GetValues(name).Single();
static void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}

async Task Put(string path, int expected, string? token = null, string? revision = null, string player = "a")
{
    using var req = new HttpRequestMessage(HttpMethod.Put, path);
    req.Headers.Add("Test-Player", player);
    if (token != null) req.Headers.Add("X-Memory-Binding", token);
    if (revision != null) req.Headers.Add("X-Memory-Revision", revision);
    req.Headers.Add("X-Memory-Write", Guid.NewGuid().ToString());
    req.Content = new StringContent(path.EndsWith("/place") ? position : full);
    var before = store.Writes;
    using var result = await http.SendAsync(req);
    Check((int)result.StatusCode == expected && store.Writes == before + (expected == 204 ? 1 : 0),
        $"{path} as {player} expected {expected}, got {(int)result.StatusCode}");
}
await Put("demo/memory", 204);
using var first = await http.GetAsync("demo/memory");
var token = Header(first, "X-Memory-Binding");
var revision = Header(first, "X-Memory-Revision");
var expired = protection.CreateProtector("Explorer.Memory.v1", "a", "demo")
    .ToTimeLimitedDataProtector().Protect("a", DateTimeOffset.UtcNow.AddMinutes(-1));
foreach (var suffix in new[] { "", "/place" })
{
    var path = "demo/bound-memory" + suffix;
    await Put(path, 403, token, revision, "b");
    await Put("elsewhere/bound-memory" + suffix, 403, token, revision);
    await Put(path, 403, "invalid", revision);
    await Put(path, 403, expired, revision);
    await Put(path, 403, null, revision);
    await Put("demo/memory" + suffix, 403, token, revision, "b");
}
await Put("demo/bound-memory/place", 204, token, revision);
await Put("demo/bound-memory", 412, token, revision);
using var next = await http.GetAsync("demo/memory");
var body = await next.Content.ReadFromJsonAsync<JsonElement>();
Check(body.GetProperty("place").GetProperty("x").GetInt32() == 35 &&
    body.GetProperty("checkpoints").GetProperty("meadow").GetInt32() == 21 &&
    body.GetProperty("talked").GetProperty("keeper").GetInt32() == 1, "position preserves existing memory");
revision = Header(next, "X-Memory-Revision");
store.Race = true;
await Put("demo/bound-memory/place", 412, token, revision);
await Put("demo/bound-memory", 204, token, revision);
await Put("demo/memory/place", 204);

// Force a second HTTP write into the interval between download and conditional upload.
async Task<HttpResponseMessage> SplitPut(HttpResponseMessage basis, string mode, string json)
{
    using var request = new HttpRequestMessage(HttpMethod.Put,
        mode == "place" ? "demo/bound-memory/place" : "demo/bound-memory");
    foreach (var name in new[] { "Binding", "Revision", "Progress", "Position" })
        request.Headers.Add("X-Memory-" + name, Header(basis, "X-Memory-" + name));
    request.Headers.Add("X-Memory-Mode", mode);
    request.Headers.Add("X-Memory-Write", Guid.NewGuid().ToString());
    request.Content = new StringContent(json);
    return await http.SendAsync(request);
}

const string checkpoint = """{"facts":[],"talked":{"keeper":1},"checkpoints":{"meadow":33},"place":{"scene":"meadow","x":27,"y":5}}""";
const string reset = """{"facts":[],"talked":{},"place":{"scene":"meadow","x":27,"y":5}}""";
foreach (var rival in new[] { "place", "progress", "reset", "competing" })
{
    await Put("demo/memory", 204);
    using var basis = await http.GetAsync("demo/memory");
    store.BeforeWrite = async () =>
    {
        using var result = await SplitPut(basis, rival == "competing" ? "progress" : rival,
            rival switch { "place" => position, "progress" => checkpoint, "reset" => reset, _ => full });
        Check((int)result.StatusCode == 204, "interleaved " + rival);
    };
    var count = store.Writes;
    var conflict = rival is "reset" or "competing";
    using var pending = rival == "progress" ? await SplitPut(basis, "place", position)
                                            : await SplitPut(basis, "progress", checkpoint);
    var saved = await http.GetFromJsonAsync<JsonElement>("demo/memory");
    Check((int)pending.StatusCode == (conflict ? 412 : 204) &&
          store.Writes == count + (conflict ? 1 : 2), "conditional write after " + rival);
    if (!conflict)
        Check(saved.GetProperty("place").GetProperty("x").GetInt32() == 35 &&
              saved.GetProperty("checkpoints").GetProperty("meadow").GetInt32() == 33,
              "both changes survive " + rival);
    else
        Check(!saved.TryGetProperty("checkpoints", out var flags) || flags.ValueKind == JsonValueKind.Null ||
              flags.GetProperty("meadow").GetInt32() == 21, "no stale checkpoint after " + rival);
}

sealed class TestPlayer(IHttpContextAccessor current) : IUserContextProvider
{
    public Task<StorageUserContext> GetUserContextAsync(CancellationToken ct)
    {
        var id = current.HttpContext!.Request.Headers["Test-Player"].FirstOrDefault() ?? "a";
        return Task.FromResult(new StorageUserContext(id, id, null, null));
    }
    public Task<AzureStorageIdentityInfo> GetIdentityInfoAsync(CancellationToken ct) => throw new NotSupportedException();
}

sealed class TestStore : IBlobStore
{
    readonly Dictionary<string, StoredBlob> blobs = new();
    public int Writes { get; private set; }
    public Func<Task>? BeforeWrite { get; set; }
    public bool Race { get; set; }
    public string Location => "memory";
    public Task<StoredBlob?> DownloadAsync(string name, CancellationToken ct)
    {
        lock (blobs) return Task.FromResult(blobs.GetValueOrDefault(name));
    }
    public async Task<StoredBlobProperties> UploadAsync(string name, Stream stream, BlobWriteOptions options, CancellationToken ct)
    {
        if (BeforeWrite is { } interleave)
        {
            BeforeWrite = null;
            await interleave();
        }
        var data = await BinaryData.FromStreamAsync(stream, ct);
        lock (blobs)
        {
            var existing = blobs.GetValueOrDefault(name);
            if (Race || (existing == null ? options.Condition != BlobWriteCondition.IfNotExists :
                options.Condition != BlobWriteCondition.IfMatch || existing.Properties.ETag != options.IfMatchETag))
            {
                Race = false;
                throw new BlobConditionFailedException(412, "Concurrent write");
            }
            var props = new StoredBlobProperties((++Writes).ToString(), data.ToMemory().Length, "application/json",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, options.Metadata!);
            blobs[name] = new(data, props);
            return props;
        }
    }
    public string GetUri(string name) => throw new NotSupportedException();
    public Task<StoredBlobStream?> OpenReadAsync(string name, CancellationToken ct) => throw new NotSupportedException();
    public Task<StoredBlobProperties?> GetPropertiesAsync(string name, CancellationToken ct) => throw new NotSupportedException();
    public Task<string?> GetReadUrlAsync(string name, TimeSpan lifetime, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> DeleteIfExistsAsync(string name, CancellationToken ct) => throw new NotSupportedException();
    public Task<StoredBlobPage> ListPageAsync(string prefix, bool meta, int? size, string? token, CancellationToken ct) => throw new NotSupportedException();
}
