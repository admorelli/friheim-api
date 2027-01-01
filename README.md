# Friheim API

Intermediate API for **Friheim — Midgard Pure**: ASP.NET Core Minimal
APIs in C#, REST/JSON, OpenAPI, built-in rate limiting.

## Architecture

```
browser -> friheim-site (static + /api proxy) -> this API -> MariaDB
                                                    \-> game server (TCP probe)
```

- **This API is the only component allowed to talk to the database.**
  The site/browser never receives DB credentials and DB ports are
  never published to it.
- **Least privilege:** the API database user is SELECT-only for
  status/rankings; account writes use the narrow panel grants in
  `db/panel-grants.sql`. Passwords are Argon2id PHC hashes in
  `friheim_account_auth`; `login.user_pass` stays empty.
- **No Node/TypeScript, no public gRPC** (Allan, 2026-12-25): C# is
  the maintenance stack for this component; REST/JSON is the contract
  (mirrored in `friheim-site/src/lib/types.ts`).
- **English-first** (Allan, 2026-12-25): Friheim product and repos are
  English-first; translations are generated later from the English
  source. User-facing API strings live in `src/Messages.cs`, news in
  `news.json` — no other locales yet.

## Endpoints

| Route | Purpose |
|---|---|
| `GET /healthz` | Liveness, no dependencies |
| `GET /api/status` | Online (login/char/map TCP probe of the active blue/green backend, plus the TLS gateway edge when configured), players online (read-only DB count when configured), packetver/data pin, `realm`, `probeSource`, `activeGeneration`, `gatewayOnline` |
| `GET /api/news` | News/changelog from our own `news.json` |
| `GET /api/register/config` | Registration availability/mode for site and launcher UI |
| `POST /api/register` | Create the global account without SSO (username/email/password, Argon2id, immediate session). Mode via `FRIHEIM_REGISTRATION_MODE`: `closed` (default, `501`), `local` (testers: honeypot + fill time + 5/IP/hour, honest captcha placeholder, no mail sent), `public` (Turnstile token verified server-side, fails closed without `FRIHEIM_CAPTCHA_SECRET`) |
| `POST /api/auth/verify-email` | Single-use email token check; prepared only — no sender configured, no mail is faked |
| `POST /api/auth/login` / `logout` | Global account sign-in (one account for launcher, site, panel and every realm) |
| `GET /api/me`, `/api/me/realms`, `/api/me/characters?realm=` | Account, realm summaries, per-realm characters |
| `GET /api/ah/currencies?realm=` | Auction House price units (zeny, barter item, episode coins/tokens, valuables, Blessings, credits earned in game) and segments (cosmetics separate) |
| `GET /api/ah/listings?realm=&q=&currency=` / `orders` | Auction House browse/search (item ID or seller/buyer name) and active buy orders, per realm, filterable by price unit (`zeny`, `barter`, `item:<id>`, `episode`, `episode-coin`, `episode-token`, `valuable`, `blessings`, `credits`, `cosmetics`, or an exact unit id) |
| `GET /api/ah/mine?realm=` / `claims` / `history` / `characters` | My listings + buy orders, uncollected claims, trade history, characters with zeny |
| `GET /api/ah/listings` / `orders` full-screen filters | `category`, `sort` (`price_asc`/`price_desc`/`newest`/`ending`/`amount_desc`; price sorts group by currency, never compare across units), `minPrice`/`maxPrice` (one exact `currency` only), `refineMin`/`refineMax`, `cards` (`any`/`none`/`some`), `cardId`, `slotsMin`, `levelMin`/`levelMax`, `page`/`limit`; rows carry denormalised `category`/`itemType`/`itemSubtype`/`locations`/`slots`/`equipLevelMin`/`equipLevelMax` set by the game server (no Gravity item names). Empty `q` browses everything |
| `GET /api/ah/categories?realm=&currency=` | Full-screen left-panel categories with active listing counts (`count: null`, `metadataAvailable: false` before the server metadata migration — never invented) |
| `GET /api/ah/preview?realm=&currency=&price=&quantity=` | Authoritative fee/duration preview (total, tax, proceeds, expiry); read-only, the trade recomputes |
| `GET /api/ah/listings/{id}?realm=` / `orders/{id}` | One active listing/buy order in full detail; sold/expired/cancelled answers a structured 404 |
| `POST /api/ah/listings/{id}/buy?realm=` | Buy from a listing; the paying character must be offline, the item and the seller's proceeds (5% tax) land in Claims |
| `POST /api/ah/listings/{id}/cancel?realm=` / `orders/{id}/cancel` | Cancel my listing/buy order; escrow returns through Claims |
| `POST /api/auth/game-ticket` `{"realm":...}` | Single-use ticket minted in the selected realm's database only |
| `GET /api/discord/config` | Discord bridge availability, booleans only (never a webhook URL) |
| `POST /internal/discord/announce` | Internal: announcement embed to Discord (bridge secret required) |
| `POST /internal/discord/request` | Internal: player @request report to the staff Discord channel |
| `POST /internal/discord/chat` | Internal: one opted-in global chat message to Discord (relay off by default) |
| `GET /swagger` | OpenAPI UI (disable with `FRIHEIM_OPENAPI=0`) |

Rate-limited per client IP, CORS restricted to the site origins,
security headers on every response, no secrets in logs, database
errors never leaked to the site (player count becomes `null`).

## Run (Podman, local test)

```bash
cp .env.example .env   # local test values only, never commit .env
podman compose --profile test up -d --build
curl http://127.0.0.1:18771/api/status
```

The `test` profile adds a throwaway MariaDB with a SELECT-only API
user, on an internal network with no published ports. Production
points `FRIHEIM_DATABASE_URL` at the real MariaDB on a private
backend network and does not publish the API port.

## Tests

```bash
dotnet test tests/Friheim.Api.Tests.csproj
```

Prepared with AI assistance (Muse) and reviewed by the author.

## Global account

One sign-in, realm chosen before the ticket (Allan, 2026-12-25).
Exactly one instance runs `FRIHEIM_AUTH_MODE=global` (the home/Pure
realm) with `FRIHEIM_REALMS_JSON` pointing at the other realm
databases (environment only); realm instances run
`FRIHEIM_AUTH_MODE=disabled` and serve status/news only (auth
answers `410`). See `db/global-account-schema.sql` and the umbrella
`docs/global-account.md`.

## Auction House

Graphical Auction House for the account panel (Allan, 2026-12-27),
over the same per-realm escrow tables as the in-game script
(`friheim_ah_listing/order/claim/history`): browse/search, buy
orders, mine, claims and history per realm, authenticated by the
one global panel session (`?realm=pure|swift|storm` only selects
whose economy is shown; realm APIs answer `410` for `/api/ah/*`).
Cancel and buy are single transactions under row locks, so an
in-game trade racing the website cannot duplicate items or zeny.
Buying debits one of the buyer's own characters and therefore
requires that character verified offline (row lock + `online = 0`;
rAthena marks a character online before loading its data and
offline only after the final save). The bought item lands in
Claims, never directly in an inventory. Listing an item, creating
a buy order, selling into a buy order and collecting claims need
the live inventory/zeny of an online character and stay in game
(`@ah list`, `@ah orders`, `@ah claims`) — the panel says so.
Item/card names are Gravity data: the API returns IDs, refine,
cards, grade and random options only; names are shown in game.
Narrow grants: `db/auction-house-grants.sql`, per realm database.

Multi-unit prices (Allan, 2026-12-27): a price is an amount of
one unit — zeny, a barter item (`item:<id>`, quantity per unit),
episode coins/tokens or other valuables, Blessings, or credits
earned through gameplay (never bought power). Cosmetics are a
separate segment. Every listing/order/claim/history row carries
`currency {id,kind,label,itemId,webBuy,inGameOnly}` and
`segment`; listings/orders/mine/history filter with
`?currency=`. The catalog (`GET /api/ah/currencies`) is
extensible: new unit ids from the in-game server (for example
`episode-coin-<episode>`) pass through with a derived kind/label
so site and launcher render/filter them without a rebuild.
Escrow tables carry `currency_code` (server catalogue in
`friheim_ah_currency`: `blacksmith_blessing`, episode coins
such as `mora_coin`, badges, valuables, `earned_credit`,
`cosmetic_credit`, generic `barter_<item id>`; the catalogue
table is read when present so new units need no rebuild, and
item-backed units are labelled by item ID only). Aliases
`currency` / `price_currency` / `unit` and
`currency_item_id` / `segment` columns are also read; absent
columns mean the legacy zeny-only schema. Claims carry the
unit quantity in `currency_amount`.
Only zeny can be bought or have buy-order escrow cancelled from
the website/launcher today — other units need the live
inventory/credit balance and stay in game (`@ah`), answered
`409 ah_currency_in_game_only`, never faked. Cancelling a
listing is safe for every unit (only the item returns).

## Discord bridge

Announcements, player @request reports and an opt-in global-chat
relay, in this C# API over Discord webhooks (Allan, 2026-12-27):
same behaviour on every OS, no Node service, no bot token. Only
the global API instance runs it, so nothing is triple-posted by
the realm APIs. The game server calls the internal endpoints;
wiring @request and chat in-game is the follow-up step.

Configuration is environment-only. A webhook URL is a credential:
create one per channel in Discord (channel settings -> Integrations
-> Webhooks), put the URLs straight into the deployment environment
or vault, and never paste them into chat, git or logs.

| Variable | Purpose |
|---|---|
| `FRIHEIM_DISCORD_ANNOUNCE_WEBHOOK_URL` | Announcements channel webhook |
| `FRIHEIM_DISCORD_REQUEST_WEBHOOK_URL` | Staff channel webhook for @request |
| `FRIHEIM_DISCORD_CHAT_WEBHOOK_URL` | Chat relay channel webhook |
| `FRIHEIM_DISCORD_BRIDGE_SECRET` | Bearer secret internal callers present (16+ chars) |
| `FRIHEIM_DISCORD_CHAT_RELAY` | `1` enables chat relay; each message must also carry `optIn: true` |

Fail-closed throughout: no secret or no valid
`https://discord.com/api/webhooks/...` URL means 503 and nothing
is sent; mentions are disabled in every payload and neutralised
in text, so nobody can ping @everyone through the bridge;
@request is limited to one report per character per minute and
chat to ten messages per character per minute.


## Realm status probes (blue/green)

`/api/status` probes the realm's login/char/map TCP ports. The
backends are blue/green generations behind the TLS gateway, so a
hard-coded host goes stale at every flip — that is exactly why all
three realms reported offline on 2027-01-01 while they were up
(Pure still probed `ro-vanilla_server_1`, Swift/Storm the old
compose service name `server`).

Preferred configuration (survives flips, no API restart):

```sh
FRIHEIM_REALM_ID=pure            # pure | swift | storm
FRIHEIM_GW_ROUTES_FILE=/run/friheim/routes.json   # read-only mount
FRIHEIM_GATEWAY_HOST=friheim-gateway              # optional edge probe
# FRIHEIM_GATEWAY_LOGIN_PORT=16901  FRIHEIM_GATEWAY_CHAR_PORT=16902
# FRIHEIM_GATEWAY_MAP_PORT=16903
```

Mount the gateway's routes file read-only into each realm API
(the same file the deploy script atomically replaces; the API only
reads `host`/ports of the active generation and never returns them
to clients). The file is re-read on every uncached status check
(15 s cache), so a flip is reflected without reconfiguring the API.

Fallback without the mount — explicit current backend per realm
(must be updated by hand at the next flip):

| Realm | `FRIHEIM_GAME_HOST` | login | char | map |
|---|---|---:|---:|---:|
| Pure | `friheim-pure-blue` | 6900 | 6121 | 5121 |
| Swift | `friheim-swift-blue` | 26900 | 26121 | 25121 |
| Storm | `friheim-storm-blue` | 36900 | 36121 | 35121 |

When `FRIHEIM_GATEWAY_HOST` is set, a channel only counts as
online when both the backend and the gateway edge answer: a
healthy backend nobody can reach is not online for players.
Invalid host/port configuration fails closed (offline), never
crashes the API and never invents an online state.
