using System.Text.Json;

namespace KingdomStack.World;

internal sealed partial class PlacementPlan
{
    // Experimental owner for one validated revision. No globally shared ID/hash cache.
    // Input must be stable during capture. The owned graph never leaves this instance.
    internal sealed class Prepared
    {
        private readonly WorldDefinition world;
        private readonly SceneDefinition definition;
        private readonly PlacementPlan plan;
        internal string Version { get; }
        internal int PageCount => plan.pages?.Count ?? 0;
        internal int CandidateCount => plan.candidateCount;

        internal Prepared(WorldDefinition source, string sceneId, int? returnsPerSide = null)
        {
            world = JsonSerializer.Deserialize<WorldDefinition>(JsonSerializer.SerializeToUtf8Bytes(source))!;
            definition = world.FindScene(sceneId) ?? throw new ArgumentException(nameof(sceneId));
            Version = world.VersionHash;
            plan = new PlacementPlan(definition, returnsPerSide: returnsPerSide);
            if (plan.spacing > PageWidth && definition.Rules.Any(r => !r.Required))
                plan.pages = new();
        }

        internal ChunkDocument Chunk(int cx) => ChunkJson.ToDocument(
            SceneGenerator.Generate(world, definition, cx, plan), world, Version);
    }

    // Cache natural fits only. Keep the original window for reservation checks,
    // ranking and suppression. Never discard a candidate to meet a cache limit.
    private const int PageWidth = 512;
    internal const int MaxPages = 96, MaxCandidates = 32768;
    private Dictionary<int, List<PlacementCandidate>>? pages;
    private readonly Queue<int> fifo = new();
    private int candidateCount;

    private List<PlacementCandidate> Page(int key)
    {
        lock (pages!)
        {
            if (pages.TryGetValue(key, out var hit)) return hit;
            int start = key * PageWidth;
            var values = Offers(Math.Max(minX, start), Math.Min(maxX, start + PageWidth - 1), true);
            if (values.Count > MaxCandidates) return values;
            while (pages.Count >= MaxPages || candidateCount + values.Count > MaxCandidates)
            {
                pages.Remove(fifo.Dequeue(), out var evicted);
                candidateCount -= evicted!.Count;
            }
            pages.Add(key, values);
            fifo.Enqueue(key);
            candidateCount += values.Count;
            return values;
        }
    }

    private List<PlacementCandidate> IndexedOffers(int from, int to)
    {
        var offers = new List<PlacementCandidate>();
        var near = Nearby(from - spacing, to + spacing).ToArray();
        bool check = near.Length > 0 || protectedColumns.Count > 0;
        for (int p = ForestGenerator.FloorDiv(from, PageWidth); p <= ForestGenerator.FloorDiv(to, PageWidth); p++)
            foreach (var item in Page(p))
                if (item.X >= from && item.X <= to &&
                    (!check || Free(item.Rule, item.X, item.X, item.X + item.Stamp.Width - 1, near)))
                    offers.Add(item);
        return offers;
    }
}
