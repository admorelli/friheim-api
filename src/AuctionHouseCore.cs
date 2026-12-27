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

    // ---- Multi-unit prices (Allan, 2026-12-27) ----
    // A listing/order price is an amount of one unit: zeny, a
    // barter item (quantity of item #id), episode coins/tokens or
    // other valuables, Blessings, or credits earned through
    // gameplay. Cosmetics are a separate market segment, never a
    // pay-to-win currency. The catalog is extensible: the in-game
    // server may mint new unit ids (e.g. "episode-coin-<episode>"
    // or "item:<id>") and clients must render/filter them without
    // a rebuild, so unknown well-formed ids pass through with a
    // derived kind/label instead of being dropped or called zeny.
    //
    // Web/launcher safety: only zeny can be debited from an
    // offline character and escrowed back through claims with
    // the current tables, so only zeny buys and zeny buy-order
    // cancels are web actions. Every other unit is shown and
    // filtered here but traded in game (@ah), where the live
    // inventory/credit balance is authoritative. Cancelling a
    // listing only returns the escrowed item, so it is safe for
    // every unit.
    public sealed record AhCurrency(
        string Id, string Kind, string Label, long? ItemId,
        bool WebBuy, bool InGameOnly);

    // Family entries first (filter groups), then the in-game
    // server catalogue codes (friheim_ah_currency seed). Item-
    // backed units are labelled by item ID only: item names are
    // Gravity data and are shown in game, never shipped here.
    public static readonly AhCurrency[] CurrencyCatalog =
    {
        new("zeny", "zeny", "Zeny", null, true, false),
        new("barter", "barter", "Barter item", null, false, true),
        new("episode-coin", "episode_coin", "Episode coins", null, false, true),
        new("episode-token", "episode_token", "Episode tokens", null, false, true),
        new("valuable", "valuable", "Valuables", null, false, true),
        new("blessings", "blessing", "Blessings", null, false, true),
        new("credits", "credit", "Credits (earned in game)", null, false, true),
        new("blacksmith_blessing", "blessing", "Blessings \u00b7 Item #6635", 6635, false, true),
        new("mora_coin", "episode_coin", "Episode coin \u00b7 Item #6380", 6380, false, true),
        new("manuk_coin", "episode_coin", "Episode coin \u00b7 Item #6080", 6080, false, true),
        new("splendide_coin", "episode_coin", "Episode coin \u00b7 Item #6081", 6081, false, true),
        new("geffen_magic_coin", "episode_coin", "Episode coin \u00b7 Item #6671", 6671, false, true),
        new("bloody_coin", "episode_coin", "Episode coin \u00b7 Item #7642", 7642, false, true),
        new("eden_merit_badge", "episode_token", "Episode token \u00b7 Item #6495", 6495, false, true),
        new("kvm_badge", "episode_token", "Episode token \u00b7 Item #6376", 6376, false, true),
        new("war_badge", "episode_token", "Episode token \u00b7 Item #7773", 7773, false, true),
        new("gray_shard", "valuable", "Valuable \u00b7 Item #6672", 6672, false, true),
        new("temporal_crystal", "valuable", "Valuable \u00b7 Item #6607", 6607, false, true),
        new("earned_credit", "credit", "Earned Credits", null, false, true),
        new("cosmetic_credit", "cosmetic", "Cosmetic Credits", null, false, true),
    };

    /// <summary>Separate market segments; cosmetics never mix
    /// with power items and are never bought with real money.</summary>
    public static readonly string[] SegmentCatalog = { "standard", "cosmetic" };

    private static bool ValidUnitId(string id) =>
        id.Length is >= 1 and <= 64 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':');

    /// <summary>Canonical unit id for a stored row. Empty/legacy
    /// rows are zeny (the only unit the first escrow tables had);
    /// a barter row with an item id becomes "item:&lt;id&gt;" so
    /// clients can show/filter the exact barter item.</summary>
    public static string NormalizeCurrencyId(string? raw, long itemId)
    {
        var id = (raw ?? "").Trim().ToLowerInvariant();
        if (id.Length == 0 || id == "zeny") return "zeny";
        if ((id is "barter" or "item") && itemId > 0) return "item:" + itemId;
        if (id is "blessing") return "blessings";
        if (id is "credit") return "credits";
        if (id is "valuables") return "valuable";
        return ValidUnitId(id) ? id : "zeny";
    }

    public static AhCurrency DescribeCurrency(string? raw, long itemId = 0)
    {
        var id = NormalizeCurrencyId(raw, itemId);
        if (id.StartsWith("item:", StringComparison.Ordinal) &&
            long.TryParse(id[5..], out var barterId) && barterId > 0)
            return new AhCurrency(id, "barter", "Item #" + barterId, barterId, false, true);
        // Server generic barter code: barter_<item id>.
        if (id.StartsWith("barter_", StringComparison.Ordinal) &&
            long.TryParse(id[7..], out var genericId) && genericId > 0)
            return new AhCurrency(id, "barter", "Item #" + genericId, genericId, false, true);
        foreach (var known in CurrencyCatalog)
            if (known.Id == id) return known;
        var kind =
            id.StartsWith("episode-coin", StringComparison.Ordinal) ||
            id.EndsWith("_coin", StringComparison.Ordinal) ? "episode_coin" :
            id.StartsWith("episode-token", StringComparison.Ordinal) ||
            id.EndsWith("_badge", StringComparison.Ordinal) ? "episode_token" :
            id.StartsWith("episode", StringComparison.Ordinal) ? "episode" :
            id.Contains("blessing", StringComparison.Ordinal) ? "blessing" :
            id.StartsWith("cosmetic", StringComparison.Ordinal) ? "cosmetic" :
            id.Contains("credit", StringComparison.Ordinal) ? "credit" :
            "valuable";
        // Unknown unit: show its code (and item ID when known),
        // never an invented item name.
        var label = itemId > 0 ? id + " \u00b7 Item #" + itemId : id;
        return new AhCurrency(id, kind, label,
            itemId > 0 ? itemId : null, false, true);
    }

    public static string NormalizeSegment(string? raw)
    {
        var segment = (raw ?? "").Trim().ToLowerInvariant();
        return segment is "cosmetic" or "cosmetics" ? "cosmetic" : "standard";
    }

    /// <summary>Parse the ?currency= filter. Null means all
    /// units. Group filters (episode, barter, valuable,
    /// blessings, credits, cosmetics) match a whole family;
    /// "item:&lt;id&gt;" and exact unit ids match one unit.
    /// Returns false for a malformed filter.</summary>
    public static bool TryParseCurrencyFilter(string? raw, out string? filter)
    {
        filter = null;
        var id = (raw ?? "").Trim().ToLowerInvariant();
        if (id.Length == 0 || id == "all") return true;
        id = id switch
        {
            "blessing" => "blessings",
            "credit" => "credits",
            "valuables" => "valuable",
            "cosmetic" => "cosmetics",
            _ => id,
        };
        if (!ValidUnitId(id)) return false;
        if (id.StartsWith("item:", StringComparison.Ordinal) &&
            (!long.TryParse(id[5..], out var itemId) || itemId < 1))
            return false;
        filter = id;
        return true;
    }

    public static bool CurrencyMatchesFilter(
        AhCurrency currency, string segment, string? filter)
    {
        if (filter is null) return true;
        return filter switch
        {
            "episode" => currency.Kind.StartsWith("episode", StringComparison.Ordinal),
            "episode-coin" => currency.Kind == "episode_coin",
            "episode-token" => currency.Kind == "episode_token",
            "barter" => currency.Kind == "barter",
            "valuable" => currency.Kind == "valuable",
            "blessings" => currency.Kind == "blessing",
            "credits" => currency.Kind is "credit" or "cosmetic",
            "cosmetics" => segment == "cosmetic" || currency.Kind == "cosmetic",
            _ => currency.Id == filter ||
                (filter.StartsWith("item:", StringComparison.Ordinal) &&
                 currency.Id == "barter_" + filter[5..]),
        };
    }

    /// <summary>Only zeny may be bought/cancelled-escrow from
    /// the website or launcher today (see catalog note).</summary>
    public static bool IsWebTradeable(AhCurrency currency) => currency.Id == "zeny";
}
