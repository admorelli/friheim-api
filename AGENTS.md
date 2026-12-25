# Friheim API — agent guide

ASP.NET Core Minimal APIs (C#), REST/JSON. The intermediate API
between the website and MariaDB/game server.

## Hard boundaries

- **Only this component talks to the database**, with a
  least-privilege user: SELECT-only for status/rankings. Writes need
  their own strict user, validation, rate limiting and a decision
  from Allan before wiring (registration is contract-only today).
- No Node/TypeScript, no public gRPC (Allan, 2026-12-25). C# is the
  maintenance stack here; REST/JSON + OpenAPI is the contract,
  mirrored in `friheim-site/src/lib/types.ts`.
- Never log or return secrets, connection strings or raw DB errors.
  Player counts become `null` on failure — never invented numbers.
- SQL is fixed strings with parameters; no user input in SQL text.
- CORS only for site origins; rate-limit every public endpoint;
  security headers on every response.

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
