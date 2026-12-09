using KingdomStack.World;

namespace KingdomStack.World.Tests;

/// <summary>Passes 2 and 3 (stamps) and scene edges, Experiment 4.</summary>
public class SceneGeneratorTests
{
    // The built-in world without its decorations: the goldens pin terrain and stamps, which decorations
    // don't change (DecorationTests covers those).
    private static readonly WorldDefinition World = Worlds.ForgottenKingdom with
    {
        // Published forest-2 worlds must keep generating exactly these chunks.
        GeneratorVersion = "forest-2",
        Scenes = Worlds.ForgottenKingdom.Scenes.Select(scene => scene with { Decorations = null }).ToList(),
    };
    private static readonly SceneDefinition Overworld = World.FindScene("overworld")!;
    private static readonly SceneDefinition Valley = World.FindScene("valley")!;
    private const int RunFrom = -1000;
    private const int RunTo = 999;

    /// <summary>All stamps in a 2,000-chunk run per scene, generated once and shared by the tests.</summary>
    private static readonly Lazy<Dictionary<string, List<Chunk>>> Runs = new(() => new()
    {
        ["overworld"] = Enumerable.Range(RunFrom, RunTo - RunFrom + 1).Select(cx => SceneGenerator.Generate(World, Overworld, cx)).ToList(),
        ["valley"] = Enumerable.Range(RunFrom, RunTo - RunFrom + 1).Select(cx => SceneGenerator.Generate(World, Valley, cx)).ToList(),
    });

    private static List<PlacedStamp> AllStamps(string scene) => Runs.Value[scene].SelectMany(chunk => chunk.Stamps).Distinct().OrderBy(s => s.X).ToList();

    /// <summary>
    /// Golden chunks for forest-2. If one changes, the generator's output changed: bump
    /// SceneGenerator.Version (which changes the world version hash and every chunk URL), then update these.
    /// </summary>
    public static TheoryData<string, int, string> GoldenChunks => new()
    {
        { "overworld", -7, "05f51d847d1782682f80b903e4c0ba2232b7a53f61af0e4e72f8c91d52f60d7c" },
        { "overworld", 0, "ee00079e5c38ac695714324c3c2c031490a413f6abf6e4387563e2c2eed93b7f" },
        { "overworld", 5, "ea6cde78c68f571792c1043bbe58a42168eafe9f808f8db330fad0d5386e39bd" },
        { "valley", -6, "95b3bd410297f9b901a0c2179e35fc72b4bd07d715fc4e2d9beb33a96958d642" },
        { "valley", 0, "af1b82a3dc019c0800a948cbeca45e2d200b353aeb6bd61f415f2e43f7c08094" },
        { "valley", 4, "83b52ddfb58116b2cedf9edf821d0a56eec7957d76e07eb694145869bfe1a12c" },
        { "valley", 10, "97fd41bdae8018bad31aab59d088a619dfb894f6a7c64f1e159d388cdbdff9f7" },
    };

    [Theory]
    [MemberData(nameof(GoldenChunks))]
    public void Golden_chunk_hashes_do_not_change(string scene, int cx, string expectedHash)
    {
        Assert.Equal(expectedHash, SceneGenerator.Generate(World, World.FindScene(scene)!, cx).Hash);
    }

    [Fact]
    public void World_version_hash_does_not_change()
    {
        // Part of every chunk URL; changing the world definition moves it to new URLs.
        Assert.Equal("085a9a8ffbf98dfe", World.VersionHash);
    }

    [Theory]
    [InlineData("overworld", -37)]
    [InlineData("valley", 5)]
    public void Generating_twice_gives_identical_json(string scene, int cx)
    {
        var definition = World.FindScene(scene)!;
        Assert.Equal(
            ChunkJson.Serialize(SceneGenerator.Generate(World, definition, cx), World),
            ChunkJson.Serialize(SceneGenerator.Generate(World, definition, cx), World));
    }

    [Theory]
    [InlineData("overworld")]
    [InlineData("valley")]
    public void Spacing_rules_hold_across_two_thousand_chunks(string scene)
    {
        var stamps = AllStamps(scene);
        var rules = World.FindScene(scene)!.Rules.ToDictionary(rule => rule.Stamp);
        Assert.Contains(stamps, s => s.Stamp == TestStamps.BridgeId);
        Assert.Contains(stamps, s => s.Stamp == TestStamps.TreeId);

        // Neighbours in x order are enough: spacing only depends on x distance.
        for (var i = 0; i < stamps.Count; i++)
        {
            for (var j = i + 1; j < stamps.Count && stamps[j].X - stamps[i].X < 100; j++)
            {
                var a = stamps[i];
                var b = stamps[j];
                if (IsHandPlaced(scene, a) && IsHandPlaced(scene, b))
                {
                    continue;
                }
                var spacing = a.Stamp == b.Stamp
                    ? Math.Max(rules[a.Stamp].SameStampSpacing, rules[b.Stamp].SameStampSpacing)
                    : Math.Max(rules[a.Stamp].AnyStampSpacing, rules[b.Stamp].AnyStampSpacing);
                Assert.True(b.X - a.X >= spacing, $"{a.Stamp} at {a.X} and {b.Stamp} at {b.X} are {b.X - a.X} apart; the rule needs {spacing}.");
            }
        }
    }

    [Theory]
    [InlineData("overworld")]
    [InlineData("valley")]
    public void Stamps_crossing_a_boundary_match_from_both_sides(string scene)
    {
        var chunks = Runs.Value[scene];
        var crossing = 0;
        for (var i = 0; i + 1 < chunks.Count; i++)
        {
            var boundary = (chunks[i].Cx + 1) * ChunkLayout.Width;
            foreach (var stamp in chunks[i].Stamps.Where(s => s.X < boundary && s.X + s.Width > boundary))
            {
                crossing++;
                Assert.Contains(stamp, chunks[i + 1].Stamps);
                // Every cell of the stamp holds the stamp's tile, in whichever chunk it falls.
                foreach (var cell in TestStamps.Get(stamp.Stamp).Cells)
                {
                    var gx = stamp.X + cell.Dx;
                    var y = stamp.Y + cell.Dy;
                    var chunk = gx < boundary ? chunks[i] : chunks[i + 1];
                    var lx = gx - chunk.Cx * ChunkLayout.Width;
                    Assert.Equal(cell.Tile, chunk.Layers[stamp.Layer][ChunkLayout.Index(lx, y)]);
                }
            }
        }
        Assert.True(crossing > 0, "The run should include stamps that cross a chunk boundary.");
    }

    [Fact]
    public void Bridges_span_a_dip_with_a_walkable_stone_deck()
    {
        foreach (var bridge in AllStamps("overworld").Where(s => s.Stamp == TestStamps.BridgeId).Take(50))
        {
            var left = ForestGenerator.MainSurfaceHeight(Overworld.Seed, bridge.X);
            var right = ForestGenerator.MainSurfaceHeight(Overworld.Seed, bridge.X + bridge.Width - 1);
            Assert.True(Math.Abs(left - right) <= 1);
            var lowest = Enumerable.Range(bridge.X + 1, bridge.Width - 2).Min(x => ForestGenerator.MainSurfaceHeight(Overworld.Seed, x));
            Assert.True(lowest <= Math.Min(left, right) - 2);
            Assert.Equal(Math.Max(left, right) - 1, bridge.Y);
        }
    }

    [Fact]
    public void Open_scene_has_no_edge_and_no_portals()
    {
        Assert.All(Runs.Value["overworld"], chunk => Assert.All(chunk.Edge, value => Assert.Equal(0, value)));
        Assert.DoesNotContain(AllStamps("overworld"), s => s.Stamp == TestStamps.PortalId);
        // Nothing changes however far the player walks.
        Assert.All(SceneGenerator.Generate(World, Overworld, 9_000).Edge, value => Assert.Equal(0, value));
    }

    [Fact]
    public void Valley_edge_fades_on_both_sides()
    {
        var area = Valley.IntendedArea!;
        Assert.Equal(0, SceneGenerator.Edge(Valley, area.StartX));
        Assert.Equal(0, SceneGenerator.Edge(Valley, area.EndX - 1));
        Assert.Equal(1.0 / area.FadeWidth, SceneGenerator.Edge(Valley, area.EndX), 6);
        Assert.Equal(1.0 / area.FadeWidth, SceneGenerator.Edge(Valley, area.StartX - 1), 6);
        Assert.Equal(0.5, SceneGenerator.Edge(Valley, area.EndX + area.FadeWidth / 2 - 1), 6);
        Assert.Equal(0.5, SceneGenerator.Edge(Valley, area.StartX - area.FadeWidth / 2), 6);
        Assert.Equal(1, SceneGenerator.Edge(Valley, area.EndX + area.FadeWidth - 1));
        Assert.Equal(1, SceneGenerator.Edge(Valley, area.StartX - area.FadeWidth));
        Assert.Equal(1, SceneGenerator.Edge(Valley, 100_000));

        // The chunk carries the same values, 0-255.
        var chunk = SceneGenerator.Generate(World, Valley, area.EndX / ChunkLayout.Width);
        Assert.Equal(1, chunk.Edge[0]);
        Assert.Equal(64, chunk.Edge[ChunkLayout.Width - 1]);
    }

    [Fact]
    public void Valley_portal_is_inside_the_area_once_and_reappears_past_both_edges()
    {
        var area = Valley.IntendedArea!;
        var portals = AllStamps("valley").Where(s => s.Stamp == TestStamps.PortalId).ToList();

        var inside = portals.Where(p => p.X >= area.StartX && p.X < area.EndX).ToList();
        Assert.Single(inside);

        var repeat = TestStamps.PortalRule.RepeatPastEdge;
        var radius = SceneGenerator.RequiredSearchRadius;
        var runStart = RunFrom * ChunkLayout.Width;
        var runEnd = (RunTo + 1) * ChunkLayout.Width;
        for (var k = 1; area.EndX + k * repeat < runEnd - radius; k++)
        {
            var target = area.EndX + k * repeat;
            Assert.Contains(portals, p => Math.Abs(p.X - target) <= radius);
        }
        for (var k = 1; area.StartX - k * repeat - TestStamps.Portal.Width > runStart + radius; k++)
        {
            var target = area.StartX - k * repeat - TestStamps.Portal.Width;
            Assert.Contains(portals, p => Math.Abs(p.X - target) <= radius);
        }
        // Every portal is either the one inside the area or a repeat past the edge.
        Assert.All(portals.Except(inside), p => Assert.True(SceneGenerator.Edge(Valley, p.X) > 0, $"Portal at {p.X} is inside the area."));
    }

    [Fact]
    public void Hand_placed_stamp_is_exact_and_generated_stamps_keep_clear()
    {
        var hand = Valley.HandPlaced.Single();
        var stamps = AllStamps("valley");
        var placed = stamps.Single(s => s.Stamp == hand.Stamp && s.X == hand.X);
        Assert.Equal(ForestGenerator.BackgroundSurfaceHeight(Valley.Seed, hand.X), placed.Y);
        var rules = Valley.Rules.ToDictionary(rule => rule.Stamp);
        foreach (var other in stamps.Where(s => s != placed && s.Stamp != TestStamps.PortalId))
        {
            var spacing = other.Stamp == hand.Stamp
                ? rules[hand.Stamp].SameStampSpacing
                : Math.Max(rules[hand.Stamp].AnyStampSpacing, rules[other.Stamp].AnyStampSpacing);
            Assert.True(Math.Abs(other.X - hand.X) >= spacing, $"{other.Stamp} at {other.X} is too close to the hand-placed {hand.Stamp} at {hand.X}.");
        }
    }

    [Fact]
    public void Json_round_trips_in_format_2()
    {
        var chunk = SceneGenerator.Generate(World, Valley, 0);
        var document = ChunkJson.Deserialize(ChunkJson.Serialize(chunk, World));
        Assert.NotNull(document);
        Assert.Equal(2, document.Format);
        Assert.Equal("valley", document.Scene);
        Assert.Equal(World.VersionHash, document.WorldVersion);
        Assert.Equal(chunk.Hash, document.Hash);
        Assert.Equal(chunk.Edge, Convert.FromBase64String(document.Edge));
        Assert.Equal(chunk.Stamps.Count, document.Stamps.Count);
        foreach (var layer in document.Layers)
        {
            Assert.Equal(chunk.Layers[layer.Name], Convert.FromBase64String(layer.Tiles));
        }
    }

    [Fact]
    public void Scenes_differ_and_world_changes_change_the_version()
    {
        Assert.NotEqual(SceneGenerator.Generate(World, Overworld, 0).Hash, SceneGenerator.Generate(World, Valley, 0).Hash);
        var changed = World with { Scenes = [Overworld with { Seed = Overworld.Seed + 1 }, Valley] };
        Assert.NotEqual(World.VersionHash, changed.VersionHash);
    }

    private static bool IsHandPlaced(string scene, PlacedStamp stamp) =>
        World.FindScene(scene)!.HandPlaced.Any(hand => hand.Stamp == stamp.Stamp && hand.X == stamp.X);
}
