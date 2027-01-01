using Friheim.Api;
using Xunit;

public class RealmStatusCoreTests
{
    // The live routes shape (gateway README, blue/green section):
    // the active generation is the only correct probe target, and
    // it changes at flip time without touching the API.
    private const string Routes = """
        {
          "pure":  {"active": "blue",
                    "backends": {"blue":  {"host": "friheim-pure-blue",
                                           "login": 6900, "char": 6121, "map": 5121},
                                 "green": {"host": "friheim-pure-green",
                                           "login": 6900, "char": 6121, "map": 5121}}},
          "swift": {"active": "green",
                    "backends": {"blue":  {"host": "friheim-swift-blue",
                                           "login": 26900, "char": 26121, "map": 25121},
                                 "green": {"host": "friheim-swift-green",
                                           "login": 26900, "char": 26121, "map": 25121}}},
          "storm": {"active": "blue",
                    "backends": {"blue":  {"host": "friheim-storm-blue",
                                           "login": 36900, "char": 36121, "map": 35121}}}
        }
        """;

    [Fact]
    public void RoutesPickTheActiveGenerationPerRealm()
    {
        var pure = RealmStatusCore.ParseGatewayRoutes(Routes, "pure")!;
        Assert.Equal("friheim-pure-blue", pure.Host);
        Assert.Equal((6900, 6121, 5121),
            (pure.LoginPort, pure.CharPort, pure.MapPort));
        Assert.Equal("blue", pure.Generation);
        Assert.Equal(RealmStatusCore.SourceGatewayRoutes, pure.Source);

        // Swift flipped to green: probes must follow the flip, not
        // the draining blue generation.
        var swift = RealmStatusCore.ParseGatewayRoutes(Routes, "swift")!;
        Assert.Equal("friheim-swift-green", swift.Host);
        Assert.Equal((26900, 26121, 25121),
            (swift.LoginPort, swift.CharPort, swift.MapPort));

        var storm = RealmStatusCore.ParseGatewayRoutes(Routes, "storm")!;
        Assert.Equal("friheim-storm-blue", storm.Host);
        Assert.Equal(36900, storm.LoginPort);
    }

    [Fact]
    public void FlatRoutesShapeIsAccepted()
    {
        var target = RealmStatusCore.ParseGatewayRoutes(
            """{"swift":{"host":"swift-server","login":26900,"char":26121,"map":25121}}""",
            "swift")!;
        Assert.Equal("swift-server", target.Host);
        Assert.Null(target.Generation);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"pure":{"active":"green","backends":{"blue":{"host":"h","login":1,"char":2,"map":3}}}}""")]
    [InlineData("""{"pure":{"active":"blue","backends":{"blue":{"host":"bad host!","login":6900,"char":6121,"map":5121}}}}""")]
    [InlineData("""{"pure":{"active":"blue","backends":{"blue":{"host":"h","login":0,"char":6121,"map":5121}}}}""")]
    [InlineData("""{"pure":{"active":"blue","backends":{"blue":{"host":"h","login":70000,"char":6121,"map":5121}}}}""")]
    [InlineData("""{"pure":{"host":"h","login":6900,"char":6121}}""")]
    public void MalformedRoutesFailClosed(string? json) =>
        Assert.Null(RealmStatusCore.ParseGatewayRoutes(json, "pure"));

    [Fact]
    public void UnknownRealmInRoutesFailsClosed() =>
        Assert.Null(RealmStatusCore.ParseGatewayRoutes(Routes, "midgard"));

    [Theory]
    [InlineData("pure", "Midgard Pure", "pure")]
    [InlineData(" Swift ", "Midgard Pure", "swift")]
    [InlineData(null, "Midgard Storm", "storm")]
    [InlineData("", "Midgard Swift", "swift")]
    [InlineData("bad id!", "Midgard Pure", "pure")]
    [InlineData(null, null, "pure")]
    [InlineData(null, "Something Else", "pure")]
    public void RealmIdNormalization(
        string? configured, string? serverName, string expected) =>
        Assert.Equal(expected,
            RealmStatusCore.NormalizeRealmId(configured, serverName));

    [Theory]
    [InlineData("6900", 1, 6900)]
    [InlineData(" 26121 ", 1, 26121)]
    [InlineData("abc", 6900, 6900)]
    [InlineData("0", 6900, 6900)]
    [InlineData("65536", 6900, 6900)]
    [InlineData(null, 5121, 5121)]
    public void PortParsingNeverCrashes(
        string? raw, int fallback, int expected) =>
        Assert.Equal(expected, RealmStatusCore.ParsePort(raw, fallback));

    [Fact]
    public void ConfiguredTargetValidatesHostAndPorts()
    {
        Assert.NotNull(RealmStatusCore.ConfiguredTarget(
            "friheim-pure-blue", 6900, 6121, 5121));
        Assert.Null(RealmStatusCore.ConfiguredTarget(
            "bad host", 6900, 6121, 5121));
        Assert.Null(RealmStatusCore.ConfiguredTarget(
            "", 6900, 6121, 5121));
        Assert.Null(RealmStatusCore.ConfiguredTarget(
            "host", 6900, 6121, 0));
    }

    [Fact]
    public void GatewayEdgeIsOptionalButBlockingWhenConfigured()
    {
        Assert.Null(RealmStatusCore.GatewayTarget("", 16901, 16902, 16903));
        var edge = RealmStatusCore.GatewayTarget(
            "friheim-gateway", 16901, 16902, 16903)!;
        Assert.Equal("gateway-edge", edge.Source);

        // No edge probe configured: backend alone decides.
        Assert.True(RealmStatusCore.ChannelOnline(true, null));
        Assert.False(RealmStatusCore.ChannelOnline(false, null));
        // Edge configured: a dead gateway means players cannot
        // reach a healthy backend, so the channel is offline.
        Assert.True(RealmStatusCore.ChannelOnline(true, true));
        Assert.False(RealmStatusCore.ChannelOnline(true, false));
        Assert.False(RealmStatusCore.ChannelOnline(false, true));
    }

    [Fact]
    public void AllChannelsMustAnswer()
    {
        Assert.True(RealmStatusCore.AllOnline(true, true, true));
        Assert.False(RealmStatusCore.AllOnline(true, true, false));
        Assert.False(RealmStatusCore.AllOnline(false, false, false));
    }
}
