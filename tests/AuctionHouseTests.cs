using Friheim.Api;
using Xunit;

public class AuctionHouseCoreTests
{
    // 5% tax, integer zeny, exactly like the in-game script:
    // proceeds = total - (total * 5 / 100).
    [Theory]
    [InlineData(100, 95, 5)]
    [InlineData(101, 96, 5)]
    [InlineData(19, 19, 0)]
    [InlineData(1, 1, 0)]
    [InlineData(0, 0, 0)]
    [InlineData(2_000_000_000, 1_900_000_000, 100_000_000)]
    public void TaxAndProceeds(long total, long proceeds, long tax)
    {
        Assert.Equal(proceeds, AuctionHouseCore.Proceeds(total));
        Assert.Equal(tax, AuctionHouseCore.Tax(total));
    }

    [Fact]
    public void TotalIsChecked()
    {
        Assert.True(AuctionHouseCore.TryTotal(500_000_000, 4, out var total));
        Assert.Equal(2_000_000_000, total);
        Assert.False(AuctionHouseCore.TryTotal(long.MaxValue, 2, out _));
        Assert.False(AuctionHouseCore.TryTotal(0, 1, out _));
        Assert.False(AuctionHouseCore.TryTotal(100, 0, out _));
    }

    [Theory]
    [InlineData(1, 10, true)]
    [InlineData(10, 10, true)]
    [InlineData(11, 10, false)]
    [InlineData(0, 10, false)]
    [InlineData(1, 0, false)]
    public void BuyQuantityRules(long qty, long available, bool expected) =>
        Assert.Equal(expected, AuctionHouseCore.ValidBuyQuantity(qty, available));

    [Fact]
    public void SearchParsesItemIdOrName()
    {
        Assert.Equal((501L, (string?)null), AuctionHouseCore.ParseSearch("501"));
        Assert.Equal(((long?)null, "Allan"), AuctionHouseCore.ParseSearch(" Allan "));
        Assert.Equal(((long?)null, (string?)null), AuctionHouseCore.ParseSearch(""));
        Assert.Equal(((long?)null, (string?)null), AuctionHouseCore.ParseSearch(null));
        // "0" is not an item id; it stays a name fragment.
        Assert.Equal(((long?)null, "0"), AuctionHouseCore.ParseSearch("0"));
    }

    [Fact]
    public void LikeFragmentsAreEscaped()
    {
        Assert.Equal("100\\%\\_\\\\", AuctionHouseCore.EscapeLike("100%_\\"));
    }

    [Fact]
    public void PaginationIsClamped()
    {
        Assert.Equal(50, AuctionHouseCore.ClampLimit(null));
        Assert.Equal(100, AuctionHouseCore.ClampLimit(10_000));
        Assert.Equal(1, AuctionHouseCore.ClampLimit(0));
        Assert.Equal(0, AuctionHouseCore.ClampOffset(-5));
        Assert.Equal(10_000, AuctionHouseCore.ClampOffset(999_999));
    }

    [Fact]
    public void ExpiryBoundary()
    {
        Assert.True(AuctionHouseCore.IsExpired(100, 100));
        Assert.False(AuctionHouseCore.IsExpired(101, 100));
    }

    [Fact]
    public void CurrencyCatalogCoversEveryUnitAllanNamed()
    {
        var ids = AuctionHouseCore.CurrencyCatalog.Select(c => c.Id).ToArray();
        Assert.Equal(
            new[] { "zeny", "barter", "episode-coin", "episode-token",
                    "valuable", "blessings", "credits" }, ids.Take(7).ToArray());
        // Server catalogue codes (friheim_ah_currency seed).
        Assert.Contains("blacksmith_blessing", ids);
        Assert.Contains("mora_coin", ids);
        Assert.Contains("earned_credit", ids);
        Assert.Contains("cosmetic_credit", ids);
        // Only zeny is web-tradeable; credits are earned in game
        // and cosmetics are a separate segment, never pay-to-win.
        Assert.All(AuctionHouseCore.CurrencyCatalog,
            c => Assert.Equal(c.Id == "zeny", c.WebBuy));
        Assert.Contains("cosmetic", AuctionHouseCore.SegmentCatalog);
    }

    [Theory]
    [InlineData(null, 0, "zeny")]
    [InlineData("", 0, "zeny")]
    [InlineData("Zeny", 0, "zeny")]
    [InlineData("barter", 501, "item:501")]
    [InlineData("blessing", 0, "blessings")]
    [InlineData("credit", 0, "credits")]
    [InlineData("episode-coin-17", 0, "episode-coin-17")]
    [InlineData("bad id!", 0, "zeny")]
    public void CurrencyIdsNormalize(string? raw, long itemId, string expected) =>
        Assert.Equal(expected, AuctionHouseCore.NormalizeCurrencyId(raw, itemId));

    [Fact]
    public void UnknownEpisodeUnitsStayExtensible()
    {
        var coin = AuctionHouseCore.DescribeCurrency("episode-coin-17");
        Assert.Equal("episode_coin", coin.Kind);
        Assert.True(coin.InGameOnly);
        Assert.False(AuctionHouseCore.IsWebTradeable(coin));
        var barter = AuctionHouseCore.DescribeCurrency("barter", 501);
        Assert.Equal("item:501", barter.Id);
        Assert.Equal(501, barter.ItemId);
        var generic = AuctionHouseCore.DescribeCurrency("barter_501");
        Assert.Equal("barter", generic.Kind);
        Assert.Equal(501, generic.ItemId);
        Assert.Equal("blessing",
            AuctionHouseCore.DescribeCurrency("blacksmith_blessing").Kind);
        Assert.Equal("episode_coin",
            AuctionHouseCore.DescribeCurrency("mora_coin").Kind);
        Assert.Equal("episode_token",
            AuctionHouseCore.DescribeCurrency("eden_merit_badge").Kind);
        Assert.Equal("cosmetic",
            AuctionHouseCore.DescribeCurrency("cosmetic_credit").Kind);
    }

    [Theory]
    [InlineData(null, true, null)]
    [InlineData("all", true, null)]
    [InlineData("zeny", true, "zeny")]
    [InlineData("blessing", true, "blessings")]
    [InlineData("cosmetic", true, "cosmetics")]
    [InlineData("item:501", true, "item:501")]
    [InlineData("item:0", false, null)]
    [InlineData("bad id!", false, null)]
    public void CurrencyFilterParses(string? raw, bool ok, string? expected)
    {
        Assert.Equal(ok, AuctionHouseCore.TryParseCurrencyFilter(raw, out var filter));
        Assert.Equal(expected, filter);
    }

    [Fact]
    public void CurrencyFilterMatchesFamiliesAndCosmetics()
    {
        Assert.True(AuctionHouseCore.CurrencyMatchesFilter(
            AuctionHouseCore.DescribeCurrency("episode-token-2"), "standard", "episode"));
        Assert.True(AuctionHouseCore.CurrencyMatchesFilter(
            AuctionHouseCore.DescribeCurrency("credits"), "cosmetic", "cosmetics"));
        Assert.False(AuctionHouseCore.CurrencyMatchesFilter(
            AuctionHouseCore.DescribeCurrency("zeny"), "standard", "blessings"));
        Assert.True(AuctionHouseCore.CurrencyMatchesFilter(
            AuctionHouseCore.DescribeCurrency("barter", 501), "standard", "item:501"));
    }
}
