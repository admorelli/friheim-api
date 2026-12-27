# Friheim API — agent guide

ASP.NET Core Minimal APIs (C#), REST/JSON. The intermediate API
between the website and MariaDB/game server.

## Hard boundaries

- **Only this component talks to the database**, with a
  least-privilege user: SELECT-only for status/rankings, narrow
  column grants for account writes (`db/panel-grants.sql`).
  Registration without SSO (Allan, 2026-12-25) is mode-gated
  (`FRIHEIM_REGISTRATION_MODE`): `closed` by default, `local` for
  testers with an honest captcha placeholder (honeypot + rate limit,
  never a fake widget, no mail faked), `public` only with a real
  captcha verified server-side and failing closed without its secret.
- No Node/TypeScript, no public gRPC (Allan, 2026-12-25). C# is the
  maintenance stack here; REST/JSON + OpenAPI is the contract,
  mirrored in `friheim-site/src/lib/types.ts`.
- Never log or return secrets, connection strings or raw DB errors.
  Player counts become `null` on failure — never invented numbers.
- SQL is fixed strings with parameters; no user input in SQL text.
- Discord bridge (`src/DiscordBridge.cs`, Allan 2026-12-27):
  webhooks only, no bot token, no Node. Webhook URLs are
  credentials (environment/vault only, never logged, returned or
  pasted into chat); internal endpoints fail closed without the
  bridge secret; mentions always disabled; chat relay off unless
  explicitly enabled AND the message carries player opt-in.
- CORS only for site origins; rate-limit every public endpoint;
  security headers on every response.
- Auction House (`src/AuctionHouse.cs`, Allan 2026-12-27): same
  per-realm escrow tables as the in-game script, global panel
  session, `?realm=` selects the economy only. Buy/cancel are
  single transactions under row locks; buying requires the
  paying character verified offline (lock + `online = 0`) and
  delivers into Claims, never into a live inventory. Listing,
  buy-order creation, selling into an order and claim
  collection stay in game — do not fake them here, and never
  ship Gravity item/card names (IDs and properties only).
  Multi-unit prices (Allan, 2026-12-27): zeny, barter items,
  episode coins/tokens and other valuables, Blessings, credits
  earned in game; cosmetics a separate segment, never
  pay-to-win. Catalog/filter in `AuctionHouseCore`, rows carry
  `currency`+`segment`, `?currency=` filters. Legacy tables
  without currency columns are zeny. Only zeny buy / zeny
  buy-order cancel are web actions; other units are in-game
  only (`409 ah_currency_in_game_only`), listing cancel is
  safe for every unit.

## Project-wide rules

- Friheim product and repos are English-first; translations are
  generated later from the English source. User-facing strings live
  in `src/Messages.cs`; do not add other locales yet.
- Friheim is free, no pay-to-win; the game server is authoritative.
- Layers: Presentation -> BLL -> DML, dependencies only downwards.
  YAGNI: smallest diff that proves the need, no speculative abstraction.
- No secrets, credentials, `.env` or private keys in git. No Gravity
  game data (GRF/System/BGM/sprites/tables) in any Friheim repo.
- Version locking lives in the umbrella repo `admorelli/friheim`
  (`versions.lock.json`); do not invent local version schemes.
- Small commits in English. AI-assisted work is disclosed as such.
- Do not push unless explicitly asked.
