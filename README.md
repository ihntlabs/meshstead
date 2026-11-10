# Porchlight

Porchlight is an open-source, self-hosted platform for AI agents that serve several people at
once: a cleaner, multi-user alternative to Hermes Agent, written in .NET. People are real — every
turn knows who is speaking from authentication, never from the model — and visibility is enforced
by the system: a conversation can use only what its whole audience may see.

## Build and test

Requirements: .NET SDK 10.0.300+, Node 24 with pnpm, and Docker (for Testcontainers) or a
Postgres you point `PORCHLIGHT_TEST_PG` at.

```bash
dotnet build
dotnet test                 # starts pgvector/pgvector:pg17 via Testcontainers
# or: PORCHLIGHT_TEST_PG="Host=localhost;Port=5432;Database=porchlight_test;Username=postgres;Password=postgres" dotnet test
```

The design lives in `docs/superpowers/specs/2026-11-09-porchlight-design.md`.

## License

MIT — see `LICENSE`.

## Web app

```bash
pnpm -C web install
pnpm -C web dev        # Vite on :5173, proxying /api and /hubs to PORCHLIGHT_API (default http://localhost:5000)
pnpm -C web test       # Vitest
pnpm -C web build      # emits to src/Porchlight.Web/wwwroot
pnpm -C web e2e        # Playwright: builds, starts the host on a fresh Postgres, real passkeys
```

## Deploying (Docker Compose)

Porchlight runs as two containers, `core` and its own `postgres`. Only port 8780 is published; a
reverse proxy (Traefik here) terminates TLS and forwards to it.

```bash
cd deploy
cp .env.example .env        # set POSTGRES_PASSWORD, provider keys, and the proxy's IP
docker compose up -d --build
curl -s http://localhost:8780/health   # → ok
docker compose exec core cat /data/setup-token   # first run only: the setup token
```

Then open the site, enter the setup token, name your circle, and register your passkey.
Passkeys are bound to the hostname (`Porchlight:Passkeys:ServerDomain`), so set it before anyone
registers.

**Upgrades apply database changes at startup** (Identity migrations and the Marten schema). Take a
backup first:

```bash
./deploy/backup.sh                     # pg_dump to /srv/porchlight/backups, keeps 14 days
docker compose -f deploy/compose.yaml up -d --build
```

`backup.sh` also copies each dump off the box when `PORCHLIGHT_BACKUP_OFFBOX` is set to an rsync
destination. Run it nightly from cron. Restore with
`docker compose exec -T postgres pg_restore -U porchlight -d porchlight --clean < file.dump`.

`deploy/traefik-porchlight.yml` is a Traefik file-provider route for the hostname.
