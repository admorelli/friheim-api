using Friheim.Api;
using Xunit;

public class AhPriceHistoryCoreTests
{
    private static AhPriceHistoryCore.PriceHistoryQuery Parse(
        Dictionary<string, string> q) =>
        AhPriceHistoryCore.ParseQuery(
            name => q.TryGetValue(name, out var v) ? v : null);

    [Fact]
    public void ItemIdIsRequiredAndPositive()
    {
        Assert.Equal("ah_invalid_item", Parse(new()).Error);
        Assert.Equal("ah_invalid_item",
            Parse(new() { ["itemId"] = "0" }).Error);
        Assert.Equal("ah_invalid_item",
            Parse(new() { ["itemId"] = "-501" }).Error);
        Assert.Equal("ah_invalid_item",
            Parse(new() { ["itemId"] = "red potion" }).Error);
        var ok = Parse(new() { ["itemId"] = "501" });
        Assert.Null(ok.Error);
        Assert.Equal(501, ok.ItemId);
        Assert.Equal(30, ok.Days);
        Assert.Equal("day", ok.Bucket);
    }

    [Fact]
    public void DaysClampAndBucketValidates()
    {
        Assert.Equal(1, Parse(new()
            { ["itemId"] = "501", ["days"] = "0" }).Days);
        Assert.Equal(90, Parse(new()
            { ["itemId"] = "501", ["days"] = "365" }).Days);
        Assert.Equal("ah_invalid_filter", Parse(new()
            { ["itemId"] = "501", ["days"] = "many" }).Error);
        var week = Parse(new()
            { ["itemId"] = "501", ["bucket"] = "Week" });
        Assert.Null(week.Error);
        Assert.Equal(604_800, week.BucketSeconds);
        Assert.Equal("ah_invalid_filter", Parse(new()
            { ["itemId"] = "501", ["bucket"] = "hour" }).Error);
    }

    [Fact]
    public void BucketsAlignToUtcBoundaries()
    {
        // 2027-01-01T12:00:00Z
        const long noon = 1_798_804_800;
        Assert.Equal(noon - 43_200,
            AhPriceHistoryCore.BucketStart(noon, 86_400));
        Assert.Equal(0, AhPriceHistoryCore.BucketStart(noon, 604_800)
            % 604_800);
        Assert.Equal(noon - 30 * 86_400,
            AhPriceHistoryCore.WindowStart(noon, 30));
    }

    [Fact]
    public void AverageIsVolumeWeighted()
    {
        // 100 units at 10 + 1 unit at 1000: weighted ~19.8, the
        // naive mean of prices (505) would mislead every listing.
        Assert.Equal(2000m / 101,
            AhPriceHistoryCore.WeightedAverage(2000m, 101));
        Assert.Equal(0m, AhPriceHistoryCore.WeightedAverage(100m, 0));
    }

    private static AhPriceHistoryCore.Bucket Bucket(
        long start, string currency, long item, string segment,
        long trades, long qty, long min, long max, decimal volume) =>
        AhPriceHistoryCore.ToBucket(new AhPriceHistoryCore.BucketRow(
            start, currency, item, segment, trades, qty, min, max,
            volume));

    [Fact]
    public void SummaryNeverMergesCurrenciesOrSegments()
    {
        var buckets = new[]
        {
            Bucket(1_798_761_600, "zeny", 0, "standard",
                2, 101, 10, 1000, 2000m),
            Bucket(1_798_848_000, "zeny", 0, "standard",
                1, 10, 20, 20, 200m),
            Bucket(1_798_848_000, "mora_coin", 6380, "standard",
                1, 3, 5, 5, 15m),
            Bucket(1_798_848_000, "cosmetic_credit", 0, "cosmetic",
                1, 1, 50, 50, 50m),
        };
        var summary = AhPriceHistoryCore.Summarize(buckets);
        Assert.Equal(3, summary.Length);

        var zeny = summary.Single(s => s.Currency.Id == "zeny");
        Assert.Equal(3, zeny.Trades);
        Assert.Equal(111, zeny.Quantity);
        Assert.Equal(10, zeny.MinPrice);
        Assert.Equal(1000, zeny.MaxPrice);
        Assert.Equal(2200m / 111, zeny.AveragePrice);
        Assert.Equal(1_798_848_000, zeny.LastBucketStartUnix);

        // Item-backed units stay ID-labelled, never a Gravity name.
        var mora = summary.Single(s => s.Currency.Id == "mora_coin");
        Assert.Equal(6380, mora.Currency.ItemId);
        Assert.DoesNotContain("Mora", mora.Currency.Label);

        var cosmetic = summary.Single(
            s => s.Currency.Id == "cosmetic_credit");
        Assert.Equal("cosmetic", cosmetic.Segment);
    }

    [Fact]
    public void LegacyEmptyCurrencyIsZenyAndBarterKeepsItemId()
    {
        var legacy = Bucket(0, "", 0, "", 1, 1, 10, 10, 10m);
        Assert.Equal("zeny", legacy.Currency.Id);
        Assert.Equal("standard", legacy.Segment);
        var barter = Bucket(0, "barter_501", 0, "standard",
            1, 1, 2, 2, 2m);
        Assert.Equal("barter", barter.Currency.Kind);
        Assert.Equal(501, barter.Currency.ItemId);
    }

    [Fact]
    public void CacheKeyCoversEveryInput()
    {
        var a = AhPriceHistoryCore.CacheKey("pure", 501, null, 30, "day");
        Assert.NotEqual(a, AhPriceHistoryCore.CacheKey(
            "swift", 501, null, 30, "day"));
        Assert.NotEqual(a, AhPriceHistoryCore.CacheKey(
            "pure", 502, null, 30, "day"));
        Assert.NotEqual(a, AhPriceHistoryCore.CacheKey(
            "pure", 501, "zeny", 30, "day"));
        Assert.NotEqual(a, AhPriceHistoryCore.CacheKey(
            "pure", 501, null, 7, "day"));
        Assert.NotEqual(a, AhPriceHistoryCore.CacheKey(
            "pure", 501, null, 30, "week"));
    }
}
