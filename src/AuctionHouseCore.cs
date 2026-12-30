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

    /// <summary>Proceeds at an explicit tax percent (the
    /// friheim_ah_currency catalogue row: 5% default, 0% for
    /// cosmetic credits). Same integer formula as the script.</summary>
    public static long Proceeds(long total, int taxPercent)
    {
        if (total <= 0) return 0;
        var tax = Math.Clamp(taxPercent, 0, 100);
        return total - total * tax / 100;
    }

    public static long Tax(long total, int taxPercent) =>
        total <= 0 ? 0 : total - Proceeds(total, taxPercent);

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
        bool WebBuy, bool InGameOnly,
        int TaxPercent = TaxPercent, long MaxPrice = 100_000,
        long MaxTotal = 30_000);

    // Family entries first (filter groups), then the in-game
    // server catalogue codes (friheim_ah_currency seed). Item-
    // backed units are labelled by item ID only: item names are
    // Gravity data and are shown in game, never shipped here.
    public static readonly AhCurrency[] CurrencyCatalog =
    {
        new("zeny", "zeny", "Zeny", null, true, false, TaxPercent, 500_000_000, 2_000_000_000),
        new("barter", "barter", "Barter item", null, false, true),
        new("episode-coin", "episode_coin", "Episode coins", null, false, true),
        new("episode-token", "episode_token", "Episode tokens", null, false, true),
        new("valuable", "valuable", "Valuables", null, false, true),
        new("blessings", "blessing", "Blessings", null, false, true),
        new("credits", "credit", "Credits (earned in game)", null, false, true),
        new("blacksmith_blessing", "blessing", "Blessings \u00b7 Item #6635", 6635, false, true, TaxPercent, 10_000, 30_000),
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
        new("earned_credit", "credit", "Earned Credits", null, false, true, TaxPercent, 1_000_000, 1_000_000),
        new("cosmetic_credit", "cosmetic", "Cosmetic Credits", null, false, true, 0, 1_000_000, 1_000_000),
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

    // ---- Full-screen search (Allan, 2026-12-27) ----
    // Categories/filters for the WoW-style Auction House screen:
    // left panel picks category + filters, right panel lists.
    // Item metadata (type/subtype/locations/slots/equip level)
    // is denormalised onto the escrow row by the game server at
    // list/order time from its item database, so this API can
    // filter without shipping Gravity item data. Class/job
    // restrictions are not exposed by the script item API, so
    // there is deliberately no class filter here yet.
    public sealed record AhCategory(string Id, string Label);

    public static readonly AhCategory[] CategoryCatalog =
    {
        new("all", "All"),
        new("weapon", "Weapons"),
        new("armor", "Armor"),
        new("costume", "Costumes"),
        new("shadow", "Shadow gear"),
        new("card", "Cards"),
        new("consumable", "Consumables"),
        new("ammo", "Ammunition"),
        new("pet", "Pets"),
        new("etc", "Etc."),
        new("other", "Other"),
    };

    /// <summary>Category of a denormalised item_type/locations
    /// pair (rAthena item_types; costume locations 1024|2048|
    /// 4096|8192). Unknown metadata (-1) is "other", never a
    /// guessed category.</summary>
    public static string CategoryOf(long itemType, long locations)
    {
        if ((locations & 15360) != 0 && (locations & ~15360L) == 0)
            return "costume";
        return itemType switch
        {
            5 => "weapon",
            4 => "armor",
            12 => "shadow",
            6 => "card",
            0 or 2 or 11 => "consumable",
            10 => "ammo",
            7 or 8 => "pet",
            3 => "etc",
            _ => "other",
        };
    }

    /// <summary>Fixed SQL fragment for a category filter over
    /// the denormalised columns. Null for "all", empty string
    /// for an unknown category (caller answers 400).</summary>
    public static string? CategoryWhereSql(string? category)
    {
        var id = (category ?? "").Trim().ToLowerInvariant();
        return id switch
        {
            "" or "all" => null,
            "weapon" => "item_type = 5 AND NOT (locations & 15360 AND NOT (locations & ~15360))",
            "armor" => "item_type = 4 AND NOT (locations & 15360 AND NOT (locations & ~15360))",
            "costume" => "(locations & 15360) != 0 AND (locations & ~15360) = 0",
            "shadow" => "item_type = 12",
            "card" => "item_type = 6",
            "consumable" => "item_type IN (0, 2, 11)",
            "ammo" => "item_type = 10",
            "pet" => "item_type IN (7, 8)",
            "etc" => "item_type = 3",
            "other" => "item_type NOT IN (0, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12)",
            _ => "",
        };
    }

    public static readonly string[] SortCatalog =
        { "price_asc", "price_desc", "newest", "ending", "amount_desc" };

    /// <summary>Deterministic ORDER BY. Price sorts group by
    /// currency first and compare only inside one currency:
    /// there is no exchange rate, so a cross-currency price
    /// ranking would be a conversion that does not exist.
    /// Null for an unknown sort (caller answers 400).</summary>
    public static string? SortOrderSql(string? sort, bool orders)
    {
        var id = (sort ?? "").Trim().ToLowerInvariant();
        if (id.Length == 0) id = orders ? "price_desc" : "price_asc";
        return id switch
        {
            "price_asc" => "currency_code ASC, price ASC, id ASC",
            "price_desc" => "currency_code ASC, price DESC, id ASC",
            "newest" => "created_at DESC, id DESC",
            "ending" => "expires_at ASC, id ASC",
            "amount_desc" => "amount DESC, id ASC",
            _ => null,
        };
    }

    /// <summary>Exact-unit test for price-range filters: a
    /// family filter (episode, barter, ...) spans units, so a
    /// numeric price range over it would compare amounts of
    /// different currencies. Only one exact unit may carry a
    /// price range.</summary>
    public static bool IsExactCurrencyFilter(string? filter) =>
        filter is not null && filter is not
            ("episode" or "episode-coin" or "episode-token" or
             "barter" or "valuable" or "blessings" or "credits" or
             "cosmetics");

    public sealed record AhSearch(
        string? Category, string Sort, long? MinPrice, long? MaxPrice,
        int? RefineMin, int? RefineMax, string Cards, long? CardId,
        int? SlotsMin, int? LevelMin, int? LevelMax, string? Error);

    /// <summary>Parse/validate the full-screen search filters.
    /// Every value is checked here; the endpoint only ever
    /// interpolates fixed fragments and bound parameters.
    /// Error is a stable machine code for the client.</summary>
    public static AhSearch ParseSearchFilters(
        Func<string, string?> query, string? currencyFilter)
    {
        AhSearch Fail(string error) => new(
            null, "price_asc", null, null, null, null, "any", null,
            null, null, null, error);

        var category = (query("category") ?? "").Trim().ToLowerInvariant();
        if (category.Length == 0) category = "all";
        if (CategoryWhereSql(category) == "") return Fail("ah_invalid_category");

        var sort = (query("sort") ?? "").Trim().ToLowerInvariant();
        if (sort.Length > 0 && !SortCatalog.Contains(sort))
            return Fail("ah_invalid_sort");

        long? Long(string name)
        {
            var raw = query(name);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return long.TryParse(raw.Trim(), out var v) ? v : -1;
        }
        var minPrice = Long("minPrice");
        var maxPrice = Long("maxPrice");
        if (minPrice is < 0 || maxPrice is < 0 ||
            (minPrice is not null && maxPrice is not null && minPrice > maxPrice))
            return Fail("ah_invalid_price_range");
        if ((minPrice is not null || maxPrice is not null) &&
            !IsExactCurrencyFilter(currencyFilter))
            return Fail("ah_price_filter_needs_currency");

        int? Int(string name, int lo, int hi, out bool bad)
        {
            bad = false;
            var raw = query(name);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (!int.TryParse(raw.Trim(), out var v) || v < lo || v > hi)
            {
                bad = true;
                return null;
            }
            return v;
        }
        var refineMin = Int("refineMin", 0, 20, out var bad1);
        var refineMax = Int("refineMax", 0, 20, out var bad2);
        var slotsMin = Int("slotsMin", 0, 4, out var bad3);
        var levelMin = Int("levelMin", 0, 300, out var bad4);
        var levelMax = Int("levelMax", 0, 300, out var bad5);
        if (bad1 || bad2 || bad3 || bad4 || bad5 ||
            (refineMin is not null && refineMax is not null && refineMin > refineMax) ||
            (levelMin is not null && levelMax is not null && levelMin > levelMax))
            return Fail("ah_invalid_filter");

        var cards = (query("cards") ?? "").Trim().ToLowerInvariant();
        if (cards.Length == 0) cards = "any";
        if (cards is not ("any" or "none" or "some"))
            return Fail("ah_invalid_filter");
        var cardId = Long("cardId");
        if (cardId is <= 0) return Fail("ah_invalid_filter");

        return new AhSearch(
            category == "all" ? null : category,
            sort.Length == 0 ? "price_asc" : sort,
            minPrice, maxPrice, refineMin, refineMax, cards, cardId,
            slotsMin, levelMin, levelMax, null);
    }

    /// <summary>Authoritative fee/duration preview for the
    /// publish/buy panels: the client shows these numbers, the
    /// server recomputes them at trade time. Null when the
    /// price/quantity cannot trade in this currency.</summary>
    public sealed record AhPreview(
        long Total, long Tax, long Proceeds, int TaxPercent,
        int DurationDays, long ExpiresAtUnix);

    public static AhPreview? Preview(
        AhCurrency currency, long price, long quantity, long nowUnix)
    {
        if (price < 1 || price > currency.MaxPrice) return null;
        if (!TryTotal(price, quantity, out var total)) return null;
        if (total > currency.MaxTotal) return null;
        return new AhPreview(
            total, Tax(total, currency.TaxPercent),
            Proceeds(total, currency.TaxPercent), currency.TaxPercent,
            ListingDays, nowUnix + ListingDays * 86400L);
    }
}
