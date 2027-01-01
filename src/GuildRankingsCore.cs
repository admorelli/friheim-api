namespace Friheim.Api;

/// <summary>
/// Public guild rankings (growth, 2027-01-01): WoE, Battlegrounds,
/// MVP and founding guilds, per realm, cosmetic only — ranks grant
/// no stats, items or currency, ever (free, no pay-to-win).
///
/// Data honesty, per category:
/// - WoE: existing rAthena tables (guild_castle holdings joined to
///   guild). Castle ids only; castle names are game data shown in
///   game, never shipped here.
/// - MVP: existing mvplog kills attributed through the killer
///   character's current guild. mvplog lives in the log database in
///   some deployments; when the table is absent here the category
///   reports available=false instead of inventing kills.
/// - Battlegrounds: rAthena keeps no per-guild BG score, so this
///   branch adds one minimal table (db/guild-rankings.sql,
///   friheim_guild_score) for the game server to write; until it
///   exists/is populated the category is honestly unavailable/empty.
/// - Founding: guild has no creation-date column, so founding
///   order is guild_id order (auto-increment) and the response says
///   so. The first guilds carry a cosmetic founding badge.
///
/// Only public guild facts are exposed (name, master name, level,
/// member count): never guild messages, emblem blobs, storage,
/// member lists or account data.
///
/// Layers: this file is the BLL (pure parsing/ranking, unit
/// tested); GuildRankings.cs is Presentation + DML.
/// </summary>
public static class GuildRankingsCore
{
    public sealed record Category(string Id, string Label, string Note);

    public static readonly Category[] Categories =
    {
        new("woe", "War of Emperium",
            "Castles currently held; ties ordered by castle economy + defense."),
        new("bg", "Battlegrounds",
            "Guild Battlegrounds points recorded by the game server."),
        new("mvp", "MVP kills",
            "MVP kills by current guild members (mvplog)."),
        new("founding", "Founding guilds",
            "Founding order by guild id; creation dates are not recorded. Cosmetic badge only."),
    };

    /// <summary>First N guilds carry the cosmetic founding badge.</summary>
    public const int FoundingBadgeCount = 10;

    public static Category? FindCategory(string? raw)
    {
        var id = (raw ?? "").Trim().ToLowerInvariant();
        if (id.Length == 0) return null;
        return Categories.FirstOrDefault(c => c.Id == id);
    }

    public static bool IsKnownCategoryFilter(string? raw) =>
        string.IsNullOrWhiteSpace(raw) || FindCategory(raw) is not null;

    public static int ClampLimit(int? limit) =>
        Math.Clamp(limit ?? 20, 1, 50);

    /// <summary>Realm id of this instance (explicit env wins, else
    /// derive from "Midgard Swift" -&gt; "swift", else home).</summary>
    public static string NormalizeRealmId(
        string? configured, string? serverName)
    {
        var id = (configured ?? "").Trim().ToLowerInvariant();
        if (id.Length is >= 2 and <= 32 &&
            id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            return id;
        var name = (serverName ?? "").Trim().ToLowerInvariant();
        foreach (var known in new[] { "pure", "swift", "storm" })
            if (name.EndsWith(known, StringComparison.Ordinal))
                return known;
        return RealmConfig.HomeRealmId;
    }

    public sealed record GuildItem(
        int Rank, long GuildId, string Name, string Master,
        long Level, long Members, long Score,
        long? Castles = null, long[]? CastleIds = null,
        long? Economy = null, long? Defense = null,
        long? Wins = null, long? Losses = null,
        long? DistinctMvps = null, bool Founding = false,
        string? Badge = null);

    /// <summary>Competition ranking ("1224") over rows already
    /// ordered by the category SQL: equal scores share a rank, the
    /// next rank skips. Secondary ordering never splits a tie.</summary>
    public static GuildItem[] AssignRanks(IReadOnlyList<GuildItem> ordered)
    {
        var ranked = new GuildItem[ordered.Count];
        for (var i = 0; i < ordered.Count; i++)
        {
            var rank = i > 0 && ordered[i].Score == ordered[i - 1].Score
                ? ranked[i - 1].Rank
                : i + 1;
            ranked[i] = ordered[i] with { Rank = rank };
        }
        return ranked;
    }

    /// <summary>Cosmetic founding badge for the earliest guilds.
    /// Rank here is founding order (1 = first guild created).</summary>
    public static GuildItem WithFoundingBadge(GuildItem item) =>
        item.Rank <= FoundingBadgeCount
            ? item with { Founding = true, Badge = "Founding guild" }
            : item with { Founding = false, Badge = null };

    public static string CacheKey(
        string realmId, string? category, int limit) =>
        string.Join('|', realmId, category ?? "all", limit);
}
