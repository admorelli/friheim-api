namespace Friheim.Api;

/// <summary>
/// Pure Auction House rules shared by the panel endpoints and the
/// tests (Allan, 2026-12-27). These mirror the authoritative
/// in-game script (friheim-server
/// npc/custom/friheim/auction_house.txt): fixed-price listings,
/// buy orders with zeny escrow, 7-day expiry and a 5% sale tax
/// paid by the seller. The database escrow tables are the source
/// of truth; this class only decides numbers, never state.
/// </summary>
public static class AuctionHouseCore
{
    public const int TaxPercent = 5;
    public const int ListingDays = 7;
    public const int MaxActivePerAccount = 20;

    /// <summary>Seller proceeds after the 5% tax, integer zeny,
    /// exactly as the in-game script computes it:
    /// total - (total * 5 / 100).</summary>
    public static long Proceeds(long total) =>
        total <= 0 ? 0 : total - total * TaxPercent / 100;

    public static long Tax(long total) => total <= 0 ? 0 : total - Proceeds(total);

    /// <summary>Checked price * quantity; false on overflow or
    /// non-positive inputs, so a huge listing can never wrap
    /// around into a cheap total.</summary>
    public static bool TryTotal(long price, long quantity, out long total)
    {
        total = 0;
        if (price < 1 || quantity < 1) return false;
        try
        {
            total = checked(price * quantity);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    public static bool ValidBuyQuantity(long quantity, long available) =>
        quantity >= 1 && available >= 1 && quantity <= available;

    public static bool IsExpired(long expiresAtUnix, long nowUnix) =>
        expiresAtUnix <= nowUnix;

    public static int ClampLimit(int? limit) =>
        Math.Clamp(limit ?? 50, 1, 100);

    public static int ClampOffset(int? offset) =>
        Math.Clamp(offset ?? 0, 0, 10_000);

    /// <summary>Search term: all digits means an item ID (the API
    /// has no Gravity item-name data, by design); anything else is
    /// a seller/buyer name fragment. Empty means browse all.</summary>
    public static (long? ItemId, string? Text) ParseSearch(string? query)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0) return (null, null);
        if (q.Length > 64) q = q[..64];
        if (q.All(char.IsAsciiDigit) &&
            long.TryParse(q, out var itemId) && itemId > 0)
            return (itemId, null);
        return (null, q);
    }

    /// <summary>Escape a user fragment for LIKE ... ESCAPE '\'
    /// so % and _ typed by a player match literally.</summary>
    public static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
