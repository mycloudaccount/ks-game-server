using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Amazon.S3;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

// #155 startup proof. Ordinary startup must be identical whether or not any setting tries to turn the disabled
// catalog code on, must not register it, and must not call storage. Run:
//   dotnet run -c Release --project tools/StartupProof
internal static class Entry
{
    private static readonly string[] Forbidden =
    [
        "placement-drafts", "/placement", "AsyncCatalog", "ConditionalRegistry", "IPlacementObjects", "ICatalogTransport",
        "IPrivateBodies", "DynamoCatalogTransport", "S3PrivateBodies", "IAmazonDynamoDB", "AmazonDynamoDB", "LocalPlacementHost", "CatalogSources",
    ];

    private static readonly (string Name, Dictionary<string, string?> Settings)[] Variants =
    [
        ("unset", []),
        ("false", new() { ["Placement:Enabled"] = "false" }),
        ("true", new() { ["Placement:Enabled"] = "true" }),
        ("invalid", new() { ["Placement:Enabled"] = "banana" }),
        ("catalog keys on", new()
        {
            ["Placement:Catalog:Enabled"] = "true", ["Catalog:Enabled"] = "true", ["Worlds:Catalog:Enabled"] = "true",
            ["KS_PLACEMENT_CATALOG"] = "1", ["Placement:Table"] = "t", ["PlacementCatalog:Table"] = "t", ["Placement:Mode"] = "writable",
        }),
    ];

    private static readonly (HttpMethod Method, string Path)[] Probes =
    [
        (HttpMethod.Get, "/"),
        (HttpMethod.Get, "/api/worlds"),
        (HttpMethod.Get, "/api/worlds/no-such-world"),
        (HttpMethod.Get, "/api/worlds/placement-drafts"),
        (HttpMethod.Post, "/api/worlds/placement-drafts"),
        (HttpMethod.Post, "/api/worlds/placement/prepare"),
    ];

    private static int checks;

    private static void Pass(string text) => Console.WriteLine($"PASS startup {++checks}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidOperationException("FAIL startup: " + text); }

    private static async Task<int> Main(string[] args)
    {
        if (args is ["--flags"])
        {
            try { return await FlagPrecedence.Run(); }
            catch (InvalidOperationException failure) { Console.Error.WriteLine(failure.Message); return 1; }
        }
        if (args is ["--writers"])
        {
            try { return await WriterMatrix.Run(); }
            catch (InvalidOperationException failure) { Console.Error.WriteLine(failure.Message); return 1; }
        }
        try
        {
            var inProcess = new List<Snapshot>();
            foreach (var (name, settings) in Variants) inProcess.Add(await Capture(name, settings));
            var baseline = inProcess[0];
            Require(baseline.Routes.Count > 20 && baseline.Services.Count > 100, "the probe sees the real route and service inventories");
            foreach (var other in inProcess.Skip(1))
            {
                Require(other.Routes.SequenceEqual(baseline.Routes), $"route inventory is identical for '{other.Name}'");
                Require(other.Services.SequenceEqual(baseline.Services), $"dependency inventory is identical for '{other.Name}'");
                Require(other.Statuses.SequenceEqual(baseline.Statuses), $"HTTP behaviour is identical for '{other.Name}'");
            }
            Pass($"in-process start-up with {Variants.Length} settings variants (missing, false, true, invalid, catalog keys): {baseline.Routes.Count} routes and {baseline.Services.Count} registrations are identical in every variant");

            foreach (var snapshot in inProcess)
            {
                var hits = snapshot.Routes.Concat(snapshot.Services).Where(line => Forbidden.Any(f => line.Contains(f, StringComparison.OrdinalIgnoreCase))).ToList();
                Require(hits.Count == 0, $"no placement or catalog registrations in '{snapshot.Name}': {string.Join("; ", hits.Take(3))}");
                Require(snapshot.S3Calls == 0, $"no storage calls during start-up and probes in '{snapshot.Name}'");
            }
            Require(baseline.Statuses.Where(s => s.Contains("placement")).All(s => s.EndsWith(" 404") || s.EndsWith(" 405")), "draft and placement routes are not mapped");
            Pass("no catalog, placement or DynamoDB registration, no draft route, and zero storage calls in any variant");

            // Negative control: the scan must notice a registration if one existed.
            var control = await Capture("control", [], services => services.AddSingleton(typeof(KingdomStackServer.Api.Publishing.ICatalogTransport), _ => null!));
            Require(control.Services.Any(line => Forbidden.Any(f => line.Contains(f, StringComparison.OrdinalIgnoreCase))), "the scan detects a deliberately added catalog registration");
            Require(!control.Services.SequenceEqual(baseline.Services), "the inventory comparison detects a deliberately added registration");
            Pass("negative control: a deliberately added catalog registration is caught by both the forbidden-name scan and the inventory comparison");

            await Packaged();
            Console.WriteLine($"STARTUP ALL PASS ({checks})");
            return 0;
        }
        catch (InvalidOperationException failure)
        {
            Console.Error.WriteLine(failure.Message);
            return 1;
        }
    }

    private sealed record Snapshot(string Name, List<string> Routes, List<string> Services, List<string> Statuses, int S3Calls);

    private static int s3Calls;

    private sealed class Factory(Dictionary<string, string?> settings, Action<IServiceCollection>? extra = null) : WebApplicationFactory<Program>
    {
        public List<string> Registrations { get; } = [];

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            foreach (var (key, value) in settings) builder.UseSetting(key, value);
            builder.ConfigureTestServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IAmazonS3)).ToList()) services.Remove(d);
                services.AddSingleton(DispatchProxy.Create<IAmazonS3, CountingS3>());
                extra?.Invoke(services);
                Registrations.AddRange(services.Select(d =>
                    $"{d.ServiceType.FullName}|{d.ImplementationType?.FullName ?? (d.ImplementationFactory != null ? "factory" : d.ImplementationInstance?.GetType().FullName)}|{d.Lifetime}"));
                Registrations.Sort(StringComparer.Ordinal);
            });
        }
    }

    public class CountingS3 : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Interlocked.Increment(ref s3Calls);
            throw new InvalidOperationException("Unexpected storage call: " + targetMethod?.Name);
        }
    }

    private static async Task<Snapshot> Capture(string name, Dictionary<string, string?> settings, Action<IServiceCollection>? extra = null)
    {
        s3Calls = 0;
        await using var factory = new Factory(settings, extra);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var routes = factory.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Select(e => $"{string.Join(',', (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Order(StringComparer.Ordinal))} {e.RoutePattern.RawText}")
            .Order(StringComparer.Ordinal).ToList();
        var statuses = new List<string>();
        foreach (var (method, path) in Probes)
        {
            using var request = new HttpRequestMessage(method, path);
            if (method == HttpMethod.Post) request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request);
            statuses.Add($"{method} {path} {(int)response.StatusCode}");
        }
        return new Snapshot(name, routes, factory.Registrations, statuses, s3Calls);
    }

    // ---- packaged build ----

    private static async Task Packaged()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var output = Path.Combine(Path.GetTempPath(), "rosie-startup-publish-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var publish = Process.Start(new ProcessStartInfo("dotnet", ["publish", Path.Combine(root, "KingdomStackServer.Api"), "-c", "Release", "-o", output, "--nologo", "-v", "q"])
            { RedirectStandardOutput = true, RedirectStandardError = true })!;
            var log = await publish.StandardOutput.ReadToEndAsync();
            await publish.WaitForExitAsync();
            Require(publish.ExitCode == 0, "the API publishes: " + log[..Math.Min(300, log.Length)]);
            Require(File.Exists(Path.Combine(output, "KingdomStackServer.Api.dll")), "the published package exists");

            var runs = new List<List<string>>();
            foreach (var (name, extra) in new (string, Dictionary<string, string>)[]
            {
                ("unset", []),
                ("forced on", new() { ["Placement__Enabled"] = "true", ["Placement__Catalog__Enabled"] = "true", ["Worlds__Catalog__Enabled"] = "true", ["KS_PLACEMENT_CATALOG"] = "1" }),
            })
            {
                runs.Add(await RunPackaged(output, name, extra));
            }
            Require(runs[0].SequenceEqual(runs[1]), "the packaged API answers identically with and without forced-on settings");
            Require(runs[0].Where(s => s.Contains("placement")).All(s => s.EndsWith(" 404") || s.EndsWith(" 405")), "the packaged API maps no draft or placement route");
            Pass($"packaged API (dotnet publish, Production, no reachable AWS endpoint) boots and answers {runs[0].Count} probes identically with and without forced-on settings");
        }
        finally
        {
            try { Directory.Delete(output, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<List<string>> RunPackaged(string output, string name, Dictionary<string, string> extra)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var start = new ProcessStartInfo("dotnet", [Path.Combine(output, "KingdomStackServer.Api.dll")])
        {
            WorkingDirectory = output, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
        start.Environment["AWS_ACCESS_KEY_ID"] = "fake";
        start.Environment["AWS_SECRET_ACCESS_KEY"] = "fake";
        start.Environment["AWS_REGION"] = "us-east-1";
        start.Environment["AWS_EC2_METADATA_DISABLED"] = "true";
        start.Environment["AWS_ENDPOINT_URL"] = "http://127.0.0.1:9";
        foreach (var (key, value) in extra) start.Environment[key] = value;
        using var process = Process.Start(start)!;
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(5) };
            var ready = false;
            for (var i = 0; i < 60 && !ready && !process.HasExited; i++)
            {
                try { using var r = await http.GetAsync("/"); ready = r.IsSuccessStatusCode; }
                catch (HttpRequestException) { await Task.Delay(500); }
                catch (TaskCanceledException) { await Task.Delay(500); }
            }
            Require(ready, $"the packaged API ('{name}') starts and answers /");
            var statuses = new List<string>();
            foreach (var (method, path) in Probes)
            {
                using var request = new HttpRequestMessage(method, path);
                if (method == HttpMethod.Post) request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
                using var response = await http.SendAsync(request);
                statuses.Add($"{method} {path} {(int)response.StatusCode}");
            }
            return statuses;
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
    }
}
