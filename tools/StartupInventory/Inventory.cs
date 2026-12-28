using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Amazon.S3;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// #155: dumps the ordinary start-up inventory of whichever API it is built against, so a baseline binary and the
// current head can be compared. Network off: S3 is replaced by a fake that fails on any call, and the packaged run gets
// fake credentials and an unreachable AWS endpoint.
//   dotnet run -c Release --project tools/StartupInventory -- <out.json> [<published api dir>]
internal static class Inventory
{
    private static readonly string BuiltInId = KingdomStack.World.Worlds.All[0].Id;
    private static readonly string Chunk = $"/chunks/{KingdomStack.World.Worlds.All[0].VersionHash}/{KingdomStack.World.Worlds.All[0].Scenes[0].Id}/0.json";

    private static (string Method, string Path)[] Probes => new[]
    {
        ("GET", "/"), ("GET", "/api/worlds"), ("GET", $"/api/worlds/{BuiltInId}"), ("GET", "/api/worlds/no-such-world"),
        ("GET", Chunk), ("GET", "/chunks/0123456789abcdef/valley/0.json"),
        ("POST", "/api/worlds/placement-drafts"), ("POST", "/api/worlds/placement/prepare"), ("GET", "/swagger/index.html"),
    };

    private static int storageCalls;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length < 1) { Console.Error.WriteLine("usage: <out.json> [<published api dir>]"); return 64; }
        await using var factory = new Factory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var routes = factory.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Select(e => $"{string.Join(',', (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Order(StringComparer.Ordinal))} {e.RoutePattern.RawText}")
            .Order(StringComparer.Ordinal).ToList();
        var inProcess = new List<string>();
        foreach (var (method, path) in Probes) inProcess.Add(await Probe(client, method, path));
        var packaged = args.Length > 1 ? await Packaged(args[1]) : [];
        var result = new { routes, registrations = factory.Registrations, inProcess, packaged, storageCalls };
        await File.WriteAllTextAsync(args[0], JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"inventory: {routes.Count} routes, {factory.Registrations.Count} registrations, {inProcess.Count} in-process probes, {packaged.Count} packaged probes, {storageCalls} storage calls");
        return 0;
    }

    private static async Task<string> Probe(HttpClient client, string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsByteArrayAsync();
        // Response bodies are compared by digest, except problem details, whose traceId differs on every request.
        var type = response.Content.Headers.ContentType?.MediaType ?? "";
        var digest = type.Contains("problem") ? "problem" : Convert.ToHexString(SHA256.HashData(body))[..16];
        return $"{method} {path} {(int)response.StatusCode} {type} {digest}";
    }

    private sealed class Factory : WebApplicationFactory<KingdomStackServer.Api.AzureBlobProxyService>
    {
        public List<string> Registrations { get; } = [];

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureTestServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IAmazonS3)).ToList()) services.Remove(d);
                services.AddSingleton(DispatchProxy.Create<IAmazonS3, NoStorage>());
                Registrations.AddRange(services.Where(d => d.ServiceType != typeof(IAmazonS3)).Select(d =>
                    $"{d.ServiceType.FullName}|{d.ImplementationType?.FullName ?? (d.ImplementationFactory != null ? "factory" : d.ImplementationInstance?.GetType().FullName)}|{d.Lifetime}"));
                Registrations.Sort(StringComparer.Ordinal);
            });
        }
    }

    public class NoStorage : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Interlocked.Increment(ref storageCalls);
            throw new InvalidOperationException("Unexpected storage call: " + targetMethod?.Name);
        }
    }

    private static async Task<List<string>> Packaged(string published)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var start = new ProcessStartInfo("dotnet", [Path.Combine(published, "KingdomStackServer.Api.dll")])
        {
            WorkingDirectory = published, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
        start.Environment["AWS_ACCESS_KEY_ID"] = "fake";
        start.Environment["AWS_SECRET_ACCESS_KEY"] = "fake";
        start.Environment["AWS_REGION"] = "us-east-1";
        start.Environment["AWS_EC2_METADATA_DISABLED"] = "true";
        start.Environment["AWS_ENDPOINT_URL"] = "http://127.0.0.1:9";
        using var process = Process.Start(start)!;
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) };
            for (var i = 0; i < 60 && !process.HasExited; i++)
            {
                try { using var ready = await http.GetAsync("/"); if (ready.IsSuccessStatusCode) break; }
                catch (HttpRequestException) { await Task.Delay(500); }
                catch (TaskCanceledException) { await Task.Delay(500); }
            }
            var results = new List<string>();
            foreach (var (method, path) in Probes) results.Add(await Probe(http, method, path));
            return results;
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
    }
}
