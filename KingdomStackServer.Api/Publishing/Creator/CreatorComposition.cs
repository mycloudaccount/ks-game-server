using Amazon.S3;
using KingdomStackServer.Api.Chunks;
using KingdomStackServer.Api.Storage;

namespace KingdomStackServer.Api.Publishing.Creator;

// #155 batch 14: the API's composition of the creator image library on AWS, prepared offline and OFF by default. With
// CreatorLibrary:Enabled unset or false (every deployment today) it registers nothing: no routes, no services, no
// storage calls (the startup baseline proves it). Enabled, it serves the production-shaped transport only: asks
// answer pre-signed S3 PUTs into the private media bucket's quarantine/, private bytes are pre-signed GET links, render
// jobs are objects under jobs/variants/ that the bucket notifies to the worker's SQS queue, and publish reads creator
// pictures from an async preload. The API never decodes a picture (no pipeline, no Skia in its package).
internal static class CreatorComposition
{
    internal const string Section = "CreatorLibrary";

    internal static void AddCreatorLibrary(this WebApplicationBuilder builder)
    {
        var section = builder.Configuration.GetSection(Section);
        if (!section.GetValue("Enabled", false)) return;
        var bucket = section["Bucket"];
        if (string.IsNullOrWhiteSpace(bucket)) throw new InvalidOperationException("CreatorLibrary:Bucket is required when CreatorLibrary:Enabled is true.");
        var queueUrl = section["QueueUrl"];
        if (string.IsNullOrWhiteSpace(queueUrl)) throw new InvalidOperationException("CreatorLibrary:QueueUrl is required when CreatorLibrary:Enabled is true (the worker backlog is measured there).");
        builder.Services.TryAddAWSService<Amazon.SQS.IAmazonSQS>();
        // Restricted by default: the library is only for the listed accounts unless OpenToAll is set on purpose.
        var allowedOwners = (section["AllowedOwners"] ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var openToAll = section.GetValue("OpenToAll", false);
        if (allowedOwners.Count == 0 && !openToAll)
            throw new InvalidOperationException("CreatorLibrary:Enabled needs CreatorLibrary:AllowedOwners (the accounts allowed to upload) or CreatorLibrary:OpenToAll=true.");
        if (allowedOwners.Count > 0 && openToAll)
            throw new InvalidOperationException("CreatorLibrary:AllowedOwners and CreatorLibrary:OpenToAll can't both be set.");
        builder.Services.AddSingleton(sp =>
        {
            var s3 = sp.GetRequiredService<IAmazonS3>();
            var store = new S3BlobStore(s3, bucket, null);
            return new CreatorLibrary(store,
                async (owner, ct) =>
                {
                    var games = sp.GetRequiredService<AzureBlobProxyService>();
                    var worlds = new List<SavedWorld>();
                    foreach (var game in await games.ListUserGameAssetsAsync(owner, null, ct))
                        if (await games.GetUserGameJsonAsync(owner, game.GameId, ct) is { } content && (content.Document ?? content.Game) is { } save)
                            worlds.Add(new SavedWorld(game.GameId, game.Name, save));
                    return worlds;
                },
                (owner, gameIds, id) => sp.GetRequiredService<WorldRegistry>().Verified?.VersionsHoldingCreatorImage(owner, gameIds, id) ?? [],
                new CreatorLibraryOptions { Transport = CreatorTransport.Async, RequirePreload = true, AllowedOwners = openToAll ? null : allowedOwners })
            {
                Signer = new S3CreatorSigner(s3, bucket),
                Queue = new S3CreatorQueue(store),
                BacklogGauge = new SqsCreatorBacklog(sp.GetRequiredService<Amazon.SQS.IAmazonSQS>(), queueUrl),
            };
        });
        builder.Services.AddSingleton<ICreatorReferenceFence>(sp => sp.GetRequiredService<CreatorLibrary>());
        builder.Services.AddSingleton<IOptionalEndpoints>(sp => new CreatorLibraryEndpoints(sp.GetRequiredService<CreatorLibrary>()));
        builder.Services.AddHostedService<CreatorRegistryWiring>();
    }

    /// <summary>
    /// Gives the verified (catalog) registry the library as its creator picture source. Without that registry, or
    /// without the server's media composed in it, a creator picture could be uploaded and saved but never published
    /// (or, through the ordinary publish, silently left out), so startup refuses instead: no flag-only activation.
    /// </summary>
    private sealed class CreatorRegistryWiring(WorldRegistry registry, CreatorLibrary library) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (registry.Verified is not { } verified)
                throw new InvalidOperationException("CreatorLibrary:Enabled needs the verified catalog registry (PublishingCatalog:Enabled); refusing to start.");
            if (verified.Media is null)
                throw new InvalidOperationException("CreatorLibrary:Enabled needs the server's media in the registry (CuratedMedia:Enabled); refusing to start.");
            verified.Creator = library;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
