using System.Text.RegularExpressions;

namespace LegacyExtract;

public sealed record Classified(Kind Kind, string? Scope, string? Id, string? Part, string? Problem = null);

/// <summary>
/// Maps a raw S3 key to what the legacy API stored there. Layout comes from AzureBlobProxyService
/// (prefix/users/{scope}/...) and WorldRegistry (worlds/{published|versions|games}/...).
/// </summary>
public static partial class Keys
{
    public const string SavesRoot = "user-games/games/users/";
    public const string StampsRoot = "game-assets/stacks/users/";
    public const string CharactersRoot = "game-assets/characters/users/";
    public const string WorldsRoot = "worlds/";
    public const string ChunksRoot = "chunks/";
    public static readonly string[] Roots = [SavesRoot, StampsRoot, CharactersRoot, WorldsRoot, ChunksRoot];

    private static readonly string[] StampFiles = ["definition.json", "preview.png"];
    private static readonly string[] CharacterFiles = ["definition.json", "thumbnail.png", "sprites.png", "sprites.json"];

    [GeneratedRegex("[^a-zA-Z0-9._-]+")] private static partial Regex Invalid();
    [GeneratedRegex("^[a-zA-Z0-9._-]+$")] private static partial Regex Plain();

    /// <summary>Same rule the API uses for game, stamp and character IDs.</summary>
    public static string NormalizeId(string id) => Invalid().Replace(id.Trim(), "-").Trim('-');

    public static bool IsScope(string scope) => scope.Length > 0 && Plain().IsMatch(scope);

    public static bool IsVersionHash(string value) => value.Length == 16 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static Classified Classify(string key)
    {
        if (key.Contains('\\') || key.StartsWith('/') || key.EndsWith('/') || key.Contains("//")
            || key.Split('/').Any(s => s is "." or ".."))
            return Bad("key.ambiguous");

        if (key.StartsWith(SavesRoot, StringComparison.Ordinal)) return UserTree(key, SavesRoot, "saves");
        if (key.StartsWith(StampsRoot, StringComparison.Ordinal)) return Parts(key, StampsRoot, "stack-stamps", StampFiles, Kind.StampPart);
        if (key.StartsWith(CharactersRoot, StringComparison.Ordinal)) return Parts(key, CharactersRoot, "characters", CharacterFiles, Kind.CharacterPart);
        if (key.StartsWith(WorldsRoot, StringComparison.Ordinal)) return World(key);
        if (key.StartsWith(ChunksRoot, StringComparison.Ordinal)) return Chunk(key);
        return Bad("key.unknownRoot");
    }

    private static Classified Bad(string problem) => new(Kind.Unknown, null, null, null, problem);

    // user-games/games/users/{scope}/saves/{rel}
    private static Classified UserTree(string key, string root, string leaf)
    {
        var parts = key[root.Length..].Split('/');
        if (parts.Length < 3 || parts[1] != leaf || !IsScope(parts[0])) return Bad("key.unknownLayout");
        var rel = string.Join('/', parts[2..]);
        if (parts.Length == 3 && rel.EndsWith(".json", StringComparison.Ordinal) && rel.Length > 5)
            return new(Kind.Save, parts[0], rel[..^5], null);
        return new(Kind.Upload, parts[0], rel, null);
    }

    // {root}{scope}/{leaf}/{id}/{file}
    private static Classified Parts(string key, string root, string leaf, string[] files, Kind kind)
    {
        var parts = key[root.Length..].Split('/');
        if (parts.Length != 4 || parts[1] != leaf || !IsScope(parts[0]) || parts[2].Length == 0) return Bad("key.unknownLayout");
        return files.Contains(parts[3]) ? new(kind, parts[0], parts[2], parts[3]) : Bad("key.unknownFile");
    }

    private static Classified World(string key)
    {
        var parts = key[WorldsRoot.Length..].Split('/');
        if (parts is ["published", var head] && head.EndsWith(".json", StringComparison.Ordinal) && head.Length > 5)
            return new(Kind.WorldHead, null, head[..^5], null);
        if (parts is ["versions", var version] && version.EndsWith(".json", StringComparison.Ordinal) && version.Length > 5)
            return IsVersionHash(version[..^5]) ? new(Kind.WorldVersion, null, version[..^5], null) : Bad("key.badVersionName");
        if (parts is ["games", var owner, var game] && IsScope(owner) && game.EndsWith(".json", StringComparison.Ordinal) && game.Length > 5)
            return new(Kind.WorldLink, owner, game[..^5], null);
        return Bad("key.unknownLayout");
    }

    // chunks/{version}/{scene}/{cx}.json
    private static Classified Chunk(string key)
    {
        var parts = key[ChunksRoot.Length..].Split('/');
        if (parts.Length == 3 && IsVersionHash(parts[0]) && parts[1].Length > 0
            && parts[2].EndsWith(".json", StringComparison.Ordinal) && int.TryParse(parts[2][..^5], out _))
            return new(Kind.Chunk, null, parts[0], $"{parts[1]}/{parts[2]}");
        return Bad("key.unknownLayout");
    }
}
