using System.Reflection;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;

// In-memory S3. Records every write; serves gets, metadata and listings from what was written.
public class MemoryS3 : DispatchProxy
{
    private sealed record Item(byte[] Bytes, string ETag, string? ContentType, Dictionary<string, string> Metadata, DateTime Modified);
    private readonly Dictionary<(string, string), Item> items = new();
    private int etags;
    internal readonly List<(string Op, string Bucket, string Key)> Writes = new();
    internal readonly List<string> UnknownCalls = new();
    /// <summary>Bucket of every read (get, metadata, list).</summary>
    internal readonly List<string> Reads = new();
    internal Func<string, string, bool, bool>? DenyGet;
    internal Func<string, bool>? DenyHead;

    internal static IAmazonS3 Create() => Create<IAmazonS3, MemoryS3>();

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var name = method!.Name;
        object? result;
        try { result = Handle(name, args ?? []); }
        catch (Exception e) when (method.ReturnType.IsGenericType && method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            return typeof(Task).GetMethod(nameof(Task.FromException), 1, [typeof(Exception)])!
                .MakeGenericMethod(method.ReturnType.GenericTypeArguments[0]).Invoke(null, [e]);
        }
        if (method.ReturnType.IsGenericType && method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(method.ReturnType.GenericTypeArguments[0]).Invoke(null, [result]);
        if (method.ReturnType == typeof(Task)) return Task.CompletedTask;
        return result;
    }

    private static AmazonS3Exception Missing() => new("Not found") { StatusCode = System.Net.HttpStatusCode.NotFound, ErrorCode = "NoSuchKey" };

    private object? Handle(string name, object?[] args)
    {
        lock (items)
        {
            switch (name)
            {
                case "PutObjectAsync" when args[0] is PutObjectRequest put:
                {
                    Writes.Add(("put", put.BucketName, put.Key));
                    var key = (put.BucketName, put.Key);
                    if (put.IfNoneMatch == "*" && items.ContainsKey(key)) throw new AmazonS3Exception("exists") { StatusCode = System.Net.HttpStatusCode.PreconditionFailed };
                    if (put.IfMatch is { } match && (!items.TryGetValue(key, out var current) || current.ETag != match))
                        throw new AmazonS3Exception("etag") { StatusCode = System.Net.HttpStatusCode.PreconditionFailed };
                    byte[] bytes;
                    if (put.InputStream is { } stream) { using var copy = new MemoryStream(); stream.CopyTo(copy); bytes = copy.ToArray(); }
                    else bytes = Encoding.UTF8.GetBytes(put.ContentBody ?? "");
                    var meta = put.Metadata.Keys.ToDictionary(k => k.Replace("x-amz-meta-", ""), k => put.Metadata[k]);
                    var etag = $"\"e{++etags}\"";
                    items[key] = new Item(bytes, etag, put.ContentType ?? put.Headers.ContentType, meta, DateTime.UtcNow);
                    return new PutObjectResponse { ETag = etag };
                }
                case "DeleteObjectAsync":
                {
                    var (bucket, key) = args[0] is DeleteObjectRequest d ? (d.BucketName, d.Key) : ((string)args[0]!, (string)args[1]!);
                    Writes.Add(("delete", bucket, key));
                    items.Remove((bucket, key));
                    return new DeleteObjectResponse();
                }
                case "CopyObjectAsync" when args[0] is CopyObjectRequest copy:
                    Writes.Add(("copy", copy.DestinationBucket, copy.DestinationKey));
                    if (!items.TryGetValue((copy.SourceBucket, copy.SourceKey), out var source)) throw Missing();
                    items[(copy.DestinationBucket, copy.DestinationKey)] = source;
                    return new CopyObjectResponse();
                case "DeleteObjectsAsync" when args[0] is DeleteObjectsRequest many:
                    foreach (var k in many.Objects) { Writes.Add(("delete", many.BucketName, k.Key)); items.Remove((many.BucketName, k.Key)); }
                    return new DeleteObjectsResponse();
                case "GetObjectAsync":
                {
                    var (bucket, key) = args[0] is GetObjectRequest g ? (g.BucketName, g.Key) : ((string)args[0]!, (string)args[1]!);
                    Reads.Add(bucket);
                    var found = items.TryGetValue((bucket, key), out var item);
                    if (DenyGet?.Invoke(bucket, key, found) == true)
                        throw new AmazonS3Exception("Access denied") { StatusCode = System.Net.HttpStatusCode.Forbidden, ErrorCode = "AccessDenied" };
                    if (item is null) throw Missing();
                    var response = new GetObjectResponse
                    {
                        BucketName = bucket, Key = key, ETag = item.ETag, ContentLength = item.Bytes.Length,
                        LastModified = item.Modified, ResponseStream = new MemoryStream(item.Bytes, writable: false),
                    };
                    response.Headers.ContentType = item.ContentType;
                    foreach (var (k, v) in item.Metadata) response.Metadata.Add(k, v);
                    return response;
                }
                case "GetObjectMetadataAsync":
                {
                    var (bucket, key) = args[0] is GetObjectMetadataRequest g ? (g.BucketName, g.Key) : ((string)args[0]!, (string)args[1]!);
                    if (DenyHead?.Invoke(key) == true)
                        throw new AmazonS3Exception("HEAD denied for write-only recovery") { StatusCode = System.Net.HttpStatusCode.Forbidden };
                    Reads.Add(bucket);
                    if (!items.TryGetValue((bucket, key), out var item)) throw Missing();
                    var response = new GetObjectMetadataResponse { ETag = item.ETag, ContentLength = item.Bytes.Length, LastModified = item.Modified };
                    response.Headers.ContentType = item.ContentType;
                    foreach (var (k, v) in item.Metadata) response.Metadata.Add(k, v);
                    return response;
                }
                case "ListObjectsV2Async" when args[0] is ListObjectsV2Request list:
                {
                    Reads.Add(list.BucketName);
                    var found = items.Where(p => p.Key.Item1 == list.BucketName && p.Key.Item2.StartsWith(list.Prefix ?? "", StringComparison.Ordinal))
                        .OrderBy(p => p.Key.Item2, StringComparer.Ordinal)
                        .Select(p => new S3Object { BucketName = list.BucketName, Key = p.Key.Item2, Size = p.Value.Bytes.Length, ETag = p.Value.ETag, LastModified = p.Value.Modified })
                        .ToList();
                    return new ListObjectsV2Response { S3Objects = found, KeyCount = found.Count, IsTruncated = false };
                }
                case "GetPreSignedURL" or "GetPreSignedURLAsync":
                    return "https://fake-presigned.invalid/object";
                default:
                    UnknownCalls.Add(name);
                    throw new NotSupportedException("MemoryS3 does not serve " + name);
            }
        }
    }
}
