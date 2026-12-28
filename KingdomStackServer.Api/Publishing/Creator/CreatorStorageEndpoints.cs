using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;

namespace KingdomStackServer.Api.Publishing.Creator;

// #155 batch 13: the private bucket's signed access, locally. Served only on the storage origin (its own host and
// port), anonymous (a signed URL is the only authority, as with S3), never with credentials: CORS allows any origin
// but never cookies, so a browser sends nothing of the API's to it. A PUT must match its signature exactly (method,
// key, Content-Length, SHA-256, type, expiry) and may only write quarantine/; a GET may only read image-library/ and
// is checked against the signed SHA-256 before a byte is sent. Every refusal is the same bare 403 or 404.
internal sealed class CreatorStorageEndpoints(CreatorStorage storage, IBlobStore store) : IOptionalEndpoints
{
    public IEndpointConventionBuilder Map(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/_storage");
        group.MapMethods("/{**key}", ["OPTIONS"], (HttpContext c, string key) => OnStorageHost(c, () => Task.FromResult(Cors(c, Results.NoContent()))));
        group.MapPut("/{**key}", (HttpContext c, string key) => OnStorageHost(c, () => Put(c, key)));
        group.MapGet("/{**key}", (HttpContext c, string key) => OnStorageHost(c, () => Get(c, key)));
        // A signed URL is the authority here, not a session.
        return group.AllowAnonymous();
    }

    private Task<IResult> OnStorageHost(HttpContext c, Func<Task<IResult>> run) =>
        string.Equals(c.Request.Host.Value, storage.Authority, StringComparison.OrdinalIgnoreCase) ? run() : Task.FromResult(Results.NotFound());

    private static IResult Cors(HttpContext c, IResult result)
    {
        var h = c.Response.Headers;
        h.AccessControlAllowOrigin = "*";
        h.AccessControlAllowMethods = "GET, PUT";
        h.AccessControlAllowHeaders = "Content-Type, x-amz-checksum-sha256";
        h.AccessControlMaxAge = "300";
        h.CacheControl = "private, no-store";
        h.XContentTypeOptions = "nosniff";
        return result;
    }

    private (long Length, string Sha, string Type, long Exp, string Sig)? Signed(HttpContext c)
    {
        var q = c.Request.Query;
        return long.TryParse(q["len"], out var len) && long.TryParse(q["exp"], out var exp) && q["sha"].ToString() is { Length: 64 } sha && q["type"].ToString() is { Length: > 0 } type && q["sig"].ToString() is { Length: 64 } sig
            ? (len, sha, type, exp, sig) : null;
    }

    private async Task<IResult> Put(HttpContext c, string key)
    {
        if (Signed(c) is not { } s || !key.StartsWith("quarantine/", StringComparison.Ordinal) || !storage.Verify("PUT", key, s.Length, s.Sha, s.Type, s.Exp, s.Sig, DateTimeOffset.UtcNow))
            return Cors(c, Results.StatusCode(403));
        if (c.Request.ContentLength != s.Length || c.Request.ContentType?.Split(';')[0].Trim() != s.Type) return Cors(c, Results.StatusCode(403));
        var checksum = c.Request.Headers["x-amz-checksum-sha256"].ToString();
        if (checksum != Convert.ToBase64String(Convert.FromHexString(s.Sha))) return Cors(c, Results.StatusCode(403));
        var body = await CreatorLibraryEndpoints.ReadBounded(c.Request, (int)Math.Min(s.Length, CreatorLimits.MaxInputBytes), c.RequestAborted);
        if (body is null || body.Length != s.Length || PublishedAssets.Sha256Hex(body) != s.Sha) return Cors(c, Results.StatusCode(400));
        // No overwrite: a second PUT while the object is still there answers 412 (it was received; poll the upload).
        try { await store.UploadAsync(key, new MemoryStream(body), new BlobWriteOptions(s.Type, null, BlobWriteCondition.IfNotExists), c.RequestAborted); }
        catch (BlobConditionFailedException) { return Cors(c, Results.StatusCode(412)); }
        // The bucket's object-created notification.
        await storage.ObjectCreated.Writer.WriteAsync(key, c.RequestAborted);
        return Cors(c, Results.Ok());
    }

    private async Task<IResult> Get(HttpContext c, string key)
    {
        if (Signed(c) is not { } s || !key.StartsWith("image-library/", StringComparison.Ordinal) || key.EndsWith("/index.json", StringComparison.Ordinal)
            || !storage.Verify("GET", key, s.Length, s.Sha, s.Type, s.Exp, s.Sig, DateTimeOffset.UtcNow))
            return Cors(c, Results.StatusCode(403));
        var bytes = (await store.DownloadAsync(key, c.RequestAborted))?.Content.ToArray();
        if (bytes is null) return Cors(c, Results.NotFound());
        if (bytes.Length != s.Length || PublishedAssets.Sha256Hex(bytes) != s.Sha) return Cors(c, Results.StatusCode(503));
        return Cors(c, Results.Bytes(bytes, s.Type));
    }
}

/// <summary>The local media worker: reads the storage notifications and the variant jobs, one at a time each.</summary>
internal sealed class CreatorWorker(CreatorLibrary library, CreatorStorage storage) : BackgroundService
{
    internal readonly List<string> Outcomes = [];

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(Uploads(stoppingToken), Variants(stoppingToken), Sweeps(stoppingToken));

    /// <summary>The periodic pass: expiry, lost events and leases re-queued, orphans removed.</summary>
    private async Task Sweeps(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(library.Limits.SweepEvery);
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                var report = await library.SweepAllAsync(ct);
                lock (Outcomes) Outcomes.Add($"sweep {report}");
            }
            catch (Exception e) when (e is not OperationCanceledException) { lock (Outcomes) Outcomes.Add("sweep failed: " + e.GetType().Name); }
        }
    }

    private async Task Uploads(CancellationToken ct)
    {
        await foreach (var key in storage.ObjectCreated.Reader.ReadAllAsync(ct))
        {
            string outcome;
            try { outcome = await library.ProcessUploadAsync(key, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { outcome = "failed: " + e.GetType().Name; }
            lock (Outcomes) Outcomes.Add(outcome);
        }
    }

    private async Task Variants(CancellationToken ct)
    {
        await foreach (var (folder, id, key) in storage.VariantJobs.Reader.ReadAllAsync(ct))
        {
            string outcome;
            try { outcome = await library.ProcessVariantAsync(folder, id, key, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { outcome = "failed: " + e.GetType().Name; }
            lock (Outcomes) Outcomes.Add("variant " + outcome);
        }
    }
}
