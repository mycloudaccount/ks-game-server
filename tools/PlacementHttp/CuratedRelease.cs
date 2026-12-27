using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;

// #155 batch 14: the curated library's release copy (prepared offline). It copies the pinned #156 pictures and
// ks-content sounds into a read-only prefix (curated/v1/ of the media bucket) of a target store, checking every local file against
// its pin first. Write-once: an object already there with the pinned SHA-256 is left alone, one with a different
// SHA-256 refuses the whole release (never overwritten), and the catalog is written last, so a reader that finds the
// catalog finds every file it names. A dry run (the default) reports what it would do and writes nothing.
internal static class CuratedRelease
{
    internal const string Prefix = "curated/v1/";

    internal sealed record Report(int Verified, int Written, int AlreadyThere, IReadOnlyList<string> Problems, bool Applied);

    internal static async Task<Report> RunAsync(string catalogPath, string imagesRoot, string soundsRoot, IBlobStore target, bool apply, CancellationToken ct)
    {
        // The catalog's exact bytes are what the API pins (CuratedMedia:CatalogSha256), so they are copied as they are.
        var catalogBytes = await File.ReadAllBytesAsync(catalogPath, ct);
        var catalogText = System.Text.Encoding.UTF8.GetString(catalogBytes);
        var catalog = CuratedCatalog.Parse(catalogText);
        var files = catalog.Images.Select(e => (e, Path.Combine(imagesRoot, e.File), $"{Prefix}images/{e.File}", "image/png"))
            .Concat(catalog.Sounds.Select(e => (e, Path.Combine(soundsRoot, e.File), $"{Prefix}sounds/{e.File}", "audio/mpeg"))).ToList();
        var problems = new List<string>();
        var plan = new List<(string Key, byte[] Bytes, string Type)>();
        var already = 0;
        foreach (var (entry, path, key, type) in files)
        {
            if (!File.Exists(path)) { problems.Add($"{entry.Id}: {path} is missing"); continue; }
            var bytes = await File.ReadAllBytesAsync(path, ct);
            if (PublishedAssets.Sha256Hex(bytes) != entry.Sha256) { problems.Add($"{entry.Id}: {path} doesn't match its pin"); continue; }
            var existing = await target.DownloadAsync(key, ct);
            if (existing is null) plan.Add((key, bytes, type));
            else if (PublishedAssets.Sha256Hex(existing.Content.ToArray()) == entry.Sha256) already++;
            else problems.Add($"{entry.Id}: {key} already holds different bytes; a release never overwrites");
        }
        if (problems.Count > 0 || !apply) return new Report(files.Count - problems.Count, 0, already, problems, false);
        foreach (var (key, bytes, type) in plan)
            await target.UploadAsync(key, new MemoryStream(bytes), new BlobWriteOptions(type, null, BlobWriteCondition.IfNotExists), ct);
        // The catalog last: once it is there, every file it names is too.
        var catalogKey = Prefix + "curated-media-v1.json";
        var current = await target.DownloadAsync(catalogKey, ct);
        if (current is null)
            await target.UploadAsync(catalogKey, new MemoryStream(catalogBytes), new BlobWriteOptions("application/json", null, BlobWriteCondition.IfNotExists), ct);
        else if (!current.Content.ToArray().AsSpan().SequenceEqual(catalogBytes))
            return new Report(files.Count, plan.Count, already, [$"{catalogKey} already holds a different catalog; publish a new version prefix instead"], true);
        return new Report(files.Count, plan.Count, already, [], true);
    }
}
