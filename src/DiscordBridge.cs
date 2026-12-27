using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Friheim.Api;

/// <summary>
/// Discord bridge endpoints (Allan, 2026-12-27): announcements,
/// player @request reports to staff, and an opt-in global-chat
/// relay, implemented in this C# API over Discord webhooks so it
/// runs the same on every OS and needs no Node service and no bot
/// token. Pure validation/payload rules live in DiscordBridgeCore.
///
/// Security rules, all fail-closed:
/// - Webhook URLs and the internal bridge secret come from the
///   environment only. They are never logged, returned, committed
///   or pasted into chat; a webhook URL is itself a credential.
/// - Only https://discord.com/api/webhooks/... URLs are accepted,
///   so a misconfigured value cannot turn this into an SSRF relay.
/// - Internal endpoints require the bridge secret as a bearer
///   token. With no secret configured they answer 503, send
///   nothing, and the public config endpoint reports booleans only.
/// - Chat relay is off unless FRIHEIM_DISCORD_CHAT_RELAY=1 AND the
///   message itself carries optIn=true: nobody's chat leaves the
///   game by default. Requests and chat are rate-limited per
///   character on top of the global per-IP limiter.
/// The game server calls the internal endpoints (that wiring is a
/// separate step); nothing here trusts the browser/site.
/// </summary>
public static class DiscordBridge
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(5),
    };

    private static readonly ConcurrentDictionary<string, (DateTimeOffset Start, int Count)>
        Windows = new();

    public static void Map(WebApplication app, ApiConfig cfg)
    {
        // Public, booleans only: lets site/launcher show honest
        // Discord bridge state without seeing a webhook URL/secret.
        app.MapGet("/api/discord/config", () => Results.Json(new
        {
            announcements = Configured(cfg, cfg.DiscordAnnounceWebhookUrl),
            requests = Configured(cfg, cfg.DiscordRequestWebhookUrl),
            chatRelay = cfg.DiscordChatRelay
                && Configured(cfg, cfg.DiscordChatWebhookUrl),
        }))
        .WithName("GetDiscordConfig")
        .WithSummary("Discord bridge availability (booleans only, no URLs)");

        app.MapPost("/internal/discord/announce", async (HttpContext http) =>
        {
            if (Gate(http, cfg, cfg.DiscordAnnounceWebhookUrl) is { } denied)
                return denied;
            using var body = await ReadJson(http);
            if (body is null) return Reject(StatusCodes.Status400BadRequest, "invalid_request");
            var title = DiscordBridgeCore.Clean(Get(body, "title"), 200);
            var text = DiscordBridgeCore.Clean(Get(body, "body"), 3500);
            var realm = DiscordBridgeCore.RealmLabel(Get(body, "realm"));
            if (title.Length == 0 || text.Length == 0 || realm is null)
                return Reject(StatusCodes.Status400BadRequest, "invalid_request");
            return await Send(cfg.DiscordAnnounceWebhookUrl,
                DiscordBridgeCore.AnnouncementPayload(title, text, realm), "announce");
        }).WithName("DiscordAnnounce")
          .WithSummary("Internal: post an announcement embed to Discord");

        app.MapPost("/internal/discord/request", async (HttpContext http) =>
        {
            if (Gate(http, cfg, cfg.DiscordRequestWebhookUrl) is { } denied)
                return denied;
            using var body = await ReadJson(http);
            if (body is null) return Reject(StatusCodes.Status400BadRequest, "invalid_request");
            var character = DiscordBridgeCore.Clean(Get(body, "character"), 32);
            var text = DiscordBridgeCore.Clean(Get(body, "message"), 1000);
            var realm = DiscordBridgeCore.RealmLabel(Get(body, "realm"));
            if (!DiscordBridgeCore.ValidCharacter(character)
                || text.Length == 0 || realm is null)
                return Reject(StatusCodes.Status400BadRequest, "invalid_request");
            // One report per character per minute: @request is a
            // staff ping, not a chat channel.
            if (!Allow("request:" + character.ToLowerInvariant(), 1, TimeSpan.FromMinutes(1)))
                return Reject(StatusCodes.Status429TooManyRequests, "rate_limited");
            return await Send(cfg.DiscordRequestWebhookUrl,
                DiscordBridgeCore.RequestPayload(character, realm, text), "request");
        }).WithName("DiscordRequest")
          .WithSummary("Internal: forward a player @request report to staff Discord");

        app.MapPost("/internal/discord/chat", async (HttpContext http) =>
        {
            if (Gate(http, cfg, cfg.DiscordChatWebhookUrl) is { } denied)
                return denied;
            if (!cfg.DiscordChatRelay)
                return Reject(StatusCodes.Status403Forbidden, "chat_relay_disabled");
            using var body = await ReadJson(http);
            if (body is null) return Reject(StatusCodes.Status400BadRequest, "invalid_request");
            // Opt-in is per message and must be explicit: relaying
            // chat the player did not agree to share never happens.
            if (!GetBool(body, "optIn"))
                return Reject(StatusCodes.Status403Forbidden, "chat_not_opted_in");
            var character = DiscordBridgeCore.Clean(Get(body, "character"), 32);
            var text = DiscordBridgeCore.Clean(Get(body, "message"), 500);
            var realm = DiscordBridgeCore.RealmLabel(Get(body, "realm"));
            if (!DiscordBridgeCore.ValidCharacter(character)
                || text.Length == 0 || realm is null)
                return Reject(StatusCodes.Status400BadRequest, "invalid_request");
            if (!Allow("chat:" + character.ToLowerInvariant(), 10, TimeSpan.FromMinutes(1)))
                return Reject(StatusCodes.Status429TooManyRequests, "rate_limited");
            return await Send(cfg.DiscordChatWebhookUrl,
                DiscordBridgeCore.ChatPayload(character, realm, text), "chat");
        }).WithName("DiscordChat")
          .WithSummary("Internal: relay one opted-in global chat message to Discord");
    }

    private static bool Configured(ApiConfig cfg, string webhookUrl) =>
        cfg.DiscordBridgeSecret.Length >= 16
        && DiscordBridgeCore.IsValidWebhookUrl(webhookUrl);

    /// <summary>Null when the call may proceed; an error result otherwise.</summary>
    private static IResult? Gate(HttpContext http, ApiConfig cfg, string webhookUrl)
    {
        if (!Configured(cfg, webhookUrl))
            return Reject(StatusCodes.Status503ServiceUnavailable, "discord_not_configured");
        if (!DiscordBridgeCore.BearerOk(
                http.Request.Headers.Authorization.ToString(), cfg.DiscordBridgeSecret))
            return Reject(StatusCodes.Status401Unauthorized, "unauthorized");
        return null;
    }

    private static IResult Reject(int status, string error) =>
        Results.Json(new ApiError(error, Messages.DiscordBridgeRejected), statusCode: status);

    private static async Task<IResult> Send(string webhookUrl, string payload, string kind)
    {
        try
        {
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(webhookUrl + "?wait=true", content);
            // Status only in logs: never the URL (it is a credential)
            // and never the message body (it may be player chat).
            Console.Error.WriteLine(
                $"friheim-api: discord {kind} -> {(int)response.StatusCode}");
            if (response.IsSuccessStatusCode)
                return Results.Json(new { ok = true });
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return Reject(StatusCodes.Status429TooManyRequests, "discord_rate_limited");
            return Reject(StatusCodes.Status502BadGateway, "discord_unavailable");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Console.Error.WriteLine($"friheim-api: discord {kind} -> unreachable");
            return Reject(StatusCodes.Status502BadGateway, "discord_unavailable");
        }
    }

    private static bool Allow(string key, int limit, TimeSpan window)
    {
        var now = DateTimeOffset.UtcNow;
        if (Windows.Count > 10_000)
            foreach (var stale in Windows.Where(w => now - w.Value.Start > window))
                Windows.TryRemove(stale.Key, out _);
        var entry = Windows.AddOrUpdate(key,
            _ => (now, 1),
            (_, old) => now - old.Start > window ? (now, 1) : (old.Start, old.Count + 1));
        return entry.Count <= limit;
    }

    private static async Task<JsonDocument?> ReadJson(HttpContext http)
    {
        try { return await JsonDocument.ParseAsync(http.Request.Body); }
        catch (JsonException) { return null; }
    }

    private static string Get(JsonDocument doc, string name) =>
        doc.RootElement.ValueKind == JsonValueKind.Object
        && doc.RootElement.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    private static bool GetBool(JsonDocument doc, string name) =>
        doc.RootElement.ValueKind == JsonValueKind.Object
        && doc.RootElement.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.True;
}
