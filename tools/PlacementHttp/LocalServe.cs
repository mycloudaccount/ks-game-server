using System.Net;
using System.Text.Json;
using KingdomStackServer.Api.Publishing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using ApiHost = CatalogWriterChecks.ApiHost;
// #155: a runnable local host for Patches' and Specter's end-to-end tests against the real server code (not a stand-in).
// It is the same composition the catalog checks use: catalog-backed games and libraries, the isolated registry
// (preview, publish, typed Story Screens, asset pin and verified reads), an in-memory catalog and S3, and fixture
// curated media. Real Kestrel on 127.0.0.1 only, an ephemeral port by default, no cloud, no credentials: a request is
// signed in as whatever user its X-Test-User header names (local test authentication only).
// Run: dotnet run -c Release --project tools/PlacementHttp -- --serve [port]
// It prints one JSON line (origin, header, media ids) and serves until stdin reads "stop" or closes.
internal static class LocalServe
{
    private static string H(char c) => new(c, 64);

    /// <summary>
    /// Fixture curated media: the published-assets golden's picture (cover 0.50,0.40 and contain renditions) and
    /// sounds, plus batch 7's picture. Bytes are small but real PNG/WAV/MP3 signatures and headers.
    /// </summary>
    internal static Batch7Checks.FakeMedia Media()
    {
        var media = Batch7Checks.Media();
        var bridge = "voxel-env-03-autumn-woodland-bridge";
        media.Images[bridge] = new CuratedImage("curated", bridge, H('a'), new Dictionary<string, byte[]>
        {
            [$"v1:{H('a')}:cover:0.50,0.40:1600x900"] = Batch3Checks.Png(1600, 900),
            [$"v1:{H('a')}:contain:centred:1600x900"] = Batch3Checks.Webp(1600, 900),
            [$"v1:{H('a')}:cover:0.50,0.50:1600x900"] = Batch3Checks.Jpeg(1600, 900),
        });
        return media;
    }

    internal static async Task Run(int port)
    {
        FakePublication.UseAdapter = true;
        var storage = new FakePublication();
        var media = Media();
        var host = new ApiHost(storage, catalog: true, media: media, deferStart: true);
        host.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
        host.StartServer();
        try
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                origin = host.ClientOptions.BaseAddress.ToString().TrimEnd('/'),
                userHeader = CatalogWriterChecks.HeaderAuth.Header,
                curatedImages = media.Images.Values.Select(i => new { library = i.Library, id = i.Id, contentHash = i.ContentHash, variants = i.Renditions.Keys.Order(StringComparer.Ordinal) }),
                sounds = media.Sounds.Values.Select(s => new { id = s.Id, frames = s.Frames, sampleRate = s.SampleRate, channels = s.Channels }),
                routes = new[] { "POST /api/games", "POST /api/worlds/preview-chunks", "POST /api/worlds/publish", "GET /api/worlds/{id}", "DELETE /api/worlds/{id}", "GET /assets/{version}/manifest.json", "GET /assets/{version}/{bytesHash}", "POST /api/games/{fromId}/move" },
            }));
            while (await Console.In.ReadLineAsync() is { } line && line.Trim() != "stop") { }
        }
        finally { await host.DisposeAsync(); }
    }
}
