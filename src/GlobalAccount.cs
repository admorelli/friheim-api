using System.Security.Cryptography;
using MySqlConnector;

namespace Friheim.Api;

/// <summary>
/// Global Friheim account (Allan, 2026-12-25): one sign-in for the
/// launcher, site and panel; the player picks a realm (Pure, Swift,
/// Storm) before a game ticket is issued. Identity, Argon2id hash,
/// panel sessions and SSO identities live once, in the global
/// account database (the home/Pure realm database). Each other
/// realm keeps its own database with its own characters and economy;
/// entering one provisions a shadow login row there (empty
/// user_pass, no password hash — ticket-only, like every player
/// login) linked from friheim_realm_account. A ticket is minted in
/// the selected realm's database only, bound to that realm's account
/// id, so it can never be consumed by another realm's login-server.
/// SSO stays global: identities point at the global account id and
/// realm entry works the same with or without a password.
/// </summary>
public static class GlobalAccount
{
    public sealed class RealmConflictException : Exception { }

    private const string MappingTableDdl =
        "CREATE TABLE IF NOT EXISTS friheim_realm_account (" +
        " global_account_id BIGINT NOT NULL," +
        " realm VARCHAR(32) NOT NULL," +
        " realm_account_id BIGINT NOT NULL," +
        " created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP," +
        " PRIMARY KEY (global_account_id, realm)," +
        " UNIQUE KEY uq_realm_account (realm, realm_account_id)" +
        ") ENGINE=InnoDB";

    /// <summary>Realm APIs are status/news only: sign-in moved to the
    /// global account API, so per-realm credentials can never drift
    /// apart again. Answer honestly instead of a bare 404.</summary>
    public static void MapAuthDisabled(WebApplication app)
    {
        IResult Disabled() => Results.Json(
            new ApiError("use_global_account", Messages.UseGlobalAccount),
            statusCode: StatusCodes.Status410Gone);
        app.MapMethods("/api/register", new[] { "GET", "POST" }, Disabled);
        app.MapMethods("/api/register/{**path}", new[] { "GET", "POST" }, Disabled);
        app.MapMethods("/api/auth/{**path}", new[] { "GET", "POST" }, Disabled);
        app.MapMethods("/api/me", new[] { "GET", "POST" }, Disabled);
        app.MapMethods("/api/me/{**path}", new[] { "GET", "POST" }, Disabled);
        app.MapMethods("/api/ah/{**path}", new[] { "GET", "POST" }, Disabled);
    }

    public static RealmConfig[] Realms(ApiConfig cfg) =>
        RealmConfig.All(cfg.ServerName, cfg.Realms);

    /// <summary>Resolve (provisioning on first entry) the account id
    /// this global account owns inside one realm. Throws
    /// RealmConflictException when the username already exists in
    /// that realm without a mapping: never hijack or merge it.</summary>
    public static async Task<(long RealmAccountId, bool Provisioned)> ResolveRealmAccount(
        ApiConfig cfg, long globalAccountId, RealmConfig realm)
    {
        if (realm.IsHome) return (globalAccountId, true);

        await using var global = new MySqlConnection(cfg.PanelDatabaseUrl);
        await global.OpenAsync();
        await Exec(global, MappingTableDdl);
        var mapped = await Scalar(global,
            "SELECT realm_account_id FROM friheim_realm_account " +
            "WHERE global_account_id = @g AND realm = @r",
            ("@g", globalAccountId), ("@r", realm.Id));
        if (mapped is not null) return (Convert.ToInt64(mapped), true);

        string userid, email, sex;
        long groupId, slots, state;
        await using (var cmd = new MySqlCommand(
            "SELECT userid, email, sex, group_id, character_slots, state " +
            "FROM login WHERE account_id = @id", global))
        {
            cmd.Parameters.AddWithValue("@id", globalAccountId);
            await using var reader = await cmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) throw new RealmConflictException();
            userid = reader.GetString(0);
            email = reader.IsDBNull(1) ? "" : reader.GetString(1);
            sex = reader.IsDBNull(2) ? "M" : reader.GetString(2);
            groupId = reader.GetInt64(3);
            slots = reader.GetInt64(4);
            state = reader.GetInt64(5);
        }
        if (state != 0) throw new RealmConflictException();

        await using var realmConn = new MySqlConnection(realm.DatabaseUrl);
        await realmConn.OpenAsync();
        var existing = await Scalar(realmConn,
            "SELECT account_id FROM login WHERE userid = @u", ("@u", userid));
        if (existing is not null) throw new RealmConflictException();

        // Shadow account: no password, no hash. The realm login-server
        // is ticket-only, so this row can only ever enter with a
        // ticket minted here after global sign-in.
        await Exec(realmConn,
            "INSERT INTO login (userid, user_pass, sex, email, group_id, character_slots) " +
            "VALUES (@u, '', @sex, @email, @group, @slots)",
            ("@u", userid), ("@sex", sex is "M" or "F" ? sex : "M"),
            ("@email", email), ("@group", groupId), ("@slots", slots));
        var realmAccountId = Convert.ToInt64(
            await Scalar(realmConn, "SELECT LAST_INSERT_ID()"));
        await Exec(global,
            "INSERT INTO friheim_realm_account (global_account_id, realm, realm_account_id) " +
            "VALUES (@g, @r, @a) ON DUPLICATE KEY UPDATE realm_account_id = realm_account_id",
            ("@g", globalAccountId), ("@r", realm.Id), ("@a", realmAccountId));
        var winner = await Scalar(global,
            "SELECT realm_account_id FROM friheim_realm_account " +
            "WHERE global_account_id = @g AND realm = @r",
            ("@g", globalAccountId), ("@r", realm.Id));
        return (Convert.ToInt64(winner), true);
    }

    /// <summary>The account id this global account owns inside
    /// one realm, or null when it has never entered that realm.
    /// Read-only: unlike ResolveRealmAccount this never
    /// provisions, so panel views (characters, Auction House)
    /// can say "not entered yet" instead of creating accounts
    /// as a side effect of browsing.</summary>
    public static async Task<long?> TryRealmAccountId(
        ApiConfig cfg, long globalAccountId, RealmConfig realm)
    {
        if (realm.IsHome) return globalAccountId;
        await using var global = new MySqlConnection(cfg.PanelDatabaseUrl);
        await global.OpenAsync();
        await Exec(global, MappingTableDdl);
        var mapped = await Scalar(global,
            "SELECT realm_account_id FROM friheim_realm_account " +
            "WHERE global_account_id = @g AND realm = @r",
            ("@g", globalAccountId), ("@r", realm.Id));
        return mapped is null ? null : Convert.ToInt64(mapped);
    }

    /// <summary>Mint the two-minute single-use ticket inside the
    /// selected realm's database only.</summary>
    public static async Task<(string Ticket, DateTime Expires)> MintTicket(
        ApiConfig cfg, long globalAccountId, RealmConfig realm,
        string sessionTokenHash, string ip)
    {
        var (realmAccountId, _) =
            await ResolveRealmAccount(cfg, globalAccountId, realm);
        var ticket = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var expires = DateTime.UtcNow.AddMinutes(2);
        await using var conn = new MySqlConnection(
            realm.IsHome ? cfg.PanelDatabaseUrl : realm.DatabaseUrl);
        await conn.OpenAsync();
        await Exec(conn,
            "DELETE FROM friheim_game_ticket WHERE account_id = @id AND used_at IS NULL",
            ("@id", realmAccountId));
        await Exec(conn,
            "INSERT INTO friheim_game_ticket (ticket_hash, account_id, session_token_hash, ip, expires_at) " +
            "VALUES (@th, @id, @sh, @ip, @exp)",
            ("@th", TokenHash(ticket)), ("@id", realmAccountId),
            ("@sh", sessionTokenHash), ("@ip", ip), ("@exp", expires));
        await PanelAuth.Audit(conn, realmAccountId,
            "game_ticket_issued:" + realm.Id, ip);
        if (!realm.IsHome)
        {
            await using var global = new MySqlConnection(cfg.PanelDatabaseUrl);
            await global.OpenAsync();
            await PanelAuth.Audit(global, globalAccountId,
                "game_ticket_issued:" + realm.Id, ip);
        }
        return (ticket, expires);
    }

    public static async Task<(bool Provisioned, List<object> Characters)> RealmCharacters(
        ApiConfig cfg, long globalAccountId, RealmConfig realm)
    {
        long realmAccountId;
        if (realm.IsHome)
        {
            realmAccountId = globalAccountId;
        }
        else
        {
            await using var global = new MySqlConnection(cfg.PanelDatabaseUrl);
            await global.OpenAsync();
            await Exec(global, MappingTableDdl);
            var mapped = await Scalar(global,
                "SELECT realm_account_id FROM friheim_realm_account " +
                "WHERE global_account_id = @g AND realm = @r",
                ("@g", globalAccountId), ("@r", realm.Id));
            if (mapped is null) return (false, new List<object>());
            realmAccountId = Convert.ToInt64(mapped);
        }
        await using var conn = new MySqlConnection(
            realm.IsHome ? cfg.PanelDatabaseUrl : realm.DatabaseUrl);
        await conn.OpenAsync();
        await using var cmd = new MySqlCommand(
            "SELECT name, class, base_level, job_level, last_map, online FROM `char` " +
            "WHERE account_id = @id ORDER BY char_num", conn);
        cmd.Parameters.AddWithValue("@id", realmAccountId);
        var chars = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            chars.Add(new
            {
                name = reader.GetString(0),
                classId = reader.GetInt64(1),
                baseLevel = reader.GetInt64(2),
                jobLevel = reader.GetInt64(3),
                map = reader.IsDBNull(4) ? "" : reader.GetString(4),
                online = reader.GetInt64(5) != 0,
            });
        return (true, chars);
    }

    public static async Task<List<object>> RealmSummaries(
        ApiConfig cfg, long globalAccountId)
    {
        var summaries = new List<object>();
        foreach (var realm in Realms(cfg))
        {
            try
            {
                var (provisioned, characters) =
                    await RealmCharacters(cfg, globalAccountId, realm);
                summaries.Add(new
                {
                    id = realm.Id,
                    name = realm.Name,
                    provisioned,
                    characters = characters.Count,
                    available = true,
                });
            }
            catch (MySqlException)
            {
                // A realm database being down must not break the
                // global panel; say so instead of inventing counts.
                summaries.Add(new
                {
                    id = realm.Id,
                    name = realm.Name,
                    provisioned = false,
                    characters = 0,
                    available = false,
                });
            }
        }
        return summaries;
    }

    /// <summary>Logout revokes unused tickets in every realm, not
    /// just the home one. Best effort per realm.</summary>
    public static async Task RevokeAllTickets(ApiConfig cfg, long globalAccountId)
    {
        foreach (var realm in Realms(cfg))
        {
            try
            {
                long realmAccountId;
                if (realm.IsHome)
                {
                    realmAccountId = globalAccountId;
                }
                else
                {
                    await using var global = new MySqlConnection(cfg.PanelDatabaseUrl);
                    await global.OpenAsync();
                    await Exec(global, MappingTableDdl);
                    var mapped = await Scalar(global,
                        "SELECT realm_account_id FROM friheim_realm_account " +
                        "WHERE global_account_id = @g AND realm = @r",
                        ("@g", globalAccountId), ("@r", realm.Id));
                    if (mapped is null) continue;
                    realmAccountId = Convert.ToInt64(mapped);
                }
                await using var conn = new MySqlConnection(
                    realm.IsHome ? cfg.PanelDatabaseUrl : realm.DatabaseUrl);
                await conn.OpenAsync();
                await Exec(conn,
                    "DELETE FROM friheim_game_ticket WHERE account_id = @id AND used_at IS NULL",
                    ("@id", realmAccountId));
            }
            catch (MySqlException) { /* logout must never fail on a realm */ }
        }
    }

    internal static string TokenHash(string token) =>
        Convert.ToHexString(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private static async Task<object?> Scalar(
        MySqlConnection conn, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        var value2 = await cmd.ExecuteScalarAsync();
        return value2 is DBNull ? null : value2;
    }

    private static async Task Exec(
        MySqlConnection conn, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }
}
