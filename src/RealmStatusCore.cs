using System.Text.Json;

namespace Friheim.Api;

/// <summary>
/// Realm-status probe targets (2027-01-01). Diagnosis: every realm
/// API reported offline while the realms were up, because the probe
/// configuration still named the pre-blue/green generation
/// (FRIHEIM_GAME_HOST=ro-vanilla_server_1 on Pure, =server with the
/// old compose service name on Swift/Storm). The backends are now
/// blue/green generations behind the TLS gateway
/// (friheim-&lt;realm&gt;-blue / -green, internal ports per realm), so a
/// hard-coded host goes stale again at the next flip.
///
/// The gateway routes file is the one place that always names the
/// active generation per realm (the deploy script atomically
/// replaces it and the gateway hot-reloads it). When
/// FRIHEIM_GW_ROUTES_FILE points at a read-only mount of that file
/// and FRIHEIM_REALM_ID names this instance's realm, probes follow
/// the active generation with no API reconfiguration at flip time.
/// Without it, the explicit FRIHEIM_GAME_HOST/port configuration is
/// used exactly as before. Either way the answer is a real TCP
/// probe of login/char/map: never invented, never cached as online.
///
/// Layers: this file is the BLL (pure parsing/decision, unit
/// tested); Program.cs is Presentation (endpoint) and owns the DML
/// (TCP probes + the read-only player count).
/// </summary>
public static class RealmStatusCore
{
    /// <summary>One login/char/map probe target.</summary>
    public sealed record ProbeTarget(
        string Host, int LoginPort, int CharPort, int MapPort,
        string Source, string? Generation);

    public const string SourceGatewayRoutes = "gateway-routes";
    public const string SourceConfiguredHost = "configured-host";

    /// <summary>Realm id of this API instance. Explicit
    /// FRIHEIM_REALM_ID wins; otherwise derive from the server name
    /// ("Midgard Swift" -&gt; "swift") and fall back to the home
    /// realm, so existing single-realm deployments keep working.</summary>
    public static string NormalizeRealmId(string? configured, string? serverName)
    {
        var id = (configured ?? "").Trim().ToLowerInvariant();
        if (IsRealmId(id)) return id;
        var name = (serverName ?? "").Trim().ToLowerInvariant();
        foreach (var known in new[] { "pure", "swift", "storm" })
            if (name.EndsWith(known, StringComparison.Ordinal))
                return known;
        return RealmConfig.HomeRealmId;
    }

    private static bool IsRealmId(string id) =>
        id.Length is >= 2 and <= 32 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') &&
        char.IsAsciiLetterOrDigit(id[0]);

    /// <summary>Host names are configuration, never user input, but
    /// a malformed value must fail closed (probe reports offline)
    /// instead of crashing the API or probing somewhere unintended.
    /// Accepts DNS names, container names and IP literals.</summary>
    public static bool IsProbeHost(string? host)
    {
        var h = (host ?? "").Trim();
        return h.Length is >= 1 and <= 253 &&
            h.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or ':') &&
            !h.StartsWith('-') && !h.StartsWith('.');
    }

    public static bool IsProbePort(int port) => port is >= 1 and <= 65535;

    /// <summary>Parse a port environment value; invalid values fall
    /// back instead of crashing startup (int.Parse used to take the
    /// whole API down over one typo).</summary>
    public static int ParsePort(string? raw, int fallback) =>
        int.TryParse((raw ?? "").Trim(), out var port) && IsProbePort(port)
            ? port
            : fallback;

    /// <summary>
    /// Active-generation target for one realm from the gateway
    /// routes file:
    /// {"pure":{"active":"blue","backends":{"blue":
    ///   {"host":"friheim-pure-blue","login":6900,"char":6121,"map":5121}}}}
    /// A flat {"pure":{"host":...,"login":...}} shape (the
    /// FRIHEIM_GW_REALMS_JSON form) is also accepted. Returns null
    /// on any malformed/missing data: the caller falls back to the
    /// configured host, and a probe failure still reports offline.
    /// </summary>
    public static ProbeTarget? ParseGatewayRoutes(string? json, string realmId)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            if (!doc.RootElement.TryGetProperty(realmId, out var realm) ||
                realm.ValueKind != JsonValueKind.Object)
                return null;

            string? generation = null;
            var node = realm;
            if (realm.TryGetProperty("backends", out var backends) &&
                backends.ValueKind == JsonValueKind.Object)
            {
                generation = GetString(realm, "active")?.Trim().ToLowerInvariant();
                if (generation is null or "" ||
                    !backends.TryGetProperty(generation, out node) ||
                    node.ValueKind != JsonValueKind.Object)
                    return null;
            }
            return Target(node, SourceGatewayRoutes, generation);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ProbeTarget? Target(
        JsonElement node, string source, string? generation)
    {
        var host = GetString(node, "host")?.Trim() ?? "";
        var login = GetPort(node, "login");
        var chr = GetPort(node, "char");
        var map = GetPort(node, "map");
        if (!IsProbeHost(host) || login is null || chr is null || map is null)
            return null;
        return new ProbeTarget(host, login.Value, chr.Value, map.Value,
            source, generation);
    }

    private static string? GetString(JsonElement node, string property) =>
        node.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? GetPort(JsonElement node, string property)
    {
        if (!node.TryGetProperty(property, out var value)) return null;
        var port = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(value.GetString(), out var s) => s,
            _ => -1,
        };
        return IsProbePort(port) ? port : null;
    }

    /// <summary>Configured-host fallback target, or null when the
    /// configured host/ports are unusable (status then honestly
    /// reports offline with source "configured-host").</summary>
    public static ProbeTarget? ConfiguredTarget(
        string? host, int loginPort, int charPort, int mapPort)
    {
        var h = (host ?? "").Trim();
        if (!IsProbeHost(h) || !IsProbePort(loginPort) ||
            !IsProbePort(charPort) || !IsProbePort(mapPort))
            return null;
        return new ProbeTarget(h, loginPort, charPort, mapPort,
            SourceConfiguredHost, null);
    }

    /// <summary>Gateway edge target (the player-facing TLS channel
    /// ports), when FRIHEIM_GATEWAY_HOST is configured. Probing the
    /// edge as well as the backend means "online" is the whole
    /// player path, not just a backend nobody can reach.</summary>
    public static ProbeTarget? GatewayTarget(
        string? host, int loginPort, int charPort, int mapPort)
    {
        var target = ConfiguredTarget(host, loginPort, charPort, mapPort);
        return target is null
            ? null
            : target with { Source = "gateway-edge" };
    }

    /// <summary>Per-channel online decision: the backend channel
    /// must answer, and the gateway channel too when an edge probe
    /// is configured (null = not configured, does not block).</summary>
    public static bool ChannelOnline(bool backend, bool? gateway) =>
        backend && gateway is not false;

    public static bool AllOnline(
        bool login, bool chr, bool map) => login && chr && map;
}
