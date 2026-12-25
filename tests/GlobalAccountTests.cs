using Friheim.Api;
using Xunit;

public class RealmConfigTests
{
    [Fact]
    public void HomeRealmAlwaysPresent()
    {
        var realms = RealmConfig.All("Midgard Pure", RealmConfig.Parse(null));
        Assert.Single(realms);
        Assert.Equal("pure", realms[0].Id);
        Assert.True(realms[0].IsHome);
    }

    [Fact]
    public void ParsesConfiguredRealmsInOrder()
    {
        var realms = RealmConfig.All("Midgard Pure", RealmConfig.Parse(
            "[{\"id\":\"swift\",\"name\":\"Midgard Swift\",\"databaseUrl\":\"Server=db;Database=swift\"}," +
            "{\"id\":\"storm\",\"name\":\"Midgard Storm\",\"databaseUrl\":\"Server=db;Database=storm\"}]"));
        Assert.Equal(new[] { "pure", "swift", "storm" },
            realms.Select(r => r.Id).ToArray());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[{\"id\":\"pure\",\"name\":\"Fake\",\"databaseUrl\":\"Server=x\"}]")]
    [InlineData("[{\"id\":\"BAD ID!\",\"name\":\"X\",\"databaseUrl\":\"Server=x\"}]")]
    [InlineData("[{\"id\":\"swift\",\"name\":\"X\",\"databaseUrl\":\"\"}]")]
    [InlineData("[{\"id\":\"swift\",\"name\":\"\",\"databaseUrl\":\"Server=x\"}]")]
    public void InvalidEntriesDroppedNeverGuessed(string json) =>
        Assert.Empty(RealmConfig.Parse(json));

    [Fact]
    public void DuplicateRealmIdsDropped()
    {
        var parsed = RealmConfig.Parse(
            "[{\"id\":\"swift\",\"name\":\"A\",\"databaseUrl\":\"Server=a\"}," +
            "{\"id\":\"swift\",\"name\":\"B\",\"databaseUrl\":\"Server=b\"}]");
        Assert.Single(parsed);
        Assert.Equal("A", parsed[0].Name);
    }

    [Fact]
    public void FindDefaultsHomeAndRejectsUnknown()
    {
        var realms = RealmConfig.All("Midgard Pure", RealmConfig.Parse(
            "[{\"id\":\"swift\",\"name\":\"Midgard Swift\",\"databaseUrl\":\"Server=db\"}]"));
        Assert.Equal("pure", RealmConfig.Find(realms, null)!.Id);
        Assert.Equal("pure", RealmConfig.Find(realms, "")!.Id);
        Assert.Equal("swift", RealmConfig.Find(realms, " Swift ")!.Id);
        Assert.Null(RealmConfig.Find(realms, "storm"));
        Assert.Null(RealmConfig.Find(realms, "pure; DROP TABLE login"));
    }

    [Fact]
    public void GlobalAccountMessagesAreHonest()
    {
        Assert.Contains("no separate sign-in per server", Messages.UseGlobalAccount);
        Assert.Contains("Pure, Swift or Storm", Messages.UnknownRealm);
    }
}
