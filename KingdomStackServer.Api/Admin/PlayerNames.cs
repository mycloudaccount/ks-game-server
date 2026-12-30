using System.Text.RegularExpressions;

namespace KingdomStackServer.Api.Admin;

// Only a product reservation may supply a public label. Never derive one from identity claims.
public interface IPlayerNames
{
    Task<string?> ReservedNameAsync(string subject, CancellationToken ct);
}

public static partial class PlayerNames
{
    public const string Fallback = "Player";

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]{2,19}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Valid();

    public static string? Normalize(string? input)
    {
        if (input is null || !Valid().IsMatch(input)) return null;
        var key = input.ToLowerInvariant();
        return key is "player" or "admin" or "moderator" or "support" or "system" ? null : key;
    }

    public static string Label(string? reserved) => Normalize(reserved) is null ? Fallback : reserved!;
}
