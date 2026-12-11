using System.Text.Json;
using System.Text.Json.Serialization;
using KingdomStack.World;

namespace KingdomStackServer.Api.Publishing;

/// <summary>
/// Loads the saved characters a game's scenes place (step 6, NPCs) from the creator's library, to copy
/// their looks into the world. Missing characters are left out; the builder then warns about them.
/// </summary>
public static class CharacterLibrary
{
    // The definition as the browser sends and reads it (camelCase, no nulls).
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<IReadOnlyDictionary<string, WorldCharacter>> LoadAsync(
        AzureBlobProxyService storage,
        string scopeKey,
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken)
    {
        var loaded = await Task.WhenAll(ids
            .Where(Npcs.IsSavedCharacterId)
            .Distinct(StringComparer.Ordinal)
            .Take(Npcs.MaxCharactersPerWorld)
            .Select(async id => (id, character: await storage.GetUserEditorCharacterAsync(scopeKey, id, cancellationToken))));
        var result = new Dictionary<string, WorldCharacter>(StringComparer.Ordinal);
        foreach (var (id, character) in loaded)
        {
            if (character is null)
            {
                continue;
            }
            var name = string.IsNullOrWhiteSpace(character.Name) ? "Character" : character.Name.Trim();
            result[id] = new WorldCharacter(id, name.Length > 40 ? name[..40] : name, JsonSerializer.SerializeToElement(character.Definition, Json));
        }
        return result;
    }
}
