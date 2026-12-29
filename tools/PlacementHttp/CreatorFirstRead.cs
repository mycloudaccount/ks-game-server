using System.Text.Json.Nodes;
using Amazon.S3;
using KingdomStackServer.Api.Publishing.Creator;
using KingdomStackServer.Api.Storage;
using Microsoft.Extensions.DependencyInjection.Extensions;

internal static class CreatorFirstRead
{
    internal static async Task Run()
    {
        await using var host = new CatalogWriterChecks.ApiHost(new FakePublication(), catalog: true,
            media: Batch7Checks.Media(), settings: new Dictionary<string, string>
            {
                ["CreatorLibrary:Enabled"] = "true", ["CreatorLibrary:Bucket"] = "media-dev",
                ["CreatorLibrary:QueueUrl"] = "https://sqs.invalid/worker", ["CreatorLibrary:AllowedOwners"] = "alice,bob"
            }, extraServices: services =>
            {
                services.RemoveAll<Amazon.SQS.IAmazonSQS>();
                services.AddSingleton(FakeSdk<Amazon.SQS.IAmazonSQS>.Create((_, _) => throw new Exception("unexpected queue access")));
            });
        var s3 = (MemoryS3)(object)host.S3.Client;
        // Without ListBucket, S3 hides missing objects behind AccessDenied.
        s3.DenyGet = (bucket, _, found) => bucket == "media-dev" && !found;
        const string root = "/api/image-library";
        using var guest = host.Client(null);
        using var excluded = host.Client("carol");
        using var alice = host.Client("alice");
        using var bob = host.Client("bob");
        var reads = host.S3.ReadsIn("media-dev");
        foreach (var path in new[] { root, root + "/uploads" })
        {
            if ((int)(await guest.GetAsync(path)).StatusCode != 401 || (int)(await excluded.GetAsync(path)).StatusCode != 404)
                throw new Exception("owner gate changed");
        }
        if (host.S3.ReadsIn("media-dev") != reads || host.S3.WritesIn("media-dev") != 0) throw new Exception("gate touched media");

        async Task Empty(HttpClient client, string suffix, string field)
        {
            var result = await client.GetAsync(root + suffix);
            if ((int)result.StatusCode != 200 || JsonNode.Parse(await result.Content.ReadAsStringAsync())?[field]?.AsArray().Count != 0)
                throw new Exception($"GET {root}{suffix}: expected empty {field}, got {result.StatusCode}");
        }
        await Empty(alice, "", "images");
        await Empty(bob, "/uploads", "uploads");
        await Empty(alice, "/uploads", "uploads");
        await Empty(bob, "", "images");
        var keys = s3.Writes.Where(w => w.Bucket == "media-dev").Select(w => w.Key);
        if (!keys.SequenceEqual(new[] { "alice", "bob" }.Select(owner => $"image-library/{CreatorLibrary.OwnerHash(owner)}/index.json")))
            throw new Exception("expected exactly one initial index per owner");

        // Simulate a competing first request winning the conditional create before our PUT.
        var media = new S3BlobStore(host.S3.Client, "media-dev", null);
        var key = keys.First();
        var original = (await media.GetPropertiesAsync(key, default))!.ETag;
        var once = true;
        s3.DenyGet = (_, name, _) =>
        {
            if (!once || name != key) return false;
            once = false;
            return true;
        };
        await Empty(alice, "", "images");
        if (once) throw new Exception("missed competing initialization");

        // Even if a GET is denied for an existing index, never overwrite it or return a fake empty result.
        s3.DenyGet = (bucket, _, _) => bucket == "media-dev";
        try
        {
            var denied = await alice.GetAsync(root);
            if ((int)denied.StatusCode != 500) throw new Exception("masked access denial");
        }
        catch (AmazonS3Exception e) when (e.ErrorCode == "AccessDenied") { }
        s3.DenyGet = null;
        if ((await media.GetPropertiesAsync(key, default))!.ETag != original) throw new Exception("overwrote existing index");
        await Empty(alice, "", "images");
        Console.WriteLine("Creator first read passed: restricted routes, independent indexes, repeated reads, persistent denial.");
    }
}
