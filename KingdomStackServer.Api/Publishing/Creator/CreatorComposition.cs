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
                new CreatorLibraryOptions { Transport = CreatorTransport.Async, RequirePreload = true })
            {
                Signer = new S3CreatorSigner(s3, bucket),
                Queue = new S3CreatorQueue(store),
            };
        });
        builder.Services.AddSingleton<ICreatorReferenceFence>(sp => sp.GetRequiredService<CreatorLibrary>());
        builder.Services.AddSingleton<IOptionalEndpoints>(sp => new CreatorLibraryEndpoints(sp.GetRequiredService<CreatorLibrary>()));
        builder.Services.AddHostedService<CreatorRegistryWiring>();
    }

    /// <summary>Gives the verified (catalog) registry the library as its creator picture source, where it is composed.</summary>
    private sealed class CreatorRegistryWiring(WorldRegistry registry, CreatorLibrary library) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (registry.Verified is { } verified) verified.Creator = library;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
