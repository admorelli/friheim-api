using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using MySqlConnector;

namespace Friheim.Api;

/// <summary>
/// Global account registration without SSO (Allan, 2026-12-25):
/// username + email + password on the one global account, usable at
/// once in the launcher, site panel and every realm (realm shadow
/// accounts are provisioned on first entry, as with any sign-in).
/// The password is stored only as an Argon2id PHC hash in
/// friheim_account_auth; login.user_pass stays empty.
///
/// Modes (FRIHEIM_REGISTRATION_MODE, default closed):
/// - closed: no registration, honest 501.
/// - local: closed-testers/local stack. No real captcha exists yet,
///   so this mode is honeypot + minimum fill time + strict per-IP
///   rate limit, and the UI must say so plainly (captcha placeholder,
///   never a fake widget). Immediate sign-in for testers.
/// - public: requires a real captcha. The token is verified
///   server-side against Cloudflare Turnstile when
///   FRIHEIM_CAPTCHA_SECRET is set; without it registration fails
///   closed instead of silently opening unprotected.
///
/// Email verification is prepared, not faked: a pending row is kept
/// in friheim_email_verification and the verify endpoint exists, but
/// no mail is sent until a sender is configured, and responses say
/// emailVerificationSent=false. Local testers are not blocked on it.
/// </summary>
public static class Registration
{
    // Registration is the most abusable endpoint we have: much
    // stricter than the global per-IP limiter.
    private const int MaxPerIpPerHour = 5;
    private static readonly ConcurrentDictionary<string, List<DateTimeOffset>> Attempts = new();

    public static bool Enabled(ApiConfig cfg) =>
        cfg.AuthEnabled && cfg.RegistrationMode is "local" or "public";

    public static void Map(WebApplication app, ApiConfig cfg)
    {
        app.MapGet("/api/register/config", () => Results.Json(new
        {
            enabled = Enabled(cfg),
            mode = cfg.AuthEnabled ? cfg.RegistrationMode : "closed",
            captcha = cfg.RegistrationMode switch
            {
                "local" => "placeholder_local",
                "public" => "turnstile",
                _ => "closed",
            },
            emailVerification = "pending_not_sent",
        })).WithName("RegisterConfig")
          .WithSummary("Registration availability for site/launcher UI");

        app.MapPost("/api/register", async (HttpContext http, RegisterRequest req) =>
        {
            if (!PanelAuth.HasPanelHeader(http))
                return Error("csrf", Messages.PanelCsrf, 403);
            if (!Enabled(cfg))
                return Error("registration_closed", Messages.RegistrationManual, 501);
            if (cfg.PanelDatabaseUrl.Length == 0)
                return Error("panel_unavailable", Messages.PanelUnavailable, 503);

            var ip = PanelAuth.ClientIp(http);
            if (!AllowAttempt(ip))
                return Error("rate_limited", Messages.RegistrationThrottled, 429);

            var username = (req.Username ?? "").Trim();
            var email = (req.Email ?? "").Trim().ToLowerInvariant();
            var sex = (req.Sex ?? "M").Trim().ToUpperInvariant();
            // Honeypot + fill time are local anti-bot friction only;
            // they are not a captcha and are never presented as one.
            if (!string.IsNullOrEmpty(req.Website) ||
                req.ElapsedMs is < 1500 ||
                !Validation.ValidUsername(username) ||
                Validation.ReservedUsername(username) ||
                !Validation.ValidRegisterEmail(email) ||
                !Validation.ValidRegisterPassword(req.Password, username) ||
                req.AcceptRules != true ||
                sex is not ("M" or "F"))
                return Error("invalid_request", Messages.InvalidRegisterRequest, 400);

            if (cfg.RegistrationMode == "public" &&
                !await CaptchaOk(cfg, req.CaptchaToken, ip))
                return Error("captcha_required", Messages.CaptchaRequired, 400);

            try
            {
                await using var conn = new MySqlConnection(cfg.PanelDatabaseUrl);
                await conn.OpenAsync();
                await EnsureVerificationTable(conn);
                // login is MyISAM with a non-unique userid key, so a
                // named lock serialises check-then-insert instead of
                // a transaction that cannot roll the login row back.
                var locked = await Scalar(conn,
                    "SELECT GET_LOCK('friheim_register', 5)");
                if (locked is null || Convert.ToInt64(locked) != 1)
                    return Error("panel_unavailable", Messages.PanelUnavailable, 503);
                try
                {
                    if (await Scalar(conn,
                            "SELECT account_id FROM login WHERE userid = @u",
                            ("@u", username)) is not null)
                        return Error("username_taken", Messages.UsernameTaken, 409);
                    if (await Scalar(conn,
                            "SELECT account_id FROM login WHERE email = @e",
                            ("@e", email)) is not null)
                        return Error("email_in_use", Messages.EmailInUse, 409);

                    long accountId;
                    await using (var cmd = new MySqlCommand(
                        "INSERT INTO login (userid, user_pass, sex, email, group_id, character_slots) " +
                        "VALUES (@u, '', @sex, @e, 0, 9); SELECT LAST_INSERT_ID();", conn))
                    {
                        cmd.Parameters.AddWithValue("@u", username);
                        cmd.Parameters.AddWithValue("@sex", sex);
                        cmd.Parameters.AddWithValue("@e", email);
                        accountId = Convert.ToInt64(await cmd.ExecuteScalarAsync());
                    }
                    try
                    {
                        await Exec(conn,
                            "INSERT INTO friheim_account_auth (account_id, password_hash) VALUES (@id, @h)",
                            ("@id", accountId),
                            ("@h", PasswordHasher.Hash(req.Password!)));
                        await Exec(conn,
                            "INSERT INTO friheim_email_verification (account_id, email) VALUES (@id, @e) " +
                            "ON DUPLICATE KEY UPDATE email = VALUES(email), verified_at = NULL, token_hash = NULL",
                            ("@id", accountId), ("@e", email));
                    }
                    catch (MySqlException)
                    {
                        // Compensate the MyISAM login row: no account
                        // without a password hash may survive.
                        await Exec(conn,
                            "DELETE FROM login WHERE account_id = @id",
                            ("@id", accountId));
                        throw;
                    }
                    await PanelAuth.Audit(conn, accountId,
                        "account_created_password", ip);

                    // Immediate sign-in for local testers: same
                    // session cookie as panel login, so the site
                    // lands on the dashboard and the launcher keeps
                    // only the session token, never the password.
                    var token = NewToken();
                    await Exec(conn,
                        "INSERT INTO friheim_panel_session (token_hash, account_id, expires_at, ip, user_agent) " +
                        "VALUES (@th, @id, @exp, @ip, @ua)",
                        ("@th", Hash(token)), ("@id", accountId),
                        ("@exp", DateTime.UtcNow.AddDays(7)),
                        ("@ip", ip),
                        ("@ua", Truncate(http.Request.Headers.UserAgent.ToString(), 255)));
                    http.Response.Cookies.Append(PanelAuth.CookieName, token,
                        PanelAuth.CookieOptions(cfg, TimeSpan.FromDays(7)));
                    return Results.Json(new
                    {
                        username,
                        email,
                        emailVerification = "pending",
                        emailVerificationSent = false,
                        captcha = cfg.RegistrationMode == "local"
                            ? "placeholder_local" : "turnstile",
                        realms = GlobalAccount.Realms(cfg)
                            .Select(r => new { id = r.Id, name = r.Name }).ToArray(),
                    }, statusCode: StatusCodes.Status201Created);
                }
                finally
                {
                    await Scalar(conn, "SELECT RELEASE_LOCK('friheim_register')");
                }
            }
            catch (MySqlException)
            {
                return Error("panel_unavailable", Messages.PanelUnavailable, 503);
            }
        }).WithName("Register")
          .WithSummary("Create the global Friheim account (no SSO)")
          .WithDescription("Username, email and password; Argon2id hash only, "
              + "immediate session for local testers. Local mode is honeypot + "
              + "rate limit with an honest captcha placeholder; public mode "
              + "verifies a Turnstile token server-side and fails closed "
              + "without a configured secret. Email verification is recorded "
              + "as pending; no mail is sent yet.");

        // Prepared verification endpoint: works once a sender issues
        // tokens (only their SHA-256 hash is stored). Until then no
        // token exists, so this can only answer honestly.
        app.MapPost("/api/auth/verify-email", async (HttpContext http, VerifyEmailRequest req) =>
        {
            if (!PanelAuth.HasPanelHeader(http))
                return Error("csrf", Messages.PanelCsrf, 403);
            if (cfg.PanelDatabaseUrl.Length == 0 || string.IsNullOrWhiteSpace(req.Token))
                return Error("invalid_request", Messages.EmailVerificationInvalid, 400);
            try
            {
                await using var conn = new MySqlConnection(cfg.PanelDatabaseUrl);
                await conn.OpenAsync();
                await EnsureVerificationTable(conn);
                await using var cmd = new MySqlCommand(
                    "UPDATE friheim_email_verification SET verified_at = UTC_TIMESTAMP(), token_hash = NULL " +
                    "WHERE token_hash = @th AND verified_at IS NULL " +
                    "AND (expires_at IS NULL OR expires_at > UTC_TIMESTAMP())", conn);
                cmd.Parameters.AddWithValue("@th", Hash(req.Token.Trim()));
                if (await cmd.ExecuteNonQueryAsync() != 1)
                    return Error("invalid_request", Messages.EmailVerificationInvalid, 400);
                return Results.Json(new { ok = true, emailVerification = "verified" });
            }
            catch (MySqlException)
            {
                return Error("panel_unavailable", Messages.PanelUnavailable, 503);
            }
        }).WithName("VerifyEmail")
          .WithSummary("Verify email with a single-use token (sender not configured yet)");
    }

    private static bool AllowAttempt(string ip)
    {
        var now = DateTimeOffset.UtcNow;
        var list = Attempts.GetOrAdd(ip, _ => new List<DateTimeOffset>());
        lock (list)
        {
            list.RemoveAll(t => now - t > TimeSpan.FromHours(1));
            if (list.Count >= MaxPerIpPerHour) return false;
            list.Add(now);
            return true;
        }
    }

    private static async Task<bool> CaptchaOk(ApiConfig cfg, string? token, string ip)
    {
        // Fail closed: public registration without a configured
        // captcha secret must never silently open unprotected.
        if (cfg.CaptchaSecret.Length == 0 || string.IsNullOrWhiteSpace(token))
            return false;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["secret"] = cfg.CaptchaSecret,
                ["response"] = token,
                ["remoteip"] = ip,
            });
            using var res = await http.PostAsync(
                "https://challenges.cloudflare.com/turnstile/v0/siteverify", form);
            if (!res.IsSuccessStatusCode) return false;
            using var doc = System.Text.Json.JsonDocument.Parse(
                await res.Content.ReadAsStringAsync());
            return doc.RootElement.TryGetProperty("success", out var ok) &&
                   ok.ValueKind == System.Text.Json.JsonValueKind.True;
        }
        catch { return false; }
    }

    private static async Task EnsureVerificationTable(MySqlConnection conn) =>
        await Exec(conn,
            "CREATE TABLE IF NOT EXISTS friheim_email_verification (" +
            " account_id BIGINT NOT NULL PRIMARY KEY," +
            " email VARCHAR(255) NOT NULL DEFAULT ''," +
            " token_hash CHAR(64) NULL," +
            " expires_at TIMESTAMP NULL," +
            " verified_at TIMESTAMP NULL," +
            " created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP" +
            ") ENGINE=InnoDB");

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))
            .ToLowerInvariant();

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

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

    private static IResult Error(string code, string message, int status) =>
        Results.Json(new ApiError(code, message), statusCode: status);

    public record RegisterRequest(string? Username, string? Email, string? Password,
        string? Sex, bool? AcceptRules, string? Website, long? ElapsedMs,
        string? CaptchaToken);
    public record VerifyEmailRequest(string? Token);
}
