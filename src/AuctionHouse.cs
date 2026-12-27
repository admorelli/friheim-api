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

    public static void Map(WebApplication app, ApiConfig cfg)
    {
        app.MapGet("/api/ah/listings", async (HttpContext http) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            var (itemId, text) = AuctionHouseCore.ParseSearch(http.Request.Query["q"]);
            var limit = AuctionHouseCore.ClampLimit(QueryInt(http, "limit"));
            var offset = AuctionHouseCore.ClampOffset(QueryInt(http, "offset"));
            try
            {
                await using var conn = await Open(ctx);
                var where = "status = 'active' AND amount > 0 AND expires_at > @now" +
                    (itemId is not null ? " AND item_id = @item" : "") +
                    (text is not null ? " AND seller_name LIKE @like ESCAPE '\\\\'" : "");
                var total = await Count(conn,
                    "SELECT COUNT(*) FROM friheim_ah_listing WHERE " + where,
                    SearchParams(itemId, text));
                var items = await ReadListings(conn,
                    "SELECT id, account_id, seller_name, item_id, amount, price, " +
                    ItemProps + ", status, created_at, expires_at " +
                    "FROM friheim_ah_listing WHERE " + where +
                    $" ORDER BY price ASC, id ASC LIMIT {limit} OFFSET {offset}",
                    ctx.RealmAccountId, SearchParams(itemId, text));
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = ctx.RealmAccountId is not null,
                    total, limit, offset, items,
                });
            }
            catch (MySqlException) { return Unavailable(); }
        }).WithName("AhListings").WithSummary("Browse/search active Auction House listings in one realm");

        app.MapGet("/api/ah/orders", async (HttpContext http) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            var (itemId, text) = AuctionHouseCore.ParseSearch(http.Request.Query["q"]);
            var limit = AuctionHouseCore.ClampLimit(QueryInt(http, "limit"));
            var offset = AuctionHouseCore.ClampOffset(QueryInt(http, "offset"));
            try
            {
                await using var conn = await Open(ctx);
                var where = "status = 'active' AND amount > 0 AND expires_at > @now" +
                    (itemId is not null ? " AND item_id = @item" : "") +
                    (text is not null ? " AND buyer_name LIKE @like ESCAPE '\\\\'" : "");
                var total = await Count(conn,
                    "SELECT COUNT(*) FROM friheim_ah_order WHERE " + where,
                    SearchParams(itemId, text));
                var items = await ReadOrders(conn,
                    "SELECT id, account_id, buyer_name, item_id, amount, price, " +
                    "status, created_at, expires_at FROM friheim_ah_order WHERE " + where +
                    $" ORDER BY price DESC, id ASC LIMIT {limit} OFFSET {offset}",
                    ctx.RealmAccountId, SearchParams(itemId, text));
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = ctx.RealmAccountId is not null,
                    total, limit, offset, items,
                });
            }
            catch (MySqlException) { return Unavailable(); }
        }).WithName("AhOrders").WithSummary("Active buy orders in one realm");

        app.MapGet("/api/ah/mine", async (HttpContext http) =>
        {
            var ctx = await Resolve(cfg, http);
            if (ctx.Error is not null) return ctx.Error;
            if (ctx.RealmAccountId is null)
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = false,
                    listings = Array.Empty<object>(), orders = Array.Empty<object>(),
                });
            try
            {
                await using var conn = await Open(ctx);
                var listings = await ReadListings(conn,
                    "SELECT id, account_id, seller_name, item_id, amount, price, " +
                    ItemProps + ", status, created_at, expires_at " +
                    "FROM friheim_ah_listing WHERE account_id = @me AND status = 'active' " +
                    "ORDER BY id DESC LIMIT 100",
                    ctx.RealmAccountId, ("@me", ctx.RealmAccountId.Value));
                var orders = await ReadOrders(conn,
                    "SELECT id, account_id, buyer_name, item_id, amount, price, " +
                    "status, created_at, expires_at FROM friheim_ah_order " +
                    "WHERE account_id = @me AND status = 'active' ORDER BY id DESC LIMIT 100",
                    ctx.RealmAccountId, ("@me", ctx.RealmAccountId.Value));
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = true, listings, orders,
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
                var items = new List<object>();
                await using var cmd = new MySqlCommand(
                    "SELECT id, kind, zeny, item_id, amount, " + ItemProps +
                    ", note, created_at FROM friheim_ah_claim " +
                    "WHERE account_id = @me ORDER BY id ASC LIMIT 200", conn);
                cmd.Parameters.AddWithValue("@me", ctx.RealmAccountId.Value);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    items.Add(new
                    {
                        id = reader.GetInt64(0),
                        kind = reader.GetString(1),
                        zeny = reader.GetInt64(2),
                        itemId = reader.GetInt64(3),
                        amount = reader.GetInt64(4),
                        props = ReadProps(reader, 5),
                        note = reader.GetString(28),
                        createdAt = Iso(reader.GetInt64(29)),
                    });
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = true, items,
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
            if (ctx.RealmAccountId is null)
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = false,
                    items = Array.Empty<object>(),
                });
            var limit = AuctionHouseCore.ClampLimit(QueryInt(http, "limit"));
            try
            {
                await using var conn = await Open(ctx);
                var items = new List<object>();
                await using var cmd = new MySqlCommand(
                    "SELECT id, kind, item_id, amount, price, counterpart, created_at " +
                    "FROM friheim_ah_history WHERE account_id = @me " +
                    $"ORDER BY id DESC LIMIT {limit}", conn);
                cmd.Parameters.AddWithValue("@me", ctx.RealmAccountId.Value);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    items.Add(new
                    {
                        id = reader.GetInt64(0),
                        kind = reader.GetString(1),
                        itemId = reader.GetInt64(2),
                        amount = reader.GetInt64(3),
                        price = reader.GetInt64(4),
                        counterpart = reader.GetString(5),
                        createdAt = Iso(reader.GetInt64(6)),
                    });
                return Results.Json(new
                {
                    realm = ctx.Realm.Id, provisioned = true, items,
                });
            }
            catch (MySqlException) { return Unavailable(); }
        }).WithName("AhHistory").WithSummary("My Auction House trade history in one realm");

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
                await using var tx = await conn.BeginTransactionAsync();
                var listing = await LockListing(conn, tx, id);
                if (listing is null)
                    return Error("ah_listing_unavailable", Messages.AhListingUnavailable, 404);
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
                await Exec(conn, tx,
                    "INSERT INTO friheim_ah_claim (account_id, kind, zeny, note, created_at) " +
                    "VALUES (@seller, 'zeny', @proceeds, @note, @now)",
                    ("@seller", listing.AccountId), ("@proceeds", proceeds),
                    ("@note", $"Sale: item #{listing.ItemId} x{req.Quantity}"),
                    ("@now", now));
                await InsertItemClaim(conn, tx, ctx.RealmAccountId.Value, listing,
                    req.Quantity, "Auction House purchase (website)", now);
                await Exec(conn, tx,
                    "INSERT INTO friheim_ah_history " +
                    "(account_id, kind, item_id, amount, price, counterpart, created_at) VALUES " +
                    "(@buyer, 'buy', @item, @qty, @price, @sellerName, @now), " +
                    "(@seller, 'sell', @item, @qty, @price, @buyerName, @now)",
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
                await using var tx = await conn.BeginTransactionAsync();
                var listing = await LockListing(conn, tx, id);
                // Not yours looks exactly like not found.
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
                    returned = listing.Amount, collectInGame = "@ah claims",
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
                await using var tx = await conn.BeginTransactionAsync();
                long accountId, amount, price; string status;
                await using (var cmd = new MySqlCommand(
                    "SELECT account_id, amount, price, status FROM friheim_ah_order " +
                    "WHERE id = @id FOR UPDATE", conn, tx))
                {
                    cmd.Parameters.AddWithValue("@id", id);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    if (!await reader.ReadAsync())
                        return Error("ah_order_unavailable", Messages.AhOrderUnavailable, 404);
                    accountId = reader.GetInt64(0);
                    amount = reader.GetInt64(1);
                    price = reader.GetInt64(2);
                    status = reader.GetString(3);
                }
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
                    await Exec(conn, tx,
                        "INSERT INTO friheim_ah_claim (account_id, kind, zeny, note, created_at) " +
                        "VALUES (@me, 'zeny', @escrow, 'Buy order cancelled', @now)",
                        ("@me", ctx.RealmAccountId.Value), ("@escrow", escrow),
                        ("@now", now));
                if (await Exec(conn, tx,
                        "UPDATE friheim_ah_order SET status = 'cancelled' " +
                        "WHERE id = @id AND account_id = @me AND status = 'active'",
                        ("@id", id), ("@me", ctx.RealmAccountId.Value)) != 1)
                    return Error("ah_order_unavailable", Messages.AhOrderUnavailable, 409);
                await tx.CommitAsync();
                await Audit(cfg, ctx, "ah_cancel_order:" + ctx.Realm.Id, http);
                return Results.Json(new
                {
                    ok = true, realm = ctx.Realm.Id, orderId = id,
                    escrowReturned = escrow, collectInGame = "@ah claims",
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
        long Price, long[] Props, string Status, long ExpiresAt);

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
        MySqlConnection conn, MySqlTransaction tx, long id)
    {
        await using var cmd = new MySqlCommand(
            "SELECT account_id, seller_name, item_id, amount, price, " + ItemProps +
            ", status, expires_at FROM friheim_ah_listing WHERE id = @id FOR UPDATE",
            conn, tx);
        cmd.Parameters.AddWithValue("@id", id);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        var props = new long[23]; // ItemProps column count
        for (var i = 0; i < props.Length; i++) props[i] = reader.GetInt64(5 + i);
        return new ListingRow(
            reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2),
            reader.GetInt64(3), reader.GetInt64(4), props,
            reader.GetString(28), reader.GetInt64(29));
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
