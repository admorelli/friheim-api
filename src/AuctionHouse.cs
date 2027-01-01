using System.Collections.Concurrent;
using MySqlConnector;

namespace Friheim.Api;

/// <summary>
/// Graphical Auction House for the account panel (Allan,
/// 2026-12-27): the same escrow tables the authoritative in-game
/// script uses (friheim_ah_listing / friheim_ah_order /
/// friheim_ah_claim / friheim_ah_history, one set per realm
/// database), exposed through the global panel session. The site
/// never talks to the database; realm is only a view/action
/// selector on the one global sign-in, and every query runs
/// against that realm's database only, so listings, escrow and
/// claims can never cross realms.
///
/// Which actions are safe from the website, and why:
/// - Browse/search, buy orders, mine, claims and history are
///   reads of escrow state: always safe.
/// - Cancel listing / cancel buy order only move escrow back
///   into a claim row, in one transaction under a row lock.
///   An in-game cancel/buy/fill racing us blocks on the same
///   row and then re-checks status/amount, so exactly one side
///   wins: no duplication, online or offline.
/// - Buy a listing debits zeny from one of the buyer's own
///   characters, so it requires that character to be verified
///   offline: the character row is locked FOR UPDATE and
///   online must be 0. rAthena marks a character online before
///   loading its data (char_clif.cpp: "set char as online prior
///   to loading its data so 3rd party applications will realise
///   the sql data is not reliable") and only marks it offline
///   after the final save, so the lock + online check closes
///   the login/logout race. The bought item and the seller's
///   proceeds (5% tax) land in claims, never directly in an
///   inventory the map server might overwrite.
/// - Multi-unit prices (Allan, 2026-12-27): zeny, barter items,
///   episode coins/tokens and other valuables, Blessings and
///   credits earned through gameplay; cosmetics are a separate
///   segment. Rows expose a `currency` object and listings/orders
///   filter with ?currency= (see AuctionHouseCore catalog).
///   Legacy escrow rows without currency columns are zeny. Only
///   zeny buys and zeny buy-order escrow can move from the web
///   today; other units are in-game-only here, never faked.
/// - Listing an item, creating a buy order, selling into a buy
///   order and collecting claims all need the live inventory /
///   zeny of an online character (and, for buy orders, item-type
///   validation this API deliberately has no Gravity data for).
///   Those stay in game (@ah list / @ah orders / @ah claims);
///   the panel says so instead of faking them.
/// </summary>
public static class AuctionHouse
{
    private const string ItemProps =
        "refine, identify, attribute, card1, card2, card3, card4, grade, " +
        "opt1, opt1v, opt1p, opt2, opt2v, opt2p, opt3, opt3v, opt3p, " +
        "opt4, opt4v, opt4p, opt5, opt5v, opt5p";

    private const string ClaimItemColumns =
        "account_id, kind, item_id, amount, " + ItemProps + ", note, created_at";

    // Optional multi-unit columns the in-game server may add to
    // the escrow tables. Allowlisted names only; absent columns
    // mean the legacy zeny-only schema, so this API deploys
    // safely before, during and after that migration.
    private sealed record TableCurrency(
        string? Currency, string? Item, string? Segment,
        string? Amount = null, bool Meta = false);
    private sealed record AhSchema(
        Dictionary<string, TableCurrency> Tables, DateTimeOffset LoadedAt,
        AuctionHouseCore.AhCurrency[]? Catalog = null);
    private static readonly ConcurrentDictionary<string, AhSchema> SchemaCache = new();
    // Public price-history answers, 60s: aggregates move slowly and
    // the endpoint needs no session, so protect the realm DB from
    // unauthenticated repetition (global rate limit still applies).
    private static readonly ConcurrentDictionary<string,
        (DateTimeOffset At, object Body)> PriceHistoryCache = new();
    private static readonly string[] CurrencyColumns =
        { "currency", "currency_code", "price_currency", "unit" };
    private static readonly string[] CurrencyItemColumns =
        { "currency_item_id", "barter_item_id", "price_item_id", "unit_item_id" };
    private static readonly string[] SegmentColumns =
        { "segment", "market_segment", "category" };

    public static void Map(WebApplication app, ApiConfig cfg)
    {
        // Extensible unit catalog: clients build their filter
        // from this plus any unit id a row carries, so a new
        // episode coin/token needs no site/launcher rebuild.
        app.MapGet("/api/ah/currencies", async (HttpContext http) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            AhSchema? schema = null;
            try
            {
                await using var conn = await Open(ctx);
                schema = await LoadSchema(ctx, conn);
            }
            catch (MySqlException) { /* static catalog fallback */ }
            return Results.Json(new
            {
                realm = ctx.Realm.Id,
                currencies = CatalogJson(schema),
                segments = SegmentJson(),
                webBuyUnits = new[] { "zeny" },
                note = "Only zeny can be paid from the website or launcher today; " +
                    "barter items, episode coins/tokens, valuables, Blessings and " +
                    "credits earned in game are traded in game (@ah). Cosmetics " +
                    "are a separate segment and never pay-to-win.",
            });
        }).WithName("AhCurrencies").WithSummary("Auction House price units and segments");

        // Credit balances (earned and cosmetic, always separate
        // friheim_ah_balance rows, never mixed). Read-only here:
        // crediting/debiting stays in game with the live balance.
        // A missing table/row is an honest empty/zero, not an error.
        app.MapGet("/api/ah/balances", async (HttpContext http) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            if (ctx.RealmAccountId is null)
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = false,
                    items = Array.Empty<object>(),
                });
            var items = new List<object>();
            try
            {
                await using var conn = await Open(ctx);
                await using var cmd = new MySqlCommand(
                    "SELECT currency_code, amount FROM friheim_ah_balance " +
                    "WHERE account_id = @me ORDER BY currency_code ASC", conn);
                cmd.Parameters.AddWithValue("@me", ctx.RealmAccountId.Value);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    items.Add(new
                    {
                        currencyCode = reader.GetString(0),
                        amount = reader.GetInt64(1),
                    });
            }
            catch (MySqlException) { /* table not migrated yet: empty */ }
            return Results.Json(new
            {
                realm = ctx.Realm.Id, provisioned = true, items,
            });
        }).WithName("AhBalances").WithSummary("My Auction House credit balances in one realm");

        app.MapGet("/api/ah/listings", async (HttpContext http) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            if (!AuctionHouseCore.TryParseCurrencyFilter(
                    http.Request.Query["currency"], out var currencyFilter))
                return Error("ah_invalid_currency", Messages.AhInvalidCurrency, 400);
            var (itemId, text) = AuctionHouseCore.ParseSearch(http.Request.Query["q"]);
            var search = AuctionHouseCore.ParseSearchFilters(
                name => http.Request.Query[name].ToString(), currencyFilter);
            if (search.Error is not null) return SearchError(search.Error);
            var limit = AuctionHouseCore.ClampLimit(QueryInt(http, "limit"));
            var offset = PageOffset(http, limit);
            try
            {
                await using var conn = await Open(ctx);
                var schema = await LoadSchema(ctx, conn);
                var ps = SearchParams(itemId, text).ToList();
                var (searchWhere, searchError) = SearchWhere(
                    schema, "friheim_ah_listing", search, ps, listing: true);
                if (searchError is not null) return SearchError(searchError);
                var where = "status = 'active' AND amount > 0 AND expires_at > @now" +
                    (itemId is not null ? " AND item_id = @item" : "") +
                    (text is not null ? " AND seller_name LIKE @like ESCAPE '\\\\'" : "") +
                    CurrencyWhere(schema, "friheim_ah_listing", currencyFilter, ps) +
                    searchWhere;
                var total = await Count(conn,
                    "SELECT COUNT(*) FROM friheim_ah_listing WHERE " + where,
                    ps.ToArray());
                var items = await ReadListings(conn,
                    "SELECT id, account_id, seller_name, item_id, amount, price, " +
                    ItemProps + ", status, created_at, expires_at" +
                    CurrencySelect(schema, "friheim_ah_listing") +
                    MetaSelect(schema, "friheim_ah_listing") +
                    " FROM friheim_ah_listing WHERE " + where +
                    $" ORDER BY {OrderBy(schema, "friheim_ah_listing", search.Sort, orders: false)}" +
                    $" LIMIT {limit} OFFSET {offset}",
                    ctx.RealmAccountId, ps.ToArray());
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = ctx.RealmAccountId is not null,
                    total, limit, offset, items, currencyFilter,
                    page = offset / limit + 1, pageSize = limit,
                    pages = total == 0 ? 0 : (total + limit - 1) / limit,
                    sort = search.Sort, category = search.Category ?? "all",
                    categories = CategoryJson(),
                    currencies = CatalogJson(schema), segments = SegmentJson(),
                });
            }
            catch (MySqlException) { return Unavailable(); }
        }).WithName("AhListings").WithSummary("Browse/search active Auction House listings in one realm, optionally by price unit (?currency=)");

        app.MapGet("/api/ah/orders", async (HttpContext http) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            if (!AuctionHouseCore.TryParseCurrencyFilter(
                    http.Request.Query["currency"], out var currencyFilter))
                return Error("ah_invalid_currency", Messages.AhInvalidCurrency, 400);
            var (itemId, text) = AuctionHouseCore.ParseSearch(http.Request.Query["q"]);
            var search = AuctionHouseCore.ParseSearchFilters(
                name => http.Request.Query[name].ToString(), currencyFilter);
            if (search.Error is not null) return SearchError(search.Error);
            var sort = http.Request.Query["sort"].ToString().Length == 0
                ? "price_desc" : search.Sort;
            var limit = AuctionHouseCore.ClampLimit(QueryInt(http, "limit"));
            var offset = PageOffset(http, limit);
            try
            {
                await using var conn = await Open(ctx);
                var schema = await LoadSchema(ctx, conn);
                var ps = SearchParams(itemId, text).ToList();
                var (searchWhere, searchError) = SearchWhere(
                    schema, "friheim_ah_order", search, ps, listing: false);
                if (searchError is not null) return SearchError(searchError);
                var where = "status = 'active' AND amount > 0 AND expires_at > @now" +
                    (itemId is not null ? " AND item_id = @item" : "") +
                    (text is not null ? " AND buyer_name LIKE @like ESCAPE '\\\\'" : "") +
                    CurrencyWhere(schema, "friheim_ah_order", currencyFilter, ps) +
                    searchWhere;
                var total = await Count(conn,
                    "SELECT COUNT(*) FROM friheim_ah_order WHERE " + where,
                    ps.ToArray());
                var items = await ReadOrders(conn,
                    "SELECT id, account_id, buyer_name, item_id, amount, price, " +
                    "status, created_at, expires_at" +
                    CurrencySelect(schema, "friheim_ah_order") +
                    MetaSelect(schema, "friheim_ah_order") +
                    " FROM friheim_ah_order WHERE " + where +
                    $" ORDER BY {OrderBy(schema, "friheim_ah_order", sort, orders: true)}" +
                    $" LIMIT {limit} OFFSET {offset}",
                    ctx.RealmAccountId, ps.ToArray());
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = ctx.RealmAccountId is not null,
                    total, limit, offset, items, currencyFilter,
                    page = offset / limit + 1, pageSize = limit,
                    pages = total == 0 ? 0 : (total + limit - 1) / limit,
                    sort, category = search.Category ?? "all",
                    categories = CategoryJson(),
                    currencies = CatalogJson(schema), segments = SegmentJson(),
                });
            }
            catch (MySqlException) { return Unavailable(); }
        }).WithName("AhOrders").WithSummary("Active buy orders in one realm");

        app.MapGet("/api/ah/mine", async (HttpContext http) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            if (!AuctionHouseCore.TryParseCurrencyFilter(
                    http.Request.Query["currency"], out var currencyFilter))
                return Error("ah_invalid_currency", Messages.AhInvalidCurrency, 400);
            if (ctx.RealmAccountId is null)
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = false,
                    listings = Array.Empty<object>(), orders = Array.Empty<object>(),
                    currencyFilter, currencies = CatalogJson(),
                });
            try
            {
                await using var conn = await Open(ctx);
                var schema = await LoadSchema(ctx, conn);
                var listingPs = new List<(string, object)>
                    { ("@me", ctx.RealmAccountId.Value) };
                var listingWhere = "account_id = @me AND status = 'active'" +
                    CurrencyWhere(schema, "friheim_ah_listing", currencyFilter, listingPs);
                var listings = await ReadListings(conn,
                    "SELECT id, account_id, seller_name, item_id, amount, price, " +
                    ItemProps + ", status, created_at, expires_at" +
                    CurrencySelect(schema, "friheim_ah_listing") +
                    MetaSelect(schema, "friheim_ah_listing") +
                    " FROM friheim_ah_listing WHERE " + listingWhere +
                    " ORDER BY id DESC LIMIT 100",
                    ctx.RealmAccountId, listingPs.ToArray());
                var orderPs = new List<(string, object)>
                    { ("@me", ctx.RealmAccountId.Value) };
                var orderWhere = "account_id = @me AND status = 'active'" +
                    CurrencyWhere(schema, "friheim_ah_order", currencyFilter, orderPs);
                var orders = await ReadOrders(conn,
                    "SELECT id, account_id, buyer_name, item_id, amount, price, " +
                    "status, created_at, expires_at" +
                    CurrencySelect(schema, "friheim_ah_order") +
                    MetaSelect(schema, "friheim_ah_order") +
                    " FROM friheim_ah_order WHERE " + orderWhere +
                    " ORDER BY id DESC LIMIT 100",
                    ctx.RealmAccountId, orderPs.ToArray());
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = true, listings, orders,
                    currencyFilter, currencies = CatalogJson(schema),
                    segments = SegmentJson(),
                });
            }
            catch (MySqlException) { return Unavailable(); }
        }).WithName("AhMine").WithSummary("My active listings and buy orders in one realm");

        app.MapGet("/api/ah/claims", async (HttpContext http) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            if (ctx.RealmAccountId is null)
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = false,
                    items = Array.Empty<object>(), collectInGame = "@ah claims",
                });
            try
            {
                await using var conn = await Open(ctx);
                var schema = await LoadSchema(ctx, conn);
                var limit = AuctionHouseCore.ClampLimit(QueryInt(http, "limit"));
                var offset = PageOffset(http, limit);
                var total = await Count(conn,
                    "SELECT COUNT(*) FROM friheim_ah_claim WHERE account_id = @me",
                    ("@me", ctx.RealmAccountId.Value));
                var items = new List<object>();
                await using var cmd = new MySqlCommand(
                    "SELECT id, kind, zeny, item_id, amount, " + ItemProps +
                    ", note, created_at" +
                    CurrencySelect(schema, "friheim_ah_claim") +
                    " FROM friheim_ah_claim " +
                    $"WHERE account_id = @me ORDER BY id ASC LIMIT {limit} OFFSET {offset}", conn);
                cmd.Parameters.AddWithValue("@me", ctx.RealmAccountId.Value);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var kind = reader.GetString(1);
                    var currency = RowCurrency(reader, 30, kind);
                    items.Add(new
                    {
                        id = reader.GetInt64(0),
                        kind,
                        zeny = reader.GetInt64(2),
                        itemId = reader.GetInt64(3),
                        amount = reader.GetInt64(4),
                        currency = CurrencyJson(currency),
                        segment = RowSegment(reader, 32),
                        // Quantity of the unit waiting: zeny column
                        // for zeny, amount for barter/tokens/credits.
                        currencyAmount = LongAt(reader, 33) > 0
                            ? LongAt(reader, 33)
                            : currency.Id == "zeny"
                                ? reader.GetInt64(2) : reader.GetInt64(4),
                        props = ReadProps(reader, 5),
                        note = reader.GetString(28),
                        createdAt = Iso(reader.GetInt64(29)),
                    });
                }
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = true, items,
                    total, limit, offset,
                    page = offset / limit + 1, pageSize = limit,
                    pages = total == 0 ? 0 : (total + limit - 1) / limit,
                    currencies = CatalogJson(schema), segments = SegmentJson(),
                    // Collecting delivers into a live inventory/zeny
                    // balance: in game only, never faked here.
                    collectInGame = "@ah claims",
                });
            }
            catch (MySqlException) { return Unavailable(); }
        }).WithName("AhClaims").WithSummary("My uncollected Auction House claims in one realm");

        app.MapGet("/api/ah/history", async (HttpContext http) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            if (!AuctionHouseCore.TryParseCurrencyFilter(
                    http.Request.Query["currency"], out var currencyFilter))
                return Error("ah_invalid_currency", Messages.AhInvalidCurrency, 400);
            if (ctx.RealmAccountId is null)
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = false,
                    items = Array.Empty<object>(), currencyFilter,
                    currencies = CatalogJson(),
                });
            var limit = AuctionHouseCore.ClampLimit(QueryInt(http, "limit"));
            var offset = PageOffset(http, limit);
            try
            {
                await using var conn = await Open(ctx);
                var schema = await LoadSchema(ctx, conn);
                var ps = new List<(string, object)>
                    { ("@me", ctx.RealmAccountId.Value) };
                var where = "account_id = @me" +
                    CurrencyWhere(schema, "friheim_ah_history", currencyFilter, ps);
                var total = await Count(conn,
                    "SELECT COUNT(*) FROM friheim_ah_history WHERE " + where,
                    ps.ToArray());
                var items = new List<object>();
                await using var cmd = new MySqlCommand(
                    "SELECT id, kind, item_id, amount, price, counterpart, created_at" +
                    CurrencySelect(schema, "friheim_ah_history") +
                    " FROM friheim_ah_history WHERE " + where +
                    $" ORDER BY id DESC LIMIT {limit} OFFSET {offset}", conn);
                foreach (var (name, value) in ps)
                    cmd.Parameters.AddWithValue(name, value);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    items.Add(new
                    {
                        id = reader.GetInt64(0),
                        kind = reader.GetString(1),
                        itemId = reader.GetInt64(2),
                        amount = reader.GetInt64(3),
                        price = reader.GetInt64(4),
                        currency = CurrencyJson(RowCurrency(reader, 7)),
                        segment = RowSegment(reader, 9),
                        counterpart = reader.GetString(5),
                        createdAt = Iso(reader.GetInt64(6)),
                    });
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = true, items,
                    total, limit, offset,
                    page = offset / limit + 1, pageSize = limit,
                    pages = total == 0 ? 0 : (total + limit - 1) / limit,
                    currencyFilter, currencies = CatalogJson(schema),
                    segments = SegmentJson(),
                });
            }
            catch (MySqlException) { return Unavailable(); }
        }).WithName("AhHistory").WithSummary("My Auction House trade history in one realm");

        // Public price history (2027-01-01): aggregates only, no
        // session. One item, one realm, per price unit and segment,
        // day/week buckets. Only the 'sell' side of each trade is
        // counted (history writes buy+sell rows); account ids and
        // counterpart names are never selected. See
        // AhPriceHistoryCore for the privacy boundary.
        app.MapGet("/api/ah/price-history", async (HttpContext http) =>
        {
            var realm = RealmConfig.Find(
                GlobalAccount.Realms(cfg),
                http.Request.Query["realm"].ToString());
            if (realm is null)
                return Error("unknown_realm", Messages.UnknownRealm, 400);
            var query = AhPriceHistoryCore.ParseQuery(
                name => http.Request.Query[name].ToString());
            if (query.Error is not null)
                return Error(query.Error,
                    query.Error == "ah_invalid_item"
                        ? Messages.AhInvalidItem
                        : Messages.AhInvalidFilter, 400);
            if (!AuctionHouseCore.TryParseCurrencyFilter(
                    http.Request.Query["currency"], out var currencyFilter))
                return Error("ah_invalid_currency",
                    Messages.AhInvalidCurrency, 400);
            // Home realm prefers the read-only status login; other
            // realms use their configured login (column-scoped
            // grant in db/ah-price-history.sql).
            var url = realm.IsHome
                ? (cfg.DatabaseUrl.Length > 0
                    ? cfg.DatabaseUrl : cfg.PanelDatabaseUrl)
                : realm.DatabaseUrl;
            if (url.Length == 0) return Unavailable();

            var cacheKey = AhPriceHistoryCore.CacheKey(
                realm.Id, query.ItemId, currencyFilter,
                query.Days, query.Bucket);
            if (PriceHistoryCache.TryGetValue(cacheKey, out var hit) &&
                DateTimeOffset.UtcNow - hit.At < TimeSpan.FromSeconds(60))
                return Results.Json(hit.Body);

            var ctx = new Context(0, realm, null, url, null);
            try
            {
                await using var conn = await Open(ctx);
                var schema = await LoadSchema(ctx, conn);
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var ps = new List<(string, object)>
                {
                    ("@item", query.ItemId),
                    ("@since", AhPriceHistoryCore.WindowStart(now, query.Days)),
                    ("@bucket", query.BucketSeconds),
                };
                var where = "kind = 'sell' AND item_id = @item " +
                    "AND created_at >= @since AND price > 0 AND amount > 0" +
                    CurrencyWhere(schema, "friheim_ah_history",
                        currencyFilter, ps);
                var rows = new List<AhPriceHistoryCore.BucketRow>();
                await using (var cmd = new MySqlCommand(
                    "SELECT FLOOR(created_at / @bucket) * @bucket AS bucket_start, " +
                    CurrencyExpr(schema, "friheim_ah_history") + " AS ah_currency, " +
                    CurrencyItemExpr(schema, "friheim_ah_history") + " AS ah_currency_item, " +
                    SegmentExpr(schema, "friheim_ah_history") + " AS ah_segment, " +
                    "COUNT(*) AS trades, SUM(amount) AS quantity, " +
                    "MIN(price) AS min_price, MAX(price) AS max_price, " +
                    "SUM(CAST(price AS DECIMAL(30,0)) * amount) AS volume " +
                    "FROM friheim_ah_history WHERE " + where + " " +
                    "GROUP BY bucket_start, ah_currency, ah_currency_item, ah_segment " +
                    "ORDER BY bucket_start ASC, ah_currency ASC, ah_segment ASC " +
                    "LIMIT 1000", conn))
                {
                    foreach (var (name, value) in ps)
                        cmd.Parameters.AddWithValue(name, value);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                        rows.Add(new AhPriceHistoryCore.BucketRow(
                            LongAt(reader, 0), StrAt(reader, 1),
                            LongAt(reader, 2), StrAt(reader, 3),
                            LongAt(reader, 4), LongAt(reader, 5),
                            LongAt(reader, 6), LongAt(reader, 7),
                            reader.IsDBNull(8) ? 0m
                                : Convert.ToDecimal(reader.GetValue(8))));
                }
                var buckets = rows.Select(AhPriceHistoryCore.ToBucket).ToArray();
                var body = new
                {
                    realm = realm.Id,
                    itemId = query.ItemId,
                    days = query.Days,
                    bucket = query.Bucket,
                    currencyFilter,
                    generatedAtUnix = now,
                    summary = AhPriceHistoryCore.Summarize(buckets)
                        .Select(x => new
                        {
                            currency = CurrencyJson(x.Currency),
                            segment = x.Segment,
                            trades = x.Trades,
                            quantity = x.Quantity,
                            minPrice = x.MinPrice,
                            maxPrice = x.MaxPrice,
                            averagePrice = x.AveragePrice,
                            volume = x.Volume,
                            lastBucketStartUnix = x.LastBucketStartUnix,
                        }).ToArray(),
                    series = buckets.Select(b => new
                    {
                        bucketStartUnix = b.BucketStartUnix,
                        bucketStart = b.BucketStart,
                        currency = CurrencyJson(b.Currency),
                        segment = b.Segment,
                        trades = b.Trades,
                        quantity = b.Quantity,
                        minPrice = b.MinPrice,
                        maxPrice = b.MaxPrice,
                        averagePrice = b.AveragePrice,
                        volume = b.Volume,
                    }).ToArray(),
                    note = "Aggregates of completed trades, sell side " +
                        "only, per currency with no conversion between " +
                        "units. Item names are shown in game.",
                };
                PriceHistoryCache[cacheKey] =
                    (DateTimeOffset.UtcNow, body);
                return Results.Json(body);
            }
            catch (MySqlException) { return Unavailable(); }
        }).WithName("AhPriceHistory").WithSummary(
            "Public Auction House price history aggregates for one item in one realm");

        // Own characters with the zeny a website purchase would
        // debit; online characters are shown but cannot pay.
        app.MapGet("/api/ah/characters", async (HttpContext http) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            if (ctx.RealmAccountId is null)
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = false,
                    characters = Array.Empty<object>(),
                });
            try
            {
                await using var conn = await Open(ctx);
                var characters = new List<object>();
                await using var cmd = new MySqlCommand(
                    "SELECT char_id, name, base_level, job_level, last_map, online, zeny " +
                    "FROM `char` WHERE account_id = @me ORDER BY char_num", conn);
                cmd.Parameters.AddWithValue("@me", ctx.RealmAccountId.Value);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    characters.Add(new
                    {
                        charId = reader.GetInt64(0),
                        name = reader.GetString(1),
                        baseLevel = reader.GetInt64(2),
                        jobLevel = reader.GetInt64(3),
                        map = reader.IsDBNull(4) ? "" : reader.GetString(4),
                        online = reader.GetInt64(5) != 0,
                        zeny = reader.GetInt64(6),
                    });
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = true, characters,
                });
            }
            catch (MySqlException) { return Unavailable(); }
        }).WithName("AhCharacters").WithSummary("My characters and zeny in one realm (website purchase payer)");


        // Category counts for the left panel of the full-screen
        // Auction House. Counts are null (not invented) until
        // the server migration denormalises item metadata.
        app.MapGet("/api/ah/categories", async (HttpContext http) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            if (!AuctionHouseCore.TryParseCurrencyFilter(
                    http.Request.Query["currency"], out var currencyFilter))
                return Error("ah_invalid_currency", Messages.AhInvalidCurrency, 400);
            try
            {
                await using var conn = await Open(ctx);
                var schema = await LoadSchema(ctx, conn);
                var meta = TableOf(schema, "friheim_ah_listing").Meta;
                var counts = new Dictionary<string, long>();
                if (meta)
                {
                    var ps = SearchParams(null, null).ToList();
                    var where = "status = 'active' AND amount > 0 AND expires_at > @now" +
                        CurrencyWhere(schema, "friheim_ah_listing", currencyFilter, ps);
                    foreach (var category in AuctionHouseCore.CategoryCatalog)
                    {
                        var fragment =
                            AuctionHouseCore.CategoryWhereSql(category.Id);
                        counts[category.Id] = await Count(conn,
                            "SELECT COUNT(*) FROM friheim_ah_listing WHERE " + where +
                            (fragment is null ? "" : " AND (" + fragment + ")"),
                            ps.ToArray());
                    }
                }
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, currencyFilter,
                    metadataAvailable = meta,
                    categories = AuctionHouseCore.CategoryCatalog.Select(c => new
                    {
                        id = c.Id, label = c.Label,
                        count = meta ? counts[c.Id] : (long?)null,
                    }).ToArray(),
                    currencies = CatalogJson(schema), segments = SegmentJson(),
                });
            }
            catch (MySqlException) { return Unavailable(); }
        }).WithName("AhCategories").WithSummary("Auction House categories with active listing counts");

        // Authoritative fee/duration preview for publish/buy
        // panels. Read-only: the trade itself recomputes.
        app.MapGet("/api/ah/preview", async (HttpContext http) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            var code = http.Request.Query["currency"].ToString();
            if (code.Length == 0) code = "zeny";
            if (!AuctionHouseCore.TryParseCurrencyFilter(code, out var filter) ||
                filter is null || !AuctionHouseCore.IsExactCurrencyFilter(filter))
                return Error("ah_invalid_currency", Messages.AhInvalidCurrency, 400);
            var price = long.TryParse(http.Request.Query["price"], out var pr) ? pr : 0;
            var quantity = long.TryParse(http.Request.Query["quantity"], out var q) ? q : 1;
            try
            {
                await using var conn = await Open(ctx);
                var schema = await LoadSchema(ctx, conn);
                var currency = (schema.Catalog ??
                        AuctionHouseCore.CurrencyCatalog.Skip(7))
                    .FirstOrDefault(c => c.Id == filter);
                if (currency is null &&
                    AuctionHouseCore.CurrencyCatalog.All(c => c.Id != filter) &&
                    !filter.StartsWith("item:", StringComparison.Ordinal) &&
                    !filter.StartsWith("barter_", StringComparison.Ordinal))
                    return Error("ah_invalid_currency",
                        Messages.AhInvalidCurrency, 400);
                currency ??= AuctionHouseCore.DescribeCurrency(filter);
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var preview = AuctionHouseCore.Preview(currency, price, quantity, now);
                if (preview is null)
                    return Error("ah_invalid_preview", Messages.AhInvalidPreview, 400);
                return Results.Json(new
                {
                    realm = ctx.Realm.Id,
                    currency = CurrencyJson(currency),
                    price, quantity,
                    total = preview.Total, tax = preview.Tax,
                    proceeds = preview.Proceeds,
                    taxPercent = preview.TaxPercent,
                    durationDays = preview.DurationDays,
                    expiresAt = Iso(preview.ExpiresAtUnix),
                });
            }
            catch (MySqlException) { return Unavailable(); }
        }).WithName("AhPreview").WithSummary("Authoritative Auction House fee/duration preview");

        // One listing, full detail for the right-hand panel:
        // escrowed properties, metadata, fee preview at the
        // listed amount. Expired/sold listings answer 404/409
        // with a structured code, never stale data.
        app.MapGet("/api/ah/listings/{id:long}", async (HttpContext http, long id) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            try
            {
                await using var conn = await Open(ctx);
                var schema = await LoadSchema(ctx, conn);
                var items = await ReadListings(conn,
                    "SELECT id, account_id, seller_name, item_id, amount, price, " +
                    ItemProps + ", status, created_at, expires_at" +
                    CurrencySelect(schema, "friheim_ah_listing") +
                    MetaSelect(schema, "friheim_ah_listing") +
                    " FROM friheim_ah_listing WHERE id = @id" +
                    " AND status = 'active' AND amount > 0" +
                    " AND expires_at > @now",
                    ctx.RealmAccountId, ("@id", id),
                    ("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                if (items.Count == 0)
                    return Error("ah_listing_unavailable",
                        Messages.AhListingUnavailable, 404);
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, item = items[0],
                    durationDays = AuctionHouseCore.ListingDays,
                });
            }
            catch (MySqlException) { return Unavailable(); }
        }).WithName("AhListingDetail").WithSummary("One Auction House listing in full detail");

        app.MapGet("/api/ah/orders/{id:long}", async (HttpContext http, long id) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            try
            {
                await using var conn = await Open(ctx);
                var schema = await LoadSchema(ctx, conn);
                var items = await ReadOrders(conn,
                    "SELECT id, account_id, buyer_name, item_id, amount, price, " +
                    "status, created_at, expires_at" +
                    CurrencySelect(schema, "friheim_ah_order") +
                    MetaSelect(schema, "friheim_ah_order") +
                    " FROM friheim_ah_order WHERE id = @id" +
                    " AND status = 'active' AND amount > 0" +
                    " AND expires_at > @now",
                    ctx.RealmAccountId, ("@id", id),
                    ("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                if (items.Count == 0)
                    return Error("ah_order_unavailable",
                        Messages.AhOrderUnavailable, 404);
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, item = items[0],
                    durationDays = AuctionHouseCore.ListingDays,
                });
            }
            catch (MySqlException) { return Unavailable(); }
        }).WithName("AhOrderDetail").WithSummary("One Auction House buy order in full detail");

        app.MapPost("/api/ah/listings/{id:long}/buy",
            async (HttpContext http, long id, BuyRequest req) =>
        {
            if (!PanelAuth.HasPanelHeader(http))
                return Error("csrf", Messages.PanelCsrf, 403);
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            if (ctx.RealmAccountId is null)
                return Error("ah_not_provisioned", Messages.AhNotProvisioned, 409);
            if (req.CharId < 1 || req.Quantity < 1)
                return Error("ah_invalid_quantity", Messages.AhInvalidQuantity, 400);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            try
            {
                await using var conn = await Open(ctx);
                var schema = await LoadSchema(ctx, conn);
                await using var tx = await conn.BeginTransactionAsync();
                var listing = await LockListing(conn, tx, id, schema);
                if (listing is null)
                    return Error("ah_listing_unavailable", Messages.AhListingUnavailable, 404);
                // Only zeny can be debited safely from an offline
                // character here. Barter/episode/Blessings/credit
                // prices need the live inventory/balance in game.
                if (!AuctionHouseCore.IsWebTradeable(listing.Currency))
                    return Error("ah_currency_in_game_only",
                        Messages.AhCurrencyInGameOnly, 409);
                if (listing.Status != "active" ||
                    !AuctionHouseCore.ValidBuyQuantity(req.Quantity, listing.Amount))
                    return Error("ah_listing_unavailable", Messages.AhListingUnavailable, 409);
                if (AuctionHouseCore.IsExpired(listing.ExpiresAt, now))
                    return Error("ah_listing_expired", Messages.AhListingExpired, 409);
                if (listing.AccountId == ctx.RealmAccountId.Value)
                    return Error("ah_own_listing", Messages.AhOwnListing, 409);
                if (!AuctionHouseCore.TryTotal(listing.Price, req.Quantity, out var total))
                    return Error("ah_invalid_quantity", Messages.AhInvalidQuantity, 400);

                // Lock the paying character and require it offline
                // (see class summary): login marks online before
                // loading data and blocks on this row lock, logout
                // marks offline only after the final save.
                string charName; long zeny; long online;
                await using (var cmd = new MySqlCommand(
                    "SELECT name, zeny, online FROM `char` " +
                    "WHERE char_id = @c AND account_id = @me FOR UPDATE", conn, tx))
                {
                    cmd.Parameters.AddWithValue("@c", req.CharId);
                    cmd.Parameters.AddWithValue("@me", ctx.RealmAccountId.Value);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    if (!await reader.ReadAsync())
                        return Error("ah_character_not_found", Messages.AhCharacterNotFound, 404);
                    charName = reader.GetString(0);
                    zeny = reader.GetInt64(1);
                    online = reader.GetInt64(2);
                }
                if (online != 0)
                    return Error("ah_character_online", Messages.AhCharacterOnline, 409);
                if (zeny < total)
                    return Error("ah_insufficient_zeny", Messages.AhInsufficientZeny, 409);

                if (await Exec(conn, tx,
                        "UPDATE `char` SET zeny = zeny - @total " +
                        "WHERE char_id = @c AND account_id = @me AND online = 0 AND zeny >= @total",
                        ("@total", total), ("@c", req.CharId),
                        ("@me", ctx.RealmAccountId.Value)) != 1)
                    return Error("ah_insufficient_zeny", Messages.AhInsufficientZeny, 409);
                if (await Exec(conn, tx,
                        "UPDATE friheim_ah_listing SET " +
                        "status = CASE WHEN amount = @qty THEN 'sold' ELSE status END, " +
                        "amount = amount - @qty " +
                        "WHERE id = @id AND status = 'active' AND amount >= @qty",
                        ("@qty", req.Quantity), ("@id", id)) != 1)
                    return Error("ah_listing_unavailable", Messages.AhListingUnavailable, 409);

                var proceeds = AuctionHouseCore.Proceeds(total);
                await Exec(conn, tx, ZenyClaimInsert(schema, "@seller"),
                    ("@seller", listing.AccountId), ("@amount", proceeds),
                    ("@note", $"Sale: item #{listing.ItemId} x{req.Quantity}"),
                    ("@now", now));
                await InsertItemClaim(conn, tx, ctx.RealmAccountId.Value, listing,
                    req.Quantity, "Auction House purchase (website)", now);
                await Exec(conn, tx, HistoryInsert(schema),
                    ("@buyer", ctx.RealmAccountId.Value), ("@seller", listing.AccountId),
                    ("@item", listing.ItemId), ("@qty", req.Quantity),
                    ("@price", listing.Price), ("@sellerName", listing.SellerName),
                    ("@buyerName", charName), ("@now", now));
                await tx.CommitAsync();
                await Audit(cfg, ctx, "ah_buy:" + ctx.Realm.Id, http);
                return Results.Json(new
                {
                    ok = true, realm = ctx.Realm.Id, listingId = id,
                    itemId = listing.ItemId, quantity = req.Quantity,
                    price = listing.Price, total,
                    currency = CurrencyJson(listing.Currency),
                    segment = listing.Segment,
                    tax = AuctionHouseCore.Tax(total), proceeds,
                    remaining = listing.Amount - req.Quantity,
                    collectInGame = "@ah claims",
                });
            }
            catch (MySqlException ex) { return DbError(ex); }
        }).WithName("AhBuy").WithSummary("Buy from a listing; paying character must be offline, item lands in Claims");

        app.MapPost("/api/ah/listings/{id:long}/cancel", async (HttpContext http, long id) =>
        {
            if (!PanelAuth.HasPanelHeader(http))
                return Error("csrf", Messages.PanelCsrf, 403);
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            if (ctx.RealmAccountId is null)
                return Error("ah_not_provisioned", Messages.AhNotProvisioned, 409);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            try
            {
                await using var conn = await Open(ctx);
                var schema = await LoadSchema(ctx, conn);
                await using var tx = await conn.BeginTransactionAsync();
                var listing = await LockListing(conn, tx, id, schema);
                // Not yours looks exactly like not found. Any
                // unit may cancel: only the escrowed item returns.
                if (listing is null || listing.AccountId != ctx.RealmAccountId.Value)
                    return Error("ah_listing_unavailable", Messages.AhListingUnavailable, 404);
                if (listing.Status != "active")
                    return Error("ah_listing_unavailable", Messages.AhListingUnavailable, 409);
                if (listing.Amount > 0)
                    await InsertItemClaim(conn, tx, ctx.RealmAccountId.Value, listing,
                        listing.Amount, "Listing cancelled", now);
                if (await Exec(conn, tx,
                        "UPDATE friheim_ah_listing SET status = 'cancelled', amount = 0 " +
                        "WHERE id = @id AND account_id = @me AND status = 'active'",
                        ("@id", id), ("@me", ctx.RealmAccountId.Value)) != 1)
                    return Error("ah_listing_unavailable", Messages.AhListingUnavailable, 409);
                await tx.CommitAsync();
                await Audit(cfg, ctx, "ah_cancel_listing:" + ctx.Realm.Id, http);
                return Results.Json(new
                {
                    ok = true, realm = ctx.Realm.Id, listingId = id,
                    returned = listing.Amount,
                    currency = CurrencyJson(listing.Currency),
                    segment = listing.Segment,
                    collectInGame = "@ah claims",
                });
            }
            catch (MySqlException ex) { return DbError(ex); }
        }).WithName("AhCancelListing").WithSummary("Cancel my listing; items return through Claims");

        app.MapPost("/api/ah/orders/{id:long}/cancel", async (HttpContext http, long id) =>
        {
            if (!PanelAuth.HasPanelHeader(http))
                return Error("csrf", Messages.PanelCsrf, 403);
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            if (ctx.RealmAccountId is null)
                return Error("ah_not_provisioned", Messages.AhNotProvisioned, 409);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            try
            {
                await using var conn = await Open(ctx);
                var schema = await LoadSchema(ctx, conn);
                await using var tx = await conn.BeginTransactionAsync();
                long accountId, amount, price; string status;
                AuctionHouseCore.AhCurrency currency;
                string segment;
                await using (var cmd = new MySqlCommand(
                    "SELECT account_id, amount, price, status" +
                    CurrencySelect(schema, "friheim_ah_order") +
                    " FROM friheim_ah_order WHERE id = @id FOR UPDATE", conn, tx))
                {
                    cmd.Parameters.AddWithValue("@id", id);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    if (!await reader.ReadAsync())
                        return Error("ah_order_unavailable", Messages.AhOrderUnavailable, 404);
                    accountId = reader.GetInt64(0);
                    amount = reader.GetInt64(1);
                    price = reader.GetInt64(2);
                    status = reader.GetString(3);
                    currency = RowCurrency(reader, 4);
                    segment = RowSegment(reader, 6);
                }
                // Escrowed non-zeny units cannot be returned
                // through a zeny claim; cancel those in game.
                if (!AuctionHouseCore.IsWebTradeable(currency))
                    return Error("ah_currency_in_game_only",
                        Messages.AhCurrencyInGameOnly, 409);
                if (accountId != ctx.RealmAccountId.Value)
                    return Error("ah_order_unavailable", Messages.AhOrderUnavailable, 404);
                if (status != "active")
                    return Error("ah_order_unavailable", Messages.AhOrderUnavailable, 409);
                // Escrow still held is amount * price under the row
                // lock: a fill racing us either committed before
                // the lock (amount already lower) or waits and
                // then sees the cancelled status.
                if (!AuctionHouseCore.TryTotal(price, amount, out var escrow) && amount > 0)
                    return Error("ah_order_unavailable", Messages.AhOrderUnavailable, 409);
                if (escrow > 0)
                    await Exec(conn, tx, ZenyClaimInsert(schema, "@me"),
                        ("@me", ctx.RealmAccountId.Value), ("@amount", escrow),
                        ("@note", "Buy order cancelled"), ("@now", now));
                if (await Exec(conn, tx,
                        "UPDATE friheim_ah_order SET status = 'cancelled', amount = 0 " +
                        "WHERE id = @id AND account_id = @me AND status = 'active'",
                        ("@id", id), ("@me", ctx.RealmAccountId.Value)) != 1)
                    return Error("ah_order_unavailable", Messages.AhOrderUnavailable, 409);
                await tx.CommitAsync();
                await Audit(cfg, ctx, "ah_cancel_order:" + ctx.Realm.Id, http);
                return Results.Json(new
                {
                    ok = true, realm = ctx.Realm.Id, orderId = id,
                    escrowReturned = escrow,
                    currency = CurrencyJson(currency), segment,
                    collectInGame = "@ah claims",
                });
            }
            catch (MySqlException ex) { return DbError(ex); }
        }).WithName("AhCancelOrder").WithSummary("Cancel my buy order; escrow returns through Claims");
    }

    public record BuyRequest(long CharId, long Quantity);

    private sealed record Context(
        long GlobalAccountId, RealmConfig Realm, long? RealmAccountId,
        string DatabaseUrl, IResult? Error);

    private sealed record ListingRow(
        long AccountId, string SellerName, long ItemId, long Amount,
        long Price, long[] Props, string Status, long ExpiresAt,
        AuctionHouseCore.AhCurrency Currency, string Segment);

    private static async Task<Context> Resolve(ApiConfig cfg, HttpContext http)
    {
        var realm = RealmConfig.Find(
            GlobalAccount.Realms(cfg), http.Request.Query["realm"].ToString());
        if (realm is null)
            return new Context(0, RealmConfig.All(cfg.ServerName, cfg.Realms)[0], null, "",
                Error("unknown_realm", Messages.UnknownRealm, 400));
        var globalId = await PanelAuth.SessionAccount(cfg, http);
        if (globalId is null)
            return new Context(0, realm, null, "",
                Error("unauthorized", Messages.PanelUnauthorized, 401));
        var url = realm.IsHome ? cfg.PanelDatabaseUrl : realm.DatabaseUrl;
        if (url.Length == 0)
            return new Context(globalId.Value, realm, null, "", Unavailable());
        try
        {
            var realmAccountId = await GlobalAccount.TryRealmAccountId(
                cfg, globalId.Value, realm);
            return new Context(globalId.Value, realm, realmAccountId, url, null);
        }
        catch (MySqlException)
        {
            return new Context(globalId.Value, realm, null, "", Unavailable());
        }
    }

    private static async Task<MySqlConnection> Open(Context ctx)
    {
        var conn = new MySqlConnection(ctx.DatabaseUrl);
        await conn.OpenAsync();
        return conn;
    }

    private static (string Name, object Value)[] SearchParams(long? itemId, string? text)
    {
        var list = new List<(string, object)>
        {
            ("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
        };
        if (itemId is not null) list.Add(("@item", itemId.Value));
        if (text is not null)
            list.Add(("@like", "%" + AuctionHouseCore.EscapeLike(text) + "%"));
        return list.ToArray();
    }

    private static async Task<long> Count(
        MySqlConnection conn, string sql, params (string Name, object Value)[] ps)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        foreach (var (name, value) in ps) cmd.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0);
    }

    private static async Task<List<object>> ReadListings(
        MySqlConnection conn, string sql, long? me,
        params (string Name, object Value)[] ps)
    {
        var items = new List<object>();
        await using var cmd = new MySqlCommand(sql, conn);
        foreach (var (name, value) in ps) cmd.Parameters.AddWithValue(name, value);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            items.Add(new
            {
                id = reader.GetInt64(0),
                mine = me is not null && reader.GetInt64(1) == me.Value,
                sellerName = reader.GetString(2),
                itemId = reader.GetInt64(3),
                amount = reader.GetInt64(4),
                price = reader.GetInt64(5),
                currency = CurrencyJson(RowCurrency(reader, 32)),
                segment = RowSegment(reader, 34),
                category = AuctionHouseCore.CategoryOf(
                    LongAt(reader, 36), LongAt(reader, 38)),
                itemType = LongAt(reader, 36),
                itemSubtype = LongAt(reader, 37),
                locations = LongAt(reader, 38),
                slots = LongAt(reader, 39),
                equipLevelMin = LongAt(reader, 40),
                equipLevelMax = LongAt(reader, 41),
                props = ReadProps(reader, 6),
                status = reader.GetString(29),
                createdAt = Iso(reader.GetInt64(30)),
                expiresAt = Iso(reader.GetInt64(31)),
            });
        return items;
    }

    private static async Task<List<object>> ReadOrders(
        MySqlConnection conn, string sql, long? me,
        params (string Name, object Value)[] ps)
    {
        var items = new List<object>();
        await using var cmd = new MySqlCommand(sql, conn);
        foreach (var (name, value) in ps) cmd.Parameters.AddWithValue(name, value);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            items.Add(new
            {
                id = reader.GetInt64(0),
                mine = me is not null && reader.GetInt64(1) == me.Value,
                buyerName = reader.GetString(2),
                itemId = reader.GetInt64(3),
                amount = reader.GetInt64(4),
                price = reader.GetInt64(5),
                currency = CurrencyJson(RowCurrency(reader, 9)),
                segment = RowSegment(reader, 11),
                category = AuctionHouseCore.CategoryOf(
                    LongAt(reader, 13), LongAt(reader, 15)),
                itemType = LongAt(reader, 13),
                itemSubtype = LongAt(reader, 14),
                locations = LongAt(reader, 15),
                slots = LongAt(reader, 16),
                equipLevelMin = LongAt(reader, 17),
                equipLevelMax = LongAt(reader, 18),
                escrow = reader.GetInt64(4) * reader.GetInt64(5),
                status = reader.GetString(6),
                createdAt = Iso(reader.GetInt64(7)),
                expiresAt = Iso(reader.GetInt64(8)),
            });
        return items;
    }

    /// <summary>Item properties exactly as escrowed: refine,
    /// identify, attribute, cards, grade and random options.
    /// IDs only — item/card names are Gravity data and are shown
    /// in game, never shipped by this API.</summary>
    private static object ReadProps(MySqlDataReader reader, int offset)
    {
        var cards = new[] { 3, 4, 5, 6 }
            .Select(i => reader.GetInt64(offset + i)).Where(c => c != 0).ToArray();
        var options = new List<object>();
        for (var i = 0; i < 5; i++)
        {
            var id = reader.GetInt64(offset + 8 + i * 3);
            if (id == 0) continue;
            options.Add(new
            {
                id,
                value = reader.GetInt64(offset + 9 + i * 3),
                param = reader.GetInt64(offset + 10 + i * 3),
            });
        }
        return new
        {
            refine = reader.GetInt64(offset),
            identified = reader.GetInt64(offset + 1) != 0,
            broken = reader.GetInt64(offset + 2) != 0,
            cards,
            grade = reader.GetInt64(offset + 7),
            options,
        };
    }

    private static async Task<ListingRow?> LockListing(
        MySqlConnection conn, MySqlTransaction tx, long id, AhSchema schema)
    {
        await using var cmd = new MySqlCommand(
            "SELECT account_id, seller_name, item_id, amount, price, " + ItemProps +
            ", status, expires_at" + CurrencySelect(schema, "friheim_ah_listing") +
            " FROM friheim_ah_listing WHERE id = @id FOR UPDATE",
            conn, tx);
        cmd.Parameters.AddWithValue("@id", id);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        var props = new long[23]; // ItemProps column count
        for (var i = 0; i < props.Length; i++) props[i] = reader.GetInt64(5 + i);
        return new ListingRow(
            reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2),
            reader.GetInt64(3), reader.GetInt64(4), props,
            reader.GetString(28), reader.GetInt64(29),
            RowCurrency(reader, 30), RowSegment(reader, 32));
    }

    // ---- multi-unit schema / rendering helpers ----

    private static object CurrencyJson(AuctionHouseCore.AhCurrency c) => new
    {
        id = c.Id, kind = c.Kind, label = c.Label, itemId = c.ItemId,
        webBuy = c.WebBuy, inGameOnly = c.InGameOnly,
        taxPercent = c.TaxPercent, maxPrice = c.MaxPrice,
        maxTotal = c.MaxTotal,
        durationDays = AuctionHouseCore.ListingDays,
    };

    private static object CategoryJson() =>
        AuctionHouseCore.CategoryCatalog
            .Select(c => (object)new { id = c.Id, label = c.Label }).ToArray();

    /// <summary>Denormalised item metadata appended after the
    /// currency columns (fixed offsets in the readers). Absent
    /// columns (pre-migration) read as unknown, never guessed.</summary>
    private static string MetaSelect(AhSchema schema, string table) =>
        TableOf(schema, table).Meta
            ? ", item_type, item_subtype, locations, slots, " +
              "equip_level_min, equip_level_max"
            : ", -1, 0, 0, 0, 0, 0";

    /// <summary>WHERE fragment + parameters for the full-screen
    /// search filters. Returns an error code instead when the
    /// filter cannot be honoured honestly (metadata columns not
    /// migrated yet, or refine/card filters on buy orders,
    /// which are plain stackable items by design).</summary>
    private static (string Where, string? Error) SearchWhere(
        AhSchema schema, string table, AuctionHouseCore.AhSearch search,
        List<(string, object)> ps, bool listing)
    {
        var meta = TableOf(schema, table).Meta;
        if (!listing && (search.RefineMin is not null ||
                search.RefineMax is not null || search.Cards != "any" ||
                search.CardId is not null))
            return ("", "ah_invalid_filter");
        if ((search.Category is not null || search.SlotsMin is not null ||
                search.LevelMin is not null || search.LevelMax is not null) && !meta)
            return ("", "ah_metadata_unavailable");
        var where = "";
        var category = AuctionHouseCore.CategoryWhereSql(search.Category);
        if (category is not null) where += " AND (" + category + ")";
        if (search.MinPrice is not null)
        { where += " AND price >= @minPrice"; ps.Add(("@minPrice", search.MinPrice.Value)); }
        if (search.MaxPrice is not null)
        { where += " AND price <= @maxPrice"; ps.Add(("@maxPrice", search.MaxPrice.Value)); }
        if (search.RefineMin is not null)
        { where += " AND refine >= @refineMin"; ps.Add(("@refineMin", search.RefineMin.Value)); }
        if (search.RefineMax is not null)
        { where += " AND refine <= @refineMax"; ps.Add(("@refineMax", search.RefineMax.Value)); }
        if (search.Cards == "none")
            where += " AND card1 = 0 AND card2 = 0 AND card3 = 0 AND card4 = 0";
        else if (search.Cards == "some")
            where += " AND (card1 != 0 OR card2 != 0 OR card3 != 0 OR card4 != 0)";
        if (search.CardId is not null)
        {
            where += " AND (card1 = @cardId OR card2 = @cardId OR " +
                     "card3 = @cardId OR card4 = @cardId)";
            ps.Add(("@cardId", search.CardId.Value));
        }
        if (search.SlotsMin is not null)
        { where += " AND slots >= @slotsMin"; ps.Add(("@slotsMin", search.SlotsMin.Value)); }
        if (search.LevelMin is not null)
        { where += " AND equip_level_min >= @levelMin"; ps.Add(("@levelMin", search.LevelMin.Value)); }
        if (search.LevelMax is not null)
        { where += " AND equip_level_min <= @levelMax"; ps.Add(("@levelMax", search.LevelMax.Value)); }
        return (where, null);
    }

    private static IResult SearchError(string code) => code switch
    {
        "ah_invalid_category" => Error(code, Messages.AhInvalidCategory, 400),
        "ah_invalid_sort" => Error(code, Messages.AhInvalidSort, 400),
        "ah_invalid_price_range" => Error(code, Messages.AhInvalidPriceRange, 400),
        "ah_price_filter_needs_currency" =>
            Error(code, Messages.AhPriceFilterNeedsCurrency, 400),
        "ah_metadata_unavailable" =>
            Error(code, Messages.AhMetadataUnavailable, 409),
        _ => Error("ah_invalid_filter", Messages.AhInvalidFilter, 400),
    };

    /// <summary>ORDER BY for a search: price sorts group by the
    /// currency expression first (legacy schema: constant
    /// 'zeny'), then compare inside the currency only.</summary>
    private static string OrderBy(
        AhSchema schema, string table, string sort, bool orders) =>
        (AuctionHouseCore.SortOrderSql(sort, orders) ?? "id ASC")
            .Replace("currency_code", CurrencyExpr(schema, table));

    private static object[] CatalogJson(AhSchema? schema = null)
    {
        // Family groups first, then the server catalogue (or the
        // static seed when the table is not there yet).
        var families = AuctionHouseCore.CurrencyCatalog.Take(7);
        var units = schema?.Catalog ?? AuctionHouseCore.CurrencyCatalog.Skip(7);
        return families.Concat(units)
            .GroupBy(c => c.Id).Select(g => g.First())
            .Select(CurrencyJson).ToArray();
    }

    private static object[] SegmentJson() => new object[]
    {
        new { id = "standard", label = "Standard" },
        new { id = "cosmetic", label = "Cosmetics (separate)" },
    };

    private static string StrAt(MySqlDataReader reader, int i) =>
        reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i)) ?? "";

    private static long LongAt(MySqlDataReader reader, int i) =>
        reader.IsDBNull(i) ? 0 : Convert.ToInt64(reader.GetValue(i));

    /// <summary>Currency columns are appended by CurrencySelect
    /// at a fixed offset: id, barter item id, segment. A claim
    /// whose kind names a unit (e.g. kind='credits') is honoured
    /// even on the legacy schema.</summary>
    private static AuctionHouseCore.AhCurrency RowCurrency(
        MySqlDataReader reader, int offset, string? kindHint = null)
    {
        var raw = StrAt(reader, offset);
        if ((raw.Length == 0 || raw == "zeny") &&
            kindHint is not null && kindHint is not ("zeny" or "item" or "buy" or "sell"))
            raw = kindHint;
        return AuctionHouseCore.DescribeCurrency(raw, LongAt(reader, offset + 1));
    }

    private static string RowSegment(MySqlDataReader reader, int i) =>
        AuctionHouseCore.NormalizeSegment(StrAt(reader, i));

    private static TableCurrency TableOf(AhSchema schema, string table) =>
        schema.Tables.TryGetValue(table, out var t)
            ? t : new TableCurrency(null, null, null);

    private static string CurrencyExpr(AhSchema schema, string table)
    {
        var col = TableOf(schema, table).Currency;
        return col is null ? "'zeny'"
            : $"(CASE WHEN {col} IS NULL OR {col} = '' THEN 'zeny' ELSE LOWER({col}) END)";
    }

    private static string CurrencyItemExpr(AhSchema schema, string table)
    {
        var col = TableOf(schema, table).Item;
        return col is null ? "0" : $"COALESCE({col}, 0)";
    }

    private static string SegmentExpr(AhSchema schema, string table)
    {
        var col = TableOf(schema, table).Segment;
        return col is null ? "'standard'"
            : $"(CASE WHEN {col} IS NULL OR {col} = '' THEN 'standard' ELSE LOWER({col}) END)";
    }

    private static string CurrencySelect(AhSchema schema, string table) =>
        $", {CurrencyExpr(schema, table)} AS ah_currency" +
        $", {CurrencyItemExpr(schema, table)} AS ah_currency_item" +
        $", {SegmentExpr(schema, table)} AS ah_segment" +
        $", {CurrencyAmountExpr(schema, table)} AS ah_currency_amount";

    private static string CurrencyAmountExpr(AhSchema schema, string table)
    {
        // Claims carry the unit quantity in currency_amount.
        var cols = TableOf(schema, table);
        return table == "friheim_ah_claim" && cols.Amount is not null
            ? $"COALESCE({cols.Amount}, 0)" : "0";
    }

    /// <summary>Fixed SQL fragment + parameters for ?currency=.
    /// On the legacy schema every row is zeny/standard, so a
    /// non-zeny filter honestly matches nothing yet.</summary>
    private static string CurrencyWhere(
        AhSchema schema, string table, string? filter,
        List<(string Name, object Value)> ps)
    {
        if (filter is null) return "";
        var c = CurrencyExpr(schema, table);
        var item = CurrencyItemExpr(schema, table);
        var segment = SegmentExpr(schema, table);
        switch (filter)
        {
            case "zeny": return $" AND {c} = 'zeny'";
            case "episode":
                return $" AND ({c} LIKE 'episode%' OR {c} LIKE '%\\_coin' OR {c} LIKE '%\\_badge')";
            case "episode-coin":
                return $" AND ({c} LIKE 'episode-coin%' OR {c} LIKE '%\\_coin')";
            case "episode-token":
                return $" AND ({c} LIKE 'episode-token%' OR {c} LIKE '%\\_badge')";
            case "barter":
                return $" AND ({c} IN ('barter', 'item') OR {c} LIKE 'item:%' OR {c} LIKE 'barter\\_%' OR {item} > 0)";
            case "valuable":
                return $" AND {c} NOT IN ('zeny', 'barter', 'item', 'credits', 'credit', 'earned_credit', 'cosmetic_credit', 'blessings', 'blessing', 'blacksmith_blessing')" +
                    $" AND {c} NOT LIKE 'episode%' AND {c} NOT LIKE 'item:%' AND {c} NOT LIKE 'barter\\_%'" +
                    $" AND {c} NOT LIKE '%\\_coin' AND {c} NOT LIKE '%\\_badge' AND {c} NOT LIKE '%blessing%'";
            case "blessings": return $" AND {c} LIKE '%blessing%'";
            case "credits":
                return $" AND ({c} IN ('earned_credit', 'cosmetic_credit') OR {c} LIKE '%credit%')";
            case "cosmetics":
                return $" AND ({segment} IN ('cosmetic', 'cosmetics') OR {c} = 'cosmetic_credit' OR {c} LIKE 'cosmetic%')";
            default:
                ps.Add(("@currency", filter));
                if (filter.StartsWith("item:", StringComparison.Ordinal) &&
                    long.TryParse(filter[5..], out var itemId))
                {
                    ps.Add(("@currencyItem", itemId));
                    ps.Add(("@currencyBarter", "barter_" + itemId));
                    return $" AND ({item} = @currencyItem OR {c} = @currency OR {c} = @currencyBarter)";
                }
                return $" AND {c} = @currency";
        }
    }

    /// <summary>Discover optional currency columns (60s cache per
    /// realm database). Failure means legacy zeny-only schema,
    /// never a leaked DB error.</summary>
    private static async Task<AhSchema> LoadSchema(Context ctx, MySqlConnection conn)
    {
        var key = ctx.Realm.Id;
        if (SchemaCache.TryGetValue(key, out var cached) &&
            DateTimeOffset.UtcNow - cached.LoadedAt < TimeSpan.FromSeconds(60))
            return cached;
        var tables = new Dictionary<string, TableCurrency>();
        var columns = new Dictionary<string, HashSet<string>>();
        try
        {
            await using var cmd = new MySqlCommand(
                "SELECT TABLE_NAME, COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS " +
                "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME IN " +
                "('friheim_ah_listing', 'friheim_ah_order', " +
                "'friheim_ah_claim', 'friheim_ah_history', " +
                "'friheim_ah_currency')", conn);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var table = reader.GetString(0);
                if (!columns.TryGetValue(table, out var set))
                    columns[table] = set = new HashSet<string>();
                set.Add(reader.GetString(1).ToLowerInvariant());
            }
            foreach (var (table, set) in columns)
                tables[table] = new TableCurrency(
                    CurrencyColumns.FirstOrDefault(set.Contains),
                    CurrencyItemColumns.FirstOrDefault(set.Contains),
                    SegmentColumns.FirstOrDefault(set.Contains),
                    set.Contains("currency_amount") ? "currency_amount" : null,
                    set.Contains("item_type") && set.Contains("locations") &&
                    set.Contains("slots") && set.Contains("equip_level_min"));
        }
        catch (MySqlException) { /* legacy schema */ }
        // Extensible catalogue from the game server, when present:
        // a new episode coin/token row appears in clients with no
        // rebuild. Item-backed labels stay ID-only (Gravity names
        // are shown in game); our own credit labels pass through.
        AuctionHouseCore.AhCurrency[]? catalog = null;
        if (tables.ContainsKey("friheim_ah_currency"))
        {
            try
            {
                var rows = new List<AuctionHouseCore.AhCurrency>();
                var cols = columns.TryGetValue("friheim_ah_currency", out var cset)
                    ? cset : new HashSet<string>();
                string Col(string name, string fallback) =>
                    cols.Contains(name) ? name : fallback;
                await using var cmd = new MySqlCommand(
                    "SELECT code, kind, item_id, label, " +
                    Col("tax_percent", "5") + ", " + Col("max_price", "100000") +
                    ", " + Col("max_total", "30000") +
                    " FROM friheim_ah_currency " +
                    "WHERE enabled = 1 ORDER BY sort_order ASC, code ASC LIMIT 100", conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var described = AuctionHouseCore.DescribeCurrency(
                        StrAt(reader, 0), LongAt(reader, 2));
                    var label = StrAt(reader, 3);
                    if (label.Length > 0 && described.ItemId is null)
                        described = described with { Label = label };
                    described = described with
                    {
                        TaxPercent = (int)LongAt(reader, 4),
                        MaxPrice = LongAt(reader, 5),
                        MaxTotal = LongAt(reader, 6),
                    };
                    rows.Add(described);
                }
                if (rows.Count > 0) catalog = rows.ToArray();
            }
            catch (MySqlException) { /* static catalog fallback */ }
        }
        var schema = new AhSchema(tables, DateTimeOffset.UtcNow, catalog);
        SchemaCache[key] = schema;
        return schema;
    }

    private static async Task InsertItemClaim(
        MySqlConnection conn, MySqlTransaction tx, long accountId,
        ListingRow listing, long amount, string note, long now)
    {
        var placeholders = string.Join(", ",
            Enumerable.Range(0, listing.Props.Length).Select(i => "@p" + i));
        var ps = new List<(string, object)>
        {
            ("@me", accountId), ("@item", listing.ItemId),
            ("@amount", amount), ("@note", note), ("@now", now),
        };
        for (var i = 0; i < listing.Props.Length; i++)
            ps.Add(("@p" + i, listing.Props[i]));
        await Exec(conn, tx,
            "INSERT INTO friheim_ah_claim (" + ClaimItemColumns + ") VALUES " +
            "(@me, 'item', @item, @amount, " + placeholders + ", @note, @now)",
            ps.ToArray());
    }

    private static string ZenyClaimInsert(AhSchema schema, string accountParam)
    {
        var cols = TableOf(schema, "friheim_ah_claim");
        var extra = "";
        var values = "";
        if (cols.Currency is not null)
        { extra += ", " + cols.Currency; values += ", 'zeny'"; }
        if (cols.Amount is not null)
        { extra += ", " + cols.Amount; values += ", @amount"; }
        return "INSERT INTO friheim_ah_claim (account_id, kind, zeny" + extra +
               ", note, created_at) VALUES (" + accountParam +
               ", 'zeny', @amount" + values + ", @note, @now)";
    }

    private static string HistoryInsert(AhSchema schema)
    {
        var cols = TableOf(schema, "friheim_ah_history");
        var extra = cols.Currency is null ? "" : ", " + cols.Currency;
        var value = cols.Currency is null ? "" : ", 'zeny'";
        return "INSERT INTO friheim_ah_history " +
               "(account_id, kind, item_id, amount, price" + extra +
               ", counterpart, created_at) VALUES " +
               "(@buyer, 'buy', @item, @qty, @price" + value + ", @sellerName, @now), " +
               "(@seller, 'sell', @item, @qty, @price" + value + ", @buyerName, @now)";
    }

    private static async Task<int> Exec(
        MySqlConnection conn, MySqlTransaction tx, string sql,
        params (string Name, object Value)[] ps)
    {
        await using var cmd = new MySqlCommand(sql, conn, tx);
        foreach (var (name, value) in ps) cmd.Parameters.AddWithValue(name, value);
        return await cmd.ExecuteNonQueryAsync();
    }

    private static async Task Audit(
        ApiConfig cfg, Context ctx, string evt, HttpContext http)
    {
        // Best effort, after commit, in the global account DB.
        try
        {
            await using var conn = new MySqlConnection(cfg.PanelDatabaseUrl);
            await conn.OpenAsync();
            await PanelAuth.Audit(conn, ctx.GlobalAccountId, evt,
                PanelAuth.ClientIp(http));
        }
        catch (MySqlException) { /* audit must never undo a trade */ }
    }

    /// <summary>limit/offset (existing clients) or 1-based
    /// page/pageSize (full-screen clients); page wins when
    /// present. Both are clamped, never trusted.</summary>
    private static int PageOffset(HttpContext http, int limit)
    {
        var page = QueryInt(http, "page");
        if (page is not null)
            return AuctionHouseCore.ClampOffset(
                (Math.Clamp(page.Value, 1, 10_000) - 1) * limit);
        return AuctionHouseCore.ClampOffset(QueryInt(http, "offset"));
    }

    private static int? QueryInt(HttpContext http, string name) =>
        int.TryParse(http.Request.Query[name].ToString(), out var v) ? v : null;

    private static string Iso(long unix) =>
        unix is > 0 and < 4102444800
            ? DateTimeOffset.FromUnixTimeSeconds(unix).ToString("o")
            : "";

    private static IResult Unavailable() =>
        Error("ah_unavailable", Messages.AhUnavailable, 503);

    private static IResult DbError(MySqlException ex) =>
        // Lock wait timeout / deadlock: the trade did not happen,
        // the player can simply retry.
        ex.Number is 1205 or 1213
            ? Error("ah_busy", Messages.AhBusy, 409)
            : Unavailable();

    private static IResult Error(string code, string message, int status) =>
        Results.Json(new ApiError(code, message), statusCode: status);
}
