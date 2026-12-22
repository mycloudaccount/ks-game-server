using KingdomStack.World;

namespace KingdomStack.World.Tests;

public class PlacementPlanTests
{
    private static readonly WorldDefinition World = Worlds.ForgottenKingdom;
    private static readonly StampRule House = new("house", ["forest"], StampFit.FlatMain, 24, 8, 0, Required: true);
    private static SceneDefinition Fixture(int seed = 51, int width = 12) =>
        new("test", "Test", seed, "forest", new(0, 128, 16), [House], [],
            Stamps: [new LibraryStamp("house", "foreground", width, 6,
                [.. Enumerable.Range(0, width).Select(x => new LibraryStampCell(x, 0, "minecraft_stone")),
                    new(0, 5, "minecraft_stone")])]);

    private static Chunk Generate(SceneDefinition scene, int cx) =>
        SceneGenerator.Generate(World, scene, cx, PlacementPlan.For(scene));

    [Theory]
    [InlineData(1337, 12, 77)]
    [InlineData(1337, 5, 62)]
    [InlineData(81, 12, 58)]
    public void NaturalBeforeGradingEvenAtZeroChance(int seed, int width, int x)
    {
        var site = Assert.Single(PlacementPlan.For(Fixture(seed, width)).Results).Site!;
        Assert.Equal(x, site.X);
        Assert.Empty(site.Changes);
    }

    [Fact]
    public void SameStampOptionalNeverGradesAndRequiredIsBounded()
    {
        var scene = Fixture();
        var optional = scene with { Rules = [House with { Required = false, Chance = 1 }] };
        var result = Assert.Single(PlacementPlan.For(scene).Results);
        var site = Assert.IsType<Site>(result.Site);
        Assert.InRange(site.Cost, 1, 32);
        Assert.InRange(site.Peak, 1, 2);
        Assert.InRange(site.X, 26, 90);
        foreach (var c in site.Changes)
            Assert.InRange(c.X, site.X - 3, site.X + 14);
        foreach (int cx in new[] { 0, 1 })
        {
            var original = ForestGenerator.GenerateTerrain(scene.Seed, cx, false, true);
            Assert.Equal(original["main"], Generate(optional, cx).Layers["main"]);
            var chunk = Generate(scene, cx);
            var ground = chunk.Layers["main"];
            var changed = site.Changes.Where(c => c.X / 64 == cx).Sum(c => c.Cells);
            Assert.Equal(changed, ground.Where((v, i) => v != original["main"][i]).Count());
            for (int x = site.X; x < site.X + 12; x++)
                if (x / 64 == cx)
                {
                    Assert.Equal(ForestGenerator.Grass, ground[ChunkLayout.Index(x % 64, site.Y - 1)]);
                    Assert.Equal(ForestGenerator.Empty, ground[ChunkLayout.Index(x % 64, site.Y)]);
                }
        }
    }

    [Fact]
    public void DryFoundationIsNeverForcedThroughWater()
    {
        var scene = Fixture(2024);
        var failure = Assert.Single(PlacementPlan.For(scene).Results);
        Assert.Null(failure.Site);
        Assert.Contains("water", failure.Problem);
        Assert.Empty(Generate(scene, 0).Stamps);
    }

    [Fact]
    public void NaturalBridgeHasTwoSupportsAndClearDeck()
    {
        var scene = Fixture(81) with { Rules = [TestStamps.BridgeRule with { Required = true }] };
        var site = Assert.Single(PlacementPlan.For(scene).Results).Site!;
        Assert.Equal((72, 50), (site.X, site.Y));
        Assert.Empty(site.Changes);
        var layer = Generate(scene, 1).Layers["main"];
        for (int x = 72; x < 90; x++)
        {
            Assert.Equal(ForestGenerator.Stone, layer[ChunkLayout.Index(x - 64, 50)]);
            Assert.Equal(ForestGenerator.Empty, layer[ChunkLayout.Index(x - 64, 51)]);
            if (x is 72 or 89) Assert.NotEqual(ForestGenerator.Empty, layer[ChunkLayout.Index(x - 64, 49)]);
        }
    }

    [Fact]
    public void AuthoredContentWinsWithoutSlidingSuppressedStamps()
    {
        var scene = Fixture(81) with { IntendedArea = new(58, 70, 1) };
        Assert.False(PlacementPlan.For(scene).Blocked);
        foreach (var blocked in new[]
        {
            scene with { Start = new(64, null) },
            scene with { Arrivals = [new("arrival-a", "A", 64, null)] },
            scene with { Checkpoints = [new(64, 60)] },
            scene with { Exits = [new("exit-a", 64, null)] },
            scene with { HandPlaced = [new("house", 62)] },
            scene with { Edits = new(null, [new("main", 64, 50)], null) },
            scene with { Edits = new([new("main", 64, 51, "minecraft_stone")], null, null) },
            Fixture(81) with { Edits = new(null, null, [new("house", 58)]) },
            scene with { IntendedArea = new(58, 69, 1) },
            scene with { IntendedArea = null }
        })
        {
            var failure = Assert.Single(PlacementPlan.For(blocked).Results);
            Assert.Null(failure.Site);
            Assert.NotNull(failure.Problem);
        }
    }

    [Fact]
    public void RuleOrderWinsAndOnlyOneCanOccupyNarrowArea()
    {
        var portal = TestStamps.PortalRule with { RepeatPastEdge = 0 };
        foreach (StampRule[] rules in new[] { new[] { House, portal }, new[] { portal, House } })
        {
            var scene = Fixture(81) with { IntendedArea = new(58, 70, 1), Rules = rules };
            var outcomes = PlacementPlan.For(scene).Results;
            Assert.NotNull(outcomes[0].Site);
            Assert.Null(outcomes[1].Site);
            Assert.Equal(rules[0].Stamp, Assert.Single(Generate(scene, 1).Stamps).Stamp);
        }
    }

    [Fact]
    public void RepeatTargetsUseExteriorIntervalsAndNeverTruncate()
    {
        var scene = Fixture() with { Rules = [House with { RepeatPastEdge = 192 }] };
        var plan = new PlacementPlan(scene, 6);
        Assert.Equal(new[] { 58, -204, 320 }, plan.Results.Select(r => r.Anchor));
        Assert.All(plan.Results.Where(t => t.Site != null), t => Assert.InRange(Math.Abs(t.Anchor - t.Site!.X), 0, 32));
        var dense = scene with { Rules = [House with { RepeatPastEdge = 16 }] };
        var failure = Assert.Single(PlacementPlan.For(dense).Results);
        Assert.Contains("8192", failure.Problem);
        Assert.Null(failure.Site);
    }

    [Fact]
    public void ChunkOrderAndCacheDoNotAffectSeams()
    {
        var scene = Fixture(81) with { Rules = [House with { RepeatPastEdge = 192 }, TestStamps.TreeRule] };
        var coords = new[] { -10000, -4, -3, -2, -1, 0, 1, 2, 3, 4, 10000 };
        var expected = coords.ToDictionary(x => x, x => Generate(scene, x).Hash);
        var copy = scene with { };
        Parallel.ForEach(coords.Reverse(), x => Assert.Equal(expected[x], Generate(copy, x).Hash));
        Assert.Same(PlacementPlan.For(copy), PlacementPlan.For(copy));
        Assert.Equal(Generate(scene, 0).Stamps.Single(p => p.Stamp == "house"),
            Generate(scene, 1).Stamps.Single(p => p.Stamp == "house"));
    }

    [Fact]
    public void AdaptedSeamHasOneFoundationViewedFromEitherChunk()
    {
        var scene = Fixture(111) with { IntendedArea = new(58, 70, 1) };
        // Same narrow area on seed 9 would require cutting into a waterfall column.
        Assert.True(ForestGenerator.IsWaterfallColumn(9, 67));
        Assert.True(PlacementPlan.For(scene with { Seed = 9 }).Blocked);
        var plan = PlacementPlan.For(scene);
        var site = Assert.IsType<Site>(Assert.Single(plan.Results).Site);
        Assert.Equal(52, site.Y);
        Assert.Contains(site.Changes, c => c.X < 64);
        Assert.Contains(site.Changes, c => c.X >= 64);
        var right = Generate(scene, 1);
        var left = Generate(scene, 0);
        Assert.Equal(Assert.Single(left.Stamps), Assert.Single(right.Stamps));
        for (int x = 58; x < 70; x++)
        {
            var main = (x < 64 ? left : right).Layers["main"];
            Assert.Equal(ForestGenerator.Grass, main[ChunkLayout.Index(x % 64, site.Y - 1)]);
            Assert.Equal(ForestGenerator.Empty, main[ChunkLayout.Index(x % 64, site.Y)]);
        }
    }

    [Fact]
    public void DryNotchCanBePreparedWithoutFillingTheSpan()
    {
        var scene = Fixture(209) with
        {
            IntendedArea = new(55, 73, 1),
            Rules = [TestStamps.BridgeRule with { Required = true }]
        };
        var site = Assert.IsType<Site>(Assert.Single(PlacementPlan.For(scene).Results).Site);
        Assert.NotEmpty(site.Changes);
        Assert.All(site.Changes.Where(c => c.X > 55 && c.X < 72), c => Assert.True(c.After < c.Before));
        var left = Generate(scene, 0);
        var right = Generate(scene, 1);
        for (int x = 55; x <= 72; x++)
        {
            var main = (x < 64 ? left : right).Layers["main"];
            Assert.Equal(ForestGenerator.Stone, main[ChunkLayout.Index(x % 64, site.Y)]);
            Assert.Equal(ForestGenerator.Empty, main[ChunkLayout.Index(x % 64, site.Y + 1)]);
        }
    }

    [Fact]
    public void OptionalChanceSpacingAndEdgeRemainIndependent()
    {
        var scene = Fixture(81) with { Rules = [TestStamps.TreeRule] };
        var zero = scene with { Rules = [TestStamps.TreeRule with { Chance = 0 }] };
        var inside = scene with { Rules = [TestStamps.TreeRule with { EdgeMax = 0 }] };
        var trees = Enumerable.Range(-30, 60).SelectMany(i => Generate(scene, i).Stamps)
            .Distinct().OrderBy(p => p.X).ToArray();
        Assert.True(trees.Length > 1);
        for (int i = 1; i < trees.Length; i++)
            Assert.True(trees[i].X - trees[i - 1].X >= TestStamps.TreeRule.SameStampSpacing);
        foreach (int cx in Enumerable.Range(-30, 60))
        {
            Assert.Empty(Generate(zero, cx).Stamps);
            Assert.All(Generate(inside, cx).Stamps, s => Assert.InRange(s.X, 0, 127));
        }
    }

    [Fact]
    public void AdjacentRequiredRulesRespectLargerSpacingAndNegativeBounds()
    {
        var scene = Fixture(81) with
        {
            Rules = [House with { AnyStampSpacing = 200 }, TestStamps.PortalRule with { RepeatPastEdge = 0 }]
        };
        var plan = PlacementPlan.For(scene);
        Assert.NotNull(plan.Results[0].Site);
        Assert.Null(plan.Results[1].Site);
        var negative = Fixture(81) with { IntendedArea = new(-160, -32, 12) };
        var target = Assert.Single(PlacementPlan.For(negative).Results);
        Assert.Equal(-102, target.Anchor);
        if (target.Site != null) Assert.InRange(target.Site.X, -160, -44);
    }
}
