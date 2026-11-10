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

Porchlight is licensed under the GNU Affero General Public License v3.0 only (`AGPL-3.0-only`); see
`LICENSE`. If you run a modified version as a network service, you must offer its source code to the
users of that service.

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
cp .env.example .env        # set POSTGRES_PASSWORD, PublicUrl, provider keys, and the proxy's IP
docker compose up -d --build
curl -s http://localhost:8780/health   # → ok
docker compose logs core | grep "set up Porchlight"   # first run only: the setup link
```

Then open the setup link from the log (`https://<your host>/setup#token=...`), name your circle, and
register your passkey. The token rides in the link's fragment, so it never reaches a proxy or access
log, and the page removes it from the address bar. To print the link again (from the repo root):

```bash
cd deploy && docker compose exec core dotnet Porchlight.Web.dll setup-link
```

With a generated token (the default) it exits 1 once Porchlight is set up, because the token is gone.
With `Porchlight:SetupToken` configured it always prints the link, set up or not; the link stops working
once setup is done.

`Porchlight:PublicUrl` (env `Porchlight__PublicUrl`) is required: the address people open Porchlight at,
for example `https://porchlight.example.org`. Porchlight will not start without it. Passkeys are bound to its
hostname, so set it before anyone registers. (`Porchlight:Passkeys:ServerDomain` overrides the hostname only.)

**When agents speak in shared rooms.** In a private room the agent answers everything. In a shared
room an agent answers when someone names it (`@carlos` must be answered; a plain "Carlos" may be
passed), then listens in that conversation until someone presses **Send away**, nobody involves it
for an hour, or 15 people-messages go by without it. While listening it stays quiet unless it
has something to say. The timings are settings (env form shown):

```bash
Porchlight__Engagement__IdleMinutes=60      # listening ends after this long without the agent being named or posting
Porchlight__Engagement__DriftMessages=15    # ...or after this many people-messages in a row that don't involve it
Porchlight__Engagement__DebounceSeconds=3   # a burst of messages within this window gets one optional turn
```

**How long a turn may run.** A turn is cancelled after `Porchlight:Turns:TimeoutSeconds` (default
120). Wolverine's own execution timeout for the turn handler is set 30 seconds above it, so it never
cuts a turn short first:

```bash
Porchlight__Turns__TimeoutSeconds=120       # a turn that runs longer than this fails
```

**Running more than one instance.** Porchlight is built and supported as a single instance, and
says so (`DurabilityMode.Solo`). Two things hold anyway, and two do not:

- A turn is safe on any node. It claims its thread under the thread's database lock and checks its
  own record there, so two turns for one thread never run at once and a turn never answers twice,
  however the messages are delivered. A turn whose runner died is closed as interrupted once its
  lease (the turn timeout plus a minute) has run out.
- Order is best effort across nodes. Each node's queue keeps one thread's turns in order, but two
  nodes can each pick up a turn for the same thread; the second waits for the first and then runs,
  so a later message can be answered before an earlier one.
- Even on one node, order is not kept after a crash. A turn left running by a process that died
  holds its thread until its lease runs out; the turns waiting behind it are rescheduled, and when
  the lease ends whichever retries first closes the stale turn and runs. Waiting turns can then be
  answered out of order.
- Scaling out needs Wolverine's `GlobalPartitioned` messaging over a real broker, so each thread's
  turns are ordered across the cluster, and a SignalR backplane (Redis, say), so live updates reach
  people connected to another node.

**Upgrading an install from before `Porchlight:PublicUrl` existed?** Follow "Upgrading an existing
install to this version" below instead of the general steps: the new image will not start (and, with
`restart: unless-stopped`, crash-loops) until `deploy/.env` has the public address.

**Upgrades apply database changes at startup** (Identity migrations and the Marten schema). Take a
backup first:

```bash
./deploy/backup.sh                     # pg_dump to /srv/porchlight/backups, keeps 14 days
docker compose -f deploy/compose.yaml up -d --build
```

`backup.sh` also copies each dump off the box when `PORCHLIGHT_BACKUP_OFFBOX` is set to an rsync
destination. Run it nightly from cron. Restore with
`docker compose exec -T postgres pg_restore -U porchlight -d porchlight --clean < file.dump`.

**Upgrading an existing install to this version.** Once, in this order, from the repo root.

1. Add the public address to `deploy/.env`, before building or starting anything. The app refuses to
   start without it:

   ```env
   Porchlight__PublicUrl=https://<your host>
   ```

   **Its host must be the hostname your existing passkeys were registered under**, or every sign-in
   breaks. Before this version that hostname was `Porchlight__Passkeys__ServerDomain` if you set it, and
   otherwise its old default, `porchlight.homelab.familytimeoverland.org`. If the host people open now
   differs from it, keep the passkeys working by also setting the old one:

   ```env
   Porchlight__Passkeys__ServerDomain=<the hostname passkeys were registered under>
   ```

2. Back up: `./deploy/backup.sh`.

3. Build the new image, and with it rebuild the `TurnRecord` and `MessageRecord` projections once,
   before the new version first starts. `core` is stopped so nothing writes while they are rebuilt;
   each rebuild runs in a one-off container of the new image, which also applies the new schema:

   ```bash
   cd deploy
   docker compose build core
   docker compose stop core
   docker compose run --rm core projections rebuild -p TurnRecord
   docker compose run --rm core projections rebuild -p Porchlight.Rooms.MessageRecordProjection
   docker compose up -d core
   curl -s http://localhost:8780/health   # → ok
   ```

   (`docker compose run --rm core projections list` shows the projection names; `-p` takes one name per
   run. On a store with no events yet a rebuild reports an empty store and does nothing.)

`deploy/traefik-porchlight.yml` is a Traefik file-provider route for the hostname.
