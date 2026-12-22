using System.Runtime.CompilerServices;

namespace KingdomStack.World;

internal sealed record TargetResult(int RuleIndex, int Anchor, Site? Site, string? Problem);

/// <summary>Prototype for an explicitly upgraded scene. Input is a validated, immutable scene snapshot.</summary>
internal sealed partial class PlacementPlan
{
    internal const string Version = "planned-v1";
    private readonly List<(int Left, int Right)> patrols = [];
    internal const int TargetLimit = 8192;
    private const int Radius = SceneGenerator.RequiredSearchRadius;
    private const int Reach = LibraryStamps.MaxWidth + StampTerrain.Shoulder + 2;
    private readonly SceneDefinition scene;
    private readonly int minX, maxX, spacing;
    private readonly HashSet<int> closedColumns = [];
    private readonly HashSet<int> protectedColumns = [];
    private readonly HashSet<(string Stamp, int X)> suppressed = [];
    private readonly Dictionary<int, List<Reservation>> buckets = [];
    private readonly List<TargetResult> results = [];
    private readonly record struct Target(int Ring, int Side, int Rule, int Anchor, int First, int Last);
    private sealed record Reservation(PlacementCandidate Item, int Left, int Right, Site Site);

    public IReadOnlyList<TargetResult> Results => results.AsReadOnly();
    public bool Blocked => results.Any(result => result.Problem != null);
    public SceneDefinition Scene => scene;

    // One plan per live snapshot. No cross-scene cache keyed by IDs, seeds or mutable editor state.
    private static readonly ConditionalWeakTable<SceneDefinition, Lazy<PlacementPlan>> Plans = new();
    public static PlacementPlan For(SceneDefinition scene) =>
        Plans.GetValue(scene, key => new Lazy<PlacementPlan>(() => new PlacementPlan(key))).Value;

    internal PlacementPlan(SceneDefinition scene, int maxChunk = 10_000,
        int? returnsPerSide = null, CancellationToken cancellation = default)
        : this(scene, maxChunk, returnsPerSide, cancellation, null) { }

    // Only for trusted, integrity-checked artifacts. Never accept a plan from a client.
    internal static PlacementPlan Restore(SceneDefinition scene, int? returnsPerSide,
        IReadOnlyList<TargetResult> snapshot) => new(scene, 10_000, returnsPerSide, default, snapshot);

    private PlacementPlan(SceneDefinition scene, int maxChunk, int? returnsPerSide,
        CancellationToken cancellation, IReadOnlyList<TargetResult>? snapshot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxChunk);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxChunk, 10_000);
        this.scene = scene;
        minX = -maxChunk * ChunkLayout.Width;
        maxX = maxChunk * ChunkLayout.Width + ChunkLayout.Width - 1;
        spacing = Math.Max(Reach, scene.Rules.Select(r => Math.Max(r.AnyStampSpacing, r.SameStampSpacing)).DefaultIfEmpty().Max());
        cancellation.ThrowIfCancellationRequested();
        if (returnsPerSide < 0) throw new ArgumentOutOfRangeException(nameof(returnsPerSide));
        if (scene.PlacementVersion is not (null or Version)) throw new PublishException("Unsupported placement version.");
        var targets = Schedule(returnsPerSide);
        ProtectAuthored();
        if (Blocked && (scene.PlacementVersion == null || targets.Count == 0))
        {
            if (snapshot != null) throw new InvalidDataException("Cannot replay a rejected schedule.");
            return;
        }
        if (snapshot != null && targets.Count != snapshot.Count)
            throw new InvalidDataException("Incomplete schedule.");
        if (scene.PlacementVersion == Version && spacing > PageWidth && scene.Rules.Any(r => !r.Required || r.ContinueNaturally)) pages = new();
        foreach (var t in targets.OrderBy(t => t.Ring).ThenBy(t => t.Side).ThenBy(t => t.Rule))
        {
            cancellation.ThrowIfCancellationRequested();
            if (snapshot == null)
            {
                Place(t);
                continue;
            }
            var saved = snapshot[results.Count];
            if (saved.RuleIndex != t.Rule || saved.Anchor != t.Anchor ||
                (saved.Problem == null) != (saved.Site != null))
                throw new InvalidDataException("Mismatched target.");
            if (saved.Site is { } site)
            {
                var rule = scene.Rules[t.Rule];
                if (site.X < t.First || site.X > t.Last) throw new InvalidDataException("Outside search window.");
                Reserve(rule, SceneStamps.For(scene).Get(rule.Stamp), site, 2);
            }
            results.Add(saved);
        }
    }

    private List<Target> Schedule(int? returnsPerSide)
    {
        var targets = new List<Target>();
        for (int i = 0; i < scene.Rules.Count; i++)
        {
            var rule = scene.Rules[i];
            if (!rule.Required) continue;
            if (scene.IntendedArea is not { } a)
            {
                results.Add(new(i, 0, null, "Choose an intended area for this required stamp."));
                continue;
            }
            if (a.StartX < minX || a.EndX > maxX + 1)
            {
                results.Add(new(i, 0, null, "Keep the intended area inside the playable extent."));
                continue;
            }
            int w = SceneStamps.For(scene).Get(rule.Stamp).Width;
            int d = rule.RepeatPastEdge;
            int left = Math.Max(a.StartX, minX), right = Math.Min(a.EndX - 1, maxX);
            int center = (a.StartX + a.EndX) / 2 - w / 2;
            int before = d > 0 ? Math.Max(0, (a.StartX - w - minX) / d) : 0;
            int after = d > 0 ? Math.Max(0, (maxX - w + 1 - a.EndX) / d) : 0;
            // A requested count changes obligations, never the playable chunk extent.
            int? count = scene.PlacementVersion == Version ? rule.GuaranteedRepeatsPerSide : returnsPerSide;
            if (scene.PlacementVersion == Version && (count is null or < 0 || d <= 0 && (count > 0 || rule.ContinueNaturally)))
                throw new PublishException("Choose a finite repeat count and interval for each required rule.");
            if (count is int requested && d > 0)
            {
                if (requested > before || requested > after)
                {
                    results.Add(new(i, center, null, "Requested returns exceed the playable extent."));
                    if (scene.PlacementVersion == Version) continue;
                    return [];
                }
                before = after = requested;
            }
            if (targets.Count + 1 + before + after > TargetLimit)
            {
                if (scene.PlacementVersion == Version)
                    throw new PublishException("This revision exceeds the local preparation budget. No partial plan was created.");
                results.Add(new(i, center, null, $"Plan exceeds {TargetLimit} targets. Increase return distance or disable returns."));
                return [];
            }
            targets.Add(new(0, 0, i, center, Math.Max(left, center - Radius), Math.Min(right - w + 1, center + Radius)));
            int shift = Math.Min(Radius, Math.Max(0, (d - 1) / 2));
            for (int k = 1; k <= before; k++)
            {
                int x = a.StartX - w - k * d;
                targets.Add(new(k, -1, i, x, Math.Max(minX, x - shift), x + shift));
            }
            for (int k = 1; k <= after; k++)
            {
                int x = a.EndX + k * d;
                targets.Add(new(k, 1, i, x, x - shift, Math.Min(maxX - w + 1, x + shift)));
            }
        }
        return targets;
    }

    private void ProtectAuthored()
    {
        void Guard(int x)
        {
            for (int dx = -2; dx <= 2; dx++) protectedColumns.Add(x + dx);
        }
        Guard(scene.Start?.X ?? 8);
        foreach (var p in scene.Arrivals ?? []) Guard(p.X);
        foreach (var p in scene.Exits ?? []) Guard(p.X);
        foreach (var p in scene.Checkpoints ?? []) Guard(p.X);
        void GuardActor(double x, NpcMovement? movement)
        {
            int start = (int)Math.Floor(x);
            Guard(start);
            if (scene.PlacementVersion != Version || movement is not { Kind: "patrol", Points: { Count: > 0 } points }) return;
            int left = start, right = start;
            foreach (var point in points)
            {
                int column = (int)Math.Floor(point.X);
                left = Math.Min(left, column);
                right = Math.Max(right, column);
            }
            patrols.Add((left - 2, right + 2));
        }
        foreach (var p in scene.Npcs ?? []) GuardActor(p.X, p.Behavior?.Movement);
        foreach (var p in scene.Enemies ?? []) GuardActor(p.X, p.Movement);
        // Deliberately conservative until the Studio protection contract is agreed.
        foreach (var p in scene.Edits?.Tiles ?? []) protectedColumns.Add(p.X);
        foreach (var p in scene.Edits?.Erased ?? []) protectedColumns.Add(p.X);
        foreach (var p in scene.Edits?.Suppressed ?? []) suppressed.Add((p.Stamp, p.X));
        foreach (var h in scene.HandPlaced)
        {
            var stamp = SceneStamps.For(scene).Get(h.Stamp);
            var rule = scene.Rules.FirstOrDefault(r => r.Stamp == h.Stamp)
                ?? new StampRule(h.Stamp, [scene.Biome], StampFit.FlatMain, 0, 12, 1);
            int y = stamp.Layer == "background" ? ForestGenerator.BackgroundSurfaceHeight(scene.Seed, h.X)
                : ForestGenerator.MainSurfaceHeight(scene.Seed, h.X);
            Reserve(rule, stamp, new Site(h.X, y, []), 3);
        }
    }

    private static int Bucket(int x) => ForestGenerator.FloorDiv(x, 128);
    private void Reserve(StampRule rule, Stamp stamp, Site site, int priority)
    {
        var item = new PlacementCandidate(rule, stamp, site.X, site.Y, priority, true);
        int bucket = Bucket(site.X);
        if (!buckets.TryGetValue(bucket, out var entries)) buckets.Add(bucket, entries = []);
        int left = site.X, right = site.X + stamp.Width - 1;
        foreach (var change in site.Changes)
        {
            left = Math.Min(left, change.X);
            right = Math.Max(right, change.X);
        }
        entries.Add(new(item, left, right, site));
        for (int i = left; i <= right; i++) closedColumns.Add(i);
    }

    private IEnumerable<Reservation> Nearby(int from, int to)
    {
        for (int b = Bucket(from); b <= Bucket(to); b++)
            if (buckets.TryGetValue(b, out var items))
                foreach (var item in items)
                    if (item.Item.X >= from && item.Item.X <= to) yield return item;
    }

    private static int Distance(StampRule a, StampRule b) => a.Stamp == b.Stamp
        ? Math.Max(a.SameStampSpacing, b.SameStampSpacing) : Math.Max(a.AnyStampSpacing, b.AnyStampSpacing);

    private bool Free(StampRule rule, int x, int left, int right, Reservation[] nearby)
    {
        for (int i = left - 1; i <= right + 1; i++)
            if (protectedColumns.Contains(i)) return false;
        foreach (var path in patrols)
            if (left - 1 <= path.Right && right + 1 >= path.Left) return false;
        foreach (var r in nearby)
            if ((left <= r.Right + 1 && right >= r.Left - 1) || Math.Abs(x - r.Item.X) < Distance(rule, r.Item.Rule))
                return false;
        return true;
    }

    private static bool Supported(StampRule rule, Stamp stamp)
    {
        if (rule.Fit == StampFit.Gap)
            return stamp.Layer == "main" && stamp.Width >= 3 && stamp.Height == 1 && stamp.Cells.Count == stamp.Width;
        // A solid Main wall can sever a walking route. Only allow a single step until
        // explicit doorway/path metadata is available. Non-collision layers can use Main ground.
        if (stamp.Layer == "main" && (rule.Fit != StampFit.FlatMain || stamp.Height > 1)) return false;
        if (rule.Fit == StampFit.FlatBackground && stamp.Layer != "background") return false;
        return stamp.Cells.Any(c => c.Dy == 0);
    }

    private void Place(Target t)
    {
        var rule = scene.Rules[t.Rule];
        var stamp = SceneStamps.For(scene).Get(rule.Stamp);
        void Fail(string reason) => results.Add(new(t.Rule, t.Anchor, null, reason));
        if (t.First > t.Last) { Fail("Widen the intended area to fit the full footprint."); return; }
        if (!rule.Biomes.Contains(scene.Biome)) { Fail("Choose a compatible biome."); return; }
        if (!Supported(rule, stamp)) { Fail("Check support and fit. Move tall solid structures off the collision layer."); return; }
        var near = Nearby(t.First - spacing, t.Last + spacing).ToArray();
        var ground = new StampTerrain(scene.Seed, rule.Fit, t.First, t.Last + stamp.Width - 1);
        Site? best = null;
        bool free = false;
        for (int x = t.First; x <= t.Last; x++)
        {
            if (suppressed.Contains((rule.Stamp, x)))
            {
                Fail("A suppressed instance is in this search window. Restore it or change the rule.");
                return;
            }
            if (!Free(rule, x, x, x + stamp.Width - 1, near)) continue;
            free = true;
            if (ground.Natural(rule.Fit, stamp, x) is int y &&
                (best == null || Rank(x).CompareTo(Rank(best.X)) < 0)) best = new Site(x, y, []);
        }
        if (!free) { Fail("Protected content or stamp spacing blocks all sites. Move the target or widen the area."); return; }
        if (best == null && rule.Fit != StampFit.FlatBackground)
        {
            bool gap = rule.Fit == StampFit.Gap;
            var area = scene.IntendedArea!;
            int first = t.Side < 0 ? minX : t.Side == 0 ? area.StartX : area.EndX;
            int last = t.Side > 0 ? maxX : t.Side == 0 ? area.EndX - 1 : area.StartX - 1;
            for (int x = t.First; x <= t.Last; x++)
            {
                if (!Free(rule, x, x, x + stamp.Width - 1, near)) continue;
                int level = ground.BaseLevel(x, stamp.Width, gap);
                for (int h = level - 2; h <= level + 2; h++)
                {
                    var candidate = ground.Prepare(stamp, x, gap, h, first, last);
                    if (candidate == null || best != null && Score(candidate).CompareTo(Score(best)) >= 0) continue;
                    int left = x, right = x + stamp.Width - 1;
                    foreach (var c in candidate.Changes)
                    {
                        left = Math.Min(left, c.X);
                        right = Math.Max(right, c.X);
                    }
                    if (Free(rule, x, left, right, near)) best = candidate;
                }
            }
        }
        if (best == null) { Fail("No safe fit within the grading and water limits. Change fit, area or seed."); return; }
        Reserve(rule, stamp, best, 2);
        results.Add(new(t.Rule, t.Anchor, best, null));

        (int, int) Rank(int x) => (Math.Abs(x - t.Anchor), -x);
        (int, int, (int, int), int) Score(Site p) => (p.Cost, p.Peak, Rank(p.X), p.Y);
    }

    internal IReadOnlyList<PlacementCandidate> ApplyTo(Dictionary<string, byte[]> layers, int from, int to)
    {
        if (from < minX || to > maxX) throw new ArgumentOutOfRangeException(nameof(from));
        var kept = new List<PlacementCandidate>();
        foreach (var r in Nearby(from - Reach, to + Reach))
        {
            foreach (var c in r.Site.Changes)
            {
                if (c.X < from || c.X > to) continue;
                for (int y = Math.Min(c.Before, c.After) - 1; y < Math.Max(c.Before, c.After); y++)
                    layers["main"][ChunkLayout.Index(c.X - from, y)] = y >= c.After ? ForestGenerator.Empty
                        : y == c.After - 1 ? ForestGenerator.Grass : ForestGenerator.Dirt;
            }
            if (r.Item.X <= to && r.Item.X + r.Item.Stamp.Width > from) kept.Add(r.Item);
        }
        // Compare all viable offers, including higher-ranked offers dropped by another neighbor.
        // Only anchors that can touch this chunk need a final decision.
        if (scene.Rules.Any(r => !r.Required || r.ContinueNaturally))
        {
            int start = from - SceneStamps.For(scene).MaxWidth + 1;
            int lo = Math.Max(minX, start - spacing), hi = Math.Min(maxX, to + spacing);
            var offers = pages == null ? Offers(lo, hi) : IndexedOffers(lo, hi);
            foreach (var c in offers)
            {
                if (c.X > to || c.X + c.Stamp.Width <= from) continue;
                if (offers.Any(other => SceneGenerator.Outranks(other, c) &&
                    (Math.Abs(c.X - other.X) < Distance(c.Rule, other.Rule) ||
                     other.X < c.X + c.Stamp.Width && c.X < other.X + other.Stamp.Width))) continue;
                if (!suppressed.Contains((c.Rule.Stamp, c.X))) kept.Add(c);
            }
        }
        return kept.OrderBy(c => c.Priority).ThenBy(c => c.X).ToArray();
    }

    private List<PlacementCandidate> Offers(int from, int to, bool deferProtection = false)
    {
        var offers = new List<PlacementCandidate>();
        var near = deferProtection ? [] : Nearby(from - spacing, to + spacing).ToArray();
        for (int r = 0; r < scene.Rules.Count; r++)
        {
            var rule = scene.Rules[r];
            if (rule.Required || !rule.Biomes.Contains(scene.Biome) || rule.Chance == 0) continue;
            var stamp = SceneStamps.For(scene).Get(rule.Stamp);
            if (!Supported(rule, stamp)) continue;
            const int size = SceneGenerator.SlotSize;
            for (int slot = ForestGenerator.FloorDiv(from, size); slot <= ForestGenerator.FloorDiv(to, size); slot++)
            {
                if (ForestGenerator.Hash(scene.Seed + 500 + r, slot) >= rule.Chance) continue;
                int x = slot * size + (int)(ForestGenerator.Hash(scene.Seed + 400 + r, slot) * size);
                int end = x + stamp.Width - 1;
                if (x < from || x > to || end > maxX) continue;
                double edge = SceneGenerator.Edge(scene, x);
                if (edge < rule.EdgeMin || edge > rule.EdgeMax || (!deferProtection && !Free(rule, x, x, end, near))) continue;
                var surface = new StampTerrain(scene.Seed, rule.Fit, x, end);
                if (surface.Natural(rule.Fit, stamp, x) is int y)
                    offers.Add(new(rule, stamp, x, y, ForestGenerator.Hash(scene.Seed + 600 + r, slot), false));
            }
        }
        if (scene.PlacementVersion == Version) AddContinuation(offers, from, to, deferProtection, near);
        return offers;
    }

    // Optional repeats use the same exterior grid, only beyond the requested rings.
    // Their anchors are exact. No grading, fallback, or traversal-dependent reservations.
    private void AddContinuation(List<PlacementCandidate> offers, int from, int to, bool deferProtection, Reservation[] near)
    {
        if (scene.IntendedArea is not { } area) return;
        for (int i = 0; i < scene.Rules.Count; i++)
        {
            var rule = scene.Rules[i];
            if (!rule.Required || !rule.ContinueNaturally || rule.RepeatPastEdge <= 0 ||
                rule.GuaranteedRepeatsPerSide is not int count || !rule.Biomes.Contains(scene.Biome)) continue;
            var stamp = SceneStamps.For(scene).Get(rule.Stamp);
            if (!Supported(rule, stamp)) continue;
            int step = rule.RepeatPastEdge;
            void Side(int origin, int direction)
            {
                int low = direction > 0 ? from - origin : origin - to;
                int high = direction > 0 ? to - origin : origin - from;
                long first = Math.Max((long)count + 1, (low + step - 1) / step);
                for (long k = first; k <= high / step; k++)
                {
                    int x = origin + direction * (int)(k * step);
                    int end = x + stamp.Width - 1;
                    if (end > maxX || !deferProtection && !Free(rule, x, x, end, near)) continue;
                    var ground = new StampTerrain(scene.Seed, rule.Fit, x, end);
                    if (ground.Natural(rule.Fit, stamp, x) is int y)
                        offers.Add(new(rule, stamp, x, y, ForestGenerator.Hash(scene.Seed + 700 + i, x), false));
                }
            }
            Side(area.StartX - stamp.Width, -1);
            Side(area.EndX, 1);
        }
    }

    internal bool ExcludesDecoration(int x)
    {
        return protectedColumns.Contains(x) || closedColumns.Contains(x) ||
            patrols.Any(path => x >= path.Left && x <= path.Right);
    }
}
