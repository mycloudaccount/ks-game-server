using System.Security.Cryptography;
using System.Text.Json;

namespace KingdomStack.World;

/// <summary>
/// A published world (architecture D14): a set of scenes plus the versions that decide their terrain.
/// Chunks are a pure function of the definition and the chunk coordinate (D2), so
/// <see cref="VersionHash"/> goes into chunk URLs: changing anything gives new URLs, and a cached chunk
/// is never stale.
/// </summary>
public sealed record WorldDefinition(
    string Id,
    string Name,
    string GeneratorVersion,
    string ManifestVersion,
    string StartingScene,
    IReadOnlyList<SceneDefinition> Scenes,
    // The looks of the characters the scenes' NPCs use (step 6). Left out when there are none.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<WorldCharacter>? Characters = null,
    // #169 effects v1, built by the server from game.effects (Specter's canonical text, verbatim). Left out when nothing can play.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    PublishedEffectsText? Effects = null,
    // #166 Story Screens, built by the server from the save's used screens and pinned media. Left out when none are used.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    StoryScreens? StoryScreens = null,
    // #155: SHA-256 of this world's published-assets payload (pictures and sounds pinned by hash). Always last; left out
    // when the world publishes no assets, so existing worlds keep their exact bytes and version hash.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? AssetsHash = null)
{
    private static readonly JsonSerializerOptions CanonicalJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// First 16 hex characters of SHA-256 over the definition as JSON. System.Text.Json writes record
    /// properties in declaration order and lists in order, so the same definition always gives the
    /// same bytes.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string VersionHash => CanonicalDigest()[..16];

    internal string CanonicalDigest() =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this, CanonicalJson)));

    public SceneDefinition? FindScene(string sceneId) =>
        Scenes.FirstOrDefault(scene => string.Equals(scene.Id, sceneId, StringComparison.Ordinal));
}

/// <summary>
/// One area of a world, like an overworld (D14). Endless horizontally with a fixed height (D15).
/// </summary>
public sealed record SceneDefinition(
    string Id,
    string Name,
    int Seed,
    string Biome,
    IntendedArea? IntendedArea,
    IReadOnlyList<StampRule> Rules,
    IReadOnlyList<HandPlacedStamp> HandPlaced,
    // Left out of the JSON when there are no edits, so worlds without edits keep their version hash.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    SceneEdits? Edits = null,
    // Phase 4d: Studio stack stamps the rules place. Left out when there are none, like Edits.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<LibraryStamp>? Stamps = null,
    // Where players appear. Left out when not set: column 8, on the highest Main-layer ground.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    PlayerStart? Start = null,
    // Decorations scattered along the ground (grass, shrubs, trees). Left out when there are none.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<DecorationRule>? Decorations = null,
    // Characters placed in Studio, standing in the scene (step 6). Left out when there are none.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<PlacedNpc>? Npcs = null,
    // Enemies placed in Studio (catalog IDs like "enemy-imp"). Left out when there are none.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<PlacedEnemy>? Enemies = null,
    // Milestone flags: where players come back after being defeated, once they've reached one. Left out when there are none.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<PlayerStart>? Checkpoints = null,
    // Scene links (#92): named arrival points other scenes' exits lead to. Left out when there are none.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<ArrivalPoint>? Arrivals = null,
    // Scene links (#92): invisible exit thresholds, each leading to a scene's arrival point. Left out when there are none.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<SceneExit>? Exits = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? PlacementVersion = null,
    // #166: milestone flags with a stable id (attached to a story screen, or the final one), so Explorer can map a reached
    // flag to its id. Left out when there are none; checkpoints stay as they are for respawn.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    [property: System.Text.Json.Serialization.JsonConverter(typeof(MilestonesJson))]
    IReadOnlyList<MilestoneFlag>? Milestones = null);
/// <summary>#169: a world's published effects v1 as its exact canonical text (ASCII; written raw so the version hash covers those bytes).</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(PublishedEffectsJson))]
public sealed record PublishedEffectsText(string Text);

/// <summary>#166: the Story Screens a world publishes: the used screens, the opening, and every marker attachment.
/// Written as exactly Patches' canonical text (StoryScreensText), so the version bytes match the shared reference.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(StoryScreensJson))]
public sealed record StoryScreens(
    IReadOnlyList<StoryScreen> Screens,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    StoryOpening? Opening,
    IReadOnlyList<StoryAttachment> Attachments);
/// <summary>A published screen. Text is plain (Explorer renders it as text). The image is the exact pinned variant for this use.</summary>
public sealed record StoryScreen(
    string Id,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Title,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Blurb,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    StoryImage? Image,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Music,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Cue,
    string Transition);
public sealed record StoryImage(string Library, string Id, string Variant);
public sealed record StoryOpening(string Screen, string Play);
/// <summary>A trigger by stable identity: kind start (scene), arrival, exit or milestone (scene and marker id).</summary>
public sealed record StoryTrigger(
    string Kind,
    string Scene,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Id);
public sealed record StoryAttachment(StoryTrigger Trigger, string Screen, string Play);
/// <summary>A milestone flag with a stable id at column X; Completes marks the world's one final milestone.</summary>
public sealed record MilestoneFlag(
    string Id,
    int X,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    bool? Completes);
/// <summary>A named place in a scene where a scene link arrives: column X, dropping from row Y (or the top).</summary>
public sealed record ArrivalPoint(string Id, string Name, int X, int? Y);
/// <summary>Where a scene link leads: a scene and one of its arrival points, by ID.</summary>
public sealed record SceneLink(string Scene, string Arrival);
/// <summary>An invisible threshold at column X; crossing it travels to To (null: no destination chosen yet).</summary>
public sealed record SceneExit(string Id, int X, SceneLink? To);

/// <summary>
/// Where players appear in a scene: world column X, dropping from row Y (or from the top of the scene)
/// onto the first solid Main-layer tile below it.
/// </summary>
public sealed record PlayerStart(int X, int? Y);

/// <summary>
/// The part of a scene the creator intends players to stay in (D15). Global tile x from StartX
/// (inclusive) to EndX (exclusive). Past either side the edge value rises from 0 to 1 over FadeWidth
/// tiles. Scenes without one are fully open.
/// </summary>
public sealed record IntendedArea(int StartX, int EndX, int FadeWidth);

/// <summary>A stamp placed by hand in the Scene Editor (pass 3): exact position, no rules.</summary>
public sealed record HandPlacedStamp(string Stamp, int X);

/// <summary>Worlds the server knows about. A world registry (architecture section 4) replaces this later.</summary>
public static class Worlds
{
    /// <summary>
    /// The experiment world. The overworld uses seed 1337, which matches the phone-rendering page's
    /// local terrain; the valley tests an intended area with soft edges and a reappearing portal.
    /// </summary>
    public static readonly WorldDefinition ForgottenKingdom = new(
        Id: "forgotten-kingdom",
        Name: "Forgotten Kingdom",
        GeneratorVersion: SceneGenerator.Version,
        ManifestVersion: "experiment-1",
        StartingScene: "overworld",
        Scenes:
        [
            new SceneDefinition(
                Id: "overworld",
                Name: "Overworld",
                Seed: 1337,
                Biome: "forest",
                IntendedArea: null,
                Rules: [TestStamps.BridgeRule, TestStamps.TreeRule],
                HandPlaced: [],
                Decorations: BuiltInDecorations.Defaults),
            new SceneDefinition(
                Id: "valley",
                Name: "Misty Valley",
                Seed: 2024,
                Biome: "forest",
                // 8 chunks wide around the start; fog fully in 4 chunks past either side.
                IntendedArea: new IntendedArea(StartX: -4 * ChunkLayout.Width, EndX: 4 * ChunkLayout.Width, FadeWidth: 4 * ChunkLayout.Width),
                Rules: [TestStamps.BridgeRule, TestStamps.TreeRule, TestStamps.PortalRule],
                HandPlaced: [new HandPlacedStamp(TestStamps.TreeId, 40)],
                Decorations: BuiltInDecorations.Defaults),
        ]);

    public static IReadOnlyList<WorldDefinition> All { get; } = [ForgottenKingdom];

    public static WorldDefinition? FindById(string id) =>
        All.FirstOrDefault(world => string.Equals(world.Id, id, StringComparison.Ordinal));

    public static WorldDefinition? FindByVersionHash(string hash) =>
        All.FirstOrDefault(world => string.Equals(world.VersionHash, hash, StringComparison.Ordinal));
}
