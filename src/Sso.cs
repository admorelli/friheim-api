using System.Security.Cryptography;
using System.Text;
using MySqlConnector;

namespace Friheim.Api;

/// <summary>
/// SSO-first account creation (Allan, 2026-12-25), local proof only:
/// Google/Discord are optional links AFTER password/Argon2id exists;
/// Facebook is out initially. Real providers use OIDC/OAuth2
/// Authorization Code + PKCE with minimal scopes (openid, email,
/// profile / identify, email), secrets only from the environment.
/// This build never exposes public SSO login: real-provider start
/// answers 501 until Allan creates the OAuth apps and stores the
/// secrets, and a clearly-labelled test provider (enabled only by
/// FRIHEIM_SSO_TEST_PROVIDER=1, local stack) proves the flow end to
/// end without real accounts.
///
/// Security rules, no exceptions:
/// - Identity is (issuer, subject), unique. Email is never identity.
/// - No silent account creation and no auto-merge by matching email:
///   a verified email does not prove ownership of a game account.
///   If the email already belongs to an account, creation is refused
///   and the user must sign in and link explicitly instead.
/// - Linking to an existing account requires an authenticated panel
///   session plus re-authentication (password or 2FA); unlinking
///   requires a password or another credential to remain.
/// - Pending identities live 30 minutes, are single-use, and expired
///   rows are deleted. Completion needs a unique username, email,
///   explicit rules acceptance and a honeypot/captcha check.
/// - Password is optional at SSO creation, but without one the
///   account cannot log in to the game or use write features (AH);
///   setting it later stores Argon2id like every other password.
/// </summary>
public static class Sso
{
    private static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(30);

    public static void Map(WebApplication app, ApiConfig cfg)
    {
        app.MapGet("/api/auth/sso/providers", () => Results.Json(new
        {
            providers = new[]
            {
                new { id = "google", label = "Google", configured = cfg.GoogleClientId.Length > 0 },
                new { id = "discord", label = "Discord", configured = cfg.DiscordClientId.Length > 0 },
                new { id = "test", label = "Test provider (local only)", configured = cfg.SsoTestProvider },
            },
        })).WithName("SsoProviders");

        // Real providers: not wired to public login yet. When Allan
        // creates the OAuth apps, start returns the authorize URL
        // (Authorization Code + PKCE, state + nonce) and the callback
        // exchanges the code server-side; secrets stay in env/vault.
        app.MapPost("/api/auth/sso/{provider}/start", (string provider) =>
            Results.Json(new ApiError("sso_not_configured", Messages.SsoNotConfigured),
                statusCode: StatusCodes.Status501NotImplemented))
            .WithName("SsoStart");

        // Local test provider: simulates the consented, verified
        // claims a real provider would return after consent.
        app.MapPost("/api/auth/sso/test/start", async (HttpContext http, TestStartRequest req) =>
        {
            if (!cfg.SsoTestProvider)
                return Error("sso_not_configured", Messages.SsoNotConfigured, 501);
            if (!PanelAuth.HasPanelHeader(http))
                return Error("csrf", Messages.PanelCsrf, 403);
            if (cfg.PanelDatabaseUrl.Length == 0)
                return Error("panel_unavailable", Messages.PanelUnavailable, 503);
            var subject = (req.Subject ?? "").Trim();
            var email = (req.Email ?? "").Trim();
            if (subject.Length is < 1 or > 128 || !Validation.ValidEmail(email))
                return Error("invalid_request", Messages.InvalidRegisterRequest, 400);
            try
            {
                await using var conn = new MySqlConnection(cfg.PanelDatabaseUrl);
                await conn.OpenAsync();
                await CleanupExpired(conn);
                // Already linked? That is a sign-in, not a creation:
                // refuse here so creation can never hijack or merge.
                if (await Scalar(conn,
                    "SELECT account_id FROM friheim_account_identity WHERE issuer = @i AND subject = @s",
                    ("@i", TestIssuer), ("@s", subject)) is not null)
                    return Error("identity_linked", Messages.SsoIdentityLinked, 409);
                var token = NewToken();
                await Exec(conn,
                    "INSERT INTO friheim_pending_identity " +
                    "(token_hash, issuer, subject, email, email_verified, display_name, expires_at) " +
                    "VALUES (@th, @i, @s, @e, 1, @n, @exp)",
                    ("@th", Hash(token)), ("@i", TestIssuer), ("@s", subject),
                    ("@e", email), ("@n", Truncate(req.DisplayName ?? "", 64)),
                    ("@exp", DateTime.UtcNow.Add(PendingLifetime)));
                await PanelAuth.Audit(conn, null, "sso_pending_created", PanelAuth.ClientIp(http));
                return Results.Json(new
                {
                    pendingToken = token,
                    email,
                    displayName = req.DisplayName ?? "",
                    expiresInMinutes = (int)PendingLifetime.TotalMinutes,
                });
            }
            catch (MySqlException) { return Error("panel_unavailable", Messages.PanelUnavailable, 503); }
        }).WithName("SsoTestStart");

        app.MapPost("/api/auth/sso/complete", async (HttpContext http, CompleteRequest req) =>
        {
            if (!PanelAuth.HasPanelHeader(http))
                return Error("csrf", Messages.PanelCsrf, 403);
            if (cfg.PanelDatabaseUrl.Length == 0)
                return Error("panel_unavailable", Messages.PanelUnavailable, 503);
            // Honeypot: humans leave it empty. Production adds a real
            // captcha (Turnstile) verified server-side before this.
            if (!string.IsNullOrEmpty(req.Website))
                return Error("invalid_request", Messages.InvalidRegisterRequest, 400);
            var username = (req.Username ?? "").Trim();
            var email = (req.Email ?? "").Trim();
            var sex = (req.Sex ?? "M").Trim().ToUpperInvariant();
            if (!Validation.ValidUsername(username) || !Validation.ValidEmail(email) ||
                req.AcceptRules != true || sex is not ("M" or "F") ||
                (req.Password is { Length: > 0 } && !Validation.ValidPassword(req.Password)))
                return Error("invalid_request", Messages.InvalidRegisterRequest, 400);
            try
            {
                await using var conn = new MySqlConnection(cfg.PanelDatabaseUrl);
                await conn.OpenAsync();
                await CleanupExpired(conn);
                string issuer, subject;
                await using (var cmd = new MySqlCommand(
                    "SELECT issuer, subject FROM friheim_pending_identity " +
                    "WHERE token_hash = @th AND expires_at > UTC_TIMESTAMP()", conn))
                {
                    cmd.Parameters.AddWithValue("@th", Hash(req.PendingToken ?? ""));
                    await using var reader = await cmd.ExecuteReaderAsync();
                    if (!await reader.ReadAsync())
                        return Error("pending_expired", Messages.SsoPendingExpired, 410);
                    issuer = reader.GetString(0);
                    subject = reader.GetString(1);
                }
                if (await Scalar(conn, "SELECT account_id FROM login WHERE userid = @u",
                        ("@u", username)) is not null)
                    return Error("username_taken", Messages.UsernameTaken, 409);
                // Never auto-merge by email: an existing account with
                // this email must sign in and link explicitly.
                if (await Scalar(conn, "SELECT account_id FROM login WHERE email = @e",
                        ("@e", email)) is not null)
                    return Error("email_in_use", Messages.SsoEmailInUse, 409);
                if (await Scalar(conn,
                    "SELECT account_id FROM friheim_account_identity WHERE issuer = @i AND subject = @s",
                    ("@i", issuer), ("@s", subject)) is not null)
                    return Error("identity_linked", Messages.SsoIdentityLinked, 409);

                await using var tx = await conn.BeginTransactionAsync();
                long accountId;
                await using (var cmd = new MySqlCommand(
                    "INSERT INTO login (userid, user_pass, sex, email) VALUES (@u, '', @sex, @e); " +
                    "SELECT LAST_INSERT_ID();", conn, tx))
                {
                    cmd.Parameters.AddWithValue("@u", username);
                    cmd.Parameters.AddWithValue("@sex", sex);
                    cmd.Parameters.AddWithValue("@e", email);
                    accountId = Convert.ToInt64(await cmd.ExecuteScalarAsync());
                }
                await Exec(conn, tx,
                    "INSERT INTO friheim_account_identity (issuer, subject, account_id) VALUES (@i, @s, @id)",
                    ("@i", issuer), ("@s", subject), ("@id", accountId));
                var passwordSet = req.Password is { Length: > 0 };
                if (passwordSet)
                    await Exec(conn, tx,
                        "INSERT INTO friheim_account_auth (account_id, password_hash) VALUES (@id, @h)",
                        ("@id", accountId), ("@h", PasswordHasher.Hash(req.Password!)));
                await Exec(conn, tx,
                    "DELETE FROM friheim_pending_identity WHERE token_hash = @th",
                    ("@th", Hash(req.PendingToken ?? "")));
                await tx.CommitAsync();
                await PanelAuth.Audit(conn, accountId, "account_created_sso", PanelAuth.ClientIp(http));

                var token = NewToken();
                await Exec(conn, null,
                    "INSERT INTO friheim_panel_session (token_hash, account_id, expires_at, ip, user_agent) " +
                    "VALUES (@th, @id, @exp, @ip, @ua)",
                    ("@th", Hash(token)), ("@id", accountId),
                    ("@exp", DateTime.UtcNow.AddDays(7)),
                    ("@ip", PanelAuth.ClientIp(http)),
                    ("@ua", Truncate(http.Request.Headers.UserAgent.ToString(), 255)));
                http.Response.Cookies.Append(PanelAuth.CookieName, token,
                    PanelAuth.CookieOptions(cfg, TimeSpan.FromDays(7)));
                return Results.Json(new { username, email, passwordSet });
            }
            catch (MySqlException) { return Error("panel_unavailable", Messages.PanelUnavailable, 503); }
        }).WithName("SsoComplete");
    }

    private const string TestIssuer = "https://test.invalid/friheim-sso";

    private static async Task CleanupExpired(MySqlConnection conn) =>
        await Exec(conn, null,
            "DELETE FROM friheim_pending_identity WHERE expires_at <= UTC_TIMESTAMP()");

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private static async Task<object?> Scalar(MySqlConnection conn, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return await cmd.ExecuteScalarAsync();
    }

    private static async Task Exec(MySqlConnection conn, string sql,
        params (string Name, object Value)[] parameters) =>
        await Exec(conn, null, sql, parameters);

    private static async Task Exec(MySqlConnection conn, MySqlTransaction? tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var cmd = new MySqlCommand(sql, conn, tx);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static IResult Error(string code, string message, int status) =>
        Results.Json(new ApiError(code, message), statusCode: status);

    public record TestStartRequest(string? Subject, string? Email, string? DisplayName);
    public record CompleteRequest(string? PendingToken, string? Username, string? Email,
        string? Sex, string? Password, bool? AcceptRules, string? Website);
}
