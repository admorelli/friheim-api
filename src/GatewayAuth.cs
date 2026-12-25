using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySqlConnector;

namespace Friheim.Api;

/// <summary>
/// Internal gateway ticket validation (Allan, 2026-12-25): all game
/// traffic passes through the TLS gateway on three channel ports
/// (login/char/map); realm backends stay hidden. On the login port
/// the gateway presents the player's realm game ticket here, inside
/// the internal network only, authenticated with a shared secret
/// (FRIHEIM_GATEWAY_SECRET; mTLS is the production target alongside
/// it). This endpoint checks the ticket in the selected realm's
/// database and atomically claims it for exactly one gateway route
/// WITHOUT consuming it: the realm login-server still consumes the
/// ticket from the unchanged SSO packet, so a ticket can neither be
/// replayed through the gateway nor used in another realm. The raw
/// ticket is never logged or audited, only its SHA-256 hash is read.
/// </summary>
public static class GatewayAuth
{
    public static void Map(WebApplication app, ApiConfig cfg)
    {
        app.MapPost("/internal/gateway/validate-game-ticket",
            async (HttpContext http) =>
        {
            if (cfg.GatewaySecret.Length == 0)
                return Results.Json(
                    new ApiError("gateway_not_configured",
                        "Gateway validation is not configured."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            if (!BearerOk(http, cfg.GatewaySecret))
                return Results.Json(
                    new ApiError("unauthorized", "Unauthorized."),
                    statusCode: StatusCodes.Status401Unauthorized);

            string realmId, ticket, peerIp;
            try
            {
                using var doc = await JsonDocument.ParseAsync(http.Request.Body);
                realmId = Get(doc, "realm");
                ticket = Get(doc, "ticket");
                peerIp = Get(doc, "peerIp");
            }
            catch (JsonException)
            {
                return Reject(StatusCodes.Status400BadRequest);
            }
            var realm = RealmConfig.Find(GlobalAccount.Realms(cfg), realmId);
            if (realm is null || realm.Id != realmId.Trim().ToLowerInvariant()
                || ticket.Length is < 32 or > 256
                || ticket.Any(c => !(char.IsAsciiLetterOrDigit(c)
                    || c is '-' or '_')))
                return Reject(StatusCodes.Status400BadRequest);

            await using var conn = new MySqlConnection(
                realm.IsHome ? cfg.PanelDatabaseUrl : realm.DatabaseUrl);
            await conn.OpenAsync();
            // Atomic single-route claim: only an unused, unexpired,
            // not-yet-claimed ticket in this realm's database wins.
            // used_at stays NULL for the login-server to consume.
            int claimed;
            await using (var cmd = new MySqlCommand(
                "UPDATE friheim_game_ticket SET gateway_claimed_at = NOW() " +
                "WHERE ticket_hash = @th AND used_at IS NULL " +
                "AND gateway_claimed_at IS NULL AND expires_at > NOW()",
                conn))
            {
                cmd.Parameters.AddWithValue("@th",
                    GlobalAccount.TokenHash(ticket));
                claimed = await cmd.ExecuteNonQueryAsync();
            }
            if (claimed != 1)
                return Reject(StatusCodes.Status409Conflict);

            long accountId;
            DateTime expires;
            await using (var cmd = new MySqlCommand(
                "SELECT account_id, expires_at FROM friheim_game_ticket " +
                "WHERE ticket_hash = @th", conn))
            {
                cmd.Parameters.AddWithValue("@th",
                    GlobalAccount.TokenHash(ticket));
                await using var reader = await cmd.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return Reject(StatusCodes.Status409Conflict);
                accountId = reader.GetInt64(0);
                expires = reader.GetDateTime(1);
            }
            await PanelAuth.Audit(conn, accountId,
                "gateway_route_claimed:" + realm.Id,
                peerIp.Length > 64 ? peerIp[..64] : peerIp);
            return Results.Json(new
            {
                accountId,
                realm = realm.Id,
                expiresAt = DateTime.SpecifyKind(expires, DateTimeKind.Utc)
                    .ToString("o"),
            });
        }).WithName("GatewayValidateGameTicket")
          .WithSummary("Internal: claim a realm game ticket for one gateway route");
    }

    private static IResult Reject(int status) => Results.Json(
        new ApiError("ticket_rejected", "Ticket rejected."),
        statusCode: status);

    private static string Get(JsonDocument doc, string name) =>
        doc.RootElement.ValueKind == JsonValueKind.Object
        && doc.RootElement.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    private static bool BearerOk(HttpContext http, string secret)
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
            return false;
        var presented = SHA256.HashData(
            Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim()));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        return CryptographicOperations.FixedTimeEquals(presented, expected);
    }
}
