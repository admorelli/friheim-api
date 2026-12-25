using System.Text.RegularExpressions;

namespace Friheim.Api;

public static partial class Validation
{
    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex UsernameRegex();

    public static bool ValidUsername(string? u) =>
        u is { Length: >= 4 and <= 23 } && UsernameRegex().IsMatch(u);

    public static bool ValidEmail(string? e)
    {
        if (e is null || e.Length > 254 || e.Any(char.IsWhiteSpace)) return false;
        var parts = e.Split('@');
        return parts.Length == 2 && parts[0].Length > 0 && parts[1].Contains('.');
    }

    public static bool ValidPassword(string? p) =>
        p is { Length: >= 8 and <= 128 };
}
