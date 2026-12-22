namespace KingdomStack.World;

/// <summary>
/// Local, in-process boundary for one authorized owner and saved game. The caller supplies the
/// authenticated scope and resolved libraries, never a client plan. No HTTP or storage registration.
/// </summary>
internal sealed class PlacementSession
{
    internal sealed record Issue(string Scene, int Rule, string Side, int Occurrence, int Anchor, string Message);
    internal sealed record Preview(string Revision, IReadOnlyList<Issue> Issues, IReadOnlyList<string> Warnings);

    private readonly string owner, gameId, worldId;
    private readonly object gate = new();
    private Revision? draft, published;
    internal int BuildCount { get; private set; }

    internal PlacementSession(string ownerScope, string gameId, string worldId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerScope);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentException.ThrowIfNullOrWhiteSpace(worldId);
        owner = ownerScope;
        this.gameId = gameId;
        this.worldId = worldId;
    }

    private void Authorize(string scope)
    {
        if (owner != scope) throw new UnauthorizedAccessException();
    }

    // Normalize once on entry or edit. All scene IDs, linked markers, referenced stamps and
    // actor routes are resolved exactly as for publication. Never called from a chunk lookup.
    internal Preview Prepare(string scope, StudioGame game,
        IReadOnlyDictionary<string, StackStampSource> stamps,
        IReadOnlyDictionary<string, WorldCharacter> characters,
        CancellationToken cancellation = default)
    {
        Authorize(scope);
        if (game.Id != gameId) throw new UnauthorizedAccessException();
        lock (gate)
        {
            var previous = draft;
            draft = null;
            cancellation.ThrowIfCancellationRequested();
            var warnings = new List<string>();
            var world = GameWorldBuilder.BuildCore(worldId, game, warnings, stamps, characters, preparing: true);
            var digest = world.CanonicalDigest();
            string key = $"{PlacementPlan.Version}/{ChunkJson.FormatVersion}/{digest}";
            var next = previous?.Key == key ? previous : published?.Key == key ? published : null;
            if (next == null)
            {
                next = new Revision(world, digest[..16], key, cancellation);
                BuildCount++;
            }
            cancellation.ThrowIfCancellationRequested();
            draft = next;
            return new(key, next.Issues, warnings.AsReadOnly());
        }
    }

    internal void Publish(string scope, string expectedRevision)
    {
        Authorize(scope);
        lock (gate)
        {
            var current = Require(draft, expectedRevision);
            if (current.Issues.Count != 0)
                throw new PublishException("Resolve every blocked required placement before publishing.");
            Volatile.Write(ref published, current);
        }
    }

    internal void DiscardPreview(string scope)
    {
        Authorize(scope);
        lock (gate) draft = null;
    }

    private static Revision Require(Revision? active, string expected) =>
        active != null && active.Key == expected ? active :
            throw new InvalidOperationException("This revision is no longer active. Prepare the current scene.");

    internal byte[] PreviewChunk(string scope, string revision, string scene, int cx)
    {
        Authorize(scope);
        Revision current;
        lock (gate) current = Require(draft, revision);
        return current.Chunk(scene, cx);
    }

    internal byte[] PublishedChunk(string scope, string revision, string scene, int cx)
    {
        Authorize(scope);
        return Require(Volatile.Read(ref published), revision).Chunk(scene, cx);
    }

    internal Task<bool> PrefetchDestination(string scope, string revision, string scene, int cx)
    {
        Authorize(scope);
        return Require(Volatile.Read(ref published), revision).Prefetch(scene, cx);
    }

    private sealed class Revision
    {
        private readonly RevisionChunks chunks;
        private readonly WorldDefinition world;
        private readonly string version;
        private readonly Dictionary<string, PlacementPlan> plans = new(StringComparer.Ordinal);
        internal string Key { get; }
        internal IReadOnlyList<Issue> Issues { get; }

        internal Revision(WorldDefinition world, string version, string key, CancellationToken cancellation)
        {
            this.world = world;
            chunks = new RevisionChunks(Generate);
            this.version = version;
            Key = key;
            var issues = new List<Issue>();
            foreach (var scene in world.Scenes)
            {
                if (scene.PlacementVersion == null) continue;
                ValidatePalette(scene);
                var plan = new PlacementPlan(scene, cancellation: cancellation);
                plans.Add(scene.Id, plan);
                foreach (var result in plan.Results)
                {
                    if (result.Problem == null) continue;
                    var area = scene.IntendedArea!;
                    var rule = scene.Rules[result.RuleIndex];
                    int x = result.Anchor;
                    int distance = x < area.StartX
                        ? area.StartX - SceneStamps.For(scene).Get(rule.Stamp).Width - x
                        : x - area.EndX;
                    int ring = distance > 0 && rule.RepeatPastEdge > 0 ? distance / rule.RepeatPastEdge : 0;
                    issues.Add(new(scene.Id, result.RuleIndex, ring == 0 ? "center" : x < area.StartX ? "left" : "right",
                        ring, x, result.Problem));
                }
            }
            Issues = issues.AsReadOnly();
        }

        // Legacy encoding uses one byte per cell. Reject an opted-in revision rather
        // than lose library or authored cells when their palette cannot be represented.
        private static void ValidatePalette(SceneDefinition scene)
        {
            var palette = SceneStamps.For(scene).Palette.ToHashSet(StringComparer.Ordinal);
            if ((scene.Stamps ?? []).SelectMany(s => s.Cells).Any(c => !palette.Contains(c.Tile)) ||
                (scene.Edits?.Tiles ?? []).GroupBy(t => ForestGenerator.FloorDiv(t.X, ChunkLayout.Width))
                    .Any(group => group.Select(t => t.Tile).Distinct().Count(t => !palette.Contains(t)) + palette.Count > 255))
                throw new PublishException($"Scene {scene.Name} exceeds the chunk palette. No tiles were discarded.");
        }

        internal Task<bool> Prefetch(string id, int cx) => chunks.Prefetch(id, cx);
        internal byte[] Chunk(string id, int cx) => chunks.Read(id, cx);

        private byte[] Generate(string id, int cx)
        {
            if (cx is < -10000 or > 10000) throw new ArgumentOutOfRangeException(nameof(cx));
            var scene = world.FindScene(id) ?? throw new ArgumentException("Unknown scene.", nameof(id));
            var chunk = SceneGenerator.Generate(world, scene, cx, plans.GetValueOrDefault(id));
            return ChunkJson.Serialize(chunk, world, version);
        }
    }
}
