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
  status/rankings. A future register endpoint gets its own strict
  write user, captcha/email verification and rAthena-compatible
  password hashing before it is wired up.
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
| `GET /api/status` | Online (login/char/map TCP probe), players online (read-only DB count when configured), packetver/data pin |
| `GET /api/news` | News/changelog from our own `news.json` |
| `POST /api/register` | Contract only: validates, then `501` — registration is manual in the closed-testers phase |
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
