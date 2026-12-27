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
}
