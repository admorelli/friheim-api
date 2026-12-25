using System.Text.Json;
using System.Text.RegularExpressions;

namespace Friheim.Api;

/// <summary>
/// One game realm reachable from the global account (Allan,
/// 2026-12-25): a single Friheim account signs in once, then picks a
/// realm before a game ticket is issued. Characters, items and zeny
/// stay isolated in each realm's own database; only identity is
/// global. The home realm ("pure") lives in the global account
/// database itself and needs no connection string; every other realm
/// carries its own least-privilege database login, supplied through
/// the environment only (FRIHEIM_REALMS_JSON), never committed.
/// </summary>
public sealed record RealmConfig(string Id, string Name, string DatabaseUrl)
{
    public const string HomeRealmId = "pure";

    private static readonly Regex IdPattern =
        new("^[a-z0-9][a-z0-9-]{1,31}$", RegexOptions.Compiled);

    public bool IsHome => Id == HomeRealmId;

    /// <summary>Parse FRIHEIM_REALMS_JSON: a JSON array of
    /// {"id","name","databaseUrl"} for the non-home realms. Invalid
    /// entries are dropped, never guessed; the home realm is always
    /// present even when the variable is unset.</summary>
    public static RealmConfig[] Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<RealmConfig>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return Array.Empty<RealmConfig>();
            var realms = new List<RealmConfig>();
            var seen = new HashSet<string> { HomeRealmId };
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var id = Get(item, "id").Trim().ToLowerInvariant();
                var name = Get(item, "name").Trim();
                var url = Get(item, "databaseUrl").Trim();
                if (!IdPattern.IsMatch(id) || name.Length is 0 or > 64 ||
                    url.Length == 0 || !seen.Add(id))
                    continue;
                realms.Add(new RealmConfig(id, name, url));
            }
            return realms.ToArray();
        }
        catch (JsonException)
        {
            return Array.Empty<RealmConfig>();
        }
    }

    /// <summary>Home realm first, then the configured realms in
    /// configuration order.</summary>
    public static RealmConfig[] All(string homeName, RealmConfig[] configured) =>
        new[] { new RealmConfig(HomeRealmId, homeName, "") }
            .Concat(configured.Where(r => !r.IsHome))
            .ToArray();

    public static RealmConfig? Find(RealmConfig[] realms, string? id)
    {
        var wanted = (id ?? HomeRealmId).Trim().ToLowerInvariant();
        if (wanted.Length == 0) wanted = HomeRealmId;
        return realms.FirstOrDefault(r => r.Id == wanted);
    }

    private static string Get(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}
