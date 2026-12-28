using System.Text.Json;

namespace KingdomStackServer.Api;

/// <summary>
/// POST /api/games/{fromId}/move: the destination id and the document as it should be stored there (its embedded id
/// is the destination's), and whether to keep the source (a copy).
/// </summary>
public sealed class MoveGameRequest
{
    public string? ToGameId { get; init; }
    public string? Name { get; init; }
    public JsonElement? Document { get; init; }
    public JsonElement? Game { get; init; }
    public bool? KeepSource { get; init; }
}