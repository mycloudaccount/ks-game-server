using System.Security.Cryptography;
using Amazon.DynamoDBv2;
using Amazon.S3;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace KingdomStackServer.Api.Publishing;

// #155 deployment preparation (Hazel, #71 review item 1): the production composition of the verified catalog registry,
// prepared offline and OFF by default. With PublishingCatalog:Enabled unset or false (every deployment today) it
// registers nothing, so ordinary startup is unchanged (the startup baseline proves it). Enabled, every save, list,
// world, chunk and publish goes through the catalog: DynamoDB rows (DynamoCatalogTransport) and digest-named private
// bodies in S3 (S3PrivateBodies), with no fallback to the legacy worlds/ objects and no chunk-cache writes. A storage
// failure answers 503 with the catalog outcome header (the registry's own gate); nothing is guessed or read elsewhere.
// The table's routing row (writer-epoch) is created once, before activation, by the reviewed bootstrap step; until it
// exists every catalog route answers 503.
internal static class CatalogComposition
{
    internal const string Section = "PublishingCatalog";

    internal static bool IsEnabled(IConfiguration configuration) => configuration.GetSection(Section).GetValue("Enabled", false);

    internal static void AddPublishingCatalog(this WebApplicationBuilder builder)
    {
        var section = builder.Configuration.GetSection(Section);
        if (!section.GetValue("Enabled", false)) return;
        var table = section["Table"];
        var privateBucket = section["PrivateBucket"];
        if (string.IsNullOrWhiteSpace(table) || string.IsNullOrWhiteSpace(privateBucket))
            throw new InvalidOperationException("PublishingCatalog:Table and PublishingCatalog:PrivateBucket are required when PublishingCatalog:Enabled is true.");
        var requireRevision = section.GetValue("RequireRevision", false);
        var services = builder.Services;
        services.AddHttpContextAccessor();
        services.TryAddAWSService<IAmazonDynamoDB>();
        services.AddSingleton(new CatalogOptions { Table = table });
        services.AddSingleton<ICatalogTransport>(sp => new DynamoCatalogTransport(sp.GetRequiredService<IAmazonDynamoDB>(), sp.GetRequiredService<CatalogOptions>()));
        services.AddSingleton<IPrivateBodies>(sp => new S3PrivateBodies(sp.GetRequiredService<IAmazonS3>(), privateBucket));
        services.AddSingleton(sp => new AsyncCatalog(sp.GetRequiredService<ICatalogTransport>(), sp.GetRequiredService<CatalogOptions>()));
        services.AddSingleton(sp =>
        {
            var http = sp.GetRequiredService<IHttpContextAccessor>();
            return new CatalogSources(sp.GetRequiredService<AsyncCatalog>(), sp.GetRequiredService<IPrivateBodies>())
            {
                // The caller's Idempotency-Key, If-Match / If-None-Match: * and ?rev= pin; the revision back as the ETag.
                RequestKey = () => http.HttpContext?.Request.Headers["Idempotency-Key"].ToString(),
                RequestRevision = () => (http.HttpContext?.Request.Headers.IfMatch.ToString(), http.HttpContext?.Request.Headers.IfNoneMatch.ToString() == "*"),
                ReportRevision = revision =>
                {
                    if (http.HttpContext?.Response is { HasStarted: false } response) response.Headers.ETag = $"\"{revision}\"";
                },
                RequestPin = () => http.HttpContext?.Request.Query["rev"].ToString(),
                RequestStudioFields = () => http.HttpContext?.Request.Headers[StudioFields.Header].ToString(),
                RequireRevision = requireRevision,
            };
        });
        services.AddSingleton<IPlacementObjects>(sp => new CatalogPlacementObjects(sp.GetRequiredService<AsyncCatalog>(), sp.GetRequiredService<ICatalogTransport>(), sp.GetRequiredService<IPrivateBodies>()));
        // The server's own media (curated), when composed; without it any media reference refuses the publish.
        services.AddSingleton(sp => new ConditionalRegistry(sp.GetRequiredService<IPlacementObjects>()) { Media = sp.GetService<IAuthoritativeMedia>() });
        // The ordinary registry is replaced: every world read and write goes through the verified registry.
        services.RemoveAll<WorldRegistry>();
        services.AddSingleton(sp => new WorldRegistry(sp.GetRequiredService<IAmazonS3>(), sp.GetRequiredService<IOptions<WorldRegistryOptions>>(),
            sp.GetRequiredService<ILogger<WorldRegistry>>()) { Verified = sp.GetRequiredService<ConditionalRegistry>() });
        services.AddTransient<IStartupFilter, RegistryGate>();
        // #155 stage 4 (proposed): unsaved terrain / Scene Forge previews through the draft contract's preview subset.
        services.AddSingleton<IOptionalEndpoints>(sp => new DraftPreviewEndpoints(sp.GetRequiredService<ConditionalRegistry>()));
    }

    /// <summary>The draft contract's preview subset (create and cancel; no promote, resolve or receipts).</summary>
internal sealed class DraftPreviewEndpoints(ConditionalRegistry registry) : IOptionalEndpoints
{
    public IEndpointConventionBuilder Map(IEndpointRouteBuilder app) => registry.MapDraftPreviews(app);
}

/// <summary>The registry's request gate and error mapping in front of every route (bounded bodies, permits, 503s).</summary>
    private sealed class RegistryGate : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            var registry = app.ApplicationServices.GetRequiredService<ConditionalRegistry>();
            app.Use((HttpContext context, RequestDelegate inner) => registry.Dispatch(context, inner));
            next(app);
        };
    }
}

/// <summary>
/// The registry's synchronous storage view over the asynchronous catalog and the private bodies (the production
/// counterpart of the harness's AdapterBridge). Reads pin the route and fetch rows lazily under its generation;
/// snapshots, the world list and commits go through AsyncCatalog; bodies are staged create-only by digest and verified
/// on every read. The waits are synchronous because ConditionalRegistry is; on Lambda one request runs per instance.
/// </summary>
internal sealed class CatalogPlacementObjects(AsyncCatalog catalog, ICatalogTransport transport, IPrivateBodies bodies, TimeProvider? time = null) : IPlacementObjects
{
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

    public DateTimeOffset Now => clock.GetUtcNow();

    private PublicationIndex View(PublicationIndex pinned)
    {
        // Rows are read lazily under the pinned route's generation, never under a newer route.
        var epoch = pinned.Epoch;
        var generation = Route.Parse(epoch).Generation;
        var index = new PublicationIndex(key => key == CatalogWrite.Epoch ? epoch : Wait(transport.GetAsync(AsyncCatalog.Phys(generation, key), default))) { Started = clock.GetTimestamp() };
        index.Pin(CatalogWrite.Epoch, epoch);
        return index;
    }

    public PublicationIndex Read() => View(Wait(catalog.ReadAsync(default)));

    public PublicationIndex Snapshot(string[] keys)
    {
        var snapshot = Wait(catalog.SnapshotAsync(default, keys));
        var view = View(snapshot);
        foreach (var key in keys) view.Pin(key, snapshot.Body(key));
        return view;
    }

    public IReadOnlyList<PublishedWorld> ListPublished() => Wait(catalog.ListPublishedAsync(default));

    public byte[] Fetch(BlobRef reference, int maxBytes) =>
        // A committed row names the body, so a missing one is damage, never "not found": 503, nothing served.
        Wait(bodies.GetAsync(reference.Digest, maxBytes, default)) ?? throw new InvalidDataException("A committed private body is missing.");

    public BlobRef Stage(byte[] data)
    {
        // Staging is only for a writable route, as the registry's local store requires.
        if (!Wait(catalog.ReadAsync(default)).Epoch.EndsWith("/writable", StringComparison.Ordinal)) throw new PublicationConflict();
        var digest = Convert.ToHexString(SHA256.HashData(data));
        bodies.PutAsync(digest, data, default).GetAwaiter().GetResult();
        return new BlobRef(digest, data.Length);
    }

    public bool Commit(CatalogWrite write)
    {
        var state = Wait(catalog.ReadAsync(default));
        catalog.Admit(state, write);
        return Wait(catalog.CommitAsync(state, write, default)).Committed;
    }
}
