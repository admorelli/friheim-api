using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Friheim.Api;

/// <summary>
/// Pure Discord-bridge rules (Allan, 2026-12-27), kept free of
/// ASP.NET so they are unit-tested directly: webhook URL shape,
/// bearer check, realm/character validation, mention-proof text
/// cleaning and the exact webhook payloads. The HTTP endpoints and
/// sending live in DiscordBridge.cs.
/// </summary>
public static class DiscordBridgeCore
{
    /// <summary>
    /// A webhook URL is a credential: accept only the real Discord
    /// shape over HTTPS, nothing else, so this can never be pointed
    /// at an internal service by a bad environment value.
    /// </summary>
    public static bool IsValidWebhookUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0)
            return false;
        if (uri.Host is not ("discord.com" or "discordapp.com"))
            return false;
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 4
            && parts[0] == "api" && parts[1] == "webhooks"
            && parts[2].All(char.IsAsciiDigit) && parts[2].Length >= 17
            && parts[3].Length >= 20
            && parts[3].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }

    public static bool BearerOk(string header, string secret)
    {
        if (secret.Length < 16
            || !header.StartsWith("Bearer ", StringComparison.Ordinal))
            return false;
        var presented = SHA256.HashData(
            Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim()));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        return CryptographicOperations.FixedTimeEquals(presented, expected);
    }

    /// <summary>Realm id to display label; null for anything unknown.</summary>
    public static string? RealmLabel(string? realm) =>
        realm?.Trim().ToLowerInvariant() switch
        {
            null or "" => "Friheim",
            "pure" => "Midgard Pure",
            "swift" => "Swift",
            "storm" => "Storm",
            _ => null,
        };

    public static bool ValidCharacter(string character) =>
        character.Length is >= 1 and <= 32
        && character.All(c => char.IsLetterOrDigit(c) || c is ' ' or '_' or '-');

    /// <summary>
    /// Strip control characters, neutralise mention syntax and cap
    /// the length. allowed_mentions=none in the payload is the real
    /// guard; this keeps the rendered text honest too.
    /// </summary>
    public static string Clean(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var cleaned = new string(text
            .Where(c => c == '\n' || !char.IsControl(c)).ToArray()).Trim();
        cleaned = Regex.Replace(cleaned, @"@(?=everyone|here\b)", "@\u200b",
            RegexOptions.IgnoreCase);
        cleaned = cleaned.Replace("<@", "<\u200b@").Replace("<#", "<\u200b#");
        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength].TrimEnd();
    }

    public static string AnnouncementPayload(string title, string body, string realm) =>
        Payload(new JsonObject
        {
            ["embeds"] = new JsonArray(new JsonObject
            {
                ["title"] = Clean(title, 256),
                ["description"] = Clean(body, 4096),
                ["color"] = 0x2E7D6B,
                ["footer"] = new JsonObject { ["text"] = realm },
            }),
        });

    public static string RequestPayload(string character, string realm, string message) =>
        Payload(new JsonObject
        {
            ["embeds"] = new JsonArray(new JsonObject
            {
                ["title"] = "Player request",
                ["description"] = Clean(message, 4096),
                ["color"] = 0xC9A227,
                ["fields"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = "Character", ["value"] = Clean(character, 32),
                        ["inline"] = true,
                    },
                    new JsonObject
                    {
                        ["name"] = "Realm", ["value"] = realm, ["inline"] = true,
                    }),
            }),
        });

    public static string ChatPayload(string character, string realm, string message) =>
        Payload(new JsonObject
        {
            ["content"] = Clean($"**[{realm}] {character}:** {message}", 2000),
        });

    private static string Payload(JsonObject body)
    {
        body["username"] = "Friheim";
        // Nobody gets pinged through the bridge, whatever the text says.
        body["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() };
        return body.ToJsonString();
    }
}
