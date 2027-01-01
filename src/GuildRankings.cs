using System.Collections.Concurrent;
using MySqlConnector;

namespace Friheim.Api;

/// <summary>
/// Public guild rankings endpoint (growth, 2027-01-01).
/// Presentation + DML; ranking rules live in GuildRankingsCore
/// (BLL). No session: guild name/master/level/member count and
/// castle/MVP/BG aggregates are public in game. SQL is fixed
/// strings; the only interpolated value is the clamped limit.
/// A category whose table is absent in this realm (mvplog in a
/// separate log DB, friheim_guild_score before its migration)
/// answers available=false with an honest note, never invented
/// rows and never a raw DB error.
/// </summary>
public static class GuildRankings
{
    private static readonly ConcurrentDictionary<string,
        (DateTimeOffset At, object Body)> Cache = new();

    public static void Map(WebApplication app, ApiConfig cfg)
    {
        app.MapGet("/api/guilds/rankings", async (HttpContext http) =>
        {
            var categoryRaw = http.Request.Query["category"].ToString();
            if (!GuildRankingsCore.IsKnownCategoryFilter(categoryRaw))
                return Error("guild_invalid_category",
                    Messages.GuildInvalidCategory, 400);
            var category = GuildRankingsCore.FindCategory(categoryRaw);
            var limit = GuildRankingsCore.ClampLimit(
                int.TryParse(http.Request.Query["limit"].ToString(),
                    out var parsed) ? parsed : null);

            var realm = ResolveRealm(cfg,
                http.Request.Query["realm"].ToString());
            if (realm is null)
                return Error("unknown_realm", Messages.UnknownRealm, 400);
            // Configured realm login when present; home/own realm
            // prefers the read-only status login, panel as fallback.
            var url = realm.DatabaseUrl.Length > 0
                ? realm.DatabaseUrl
                : cfg.DatabaseUrl.Length > 0
                    ? cfg.DatabaseUrl : cfg.PanelDatabaseUrl;
            if (url.Length == 0) return Unavailable();

            var cacheKey = GuildRankingsCore.CacheKey(
                realm.Id, category?.Id, limit);
            if (Cache.TryGetValue(cacheKey, out var hit) &&
                DateTimeOffset.UtcNow - hit.At < TimeSpan.FromSeconds(60))
                return Results.Json(hit.Body);

            var wanted = category is null
                ? GuildRankingsCore.Categories
                : new[] { category };
            var categories = new List<object>();
            try
            {
                await using var conn = new MySqlConnection(url);
                await conn.OpenAsync();
                foreach (var cat in wanted)
                    categories.Add(await CategoryJson(conn, cat, limit));
            }
            catch (MySqlException) { return Unavailable(); }

            var body = new
            {
                realm = realm.Id,
                limit,
                generatedAtUnix =
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                categories,
                note = "Cosmetic rankings only: ranks grant no " +
                    "stats, items or currency.",
            };
            Cache[cacheKey] = (DateTimeOffset.UtcNow, body);
            return Results.Json(body);
        }).WithName("GuildRankings").WithSummary(
            "Public guild rankings (WoE, Battlegrounds, MVP, founding) in one realm");
    }

    /// <summary>Global instance: any configured realm. Realm
    /// instance (auth disabled): only its own realm, named by
    /// FRIHEIM_REALM_ID / server name.</summary>
    private static RealmConfig? ResolveRealm(ApiConfig cfg, string? raw)
    {
        if (cfg.AuthEnabled)
            return RealmConfig.Find(GlobalAccount.Realms(cfg), raw);
        var wanted = (raw ?? "").Trim().ToLowerInvariant();
        if (wanted.Length > 0 && wanted != cfg.RealmId) return null;
        return new RealmConfig(cfg.RealmId, cfg.ServerName, "");
    }

    private static async Task<object> CategoryJson(
        MySqlConnection conn, GuildRankingsCore.Category cat, int limit)
    {
        try
        {
            var items = cat.Id switch
            {
                "woe" => await Woe(conn, limit),
                "bg" => await Battlegrounds(conn, limit),
                "mvp" => await Mvp(conn, limit),
                _ => await Founding(conn, limit),
            };
            return new
            {
                id = cat.Id, label = cat.Label, note = cat.Note,
                available = true,
                items = items.Select(ItemJson).ToArray(),
            };
        }
        catch (MySqlException)
        {
            // Missing table/grant in this realm (e.g. mvplog in a
            // separate log DB, BG score table not migrated yet):
            // honest unavailable, other categories still answer.
            return new
            {
                id = cat.Id, label = cat.Label,
                note = cat.Note + " Not available on this realm yet.",
                available = false,
                items = Array.Empty<object>(),
            };
        }
    }

    private static object ItemJson(GuildRankingsCore.GuildItem i) => new
    {
        rank = i.Rank,
        guildId = i.GuildId,
        name = i.Name,
        master = i.Master,
        level = i.Level,
        members = i.Members,
        score = i.Score,
        castles = i.Castles,
        castleIds = i.CastleIds,
        economy = i.Economy,
        defense = i.Defense,
        wins = i.Wins,
        losses = i.Losses,
        distinctMvps = i.DistinctMvps,
        founding = i.Founding,
        badge = i.Badge,
    };

    private const string GuildColumns =
        "g.guild_id, g.name, g.master, g.guild_lv, " +
        "(SELECT COUNT(*) FROM guild_member gm " +
        " WHERE gm.guild_id = g.guild_id) AS members";

    private static GuildRankingsCore.GuildItem Base(
        MySqlDataReader reader, long score) => new(
        0, LongAt(reader, 0), StrAt(reader, 1), StrAt(reader, 2),
        LongAt(reader, 3), LongAt(reader, 4), score);

    private static async Task<GuildRankingsCore.GuildItem[]> Woe(
        MySqlConnection conn, int limit)
    {
        var items = new List<GuildRankingsCore.GuildItem>();
        await using var cmd = new MySqlCommand(
            "SELECT " + GuildColumns + ", COUNT(*) AS castles, " +
            "GROUP_CONCAT(c.castle_id ORDER BY c.castle_id) AS castle_ids, " +
            "SUM(c.economy) AS economy, SUM(c.defense) AS defense " +
            "FROM guild_castle c JOIN guild g ON g.guild_id = c.guild_id " +
            "WHERE c.guild_id > 0 GROUP BY g.guild_id, g.name, g.master, g.guild_lv " +
            "ORDER BY castles DESC, (SUM(c.economy) + SUM(c.defense)) DESC, " +
            "g.guild_lv DESC, g.name ASC LIMIT " + limit, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var castles = LongAt(reader, 5);
            items.Add(Base(reader, castles) with
            {
                Castles = castles,
                CastleIds = StrAt(reader, 6)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(v => long.TryParse(v, out var id) ? id : 0)
                    .Where(id => id > 0).ToArray(),
                Economy = LongAt(reader, 7),
                Defense = LongAt(reader, 8),
            });
        }
        return GuildRankingsCore.AssignRanks(items);
    }

    private static async Task<GuildRankingsCore.GuildItem[]> Battlegrounds(
        MySqlConnection conn, int limit)
    {
        var items = new List<GuildRankingsCore.GuildItem>();
        await using var cmd = new MySqlCommand(
            "SELECT " + GuildColumns + ", s.points, s.wins, s.losses " +
            "FROM friheim_guild_score s " +
            "JOIN guild g ON g.guild_id = s.guild_id " +
            "WHERE s.category = 'bg' " +
            "ORDER BY s.points DESC, s.wins DESC, g.name ASC " +
            "LIMIT " + limit, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            items.Add(Base(reader, LongAt(reader, 5)) with
            {
                Wins = LongAt(reader, 6),
                Losses = LongAt(reader, 7),
            });
        return GuildRankingsCore.AssignRanks(items);
    }

    private static async Task<GuildRankingsCore.GuildItem[]> Mvp(
        MySqlConnection conn, int limit)
    {
        var items = new List<GuildRankingsCore.GuildItem>();
        await using var cmd = new MySqlCommand(
            "SELECT " + GuildColumns + ", COUNT(*) AS kills, " +
            "COUNT(DISTINCT m.monster_id) AS distinct_mvps " +
            "FROM mvplog m JOIN `char` ch ON ch.char_id = m.kill_char_id " +
            "JOIN guild g ON g.guild_id = ch.guild_id " +
            "WHERE ch.guild_id > 0 " +
            "GROUP BY g.guild_id, g.name, g.master, g.guild_lv " +
            "ORDER BY kills DESC, distinct_mvps DESC, g.name ASC " +
            "LIMIT " + limit, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            items.Add(Base(reader, LongAt(reader, 5)) with
            {
                DistinctMvps = LongAt(reader, 6),
            });
        return GuildRankingsCore.AssignRanks(items);
    }

    private static async Task<GuildRankingsCore.GuildItem[]> Founding(
        MySqlConnection conn, int limit)
    {
        var items = new List<GuildRankingsCore.GuildItem>();
        await using var cmd = new MySqlCommand(
            "SELECT " + GuildColumns + " FROM guild g " +
            "ORDER BY g.guild_id ASC LIMIT " + limit, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            // Score is founding order itself (unique), so ranks are
            // 1..N with no ties; badge is cosmetic only.
            items.Add(Base(reader, -LongAt(reader, 0)));
        return GuildRankingsCore.AssignRanks(items)
            .Select(i => GuildRankingsCore.WithFoundingBadge(
                i with { Score = i.Rank }))
            .ToArray();
    }

    private static string StrAt(MySqlDataReader reader, int i) =>
        reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i)) ?? "";

    private static long LongAt(MySqlDataReader reader, int i) =>
        reader.IsDBNull(i) ? 0 : Convert.ToInt64(reader.GetValue(i));

    private static IResult Unavailable() =>
        Error("guild_rankings_unavailable",
            Messages.GuildRankingsUnavailable, 503);

    private static IResult Error(string code, string message, int status) =>
        Results.Json(new ApiError(code, message), statusCode: status);
}
