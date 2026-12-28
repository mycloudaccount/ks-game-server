namespace KingdomStack.World;

/// <summary>One revision's short-lived demand cache. A hint never displaces in-flight work.</summary>
internal sealed class RevisionChunks(Func<string, int, byte[]> generate)
{
    private readonly object gate = new();
    private readonly Dictionary<(string, int), Entry> entries = [];
    private int retained;
    private bool predicting;
    private long clock;
    internal const int Capacity = 8;
    internal const int ByteBudget = 1024 * 1024;

    private sealed class Entry(Func<byte[]> load)
    {
        internal readonly Lazy<byte[]> Value = new(load);
        internal long Use;
        internal int? Size;
    }

    private bool Evict()
    {
        var victim = entries.Where(pair => pair.Value.Size.HasValue)
            .OrderBy(pair => pair.Value.Use).FirstOrDefault();
        if (victim.Value == null) return false;
        entries.Remove(victim.Key);
        retained -= victim.Value.Size!.Value;
        return true;
    }

    internal byte[] Read(string scene, int cx)
    {
        Entry entry;
        lock (gate)
        {
            while (true)
            {
                if (entries.TryGetValue((scene, cx), out var found))
                {
                    entry = found;
                    break;
                }
                if (entries.Count < Capacity || Evict())
                {
                    entry = new(() => generate(scene, cx));
                    entries.Add((scene, cx), entry);
                    break;
                }
                Monitor.Wait(gate);
            }
            entry.Use = ++clock;
        }
        return Resolve(scene, cx, entry).ToArray();
    }

    // Only a caller with a known destination requests this. The caller awaits the task
    // outside gameplay. A busy cache can simply decline speculative work.
    internal Task<bool> Prefetch(string scene, int cx)
    {
        lock (gate)
        {
            if (predicting || entries.ContainsKey((scene, cx)) || entries.Count >= Capacity && !Evict())
                return Task.FromResult(false);
            predicting = true;
            var entry = new Entry(() => generate(scene, cx)) { Use = ++clock };
            entries.Add((scene, cx), entry);
            return Task.Run(() =>
            {
                try
                {
                    Resolve(scene, cx, entry);
                    return true;
                }
                finally { lock (gate) predicting = false; }
            });
        }
    }

    private byte[] Resolve(string scene, int cx, Entry entry)
    {
        byte[]? result = null;
        try { return result = entry.Value.Value; }
        finally
        {
            lock (gate)
            {
                if (entries.GetValueOrDefault((scene, cx)) == entry && entry.Size == null)
                {
                    if (result == null || result.Length > ByteBudget)
                        entries.Remove((scene, cx));
                    else
                    {
                        entry.Size = result.Length;
                        retained += result.Length;
                        while (retained > ByteBudget) Evict();
                    }
                    Monitor.PulseAll(gate);
                }
            }
        }
    }
}
