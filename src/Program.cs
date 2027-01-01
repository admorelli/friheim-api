// Friheim intermediate API — ASP.NET Core Minimal APIs (C#), REST/JSON.
//
// Architecture rule (Allan, 2026-12-25): site/browser -> this API ->
// MariaDB/game server. The site never talks to the database, never
// receives database credentials and database ports are never published
// to it. This process is the only component with a database login, and
// that login is least-privilege: SELECT-only for status/rankings. A
// future register endpoint gets its own strict write user, never this one.
//
// Stack: C# because Allan maintains this project (C# dev; no Node/TS
// in the API). Astro stays for the static site, build-time only.
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.RateLimiting;
using Friheim.Api;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.OpenApi.Models;
using MySqlConnector;

var builder = WebApplication.CreateBuilder(args);

string Env(string key, string fallback) =>
    Environment.GetEnvironmentVariable(key) is { Length: > 0 } v ? v : fallback;

var cfg = new ApiConfig(
    Port: RealmStatusCore.ParsePort(Env("FRIHEIM_API_PORT", "8081"), 8081),
    // Realm-status probes (2027-01-01): the old defaults named the
    // pre-blue/green generation, so every realm reported offline
    // while up. Preferred: mount the gateway routes file read-only
    // (FRIHEIM_GW_ROUTES_FILE) and set FRIHEIM_REALM_ID, so probes
    // follow the active blue/green generation at flip time. The
    // explicit host/ports below are the fallback (current local
    // backends: friheim-pure-blue 6900/6121/5121, friheim-swift-blue
    // 26900/26121/25121, friheim-storm-blue 36900/36121/35121).
    // FRIHEIM_GATEWAY_HOST optionally adds the player-facing TLS
    // edge (friheim-gateway 16901/16902/16903) to the probe, so
    // "online" means the whole player path answers.
    RealmId: RealmStatusCore.NormalizeRealmId(
        Environment.GetEnvironmentVariable("FRIHEIM_REALM_ID"),
        Env("FRIHEIM_SERVER_NAME", "Midgard Pure")),
    GatewayRoutesFile: Env("FRIHEIM_GW_ROUTES_FILE", ""),
    GameHost: Env("FRIHEIM_GAME_HOST", "host.containers.internal"),
    LoginPort: RealmStatusCore.ParsePort(Env("FRIHEIM_LOGIN_PORT", "6900"), 6900),
    CharPort: RealmStatusCore.ParsePort(Env("FRIHEIM_CHAR_PORT", "6121"), 6121),
    MapPort: RealmStatusCore.ParsePort(Env("FRIHEIM_MAP_PORT", "5121"), 5121),
    GatewayHost: Env("FRIHEIM_GATEWAY_HOST", ""),
    GatewayLoginPort: RealmStatusCore.ParsePort(Env("FRIHEIM_GATEWAY_LOGIN_PORT", "16901"), 16901),
    GatewayCharPort: RealmStatusCore.ParsePort(Env("FRIHEIM_GATEWAY_CHAR_PORT", "16902"), 16902),
    GatewayMapPort: RealmStatusCore.ParsePort(Env("FRIHEIM_GATEWAY_MAP_PORT", "16903"), 16903),
    ServerName: Env("FRIHEIM_SERVER_NAME", "Midgard Pure"),
    Packetver: Env("FRIHEIM_PACKETVER", "20250402"),
    DataPin: Env("FRIHEIM_DATA_PIN", "iRO Dec-25-2026"),
    NewsPath: Env("FRIHEIM_NEWS_PATH", "/srv/friheim/news.json"),
    CorsOrigins: Env("FRIHEIM_CORS_ORIGINS", "http://127.0.0.1:18770,http://localhost:18770")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
    RateLimitPerMin: int.TryParse(Env("FRIHEIM_RATE_LIMIT_PER_MIN", "120"), out var rateLimit)
        ? Math.Clamp(rateLimit, 1, 100_000) : 120,
    // Read from the environment only. Never logged, never returned,
    // never present in the site container.
    DatabaseUrl: Environment.GetEnvironmentVariable("FRIHEIM_DATABASE_URL") ?? "",
    // Panel DB login: separate least-privilege user (db/panel-grants.sql).
    // Falls back to the read-only URL only in the local test stack.
    PanelDatabaseUrl: Environment.GetEnvironmentVariable("FRIHEIM_PANEL_DATABASE_URL")
        ?? Environment.GetEnvironmentVariable("FRIHEIM_DATABASE_URL") ?? "",
    // Enable only after the Argon2id-patched login-server is deployed.
    MigrateLegacy: Env("FRIHEIM_PANEL_MIGRATE_LEGACY", "0") == "1",
    CookieSecure: Env("FRIHEIM_COOKIE_SECURE", "0") == "1",
    // SSO: client ids are public config; secrets come from the vault/
    // environment only and are never committed. Test provider is
    // local-stack only and must stay off in production.
    GoogleClientId: Env("FRIHEIM_GOOGLE_CLIENT_ID", ""),
    DiscordClientId: Env("FRIHEIM_DISCORD_CLIENT_ID", ""),
    SsoTestProvider: Env("FRIHEIM_SSO_TEST_PROVIDER", "0") == "1",
    // Global account (Allan, 2026-12-25): exactly one API instance is
    // the account API (FRIHEIM_AUTH_MODE=global, the home/Pure realm);
    // realm APIs run FRIHEIM_AUTH_MODE=disabled and serve status/news
    // only. The global instance reaches each other realm's database
    // through FRIHEIM_REALMS_JSON (environment only, never committed)
    // to provision shadow accounts and mint realm-bound tickets.
    AuthEnabled: Env("FRIHEIM_AUTH_MODE", "global") != "disabled",
    Realms: RealmConfig.Parse(Environment.GetEnvironmentVariable("FRIHEIM_REALMS_JSON")),
    // Registration without SSO (Allan, 2026-12-25): closed by
    // default; the local testers stack sets local (honeypot + rate
    // limit, honest captcha placeholder, immediate sign-in); public
    // requires a Turnstile secret and fails closed without one.
    RegistrationMode: Env("FRIHEIM_REGISTRATION_MODE", "closed").ToLowerInvariant(),
    CaptchaSecret: Environment.GetEnvironmentVariable("FRIHEIM_CAPTCHA_SECRET") ?? "",
    // TLS gateway (Allan, 2026-12-25): shared secret for the
    // internal validate-game-ticket endpoint. Environment only;
    // empty fails closed. mTLS is the production target.
    GatewaySecret: Environment.GetEnvironmentVariable("FRIHEIM_GATEWAY_SECRET") ?? "",
    // Discord bridge (Allan, 2026-12-27): webhook URLs are
    // credentials and the bridge secret authenticates internal
    // callers; environment only, never logged or returned. Chat
    // relay stays off unless explicitly enabled here AND each
    // message carries the player's opt-in.
    DiscordAnnounceWebhookUrl: Environment.GetEnvironmentVariable("FRIHEIM_DISCORD_ANNOUNCE_WEBHOOK_URL") ?? "",
    DiscordRequestWebhookUrl: Environment.GetEnvironmentVariable("FRIHEIM_DISCORD_REQUEST_WEBHOOK_URL") ?? "",
    DiscordChatWebhookUrl: Environment.GetEnvironmentVariable("FRIHEIM_DISCORD_CHAT_WEBHOOK_URL") ?? "",
    DiscordBridgeSecret: Environment.GetEnvironmentVariable("FRIHEIM_DISCORD_BRIDGE_SECRET") ?? "",
    DiscordChatRelay: Env("FRIHEIM_DISCORD_CHAT_RELAY", "0") == "1");

builder.WebHost.ConfigureKestrel(o =>
{
    o.ListenAnyIP(cfg.Port);
    o.Limits.MaxRequestBodySize = 16 * 1024;
});
builder.Services.AddSingleton(cfg);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o => o.SwaggerDoc("v1", new OpenApiInfo
{
    Title = "Friheim API",
    Version = "v1",
    Description = "Intermediate API between the Friheim website and the "
        + "MariaDB/game server. The website and browser never talk to the "
        + "database. English-first: translations are generated later from "
        + "this English source.",
}));
builder.Services.AddCors(o => o.AddPolicy("site", p => p
    .WithOrigins(cfg.CorsOrigins)
    .WithMethods("GET", "POST")
    .WithHeaders("content-type", "x-friheim-panel")
    .AllowCredentials()));
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = async (ctx, token) =>
    {
        ctx.HttpContext.Response.ContentType = "application/json";
        await ctx.HttpContext.Response.WriteAsync(
            JsonSerializer.Serialize(
                new ApiError("rate_limited", Messages.RateLimited),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            token);
    };
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
        RateLimitPartition.GetFixedWindowLimiter(
            ClientIp(http),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = cfg.RateLimitPerMin,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));
});

var app = builder.Build();

app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["x-content-type-options"] = "nosniff";
    ctx.Response.Headers["x-frame-options"] = "DENY";
    ctx.Response.Headers["referrer-policy"] = "no-referrer";
    ctx.Response.Headers["cache-control"] = "no-store";
    await next();
});
app.UseCors("site");
app.UseRateLimiter();
// OpenAPI for maintainers; in production keep it behind the tunnel
// admin path or disable with FRIHEIM_OPENAPI=0.
if (Env("FRIHEIM_OPENAPI", "1") == "1")
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

var statusCache = new StatusCache();

app.MapGet("/healthz", () => Results.Json(new { ok = true }))
    .WithName("Healthz")
    .WithSummary("Liveness check")
    .WithDescription("Returns ok when the API process is up. No dependencies.");

app.MapGet("/api/status", async (ApiConfig c) =>
{
    if (statusCache.TryGet(out var cached)) return Results.Json(cached);
    // Presentation -> BLL (RealmStatusCore target decision) -> DML
    // (TCP probes below). The routes file is re-read on every
    // uncached check, so a blue/green flip is picked up within the
    // 15s status cache, with no API restart or reconfiguration.
    var target = await ProbeTargetFor(c);
    var edge = RealmStatusCore.GatewayTarget(
        c.GatewayHost, c.GatewayLoginPort, c.GatewayCharPort, c.GatewayMapPort);
    var backend = target is null
        ? new[] { false, false, false }
        : await Task.WhenAll(
            Probe(target.Host, target.LoginPort),
            Probe(target.Host, target.CharPort),
            Probe(target.Host, target.MapPort));
    bool?[] gateway = edge is null
        ? new bool?[] { null, null, null }
        : (await Task.WhenAll(
            Probe(edge.Host, edge.LoginPort),
            Probe(edge.Host, edge.CharPort),
            Probe(edge.Host, edge.MapPort)))
            .Select(p => (bool?)p).ToArray();
    var login = RealmStatusCore.ChannelOnline(backend[0], gateway[0]);
    var chr = RealmStatusCore.ChannelOnline(backend[1], gateway[1]);
    var map = RealmStatusCore.ChannelOnline(backend[2], gateway[2]);
    var body = new ServerStatus(
        Server: c.ServerName,
        Online: RealmStatusCore.AllOnline(login, chr, map),
        LoginOnline: login,
        CharOnline: chr,
        MapOnline: map,
        PlayersOnline: await PlayersOnline(c.DatabaseUrl),
        Packetver: c.Packetver,
        DataPin: c.DataPin,
        CheckedAtUnix: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        Realm: c.RealmId,
        ProbeSource: target?.Source ?? RealmStatusCore.SourceConfiguredHost,
        ActiveGeneration: target?.Generation,
        GatewayOnline: edge is null ? null : gateway.All(g => g == true));
    statusCache.Set(body);
    return Results.Json(body);
})
    .WithName("GetStatus")
    .WithSummary("Server status")
    .WithDescription("Online state from login/character/map TCP probes of the "
        + "active blue/green backend (gateway routes file when configured, "
        + "explicit host/ports otherwise) and of the TLS gateway edge when "
        + "configured, players online from a read-only database count when "
        + "configured (null otherwise, never invented), plus the packetver "
        + "and data pin.");

app.MapGet("/api/news", async (ApiConfig c) =>
{
    var items = new List<NewsItem>();
    try
    {
        await using var stream = File.OpenRead(c.NewsPath);
        var raw = await JsonSerializer.DeserializeAsync<List<NewsItem>>(
            stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (raw is not null)
            items = raw.Where(i => i.Date.Length > 0 && i.Title.Length > 0).ToList();
    }
    catch { /* honest empty list, never a stack trace to the site */ }
    return Results.Json(new { items });
})
    .WithName("GetNews")
    .WithSummary("News and changelog")
    .WithDescription("News items from Friheim's own news.json, newest content as "
        + "published there. An unreadable file yields an honest empty list.");

if (cfg.AuthEnabled)
{
    PanelAuth.Map(app, cfg);
    AuctionHouse.Map(app, cfg);
    GatewayAuth.Map(app, cfg);
    Registration.Map(app, cfg);
    Sso.Map(app, cfg);
    // Only the global instance bridges to Discord, so announcements
    // are never triple-posted by the realm APIs.
    DiscordBridge.Map(app, cfg);
}
else
{
    GlobalAccount.MapAuthDisabled(app);
}

app.MapFallback(() => Results.Json(
    new ApiError("not_found", Messages.NotFound),
    statusCode: StatusCodes.Status404NotFound));

Console.Error.WriteLine(
    cfg.DatabaseUrl.Length > 0
        ? "friheim-api: read-only database configured"
        : "friheim-api: no database configured, player count omitted");
app.Run();

static string ClientIp(HttpContext http)
{
    // Behind our site proxy / Cloudflare. Rate limiting only, never auth.
    foreach (var key in new[] { "CF-Connecting-IP", "X-Forwarded-For" })
    {
        var first = http.Request.Headers[key].ToString().Split(',')[0].Trim();
        if (first.Length is > 0 and <= 64) return first;
    }
    return http.Connection.RemoteIpAddress?.ToString() ?? "direct";
}

// DML: resolve the probe target. A readable routes file naming
// this realm wins (active generation); anything else falls back to
// the explicit configured host. No host/port is ever returned to
// clients: only the source/generation labels above.
static async Task<RealmStatusCore.ProbeTarget?> ProbeTargetFor(ApiConfig c)
{
    if (c.GatewayRoutesFile.Length > 0)
    {
        try
        {
            var json = await File.ReadAllTextAsync(c.GatewayRoutesFile);
            var fromRoutes = RealmStatusCore.ParseGatewayRoutes(json, c.RealmId);
            if (fromRoutes is not null) return fromRoutes;
        }
        catch { /* unreadable mount: configured-host fallback */ }
    }
    return RealmStatusCore.ConfiguredTarget(
        c.GameHost, c.LoginPort, c.CharPort, c.MapPort);
}

static async Task<bool> Probe(string host, int port)
{
    try
    {
        using var client = new TcpClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(900));
        await client.ConnectAsync(host, port, cts.Token);
        return client.Connected;
    }
    catch { return false; }
}

static async Task<long?> PlayersOnline(string databaseUrl)
{
    if (databaseUrl.Length == 0) return null;
    try
    {
        // SELECT-only user by design (see docs/site-api.md). The query
        // is fixed; no user input ever reaches SQL.
        await using var conn = new MySqlConnection(databaseUrl);
        await conn.OpenAsync();
        await using var cmd = new MySqlCommand(
            "SELECT COUNT(*) FROM `char` WHERE online = 1", conn)
        { CommandTimeout = 3 };
        var n = await cmd.ExecuteScalarAsync();
        return n is null ? null : Convert.ToInt64(n);
    }
    catch { return null; } // never leak DB errors/credentials to the site
}

public record ApiConfig(
    int Port, string RealmId, string GatewayRoutesFile,
    string GameHost, int LoginPort, int CharPort, int MapPort,
    string GatewayHost, int GatewayLoginPort, int GatewayCharPort,
    int GatewayMapPort,
    string ServerName, string Packetver, string DataPin, string NewsPath,
    string[] CorsOrigins, int RateLimitPerMin, string DatabaseUrl,
    string PanelDatabaseUrl, bool MigrateLegacy, bool CookieSecure,
    string GoogleClientId, string DiscordClientId, bool SsoTestProvider,
    bool AuthEnabled, RealmConfig[] Realms,
    string RegistrationMode, string CaptchaSecret, string GatewaySecret,
    string DiscordAnnounceWebhookUrl, string DiscordRequestWebhookUrl,
    string DiscordChatWebhookUrl, string DiscordBridgeSecret,
    bool DiscordChatRelay);

record ServerStatus(
    string Server, bool Online, bool LoginOnline, bool CharOnline,
    bool MapOnline, long? PlayersOnline, string Packetver, string DataPin,
    long CheckedAtUnix, string Realm, string ProbeSource,
    string? ActiveGeneration, bool? GatewayOnline);

record NewsItem(string Date, string Title, string Body, string Tag = Messages.DefaultNewsTag);
public record ApiError(string Error, string Message);

sealed class StatusCache
{
    private readonly object _lock = new();
    private (DateTimeOffset At, ServerStatus Body)? _entry;

    public bool TryGet(out ServerStatus body)
    {
        lock (_lock)
        {
            if (_entry is { } e && DateTimeOffset.UtcNow - e.At < TimeSpan.FromSeconds(15))
            {
                body = e.Body;
                return true;
            }
        }
        body = null!;
        return false;
    }

    public void Set(ServerStatus body)
    {
        lock (_lock) _entry = (DateTimeOffset.UtcNow, body);
    }
}
