using System.Security.Cryptography;
using System.Text;

namespace KingdomStack.World;

/// <summary>
/// The inputs that fully decide a world's terrain (architecture D2). Chunks are a pure function of
/// these plus the chunk coordinate, so <see cref="VersionHash"/> goes into chunk URLs: changing any
/// input gives new URLs, and a cached chunk is never stale.
/// </summary>
public sealed record WorldDefinition(
    string Id,
    string Name,
    int Seed,
    string Biome,
    string GeneratorVersion,
    string ManifestVersion)
{
    /// <summary>First 16 hex characters of SHA-256 over the inputs, one per line.</summary>
    public string VersionHash
    {
        get
        {
            var canonical = string.Join('\n', Id, Seed.ToString(System.Globalization.CultureInfo.InvariantCulture), Biome, GeneratorVersion, ManifestVersion);
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
            return Convert.ToHexStringLower(digest)[..16];
        }
    }
}

/// <summary>Worlds the server knows about. A world registry (architecture section 4) replaces this later.</summary>
public static class Worlds
{
    /// <summary>The experiment world. Seed 1337 matches the phone-rendering test page's local terrain.</summary>
    public static readonly WorldDefinition ForgottenKingdom = new(
        Id: "forgotten-kingdom",
        Name: "Forgotten Kingdom",
        Seed: 1337,
        Biome: "forest",
        GeneratorVersion: ForestGenerator.Version,
        ManifestVersion: "experiment-1");

    public static IReadOnlyList<WorldDefinition> All { get; } = [ForgottenKingdom];

    public static WorldDefinition? FindById(string id) =>
        All.FirstOrDefault(world => string.Equals(world.Id, id, StringComparison.Ordinal));

    public static WorldDefinition? FindByVersionHash(string hash) =>
        All.FirstOrDefault(world => string.Equals(world.VersionHash, hash, StringComparison.Ordinal));
}
