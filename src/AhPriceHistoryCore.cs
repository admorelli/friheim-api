namespace Friheim.Api;

/// <summary>
/// Public Auction House price history (growth, 2027-01-01): what an
/// item actually traded for, per realm and per price unit, as
/// day/week aggregates. Transparency is the point (MuhRO-style AH
/// history, without copying it): players can see a fair price
/// before listing or buying, in every currency the multi-unit AH
/// trades in, with no conversion between units.
///
/// Privacy boundary: aggregates only. The escrow history table
/// writes two rows per trade (buyer 'buy' + seller 'sell', same
/// price/amount); counting both would double every trade, so only
/// the 'sell' side is read. Account ids and counterpart names are
/// never selected, bucket starts are day/week boundaries (never an
/// exact trade timestamp), and item names stay in game (IDs only,
/// Gravity data is never shipped here).
///
/// Layers: this file is the BLL (pure parsing/aggregation, unit
/// tested); AuctionHouse.cs is Presentation + DML (endpoint + the
/// fixed aggregate SQL over friheim_ah_history).
/// </summary>
public static class AhPriceHistoryCore
{
    public const int DefaultDays = 30;
    public const int MaxDays = 90;
    public const long DaySeconds = 86_400;
    public const long WeekSeconds = 604_800;

    public sealed record PriceHistoryQuery(
        long ItemId, int Days, long BucketSeconds, string Bucket,
        string? Error);

    /// <summary>Parse ?itemId=&amp;days=&amp;bucket=. Item id is
    /// required (this is one item's history, not a market dump);
    /// days clamp to 1..90, bucket is day (default) or week.</summary>
    public static PriceHistoryQuery ParseQuery(
        Func<string, string?> query)
    {
        var itemRaw = (query("itemId") ?? "").Trim();
        if (!long.TryParse(itemRaw, out var itemId) || itemId < 1)
            return new PriceHistoryQuery(0, DefaultDays, DaySeconds,
                "day", "ah_invalid_item");

        var days = DefaultDays;
        var daysRaw = (query("days") ?? "").Trim();
        if (daysRaw.Length > 0)
        {
            if (!int.TryParse(daysRaw, out days))
                return new PriceHistoryQuery(itemId, DefaultDays,
                    DaySeconds, "day", "ah_invalid_filter");
            days = Math.Clamp(days, 1, MaxDays);
        }

        var bucket = (query("bucket") ?? "").Trim().ToLowerInvariant();
        return bucket switch
        {
            "" or "day" => new PriceHistoryQuery(
                itemId, days, DaySeconds, "day", null),
            "week" => new PriceHistoryQuery(
                itemId, days, WeekSeconds, "week", null),
            _ => new PriceHistoryQuery(itemId, days, DaySeconds,
                "day", "ah_invalid_filter"),
        };
    }

    /// <summary>Window start (unix) for a query ending now. Buckets
    /// align to epoch boundaries, so day buckets are UTC days.</summary>
    public static long WindowStart(long nowUnix, int days) =>
        nowUnix - days * DaySeconds;

    public static long BucketStart(long unix, long bucketSeconds) =>
        unix - unix % bucketSeconds;

    /// <summary>One aggregate row as read from the database: one
    /// bucket, one currency, one segment. Volume is the exact
    /// SUM(price * amount) in that currency's own unit.</summary>
    public sealed record BucketRow(
        long BucketStartUnix, string CurrencyCode, long CurrencyItemId,
        string Segment, long Trades, long Quantity,
        long MinPrice, long MaxPrice, decimal Volume);

    public sealed record Bucket(
        long BucketStartUnix, string BucketStart,
        AuctionHouseCore.AhCurrency Currency, string Segment,
        long Trades, long Quantity, long MinPrice, long MaxPrice,
        decimal AveragePrice, decimal Volume);

    /// <summary>Volume-weighted average unit price: a stack of 100
    /// at 10 and one unit at 1000 average near 10, not 505. Zero
    /// quantity (should not happen from SQL) yields 0, never NaN.</summary>
    public static decimal WeightedAverage(decimal volume, long quantity) =>
        quantity <= 0 ? 0m : volume / quantity;

    public static Bucket ToBucket(BucketRow row) => new(
        row.BucketStartUnix,
        DateTimeOffset.FromUnixTimeSeconds(row.BucketStartUnix)
            .ToString("yyyy-MM-dd"),
        AuctionHouseCore.DescribeCurrency(
            row.CurrencyCode, row.CurrencyItemId),
        AuctionHouseCore.NormalizeSegment(row.Segment),
        row.Trades, row.Quantity, row.MinPrice, row.MaxPrice,
        WeightedAverage(row.Volume, row.Quantity), row.Volume);

    /// <summary>Per-currency summary over the whole window, derived
    /// from the buckets so summary and series can never disagree.
    /// Currencies are never merged or converted.</summary>
    public sealed record Summary(
        AuctionHouseCore.AhCurrency Currency, string Segment,
        long Trades, long Quantity, long MinPrice, long MaxPrice,
        decimal AveragePrice, decimal Volume, long LastBucketStartUnix);

    public static Summary[] Summarize(IReadOnlyList<Bucket> buckets) =>
        buckets
            .GroupBy(b => (b.Currency.Id, b.Segment))
            .Select(g =>
            {
                var trades = g.Sum(b => b.Trades);
                var quantity = g.Sum(b => b.Quantity);
                var volume = g.Sum(b => b.Volume);
                return new Summary(
                    g.First().Currency, g.Key.Segment, trades, quantity,
                    g.Min(b => b.MinPrice), g.Max(b => b.MaxPrice),
                    WeightedAverage(volume, quantity), volume,
                    g.Max(b => b.BucketStartUnix));
            })
            .OrderBy(s => s.Currency.Id, StringComparer.Ordinal)
            .ThenBy(s => s.Segment, StringComparer.Ordinal)
            .ToArray();

    /// <summary>Cache key for the public endpoint: every input
    /// that changes the answer, nothing personal.</summary>
    public static string CacheKey(
        string realmId, long itemId, string? currencyFilter,
        int days, string bucket) =>
        string.Join('|', realmId, itemId, currencyFilter ?? "all",
            days, bucket);
}
