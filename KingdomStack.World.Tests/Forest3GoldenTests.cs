using KingdomStack.World;
namespace KingdomStack.World.Tests;
/// <summary>
/// Golden chunks for forest-3, captured before forest-4 (waterfall pools), so worlds published on
/// forest-3 keep generating exactly the same chunks.
/// </summary>
public class Forest3GoldenTests
{
    private static readonly WorldDefinition World = Worlds.ForgottenKingdom with
    {
        GeneratorVersion = "forest-3",
        Scenes = Worlds.ForgottenKingdom.Scenes.Select(scene => scene with { Decorations = null }).ToList(),
    };

    [Theory]
    [InlineData("overworld", 0, "a3cf3e2a2dc39c144191bda81fbf64a3f763452f636fb8ca9af861a0da8a4ef7")]
    [InlineData("overworld", -3, "2a18ea2e03ca1815e4eaf1ef13b4e137f4fffb2ee76a84e13425d7d0dccc820e")]
    [InlineData("overworld", 5, "a203e469441a57cf05332bd38a3bea67225d16284e1f28e999a4c271f9aaa148")]
    [InlineData("valley", 0, "af1b82a3dc019c0800a948cbeca45e2d200b353aeb6bd61f415f2e43f7c08094")]
    public void Forest_3_chunks_do_not_change(string scene, int cx, string expectedHash)
    {
        Assert.Equal(expectedHash, SceneGenerator.Generate(World, World.FindScene(scene)!, cx).Hash);
    }
}
