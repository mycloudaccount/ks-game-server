using System.Text.Json;

namespace KingdomStackServer.Api.Controllers;

internal static class CanonicalSave
{
    internal static CanonicalValidationIssueResponse? Validate(JsonElement payload, string gameId, string? requestName)
    {
        var storedSchema = TryGetNestedString(payload, "document", "schema");
        var storedVersion = TryGetNestedInt(payload, "document", "version");
        var embeddedGameId = TryGetNestedString(payload, "document", "id");
        var embeddedGameName = TryGetNestedString(payload, "document", "name");
        if (!string.Equals(storedSchema, "ks.game", StringComparison.Ordinal))
        {
            return new CanonicalValidationIssueResponse(
                    "document.schema.invalid",
                    "request.document.document.schema must be 'ks.game'.",
                    "document.document.schema");
        }

        if (!storedVersion.HasValue || storedVersion.Value <= 0)
        {
            return new CanonicalValidationIssueResponse(
                    "document.version.invalid",
                    "request.document.document.version must be a positive integer.",
                    "document.document.version");
        }

        if (string.IsNullOrWhiteSpace(embeddedGameId))
        {
            return new CanonicalValidationIssueResponse(
                    "document.id.missing",
                    "request.document.document.id is required.",
                    "document.document.id");
        }

        if (string.IsNullOrWhiteSpace(embeddedGameName))
        {
            return new CanonicalValidationIssueResponse(
                    "document.name.missing",
                    "request.document.document.name is required.",
                    "document.document.name");
        }
        if (embeddedGameId != gameId)
            return new("document.id.mismatch", "request.gameId must match request.document.document.id.",
                "document.document.id", RelatedIds: [gameId, embeddedGameId]);
        if (!string.IsNullOrWhiteSpace(requestName) && requestName != embeddedGameName)
            return new("document.name.mismatch", "request.name must match request.document.document.name when provided.",
                "document.document.name", RelatedIds: [requestName, embeddedGameName]);
        return null;
    }

    internal static string? TryGetNestedString(
        JsonElement element,
        string objectPropertyName,
        string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(objectPropertyName, out var nested)
            || nested.ValueKind != JsonValueKind.Object
            || !nested.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return property.GetString();
    }

    internal static int? TryGetNestedInt(
        JsonElement element,
        string objectPropertyName,
        string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(objectPropertyName, out var nested)
            || nested.ValueKind != JsonValueKind.Object
            || !nested.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.Number
            || !property.TryGetInt32(out var parsed))
        {
            return null;
        }

        return parsed;
    }
}
