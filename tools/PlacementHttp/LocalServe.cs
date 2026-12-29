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
// Or, on the real curated library (batch 11: the #156 pictures and the ks-content sounds, pinned and rendered or
// measured on the server; needs KS_CURATED_IMAGES and KS_CONTENT_DIR as for --catalog-batch11):
//      dotnet run -c Release --project tools/PlacementHttp -- --serve-curated [port]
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

    internal static async Task Run(int port, bool curated = false, bool production = false)
    {
        FakePublication.UseAdapter = true;
        var storage = new FakePublication();
        var fixture = curated ? null : Media();
        IAuthoritativeMedia media = curated ? Batch11Checks.Library() : fixture!;
        var catalog = curated ? CuratedCatalog.Parse(File.ReadAllText(Path.Combine(Batch11Checks.Dir, "curated-media-v1.json"))) : null;
        // #155 batch 12: the private creator image library (in-memory, owner-scoped) is part of both local hosts.
        // --serve-async (#155 batch 13): the production-shaped upload. The storage stand-in gets its own loopback port,
        // so its origin differs from the API's, and the worker runs in the background.
        static int FreePort() { var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }
        var apiPort = production && port == 0 ? FreePort() : port;
        var storagePort = production ? FreePort() : 0;
        var host = new ApiHost(storage, catalog: true, media: media, deferStart: true, creatorLibrary: true,
            creatorOptions: production ? new KingdomStackServer.Api.Publishing.Creator.CreatorLibraryOptions { Transport = KingdomStackServer.Api.Publishing.Creator.CreatorTransport.Async, RequirePreload = true } : null,
            storageOrigin: $"http://127.0.0.1:{storagePort}", creatorWorker: true, draftPreviews: true);
        host.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, apiPort);
            if (production) options.Listen(IPAddress.Loopback, storagePort);
        });
        host.StartServer();
        try
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                origin = production ? $"http://127.0.0.1:{apiPort}" : host.ClientOptions.BaseAddress.ToString().TrimEnd('/'),
                creatorTransport = production ? "async (ask 202, signed PUT to storageOrigin, poll; signed links for private bytes)" : "inline",
                storageOrigin = production ? $"http://127.0.0.1:{storagePort}" : null,
                userHeader = CatalogWriterChecks.HeaderAuth.Header,
                media = curated ? "curated library (rendered and measured on the server)" : "fixture",
                curatedImages = catalog is not null
                    ? catalog.Images.Select(i => (object)new { library = "curated", id = i.Id, contentHash = i.Sha256, variants = "any cover focus or contain, rendered on publish" })
                    : fixture!.Images.Values.Select(i => (object)new { library = i.Library, id = i.Id, contentHash = i.ContentHash, variants = i.Renditions.Keys.Order(StringComparer.Ordinal) }),
                sounds = catalog is not null
                    ? catalog.Sounds.Select(s => media.Sound(s.Id) is { } m ? new { id = s.Id, frames = m.Frames, sampleRate = m.SampleRate, channels = m.Channels } : null)
                    : fixture!.Sounds.Values.Select(s => new { id = s.Id, frames = s.Frames, sampleRate = s.SampleRate, channels = s.Channels }),
                routes = new[] { "POST /api/games", "POST /api/worlds/preview-chunks", "POST /api/worlds/publish", "GET /api/worlds/{id}", "DELETE /api/worlds/{id}", "GET /assets/{version}/manifest.json", "GET /assets/{version}/{bytesHash}", "POST /api/games/{fromId}/move",
                    "GET /api/image-library", "POST /api/image-library/uploads", "GET|PATCH|DELETE /api/image-library/{id}", "POST /api/image-library/{id}/variants",
                    "GET /api/image-library/{id}/master", "GET /api/image-library/{id}/thumbnail", "GET /api/image-library/{id}/variants/{key}" },
            }));
            while (await Console.In.ReadLineAsync() is { } line && line.Trim() != "stop") { }
        }
        finally { await host.DisposeAsync(); }
    }
}
