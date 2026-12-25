using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySqlConnector;

namespace Friheim.Api;

/// <summary>
/// Global account + read-only control panel backend (Allan
/// 2026-12-25): one Friheim account for launcher, site, panel and
/// every realm; the realm is chosen after sign-in, before the game
/// ticket is minted (see GlobalAccount). Passwords are Argon2id PHC hashes in
/// friheim_account_auth, verified here and by the patched rAthena
/// login-server (libargon2). Legacy plain-text rows migrate on first
/// successful panel login only when FRIHEIM_PANEL_MIGRATE_LEGACY=1,
/// which must be enabled after the patched login-server is deployed;
/// migration blanks login.user_pass so no plain text remains.
/// Sessions are random tokens; only their SHA-256 hash is stored.
/// The panel DB user is least-privilege (see db/panel-grants.sql):
/// SELECT on login/char/allowance, narrow writes on auth/session/audit.
/// </summary>
public static class PanelAuth
{
    public const string CookieName = "friheim_panel";
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(7);
    private static readonly ConcurrentDictionary<string, (int Fails, DateTimeOffset Until)> Throttle = new();
    // Verified against when the account does not exist, so response
    // timing does not reveal which usernames are registered.
    private static readonly string DummyHash = PasswordHasher.Hash("dummy-password-for-timing");

    public static void Map(WebApplication app, ApiConfig cfg)
    {
        app.MapPost("/api/auth/login", async (HttpContext http, LoginRequest req) =>
        {
            if (!HasPanelHeader(http))
                return Error("csrf", Messages.PanelCsrf, 403);
            if (cfg.PanelDatabaseUrl.Length == 0)
                return Error("panel_unavailable", Messages.PanelUnavailable, 503);
            var username = (req.Username ?? "").Trim();
            var password = req.Password ?? "";
            var ip = ClientIp(http);
            var key = ip + "|" + username.ToLowerInvariant();
            if (Throttle.TryGetValue(key, out var t) && t.Until > DateTimeOffset.UtcNow)
                return Error("rate_limited", Messages.PanelLoginThrottled, 429);
            if (!Validation.ValidUsername(username) || password.Length is < 1 or > 128)
                return await Fail(cfg, null, ip, key);

            try
            {
                await using var conn = new MySqlConnection(cfg.PanelDatabaseUrl);
                await conn.OpenAsync();
                long accountId; string? hash; string legacy; string email; long groupId; long state;
                await using (var cmd = new MySqlCommand(
                    "SELECT l.account_id, a.password_hash, l.user_pass, l.email, l.group_id, l.state " +
                    "FROM login l LEFT JOIN friheim_account_auth a ON a.account_id = l.account_id " +
                    "WHERE l.userid = @u", conn))
                {
                    cmd.Parameters.AddWithValue("@u", username);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    if (!await reader.ReadAsync())
                    {
                        PasswordHasher.Verify(password, DummyHash);
                        return await Fail(cfg, null, ip, key);
                    }
                    accountId = reader.GetInt64(0);
                    hash = reader.IsDBNull(1) ? null : reader.GetString(1);
                    legacy = reader.IsDBNull(2) ? "" : reader.GetString(2);
                    email = reader.IsDBNull(3) ? "" : reader.GetString(3);
                    groupId = reader.GetInt64(4);
                    state = reader.GetInt64(5);
                }
                if (state != 0)
                    return await Fail(cfg, accountId, ip, key);

                var ok = PasswordHasher.IsArgon2id(hash)
                    ? PasswordHasher.Verify(password, hash!)
                    : LegacyMatches(password, legacy);
                if (!ok)
                    return await Fail(cfg, accountId, ip, key);

                if (!PasswordHasher.IsArgon2id(hash) && cfg.MigrateLegacy)
                {
                    // First successful login after the patched
                    // login-server is live: store Argon2id, erase the
                    // plain text. Never log the password.
                    var newHash = PasswordHasher.Hash(password);
                    await using var tx = await conn.BeginTransactionAsync();
                    await Exec(conn, tx,
                        "INSERT INTO friheim_account_auth (account_id, password_hash) VALUES (@id, @h) " +
                        "ON DUPLICATE KEY UPDATE password_hash = VALUES(password_hash)",
                        ("@id", accountId), ("@h", newHash));
                    await Exec(conn, tx,
                        "UPDATE login SET user_pass = '' WHERE account_id = @id",
                        ("@id", accountId));
                    await tx.CommitAsync();
                    await Audit(conn, accountId, "password_migrated_argon2id", ip);
                }

                Throttle.TryRemove(key, out _);
                var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                    .Replace('+', '-').Replace('/', '_').TrimEnd('=');
                await Exec(conn, null,
                    "INSERT INTO friheim_panel_session (token_hash, account_id, expires_at, ip, user_agent) " +
                    "VALUES (@th, @id, @exp, @ip, @ua)",
                    ("@th", TokenHash(token)), ("@id", accountId),
                    ("@exp", DateTime.UtcNow.Add(SessionLifetime)),
                    ("@ip", ip), ("@ua", Truncate(http.Request.Headers.UserAgent.ToString(), 255)));
                await Audit(conn, accountId, "login_ok", ip);
                http.Response.Cookies.Append(CookieName, token, CookieOptions(cfg, SessionLifetime));
                return Results.Json(new
                {
                    username, email, groupId,
                    realms = GlobalAccount.Realms(cfg)
                        .Select(r => new { id = r.Id, name = r.Name }).ToArray(),
                });
            }
            catch (MySqlException)
            {
                return Error("panel_unavailable", Messages.PanelUnavailable, 503);
            }
        }).WithName("PanelLogin").WithSummary("Panel login (read-only MVP)");

        app.MapPost("/api/auth/logout", async (HttpContext http) =>
        {
            if (!HasPanelHeader(http))
                return Error("csrf", Messages.PanelCsrf, 403);
            var accountId = await SessionAccount(cfg, http);
            if (accountId is not null && cfg.PanelDatabaseUrl.Length > 0)
            {
                try
                {
                    await using var conn = new MySqlConnection(cfg.PanelDatabaseUrl);
                    await conn.OpenAsync();
                    await GlobalAccount.RevokeAllTickets(cfg, accountId.Value);
                    await Exec(conn, null,
                        "DELETE FROM friheim_panel_session WHERE token_hash = @th",
                        ("@th", TokenHash(Cookie(http))));
                    await Audit(conn, accountId, "logout", ClientIp(http));
                }
                catch (MySqlException) { /* cookie is cleared regardless */ }
            }
            http.Response.Cookies.Append(CookieName, "", CookieOptions(cfg, TimeSpan.Zero));
            return Results.Json(new { ok = true });
        }).WithName("PanelLogout");


        // Realm is selected after the single global sign-in, before
        // the ticket exists: the ticket is minted in that realm's
        // database only. No body means the home realm (older
        // launchers), never a per-realm sign-in.
        app.MapPost("/api/auth/game-ticket", async (HttpContext http) =>
        {
            if (!HasPanelHeader(http))
                return Error("csrf", Messages.PanelCsrf, 403);
            var accountId = await SessionAccount(cfg, http);
            if (accountId is null) return Error("unauthorized", Messages.PanelUnauthorized, 401);
            var realmId = await RequestedRealm(http);
            var realm = RealmConfig.Find(GlobalAccount.Realms(cfg), realmId);
            if (realm is null) return Error("unknown_realm", Messages.UnknownRealm, 400);
            try
            {
                var (ticket, expires) = await GlobalAccount.MintTicket(
                    cfg, accountId.Value, realm,
                    TokenHash(Cookie(http)), ClientIp(http));
                return Results.Json(new
                {
                    ticket,
                    realm = realm.Id,
                    expiresAt = expires.ToString("o"),
                });
            }
            catch (GlobalAccount.RealmConflictException)
            {
                return Error("realm_account_conflict", Messages.RealmAccountConflict, 409);
            }
            catch (MySqlException) { return Error("panel_unavailable", Messages.PanelUnavailable, 503); }
        }).WithName("GameTicket").WithSummary("Issue a single-use game login ticket for the selected realm");

        app.MapGet("/api/me", async (HttpContext http) =>
        {
            var accountId = await SessionAccount(cfg, http);
            if (accountId is null) return Error("unauthorized", Messages.PanelUnauthorized, 401);
            try
            {
                await using var conn = new MySqlConnection(cfg.PanelDatabaseUrl);
                await conn.OpenAsync();
                await using var cmd = new MySqlCommand(
                    "SELECT userid, email, group_id, logincount, lastlogin FROM login WHERE account_id = @id", conn);
                cmd.Parameters.AddWithValue("@id", accountId.Value);
                await using var reader = await cmd.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return Error("unauthorized", Messages.PanelUnauthorized, 401);
                var username = reader.GetString(0);
                var email = reader.IsDBNull(1) ? "" : reader.GetString(1);
                var groupId = reader.GetInt64(2);
                var loginCount = reader.GetInt64(3);
                var lastLogin = reader.IsDBNull(4) ? null : reader.GetValue(4)?.ToString();
                return Results.Json(new
                {
                    username,
                    email,
                    groupId,
                    loginCount,
                    lastLogin,
                    realms = await GlobalAccount.RealmSummaries(cfg, accountId.Value),
                });
            }
            catch (MySqlException) { return Error("panel_unavailable", Messages.PanelUnavailable, 503); }
        }).WithName("PanelMe");

        app.MapGet("/api/me/realms", async (HttpContext http) =>
        {
            var accountId = await SessionAccount(cfg, http);
            if (accountId is null) return Error("unauthorized", Messages.PanelUnauthorized, 401);
            return Results.Json(new
            {
                realms = await GlobalAccount.RealmSummaries(cfg, accountId.Value),
            });
        }).WithName("PanelRealms");

        // Characters belong to one realm; the global session reads
        // the selected realm only. Not provisioned yet is an empty
        // list, never another realm's characters.
        app.MapGet("/api/me/characters", async (HttpContext http) =>
        {
            var accountId = await SessionAccount(cfg, http);
            if (accountId is null) return Error("unauthorized", Messages.PanelUnauthorized, 401);
            var realm = RealmConfig.Find(
                GlobalAccount.Realms(cfg), http.Request.Query["realm"].ToString());
            if (realm is null) return Error("unknown_realm", Messages.UnknownRealm, 400);
            try
            {
                var (provisioned, chars) = await GlobalAccount.RealmCharacters(
                    cfg, accountId.Value, realm);
                return Results.Json(new
                {
                    realm = realm.Id,
                    provisioned,
                    characters = chars,
                });
            }
            catch (MySqlException) { return Error("panel_unavailable", Messages.PanelUnavailable, 503); }
        }).WithName("PanelCharacters");

        app.MapGet("/api/me/credits", async (HttpContext http) =>
        {
            var accountId = await SessionAccount(cfg, http);
            if (accountId is null) return Error("unauthorized", Messages.PanelUnauthorized, 401);
            // Allowance policy approved 2026-12-25: 4 manuals + 2 gums
            // per account/week, earned in game, never sold. Credits
            // are not built yet: null, never an invented balance.
            int manualsUsed = 0, gumsUsed = 0;
            try
            {
                await using var conn = new MySqlConnection(cfg.PanelDatabaseUrl);
                await conn.OpenAsync();
                await using var cmd = new MySqlCommand(
                    "SELECT manuals_used, gums_used FROM friheim_allowance WHERE account_id = @id", conn);
                cmd.Parameters.AddWithValue("@id", accountId.Value);
                await using var reader = await cmd.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    manualsUsed = reader.GetInt32(0);
                    gumsUsed = reader.GetInt32(1);
                }
            }
            catch (MySqlException) { /* table may not exist yet: zeros are the honest default */ }
            return Results.Json(new
            {
                credits = (long?)null,
                allowance = new { manualsPerWeek = 4, manualsUsed, gumsPerWeek = 2, gumsUsed },
            });
        }).WithName("PanelCredits");

        app.MapGet("/api/me/sessions", async (HttpContext http) =>
        {
            var accountId = await SessionAccount(cfg, http);
            if (accountId is null) return Error("unauthorized", Messages.PanelUnauthorized, 401);
            try
            {
                await using var conn = new MySqlConnection(cfg.PanelDatabaseUrl);
                await conn.OpenAsync();
                await using var cmd = new MySqlCommand(
                    "SELECT token_hash, created_at, expires_at, ip, user_agent FROM friheim_panel_session " +
                    "WHERE account_id = @id AND expires_at > UTC_TIMESTAMP() ORDER BY created_at DESC", conn);
                cmd.Parameters.AddWithValue("@id", accountId.Value);
                var current = TokenHash(Cookie(http));
                var sessions = new List<object>();
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    sessions.Add(new
                    {
                        id = reader.GetString(0)[..12],
                        current = reader.GetString(0) == current,
                        createdAt = reader.GetValue(1)?.ToString(),
                        expiresAt = reader.GetValue(2)?.ToString(),
                        ip = reader.IsDBNull(3) ? "" : reader.GetString(3),
                        userAgent = reader.IsDBNull(4) ? "" : reader.GetString(4),
                    });
                return Results.Json(new { sessions });
            }
            catch (MySqlException) { return Error("panel_unavailable", Messages.PanelUnavailable, 503); }
        }).WithName("PanelSessions");

        app.MapGet("/api/ah/listings", async (HttpContext http) =>
        {
            var accountId = await SessionAccount(cfg, http);
            if (accountId is null) return Error("unauthorized", Messages.PanelUnauthorized, 401);
            // Honest placeholder: the Friheim AH is not built yet and
            // the legacy auction has no client window. No fake data.
            return Error("ah_not_available", Messages.AhNotAvailable, 501);
        }).WithName("PanelAhListings");
    }

    private static async Task<string?> RequestedRealm(HttpContext http)
    {
        if (http.Request.Query.TryGetValue("realm", out var query) &&
            query.ToString().Length > 0)
            return query.ToString();
        try
        {
            using var reader = new StreamReader(http.Request.Body);
            var body = await reader.ReadToEndAsync();
            if (body.Trim().Length == 0) return null;
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("realm", out var realm) &&
                   realm.ValueKind == JsonValueKind.String
                ? realm.GetString()
                : null;
        }
        catch (JsonException) { return ""; }
    }

    private static async Task<long?> SessionAccount(ApiConfig cfg, HttpContext http)
    {
        var token = Cookie(http);
        if (token.Length < 20 || cfg.PanelDatabaseUrl.Length == 0) return null;
        try
        {
            await using var conn = new MySqlConnection(cfg.PanelDatabaseUrl);
            await conn.OpenAsync();
            await using var cmd = new MySqlCommand(
                "SELECT account_id FROM friheim_panel_session " +
                "WHERE token_hash = @th AND expires_at > UTC_TIMESTAMP()", conn);
            cmd.Parameters.AddWithValue("@th", TokenHash(token));
            var value = await cmd.ExecuteScalarAsync();
            return value is null ? null : Convert.ToInt64(value);
        }
        catch (MySqlException) { return null; }
    }

    private static async Task<IResult> Fail(ApiConfig cfg, long? accountId, string ip, string key)
    {
        var entry = Throttle.AddOrUpdate(key,
            _ => (1, DateTimeOffset.MinValue),
            (_, old) => old.Fails + 1 >= 10
                ? (0, DateTimeOffset.UtcNow.AddMinutes(15))
                : (old.Fails + 1, old.Until));
        _ = entry;
        if (cfg.PanelDatabaseUrl.Length > 0)
        {
            try
            {
                await using var conn = new MySqlConnection(cfg.PanelDatabaseUrl);
                await conn.OpenAsync();
                await Audit(conn, accountId, "login_fail", ip);
            }
            catch (MySqlException) { }
        }
        // Same message for unknown user, wrong password and banned
        // account: no account-existence oracle.
        return Error("invalid_credentials", Messages.PanelInvalidCredentials, 401);
    }

    private static bool LegacyMatches(string password, string legacy)
    {
        if (legacy.Length == 0) return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(legacy));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string TokenHash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private static string Cookie(HttpContext http) =>
        http.Request.Cookies.TryGetValue(CookieName, out var v) ? v : "";

    internal static bool HasPanelHeader(HttpContext http) =>
        http.Request.Headers["X-Friheim-Panel"].ToString() == "1";

    internal static CookieOptions CookieOptions(ApiConfig cfg, TimeSpan lifetime) => new()
    {
        HttpOnly = true,
        Secure = cfg.CookieSecure,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        MaxAge = lifetime,
        IsEssential = true,
    };

    private static async Task Exec(MySqlConnection conn, MySqlTransaction? tx,
        string sql, params (string Name, object Value)[] parameters)
    {
        await using var cmd = new MySqlCommand(sql, conn, tx);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    internal static async Task Audit(MySqlConnection conn, long? accountId, string evt, string ip)
    {
        try
        {
            await Exec(conn, null,
                "INSERT INTO friheim_panel_audit (account_id, event, ip) VALUES (@id, @e, @ip)",
                ("@id", (object?)accountId ?? DBNull.Value), ("@e", evt), ("@ip", ip));
        }
        catch (MySqlException) { /* audit must never break login */ }
    }

    internal static string ClientIp(HttpContext http)
    {
        foreach (var key in new[] { "CF-Connecting-IP", "X-Forwarded-For" })
        {
            var first = http.Request.Headers[key].ToString().Split(',')[0].Trim();
            if (first.Length is > 0 and <= 64) return NormalizeIp(first);
        }
        return NormalizeIp(http.Connection.RemoteIpAddress?.ToString() ?? "direct");
    }

    private static string NormalizeIp(string ip) =>
        ip.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase) ? ip[7..] : ip;

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private static IResult Error(string code, string message, int status) =>
        Results.Json(new ApiError(code, message), statusCode: status);

    public record LoginRequest(string? Username, string? Password);
}
