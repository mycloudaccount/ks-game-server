using System.Text.Json;
using KingdomStack.World;
using KingdomStackServer.Api.Storage;

namespace KingdomStackServer.Api.Publishing;

/// <summary>
/// Loads the stack stamps a game's generation rules use from the creator's library (Phase 4d). Missing
/// stamps are left out; the settings parser then tells the creator which rule needs fixing.
/// </summary>
public static class StackStampLibrary
{
    public static async Task<IReadOnlyDictionary<string, StackStampSource>> LoadAsync(
        AzureBlobProxyService storage,
        string scopeKey,
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken)
    {
        var loaded = await Task.WhenAll(ids
            .Where(LibraryStamps.IsStackStampId)
            .Distinct(StringComparer.Ordinal)
            .Take(SceneGenerationSettings.MaxRules * 4)
            .Select(async id => (id, stamp: await storage.GetUserStackStampAsync(scopeKey, id, cancellationToken))));

        var result = new Dictionary<string, StackStampSource>(StringComparer.Ordinal);
        foreach (var (id, stamp) in loaded)
        {
            if (stamp?.Definition is not { } definition)
            {
                continue;
            }
            result[id] = ToSource(id, stamp.Name, definition);
        }
        return result;
    }

    /// <summary>The placement input a saved stamp contributes. Shared by the legacy loader and the #155 catalog writer.</summary>
    internal static StackStampSource ToSource(string id, string? name, StackStampDefinitionDto definition)
    {
        var tiles = (definition.Entries ?? [])
            .Where(entry => string.Equals(entry.EntityType, "tile", StringComparison.Ordinal))
            .Select(entry => new StackStampTile(entry.Dx, entry.Dy, TileId(entry.Payload)))
            .ToList();
        return new StackStampSource(id, string.IsNullOrWhiteSpace(name) ? id : name, tiles);
    }

    private static string? TileId(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("tileId", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
