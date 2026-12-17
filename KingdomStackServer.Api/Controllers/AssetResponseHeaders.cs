using Microsoft.AspNetCore.Http;

namespace KingdomStackServer.Api.Controllers;

/// <summary>
/// Caching headers for asset downloads (tiles, characters, sounds, stamps, thumbnails).
/// <para>
/// Responses used to carry only Last-Modified and an ETag, so browsers guessed how long to keep them,
/// often for weeks. Copies corrupted before the Lambda sent binary files correctly (see Program.cs)
/// could stay in browser caches. Now every asset response says <c>Cache-Control: no-cache</c>, so the
/// browser checks with the server each time, and a matching If-None-Match gets a body-less 304.
/// </para>
/// <para>
/// The ETag is the storage ETag with a "v2-" prefix. Copies cached before this change carry the bare
/// storage ETag, so they no longer match and are replaced with a fresh download.
/// </para>
/// </summary>
public static class AssetResponseHeaders
{
    private const string ETagVersion = "v2-";

    /// <summary>
    /// Sets the headers for an asset response. Returns true when the browser's copy is current: the
    /// caller then returns 304 instead of the file (and the asset stream is closed here).
    /// </summary>
    public static bool Apply(HttpContext context, AzureBlobContent asset)
    {
        var response = context.Response;
        response.Headers.CacheControl = "no-cache";
        if (asset.LastModified.HasValue)
        {
            response.Headers.LastModified = asset.LastModified.Value.ToString("R");
        }

        var etag = VersionedETag(asset.ETag);
        if (etag is not null)
        {
            response.Headers.ETag = etag;
            if (Matches(context.Request.Headers.IfNoneMatch.ToString(), etag))
            {
                asset.Content.Dispose();
                return true;
            }
        }

        if (asset.ContentLength.HasValue)
        {
            response.ContentLength = asset.ContentLength.Value;
        }
        return false;
    }

    /// <summary>The storage ETag as a quoted "v2-..." ETag, or null when there is none.</summary>
    public static string? VersionedETag(string? storageETag)
    {
        var value = storageETag?.Trim().Trim('"');
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }
        if (value.StartsWith("W/", StringComparison.Ordinal))
        {
            value = value[2..].Trim('"');
        }
        return $"\"{ETagVersion}{value}\"";
    }

    /// <summary>Whether an If-None-Match header names this ETag (or is "*").</summary>
    public static bool Matches(string? ifNoneMatch, string etag)
    {
        if (string.IsNullOrWhiteSpace(ifNoneMatch))
        {
            return false;
        }
        foreach (var candidate in ifNoneMatch.Split(','))
        {
            var tag = candidate.Trim();
            if (tag == "*")
            {
                return true;
            }
            if (tag.StartsWith("W/", StringComparison.Ordinal))
            {
                tag = tag[2..];
            }
            if (string.Equals(tag, etag, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}
