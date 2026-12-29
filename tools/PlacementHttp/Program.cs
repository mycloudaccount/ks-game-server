using KingdomStackServer.Api.Auth;
using KingdomStackServer.Api.Chunks;
using KingdomStackServer.Api.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using KingdomStack.World;
using KingdomStackServer.Api.Publishing;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

if (args is ["--offline-child", var rehearsal])
{
    await RegistryChecks.Child(Guid.ParseExact(rehearsal, "N"), Input());
    return;
}
if (args is ["--adapter"])
{
    await AdapterChecks.Run();
    return;
}
if (args is ["--print-story"])
{
    Console.WriteLine(Batch3Checks.StoryGame(additions: true).ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    return;
}
if (args is ["--serve", ..] && args.Length <= 2)
{
    await LocalServe.Run(args.Length == 2 ? int.Parse(args[1]) : 0);
    return;
}
if (args is ["--creator-memory", var memoryFile])
{
    await Batch12Checks.MemoryProbe(memoryFile);
    return;
}
if (args is ["--serve-async", ..] && args.Length <= 2)
{
    await LocalServe.Run(args.Length == 2 ? int.Parse(args[1]) : 0, curated: Environment.GetEnvironmentVariable("KS_CURATED_IMAGES") is { Length: > 0 }, production: true);
    return;
}
if (args is ["--creator-first-read"])
{
    await CreatorFirstRead.Run();
    return;
}
if (args is ["--catalog-batch14"])
{
    await Batch14Checks.Run();
    return;
}
// #155 rollout stage (reviewed and approved runs only): the curated release into the dev media bucket's curated/v1/.
// Dry run unless --apply. Uses the caller's own AWS credentials (an operator role, never the API's or the worker's);
// it is never run by the suites. Needs KS_CURATED_IMAGES and KS_CONTENT_DIR.
if (args is ["--curated-release", "--bucket", var releaseBucket, ..] && args.Length <= 4 && (args.Length == 3 || args[3] == "--apply"))
{
    var apply = args.Length == 4;
    var store = new KingdomStackServer.Api.Storage.S3BlobStore(new Amazon.S3.AmazonS3Client(), releaseBucket, null);
    var report = await CuratedRelease.RunAsync(Path.Combine(Batch11Checks.Dir, "curated-media-v1.json"), Batch11Checks.Root("KS_CURATED_IMAGES"),
        Path.Combine(Batch11Checks.Root("KS_CONTENT_DIR"), "sounds"), store, apply, default);
    Console.WriteLine($"curated release to s3://{releaseBucket}/{CuratedRelease.Prefix} ({(apply ? "APPLY" : "dry run")}): verified {report.Verified}, written {report.Written}, already there {report.AlreadyThere}, applied {report.Applied}");
    foreach (var problem in report.Problems) Console.WriteLine("PROBLEM " + problem);
    Console.WriteLine($"catalog SHA-256 (CuratedMedia:CatalogSha256): {KingdomStackServer.Api.Publishing.PublishedAssets.Sha256Hex(File.ReadAllBytes(Path.Combine(Batch11Checks.Dir, "curated-media-v1.json")))}");
    Environment.ExitCode = report.Problems.Count == 0 ? 0 : 1;
    return;
}if (args is ["--cutover-checks"])
{
    await CutoverRunnerChecks.Run();
    return;
}
// #155 dev cutover (reviewed and approved runs only, operator credentials; never run by the suites).
if (args is ["--cutover", _, ..])
{
    Environment.ExitCode = await CutoverAws.RunAsync(args);
    return;
}
if (args is ["--draft-previews"])
{
    await DraftPreviewChecks.Run();
    return;
}
if (args is ["--studio-fields"])
{
    await StudioFieldsChecks.Run();
    return;
}
if (args is ["--codec-safety"])
{
    CodecSafetyChecks.Run();
    return;
}
if (args is ["--deploy-prep"])
{
    await DeployPrepChecks.Run();
    return;
}
if (args is ["--catalog-batch13"])
{
    await Batch13Checks.Run();
    return;
}
if (args is ["--catalog-batch12"])
{
    await Batch12Checks.Run();
    return;
}
if (args is ["--catalog-batch11"])
{
    await Batch11Checks.Run();
    return;
}
if (args is ["--serve-curated", ..] && args.Length <= 2)
{
    await LocalServe.Run(args.Length == 2 ? int.Parse(args[1]) : 0, curated: true);
    return;
}
if (args is ["--catalog-batch10"])
{
    await Batch10Checks.Run();
    return;
}
if (args is ["--catalog-batch9"])
{
    await Batch9Checks.Run();
    return;
}
if (args is ["--catalog-batch8"])
{
    await Batch8Checks.Run();
    return;
}
if (args is ["--catalog-batch7"])
{
    await Batch7Checks.Run();
    return;
}
if (args is ["--print-hashes"])
{
    foreach (var (name, hash) in Batch7Hashes.Current()) Console.WriteLine($"HASH {name} {hash}");
    return;
}
if (args is ["--catalog-batch6"])
{
    await Batch6Checks.Run();
    return;
}
if (args is ["--catalog-batch5"])
{
    await Batch5Checks.Run();
    return;
}
if (args is ["--catalog-batch4"])
{
    await Batch4Checks.Run();
    return;
}
if (args is ["--catalog-batch3"])
{
    await Batch3Checks.Run();
    return;
}
if (args is ["--catalog-batch2"])
{
    await Batch2Checks.Run();
    return;
}
if (args is ["--catalog-integration"])
{
    await IntegrationChecks.Run(Input());
    return;
}
if (args is ["--catalog-slice3"])
{
    await Slice3Checks.Run();
    return;
}
if (args is ["--catalog-bundles"])
{
    await BundleChecks.Run(Input());
    return;
}
if (args is ["--catalog-writers"])
{
    await CatalogWriterChecks.Run(Input());
    return;
}
if (args is ["--adapter-http"])
{
    // The same two-host HTTP suites as the default run, with storage going through the async adapter.
    FakePublication.UseAdapter = true;
    await RegistryChecks.Run(Input());
    var unscoped = AdapterBridge.Unscoped();
    Check(AdapterBridge.TotalCommits > 0 && AdapterBridge.TotalConflicts > 0 && AdapterBridge.TotalSnapshots > 0,
        "the suites ran through the adapter (commits, conflicts and snapshots observed)");
    Check(unscoped.Count == 0, "every catalog row is generation scoped: " + string.Join(", ", unscoped.Take(5)));
    Console.WriteLine($"PASS adapter path used: {AdapterBridge.TotalCommits} commits, {AdapterBridge.TotalConflicts} refused commits, " +
        $"{AdapterBridge.TotalSnapshots} snapshots through AsyncCatalog; 0 catalog rows outside the generation prefix");
    Console.WriteLine("ADAPTER HTTP ALL PASS");
    return;
}
if (args is ["--cutover"])
{
    await RegistryChecks.Rehearse(Input());
    return;
}

if (args is ["--studio"])
{
    var storage = new FakePublication();
    storage.Save("stamp", "stack-accent", Input().Stamps["stack-accent"]);
    await using var host = await Fixture.Start("", storage);
    // Ephemeral loopback fixture. Only pass credentials to the parent test over its pipe.
    Console.WriteLine(JsonSerializer.Serialize(new { origin = host.Api.BaseAddress,
        authorization = host.Api.DefaultRequestHeaders.Authorization!.ToString() }));
    // Parent pipe only. The rendered fixture crosses chunk boundaries before releasing the next commit.
    while (await Console.In.ReadLineAsync() == "hold")
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.BeforeCommit = () =>
        {
            Console.WriteLine("held");
            if (!release.Task.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException();
        };
        Console.WriteLine("armed");
        var command = await Console.In.ReadLineAsync();
        release.TrySetResult();
        if (command != "release") break;
    }
    return;
}

const string Private = "/api/worlds/placement";
var folder = Directory.CreateTempSubdirectory("placement-http-");
try
{
    string a, b, token;
    using (var one = new LocalPlacementHost(folder.FullName, "one", "game", "world"))
    using (var two = new LocalPlacementHost(folder.FullName, "two", "game", "world"))
    {
        bool rejected = false;
        try { using var extra = new LocalPlacementHost(folder.FullName, "three", "game", "world"); }
        catch (IOException) { rejected = true; }
        Check(rejected, "aggregate worker admission");
    }
    byte[] original;
    await using (var host = await Fixture.Start(folder.FullName))
    {
        var api = host.Api;
        token = host.Store.Save(Input(patrol: true), null);
        var request = new { gameId = "game", save = token };
        using var anonymous = host.Client(null);
        using var other = host.Client("other");
        await Expect(anonymous.PostAsJsonAsync(Private + "/prepare", request), 401);
        await Expect(other.PostAsJsonAsync(Private + "/prepare", request), 403);
        var blocked = await Prepare(api, token);
        Check(blocked.GetProperty("issues").EnumerateArray().Any(i =>
            i.GetProperty("message").GetString()!.Contains("Protected")), "patrol crosses the center");
        await Expect(api.PostAsJsonAsync(Private + "/publish", blocked), 400);
        await Expect(anonymous.GetAsync("/api/worlds/world"), 404);

        token = host.Store.Save(Input(), token);
        var draft = await Prepare(api, token);
        Check(draft.GetProperty("issues").GetArrayLength() == 0, "unblocked without patrol");
        using var response = await Expect(api.PostAsJsonAsync(Private + "/preview/valley/0", draft), 200);
        Check(response.Headers.CacheControl?.NoStore == true, "private no-store");
        original = await response.Content.ReadAsByteArrayAsync();
        a = ChunkJson.Deserialize(original)!.WorldVersion;
        await Expect(anonymous.GetAsync(Url(a, 0)), 404);
        await Expect(anonymous.PostAsJsonAsync(Private + "/preview/valley/0", draft), 401);
        await Expect(other.PostAsJsonAsync(Private + "/preview/valley/0", draft), 403);
        await Expect(other.PostAsJsonAsync(Private + "/publish", draft), 403);

        // A new save invalidates an old request even if the normalized bytes are identical.
        token = host.Store.Save(Input(), token);
        await Expect(api.PostAsJsonAsync(Private + "/publish", draft), 409);
        await Expect(api.PostAsJsonAsync(Private + "/preview/valley/0", draft), 409);
        draft = await Prepare(api, token);
        Check(await Publish(api, draft) == a, "published version");
        var details = await anonymous.GetFromJsonAsync<JsonElement>("/api/worlds/world");
        Check(details.GetProperty("startingScene").GetString() == "valley" &&
            details.GetProperty("scenes")[0].GetProperty("enemies").GetArrayLength() == 1 &&
            details.GetProperty("chunkUrlTemplate").GetString() == $"/chunks/{a}/{{scene}}/{{cx}}.json",
            "Explorer-facing public metadata");
        Check(Enumerable.SequenceEqual(original, await anonymous.GetByteArrayAsync(Url(a, 0))), "preview/publish parity");
        await host.CheckResponseAdmission(Url(a, 0));
        var fixture = Input();
        var world = GameWorldBuilder.BuildCore("world", GameWorldBuilder.Read(fixture.Document)!,
            null, fixture.Stamps, fixture.Characters, true);
        var plan = new PlacementPlan(world.Scenes[0]);
        byte[] Expected(int cx) => ChunkJson.Serialize(SceneGenerator.Generate(world, world.Scenes[0], cx, plan), world);
        async Task Traverse(int x)
        {
            var bytes = await anonymous.GetByteArrayAsync(Url(a, x));
            Check(bytes.SequenceEqual(Expected(x)), "A exact chunk " + x);
        }
        await Traverse(-1);
        token = host.Store.Save(Input(tile: "minecraft_dirt"), token);
        var second = await Prepare(api, token);
        b = ChunkJson.Deserialize(await (await Expect(api.PostAsJsonAsync(Private + "/preview/valley/0", second), 200))
            .Content.ReadAsByteArrayAsync())!.WorldVersion;
        Check(a != b, "referenced stamp revision");
        // Fail the manifest swap after the artifact was flushed. An orphan is never public.
        var pending = Directory.EnumerateFiles(folder.FullName, "published.json", SearchOption.AllDirectories).Single() + ".pending";
        Directory.CreateDirectory(pending);
        try { await Expect(api.PostAsJsonAsync(Private + "/publish", second), 503); }
        finally { Directory.Delete(pending); }
        await Expect(anonymous.GetAsync(Url(b, 0)), 404);
        Check(await Head(anonymous) == a, "failure preserved A");
        var readers = Enumerable.Range(1, 5).Select(Traverse).ToArray();
        Check(await Publish(api, second) == b, "B published");
        await Task.WhenAll(readers);
        for (int cx = 6; cx < 20; cx++) await Traverse(cx);
        Check(await Head(anonymous) == b, "B head");
        token = host.Store.Save(Input(tile: "minecraft_sand"), token);
        var third = await Prepare(api, token);
        var c = await Publish(api, third);
        Check(c != a && c != b, "third version");
        int builds = host.Store.BuildCount;
        await Traverse(-300);
        await Expect(anonymous.GetAsync(Url(b, 61)), 200);
        await Traverse(-301);
        Check(host.Store.BuildCount == builds, "historical eviction did not rerun placement");
        await Expect(api.PostAsJsonAsync(Private + "/rollback", new { head = c, version = b }), 200);
        Check(ChunkJson.Deserialize(await anonymous.GetByteArrayAsync(Url(b, 0)))!.WorldVersion == b, "B URL");
        await Expect(anonymous.GetAsync(Url(a, 10001)), 404);
        await Expect(anonymous.GetAsync($"/chunks/{a}/missing/0.json"), 404);
        await Expect(anonymous.PostAsJsonAsync(Private + "/rollback", new { head = b, version = a }), 401);
        Console.WriteLine("PASS private preview, actor route, blocked publication, stale save, atomic failure and A traversal across B");
    }

    await using (var host = await Fixture.Start(folder.FullName))
    {
        using var client = host.Client(null);
        Check(await Head(client) == b, "restart on B");
        var artifact = Directory.GetFiles(folder.FullName, a + ".plan", SearchOption.AllDirectories).Single();
        var copy = File.ReadAllBytes(artifact);
        File.WriteAllBytes(artifact, [1, 2, 3]);
        await Expect(client.GetAsync(Url(a, 0)), 503);
        Check(await Head(client) == b, "bad A cannot replace B");
        File.WriteAllBytes(artifact, copy);
        Check(Enumerable.SequenceEqual(original, await client.GetByteArrayAsync(Url(a, 0))), "cold recovered A");
        await Expect(host.Api.PostAsJsonAsync(Private + "/rollback", new { head = a, version = b }), 409);
        await Expect(host.Api.PostAsJsonAsync(Private + "/rollback", new { head = b, version = a }), 200);
        Check(await Head(client) == a, "rollback");
        await Expect(client.GetAsync(Url(b, 321)), 200);
        Check(host.Store.BuildCount == 0, "no fit searches after restart");
    }
    await using (var host = await Fixture.Start(folder.FullName))
    {
        Check(await Head(host.Api) == a, "rollback persisted");
        Check(Enumerable.SequenceEqual(original, await host.Api.GetByteArrayAsync(Url(a, 0))), "restored bytes");
        await Expect(host.Api.GetAsync(Url(b, -827)), 200);
        Check(host.Store.BuildCount == 0, "restore only");
    }
    Console.WriteLine("PASS cold A/B restore, corrupt artifact rejection, retry and durable rollback");
}
finally { folder.Delete(recursive: true); }
await RegistryChecks.Run(Input());
await RegistryChecks.Rehearse(Input());

static LocalPlacementHost.Inputs Input(bool patrol = false, string tile = "minecraft_stone")
{
    var doc = JsonSerializer.SerializeToElement(new
    {
        document = new { id = "game", name = "Game" },
        game = new { startSceneId = "valley" },
        scenes = new[] { new
        {
            document = new { id = "valley", name = "Valley" },
            scene = new { generation = new
            {
                seed = 81, placementVersion = "planned-v1", intendedArea = new { startX = 0, endX = 128, fadeWidth = 16 },
                rules = new object[] {
                    new { stamp = "portal", fit = "FlatMain", required = true, guaranteedRepeatsPerSide = 0,
                        repeatPastEdge = 16, continueNaturally = true, sameStampSpacing = 96, anyStampSpacing = 12, chance = 1 },
                    new { stamp = "stack-accent", fit = "FlatBackground", sameStampSpacing = 24, anyStampSpacing = 6, chance = 1 }
                }
            }},
            bricks = new object[] {
                new { id = "guard", kind = "character", definitionRef = new { id = "enemy-imp" },
                    placement = new { layerId = "actors", grid = new { gx = -10, gy = -45 } },
                    state = new { behavior = new { movement = new { kind = patrol ? "patrol" : "stand",
                        points = new[] { new { gx = 130, gy = -45 } } } } } },
                new { kind = "tile", placement = new { layerId = "details", grid = new { gx = 210, gy = -50 } },
                    state = new { tileId = "minecraft_stone" } }
            }
        }}
    });
    return new(doc, new() { ["stack-accent"] = new("stack-accent", "Accent", [new(0, 0, tile)]) }, new());
}

static string Url(string version, int x) => $"/chunks/{version}/valley/{x}.json";
static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidDataException(message);
}
static async Task<HttpResponseMessage> Expect(Task<HttpResponseMessage> request, int status)
{
    var response = await request;
    Check((int)response.StatusCode == status, $"{response.RequestMessage?.RequestUri?.AbsolutePath} expected {status}, got {response.StatusCode}");
    return response;
}
static async Task<JsonElement> Prepare(HttpClient client, string save) =>
    await (await Expect(client.PostAsJsonAsync(Private + "/prepare", new { gameId = "game", save }), 200))
        .Content.ReadFromJsonAsync<JsonElement>();
static async Task<string> Publish(HttpClient client, JsonElement draft) =>
    (await (await Expect(client.PostAsJsonAsync(Private + "/publish", draft), 200))
        .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("version").GetString()!;
static async Task<string> Head(HttpClient client) =>
    (await client.GetFromJsonAsync<JsonElement>("/api/worlds/world")).GetProperty("version").GetString()!;

sealed class Fixture : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly LocalPlacementHost? local;
    private readonly ConditionalRegistry? adapter;
    internal LocalPlacementHost Store => local!;
    internal IServiceProvider Services => app.Services;
    internal readonly HttpClient Api;
    private Fixture(WebApplication app, LocalPlacementHost? store, ConditionalRegistry? adapter)
    {
        this.app = app;
        local = store;
        this.adapter = adapter;
        Api = Client("owner");
    }

    internal static async Task<Fixture> Start(string root, IPlacementObjects? objects = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication("local").AddBearerToken("local");
        builder.Services.AddAuthorization();
        var adapter = objects == null ? null : new ConditionalRegistry(objects);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(System.Reflection.DispatchProxy.Create<Amazon.S3.IAmazonS3, LegacyReader>());
        builder.Services.AddSingleton<IUserContextProvider, CognitoUserContextProvider>();
        builder.Services.AddOptions<ChunkStorageOptions>();
        builder.Services.AddSingleton(new WorldRegistry(null!, Options.Create(new WorldRegistryOptions()),
            NullLogger<WorldRegistry>.Instance) { Verified = adapter });
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        var responses = new ResponseBarrier();
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers.ContainsKey("X-Test-Hold"))
            {
                context.Response.OnCompleted(responses.Finished);
                context.Response.OnStarting(responses.Wait);
            }
            await next();
        });
        var store = adapter != null ? null : new LocalPlacementHost(root, "owner", "game", "world");
        if (adapter == null) store!.Map(app);
        else
        {
            app.Use((HttpContext context, RequestDelegate next) => adapter.Dispatch(context, next));
            app.MapWorldEndpoints().RequireAuthorization();
            adapter.MapDrafts(app);
        }
        await app.StartAsync();
        return new(app, store, adapter) { barrier = responses };
    }

    private ResponseBarrier barrier = null!;
    private sealed class ResponseBarrier
    {
        private int started, finished;
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Finished()
        {
            if (Interlocked.Increment(ref finished) == 8) Done.TrySetResult();
            return Task.CompletedTask;
        }
        internal readonly TaskCompletionSource All = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Wait()
        {
            if (Interlocked.Increment(ref started) == 8) All.TrySetResult();
            return Release.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    internal async Task CheckResponseAdmission(string url)
    {
        using var client = Client(null);
        client.DefaultRequestHeaders.Add("X-Test-Hold", "true");
        var held = Enumerable.Range(0, 8).Select(_ => client.GetAsync(url)).ToArray();
        try
        {
            await barrier.All.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var overflow = await Api.GetAsync(url);
            if ((int)overflow.StatusCode != 503) throw new InvalidDataException("Response pin released too early");
        }
        finally { barrier.Release.TrySetResult(); }
        foreach (var response in await Task.WhenAll(held)) response.EnsureSuccessStatusCode().Dispose();
        await barrier.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var retry = await Api.GetAsync(url);
        retry.EnsureSuccessStatusCode();
        Console.WriteLine("PASS 8 blocked response writes hold admission, ninth refused, retry succeeds");
    }

    internal HttpClient Client(string? scope)
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new(app.Urls.Single()) };
        if (scope != null)
        {
            var options = app.Services.GetRequiredService<IOptionsMonitor<BearerTokenOptions>>().Get("local");
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, adapter == null ? scope : "shared"), new Claim("sub", scope.ToUpperInvariant())], "local")),
                new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(5) }, "local");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.BearerTokenProtector!.Protect(ticket));
        }
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        Api.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        local?.Dispose();
        adapter?.Dispose();
    }
}
