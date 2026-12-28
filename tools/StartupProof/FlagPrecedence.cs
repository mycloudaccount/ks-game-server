using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

// #155 deployment prep (Hazel, #71 review item 4): which value of an activation flag wins on AWS, proven with the real
// packaged API and the real SSM configuration provider, against a local stand-in for the SSM endpoint (no AWS call).
// The CDK sets each flag to "false" in the function's environment; the reviewed activation sets the SSM parameter
// /kingdom-stack/{stage}/config/{Section}/Enabled. Program.cs adds SSM after the environment, so SSM must win both
// ways, and an SSM that can't be read must stop the API from starting (never fall back to the environment's value).
// Run: dotnet run -c Release --project tools/StartupProof -- --flags
internal static class FlagPrecedence
{
    private static int checks;
    private static void Pass(string text) => Console.WriteLine($"PASS flags {++checks}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidOperationException("FAIL flags: " + text); }

    private const string Path = "/kingdom-stack/dev/config";

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>A stand-in for SSM's GetParametersByPath (the JSON 1.1 protocol the SDK speaks).</summary>
    private sealed class FakeSsm : IAsyncDisposable
    {
        private readonly WebApplication app;
        internal readonly int Port = FreePort();
        internal Dictionary<string, string> Parameters { get; set; } = new();
        internal readonly List<string> Calls = [];

        internal FakeSsm()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls($"http://127.0.0.1:{Port}");
            app = builder.Build();
            app.MapPost("/", async (HttpContext context) =>
            {
                var target = context.Request.Headers["X-Amz-Target"].ToString();
                var body = JsonNode.Parse(await new StreamReader(context.Request.Body).ReadToEndAsync())!;
                lock (Calls) Calls.Add($"{target} {body["Path"]}");
                if (target != "AmazonSSM.GetParametersByPath") return Results.BadRequest();
                var path = body["Path"]!.GetValue<string>().TrimEnd('/') + "/";
                var list = Parameters.Where(p => p.Key.StartsWith(path, StringComparison.Ordinal))
                    .Select(p => new JsonObject { ["Name"] = p.Key, ["Value"] = p.Value, ["Type"] = "String", ["Version"] = 1 }).ToArray<JsonNode?>();
                return Results.Text(new JsonObject { ["Parameters"] = new JsonArray(list) }.ToJsonString(), "application/x-amz-json-1.1");
            });
            app.StartAsync().GetAwaiter().GetResult();
        }

        public async ValueTask DisposeAsync() => await app.DisposeAsync();
    }

    internal static async Task<int> Run()
    {
        var root = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var output = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rosie-flags-publish-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var publish = Process.Start(new ProcessStartInfo("dotnet", ["publish", System.IO.Path.Combine(root, "KingdomStackServer.Api"), "-c", "Release", "-o", output, "--nologo", "-v", "q"])
            { RedirectStandardOutput = true, RedirectStandardError = true })!;
            await publish.StandardOutput.ReadToEndAsync();
            await publish.WaitForExitAsync();
            Require(publish.ExitCode == 0 && File.Exists(System.IO.Path.Combine(output, "KingdomStackServer.Api.dll")), "the API publishes");
            await using var ssm = new FakeSsm();
            // What the CDK puts in the function's environment (dev stack with creatorMedia and publishingCatalog).
            var cdk = new Dictionary<string, string>
            {
                ["KS_SSM_CONFIG_PATH"] = Path,
                ["PublishingCatalog__Enabled"] = "false", ["PublishingCatalog__Table"] = "catalog-table", ["PublishingCatalog__PrivateBucket"] = "catalog-bodies",
                ["CuratedMedia__Enabled"] = "false", ["CuratedMedia__Bucket"] = "media", ["CuratedMedia__Prefix"] = "curated/v1/", ["CuratedMedia__CatalogSha256"] = new string('a', 64),
                ["CreatorLibrary__Enabled"] = "false", ["CreatorLibrary__Bucket"] = "media", ["CreatorLibrary__QueueUrl"] = "https://sqs.us-east-1.amazonaws.com/000000000000/worker",
            };
            // The restricted test identity is set in SSM only (never in the CDK or a commit).
            Dictionary<string, string> Ssm(string value) => new()
            {
                [$"{Path}/PublishingCatalog/Enabled"] = value, [$"{Path}/CuratedMedia/Enabled"] = value, [$"{Path}/CreatorLibrary/Enabled"] = value,
                [$"{Path}/CreatorLibrary/AllowedOwners"] = "studio-test-identity",
            };

            ssm.Parameters = [];
            var off = await Probe(output, cdk, ssm.Port);
            Require(off.Started && off.Worlds == 200 && off.Library == 404, $"environment false, no SSM parameter: off (worlds {off.Worlds}, library {off.Library})");
            Require(ssm.Calls.Any(c => c.StartsWith("AmazonSSM.GetParametersByPath", StringComparison.Ordinal) && c.Contains(Path)), "the real SSM provider read the configured path from the stand-in");
            Pass($"environment false and no SSM parameter: the API starts with everything off (GET /api/worlds {off.Worlds}, /api/image-library {off.Library}); the real SSM provider read {Path}");

            ssm.Parameters = Ssm("true");
            var on = await Probe(output, cdk, ssm.Port);
            Require(on.Started && on.Library != 404 && on.Worlds == 503, $"environment false, SSM true: on (worlds {on.Worlds}, library {on.Library})");
            Pass($"environment false, SSM true: SSM wins and everything is on (the library route exists, {on.Library}; the catalog is composed and, with its storage unreachable here, the world list fails closed with {on.Worlds})");

            var forced = new Dictionary<string, string>(cdk) { ["PublishingCatalog__Enabled"] = "true", ["CuratedMedia__Enabled"] = "true", ["CreatorLibrary__Enabled"] = "true" };
            ssm.Parameters = Ssm("false");
            var rolledBack = await Probe(output, forced, ssm.Port);
            Require(rolledBack.Started && rolledBack.Worlds == 200 && rolledBack.Library == 404, $"environment true, SSM false: off (worlds {rolledBack.Worlds}, library {rolledBack.Library})");
            Pass("environment true, SSM false: SSM wins the other way too, so setting the parameter to false is the rollback whatever the environment says");

            var unreachable = await Probe(output, cdk, 9);
            Require(!unreachable.Started, "with SSM unreachable the API doesn't start");
            Pass("SSM unreachable: the API doesn't start at all (no fallback to the environment's values)");

            // The staged dev sequence (creator-media-dev-candidate.md), parameter by parameter, in its order.
            var stages = new List<(string Name, Dictionary<string, string> Parameters, Func<Result, bool> Expect, string Means)>
            {
                ("1 infrastructure", [], r => r.Started && r.Worlds == 200 && r.Library == 404, "everything off"),
                ("3 cutover", new() { [$"{Path}/PublishingCatalog/Enabled"] = "true" }, r => r.Started && r.Worlds == 503 && r.Library == 404, "the catalog on, no media routes"),
                ("4a curated", new() { [$"{Path}/PublishingCatalog/Enabled"] = "true", [$"{Path}/CuratedMedia/Enabled"] = "true" }, r => r.Started && r.Library == 404, "curated on, still no library"),
                ("4b allowlist first", new() { [$"{Path}/PublishingCatalog/Enabled"] = "true", [$"{Path}/CuratedMedia/Enabled"] = "true", [$"{Path}/CreatorLibrary/AllowedOwners"] = "studio-test-identity" }, r => r.Started && r.Library == 404, "the allowlist alone turns nothing on"),
                ("4c restricted library", Ssm("true"), r => r.Started && r.Library != 404, "the library for the listed account"),
            };
            foreach (var (name, parameters, expect, means) in stages)
            {
                ssm.Parameters = parameters;
                var result = await Probe(output, cdk, ssm.Port);
                Require(expect(result) && result.DevSession == 404, $"stage {name}: {means} (started {result.Started}, worlds {result.Worlds}, library {result.Library}, dev-session {result.DevSession})");
            }
            // The wrong order (Enabled before the allowlist) never opens uploads to everyone: the API doesn't start.
            ssm.Parameters = new() { [$"{Path}/PublishingCatalog/Enabled"] = "true", [$"{Path}/CuratedMedia/Enabled"] = "true", [$"{Path}/CreatorLibrary/Enabled"] = "true" };
            var unrestricted = await Probe(output, cdk, ssm.Port);
            Require(!unrestricted.Started, "CreatorLibrary/Enabled without an allowlist: the API doesn't start");
            Pass("the staged sequence in order: infrastructure (all off), cutover (catalog only), curated, the allowlist alone (nothing new), then the library restricted to the listed account; /api/auth/dev-session answers 404 at every stage; enabling the library before its allowlist doesn't open it to everyone: the API refuses to start, so the allowlist must be set first");
            Console.WriteLine($"FLAGS ALL PASS ({checks})");
            return 0;
        }
        finally
        {
            try { Directory.Delete(output, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed record Result(bool Started, int Worlds, int Library, int DevSession = 0);

    private static async Task<Result> Probe(string output, Dictionary<string, string> environment, int ssmPort)
    {
        var port = FreePort();
        var start = new ProcessStartInfo("dotnet", [System.IO.Path.Combine(output, "KingdomStackServer.Api.dll")])
        {
            WorkingDirectory = output, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
        start.Environment["AWS_ACCESS_KEY_ID"] = "placeholder";
        start.Environment["AWS_SECRET_ACCESS_KEY"] = "placeholder";
        start.Environment["AWS_REGION"] = "us-east-1";
        start.Environment["AWS_EC2_METADATA_DISABLED"] = "true";
        // Every AWS service goes nowhere, except SSM, which goes to the stand-in.
        start.Environment["AWS_ENDPOINT_URL"] = "http://127.0.0.1:9";
        start.Environment["AWS_ENDPOINT_URL_SSM"] = $"http://127.0.0.1:{ssmPort}";
        start.Environment["AWS_MAX_ATTEMPTS"] = "1";
        foreach (var (key, value) in environment) start.Environment[key] = value;
        using var process = Process.Start(start)!;
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(20) };
            for (var i = 0; i < 60 && !process.HasExited; i++)
            {
                try
                {
                    using var root = await http.GetAsync("/");
                    if (!root.IsSuccessStatusCode) { await Task.Delay(500); continue; }
                    using var worlds = await http.GetAsync("/api/worlds");
                    using var library = await http.GetAsync("/api/image-library");
                    using var devSession = await http.GetAsync("/api/auth/dev-session");
                    return new Result(true, (int)worlds.StatusCode, (int)library.StatusCode, (int)devSession.StatusCode);
                }
                catch (HttpRequestException) { await Task.Delay(500); }
                catch (TaskCanceledException) { await Task.Delay(500); }
            }
            return new Result(false, 0, 0);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
    }
}
