using System.Text;

namespace LegacyExtract;

/// <summary>In-memory bucket for the checks. No network, no credentials.</summary>
public sealed class MemorySource(Identity identity) : IExtractSource
{
    private readonly SortedDictionary<string, (byte[] Bytes, string ETag, string? Version, string? Type, Dictionary<string, string> Meta)> _objects = new(StringComparer.Ordinal);
    private int _counter;

    public Identity Identity => identity;
    /// <summary>Called with the 1-based list call count before each list. Lets a check change the bucket between pages.</summary>
    public Action<int>? OnList { get; set; }
    public Action<string>? OnRead { get; set; }
    public bool LoopCursor { get; set; }
    public bool ReverseOrder { get; set; }
    public int ListCalls { get; private set; }

    public MemorySource Put(string key, byte[] bytes, string? type = "application/json", Dictionary<string, string>? meta = null)
    {
        _objects[key] = (bytes, $"etag-{++_counter}", null, type, meta ?? []);
        return this;
    }

    public MemorySource Put(string key, string text, string? type = "application/json", Dictionary<string, string>? meta = null) =>
        Put(key, Encoding.UTF8.GetBytes(text), type, meta);

    /// <summary>Changes metadata only. Bytes and ETag stay the same, like a metadata-only drift.</summary>
    public MemorySource SetMetadata(string key, Dictionary<string, string> meta)
    {
        var o = _objects[key];
        _objects[key] = (o.Bytes, o.ETag, o.Version, o.Type, meta);
        return this;
    }

    public MemorySource Remove(string key) { _objects.Remove(key); return this; }
    public bool Has(string key) => _objects.ContainsKey(key);
    public int Count => _objects.Count;

    public Task<Page> ListAsync(string prefix, string? token, int pageSize, CancellationToken ct)
    {
        ListCalls++;
        OnList?.Invoke(ListCalls);
        var keys = _objects.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && (token is null || string.CompareOrdinal(k, token) > 0)).ToList();
        if (ReverseOrder) keys.Reverse();
        var take = keys.Take(pageSize).ToList();
        var items = take.Select(k => new ObjectInfo(k, _objects[k].Bytes.LongLength, _objects[k].ETag, _objects[k].Version)).ToList();
        var next = keys.Count > take.Count ? take[^1] : null;
        if (LoopCursor && token is not null) next = token;
        return Task.FromResult(new Page(items, next));
    }

    public Task<ObjectData?> ReadAsync(string key, CancellationToken ct)
    {
        OnRead?.Invoke(key);
        if (!_objects.TryGetValue(key, out var o)) return Task.FromResult<ObjectData?>(null);
        var info = new ObjectInfo(key, o.Bytes.LongLength, o.ETag, o.Version);
        return Task.FromResult<ObjectData?>(new ObjectData(info, o.Bytes, o.Type, o.Meta));
    }
}

public sealed class MemoryTarget : IStageTarget
{
    public Dictionary<string, byte[]> Objects { get; } = [];

    public Task<bool> TryCreateAsync(string key, byte[] bytes, CancellationToken ct)
    {
        if (Objects.ContainsKey(key)) return Task.FromResult(false);
        Objects[key] = bytes;
        return Task.FromResult(true);
    }

    public Task<byte[]?> ReadAsync(string key, CancellationToken ct) => Task.FromResult(Objects.GetValueOrDefault(key));
}

public sealed class FakeClock : IClock
{
    public TimeSpan Elapsed { get; set; }
}
