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

    // Registration-only rules (Allan, 2026-12-25). login.email is
    // varchar(39), so a longer address would silently truncate in
    // MyISAM; refuse it instead. Passwords for new accounts are
    // 10+ and may not be the username or an obvious common choice.
    public static bool ValidRegisterEmail(string? e) =>
        e is { Length: <= 39 } && ValidEmail(e);

    private static readonly string[] CommonPasswords =
    [
        "password123", "1234567890", "qwerty1234", "ragnarok123",
        "friheim123", "letmein123", "admin12345",
    ];

    public static bool ValidRegisterPassword(string? p, string username) =>
        p is { Length: >= 10 and <= 128 } &&
        !p.Equals(username, StringComparison.OrdinalIgnoreCase) &&
        !CommonPasswords.Contains(p.ToLowerInvariant());

    private static readonly string[] ReservedUsernames =
    [
        "admin", "administrator", "friheim", "gm", "gamemaster",
        "system", "support", "moderator", "staff", "root", "server",
    ];

    public static bool ReservedUsername(string username) =>
        ReservedUsernames.Contains(username.ToLowerInvariant());
}
