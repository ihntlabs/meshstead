# Meshstead

Formerly Porchlight.

Meshstead is an open-source, self-hosted platform for AI agents that serve several people at
once: a cleaner, multi-user alternative to Hermes Agent, written in .NET. People are real — every
turn knows who is speaking from authentication, never from the model — and visibility is enforced
by the system: a conversation can use only what its whole audience may see.

**Terms.** An *org* is the top level: everyone on one install, with its settings and admins. *Groups* (planned)
will divide an org. *Rooms* are where people and agents talk: private (one person, one agent) or shared.

## Build and test

Requirements: .NET SDK 10.0.300+, Node 24 with pnpm, and Docker (for Testcontainers) or a
Postgres you point `MESHSTEAD_TEST_PG` at.

```bash
dotnet build
dotnet test                 # starts pgvector/pgvector:pg17 via Testcontainers
# or: MESHSTEAD_TEST_PG="Host=localhost;Port=5432;Database=meshstead_test;Username=postgres;Password=postgres" dotnet test
```

How the tests are written, and when a test is a Bobcat specification (Given / When / Then), is in `docs/testing.md`.

`dotnet run -- describe` and `wolverine-diagnostics describe-routing` do not start on this app while a recurring schedule (the jobs
tick) is registered: Wolverine 6.64 runs them in MediatorOnly mode, which refuses one. `codegen write` and `codegen test` still work;
routing is checked by tests on the live runtime (for example `JobRunTests.the_job_messages_run_on_the_jobs_queue`).

The design lives in `docs/superpowers/specs/2026-11-09-porchlight-design.md` (written before the rename).

## License

Meshstead is licensed under the GNU Affero General Public License v3.0 only (`AGPL-3.0-only`); see
`LICENSE`. If you run a modified version as a network service, you must offer its source code to the
users of that service.

## Web app

```bash
pnpm -C web install
pnpm -C web dev        # Vite on :5173, proxying /api and /hubs to MESHSTEAD_API (default http://localhost:5000)
pnpm -C web test       # Vitest
pnpm -C web build      # emits to src/Meshstead.Web/wwwroot
pnpm -C web e2e        # Playwright: builds, starts the host on a fresh Postgres, real passkeys
```

## Deploying (Docker Compose)

Meshstead runs as three containers: `core`, its own `postgres`, and `sandbox`, which runs the agents' workspaces. Only port 8780 is
published (Caddy adds 80 and 443 with `--domain`, below). Something in front of it terminates TLS.

**What you need.** A Linux computer, x86_64, with:

- Docker Engine with Compose v2 (`docker compose version`). Rootful Podman works too: see "Docker or Podman" below.
- git, and what setup runs on the host: `openssl`, `setpriv` (util-linux) and `ss` (iproute2). Debian and Ubuntu have the last three
  already.
- KVM, for the workspace tools: `/dev/kvm`, in a group that is not root's (a distribution's KVM setup does that). Without it
  Meshstead runs and the workspace tools are off: see "No KVM" below.
- HTTPS for the address people open Meshstead at. Passkeys need it everywhere except `http://localhost`: see
  "HTTPS" below.

**Install.** Get the code, then two commands:

```bash
git clone <this repository's URL> meshstead && cd meshstead
sudo deploy/setup.sh        # asks for the public address once, unless you pass --url or --domain
cd deploy && docker compose up -d
```

If your account is not in the `docker` group, put `sudo` before each `docker compose` here and below (setup's summary says which).

Setup builds the images (core, sandbox and what the microVMs boot from). It needs the network and takes about 15 minutes the first
time. Then:

```bash
curl -s http://localhost:8780/health   # → ok
docker compose logs core | grep "set up Meshstead"   # first run only: the setup link
```

Setup takes these flags (the top of `deploy/setup.sh` lists them too):

- `--url https://<address>`: the address people open Meshstead at. Only `http://localhost` may be plain http.
- `--domain <name>`: add Caddy, with a certificate for that name ("HTTPS" below). It also gives the address, as `https://<name>`.
- `--preview-domain <name>`: dedicated single-host domain for live workspace previews through Caddy (requires `--domain`; no wildcard certificate needed).
- `--engine docker|podman`: use that engine instead of the one setup finds.
- `--from <folder>`: take cloud-hypervisor and the kernel from a folder instead of downloading them (`deploy/vm/fetch.sh`'s `--from`).
- `--no-build`: do everything except build the images.

Then open the setup link from the log (`https://<your host>/setup#token=...`), name your organization, circle or team, and
choose how you'll sign in: a passkey, or a name and password. The token rides in the link's fragment, so it never reaches a proxy or access
log, and the page removes it from the address bar. To print the link again (from `deploy/`):

```bash
docker compose exec core dotnet Meshstead.Web.dll setup-link
```

With a generated token (the default) it exits 1 once Meshstead is set up, because the token is gone.
With `Meshstead:SetupToken` configured it always prints the link, set up or not; the link stops working
once setup is done.

**Signing in.** Everyone signs in with a passkey or with a sign-in name and password, and can have both. An admin adds a person in
Settings → People and sends them the invite link; on it they choose either way. Settings → Sign-in adds a password to a passkey, or
changes it. A forgotten password, or a lost passkey, is reset with a new link: People → "New sign-in link". Setting a new password
from it ends the old one at once and signs the person out everywhere else. Five wrong passwords lock that name's password for 15
minutes (a passkey still works), and password tries are limited to 10 a minute per address: behind a proxy, that needs
`Meshstead__Proxy__KnownProxies__0` ("HTTPS" below), or every try shares one limit.

`Meshstead:PublicUrl` (env `Meshstead__PublicUrl`) is required: the address people open Meshstead at,
for example `https://meshstead.example.org`. Meshstead will not start without it. Passkeys are bound to its
hostname, so set it before anyone registers. (`Meshstead:Passkeys:ServerDomain` overrides the hostname only.)

**What setup does.** In order, each step changing only what is not yet as it should be, so it is safe to run again:

1. Checks: root (through sudo), x86_64, the engine and Compose v2, and whether KVM is usable. Every refusal comes before it
   writes anything. One run at a time: a second setup for the same install stops. An install already on microVMs whose `/dev/kvm`
   is missing on this run (a module not loaded after a kernel update, say) stops too, rather than turn its workspaces off.
2. `deploy/.env`: made from `.env.example` when missing, owned by the user who ran sudo, mode 0600 (`deploy/` is mode 0700). A value
   already set is never replaced, except `MESHSTEAD_KVM_GID` when `/dev/kvm`'s group changed. Written when unset: the three secrets
   (`POSTGRES_PASSWORD`, `MESHSTEAD_SANDBOX_TOKEN`, `MESHSTEAD_EGRESS_TOKEN`, each from `openssl rand -hex 32`), the public address,
   `MESHSTEAD_HOST_ADDRESSES` (from `hostname -I`), the sandbox's number (`MESHSTEAD_SANDBOX_UID` and `MESHSTEAD_SANDBOX_GID`,
   10002) and folder (`MESHSTEAD_SANDBOX_DIR`, `/var/lib/meshstead/sandbox`), and `MESHSTEAD_ENGINE`. With KVM it also writes the kvm
   group, the machines' memory and CPUs, and the sandbox service's memory limit. With `--domain` it writes the domain and Caddy's
   address. `COMPOSE_FILE` becomes `compose.yaml`, then `compose.microvm.yaml` where KVM works, then `compose.https.yaml` with a
   domain, then your own entries, in their order.
3. The secrets key: `deploy/keys.sh init` when there is none. It prints the recovery key once, straight to the terminal: keep it in a
   password manager, never beside the backups (see "Connections and the secrets key").
4. The sandbox's folder: made by root and given to the sandbox's number, mode 0700, and its `vm/` tree, made by that number itself.
5. The images: core and sandbox with `docker compose build` and, with KVM, the microVMs' root image (`deploy/vm/build-images.sh`).
6. A summary: what it made, what it left as it was, whether workspaces are microVMs or off and why, and what to run next. If the user
   who ran sudo cannot use the engine's socket without sudo, it says so and names the two ways: join the socket's group (the same as
   giving that user root on this computer), or run `docker compose` with sudo.

Setup never prints a secret, except that recovery key. It changes no user or group and starts or stops no container. The sandbox's
number belongs to no account on a new install (setup refuses root's number, yours, and a default number an account already has), so
the sandbox cannot read `deploy/.env`.

**The public address** (`--url`, or `--domain`). Setup asks for it once, on a terminal, when neither flag gave it and `deploy/.env`
has none. With no terminal it stops and asks for `--url`. It must be `https://<address>` (only `http://localhost` may be plain
http), without a `$` (Compose would read it as a variable). A value already in `deploy/.env` is kept; when a flag implies another (`--url`'s, or `--domain`'s `https://<domain>`), setup
says so in one line, naming the kept value and the flag's, and to change it you edit `deploy/.env`, then run setup again.

**Upgrading.** Back up first (`./deploy/backup.sh`; see "Upgrades apply database changes at startup" below), then, from the
repository:

```bash
git pull
sudo deploy/setup.sh                   # rebuilds every image, the microVMs' root included; leaves .env and the secrets key alone
cd deploy && docker compose up -d
```

Setup stops nothing, so the old version keeps running until `up -d` replaces its containers. Recreating the sandbox ends every
running machine (the workspaces' files stay). Run compose from `deploy/`, or with `--project-directory deploy`: both read
`deploy/.env` and its `COMPOSE_FILE`. `-f deploy/compose.yaml` ignores `COMPOSE_FILE`, so it leaves out the microVM and HTTPS files.

**No KVM.** Where `/dev/kvm` is missing, is not a device, or belongs to root's group, setup goes on without the microVM parts (on an install that already runs microVMs it stops instead: see "What setup does") and says
at the end why workspaces are off. Meshstead runs everything else. The sandbox service starts with no backend, and Admin → Sandbox says:
"No KVM here (/dev/kvm is not given to the sandbox), so workspace tools are off. Meshstead runs everything else." Nothing falls back
to a weaker wall by itself. Run setup again once KVM works. A computer without KVM can opt in to the frozen container backend instead:
see "The container backend (frozen)" under "The sandbox".

**HTTPS.** Passkeys are bound to the address, and browsers allow them only over HTTPS, or on `http://localhost`. Three ways:

- `sudo deploy/setup.sh --domain meshstead.example.org` adds `compose.https.yaml`: Caddy in front of the core, on ports 80 and 443
  (which must be free), with a certificate it gets and renews itself for that name. The name must already point at this computer. Setup
  sets `MESHSTEAD_DOMAIN`, the public address, and `Meshstead__Proxy__KnownProxies__0` (Caddy's fixed address on its own network,
  `MESHSTEAD_HTTPS_PROXY_IP`, 172.30.80.2 unless set; the core has its own, `MESHSTEAD_HTTPS_CORE_IP`, 172.30.80.3), so the core
  trusts the forwarded headers from Caddy alone. It also sets
  `MESHSTEAD_CORE_PUBLISH=127.0.0.1:8780`, so the core's plain-HTTP port answers only on this computer, never beside the HTTPS one
  (`curl localhost:8780/health` and the setup link still work). Passing `--preview-domain preview.example.org` as well adds a dedicated
  single-host live workspace preview site (`MESHSTEAD_PREVIEW_DOMAIN`, `MESHSTEAD_PREVIEW_URL=https://preview.example.org`,
  `MESHSTEAD_CADDYFILE=./Caddyfile.preview`) with its own automatic HTTP-01 certificate and no wildcard DNS setup needed; on `http://localhost`,
  previews automatically use `http://*.preview.localhost:<port>` (`MESHSTEAD_PREVIEW_URL=off` disables them).
- Your own reverse proxy (Traefik, nginx, another host's Caddy): run setup with `--url https://<your address>`, point the proxy at
  port 8780, and set `Meshstead__Proxy__KnownProxies__0` in `deploy/.env` to the address the proxy connects from. Without
  `--domain`, the core is published on port 8780 on every interface, so a proxy on another host reaches it.
- `tailscale serve` on a private network with no public domain: in front of port 8780 it should give HTTPS with the computer's
  Tailscale name, but this route has not been tried. Which address the core should trust for it (`Meshstead__Proxy__KnownProxies__0`) is
  not yet known.

**Docker or Podman.** Docker Engine is the default. Rootful Podman is supported and tested too: setup uses Docker when `docker info`
answers, otherwise rootful Podman when its socket does, and `--engine podman` chooses it (the engine is kept in `MESHSTEAD_ENGINE`).
For Podman, as root:

- Enable its socket: `sudo systemctl enable --now podman.socket`.
- Have `/var/run/docker.sock` answer. The `podman-docker` package links it to Podman's socket. Compose reaches Podman through it, so
  setup writes no `DOCKER_HOST`.
- Have Compose v2 (`docker compose version`) working against that socket.
- Enable `podman-restart.service` (`sudo systemctl enable podman-restart.service`), so the containers come back after a reboot. Docker does that itself; setup
  says to enable this one and does not do it.

Rootless Podman is not supported yet. It has three known blockers: the sandbox's user number is remapped through the installing
user's subuid range, so the data folder's owner on the host would have to be computed and is not 10002; the kvm group reaches the
container only with crun and `--group-add keep-groups`; and `podman-compose` is not Compose v2.

**The connector floor: `MESHSTEAD_HOST_ADDRESSES`.** What an agent's `web_fetch` can reach is limited by a floor that
nothing switches off: loopback, link-local and the cloud metadata addresses are always refused. Compose also refuses the
networks the core itself sits on (`Meshstead__Egress__FloorFromInterfaces`, which compose sets to `true`) and the machine's own
addresses, which come from `MESHSTEAD_HOST_ADDRESSES` in `deploy/.env`. Setup writes it from `hostname -I`: every address it
prints that the core accepts (below), the Docker bridges' included, separated by commas, not spaces, for example
`MESHSTEAD_HOST_ADDRESSES=192.168.1.20,fd12:3456::20`, and it names any it left out (a link-local `fe80…` or a site-local `fec0…`,
which QEMU's user network gives out). Set by hand, list the same: every IPv4 address and every IPv6 one the core accepts. The floor's own subnets cover only the core's own compose networks,
so the setting has to name every address of the machine. Each entry is
one address, as `hostname -I` prints it: an IPv4 address with no leading zeros, or an IPv6 address that is reached from
outside (a unique-local `fd…` or a global one). An IPv4-mapped `::ffff:192.168.1.20` is read as `192.168.1.20`. The core refuses to start,
and says which entry, when an entry is not an address, is an IPv4 address in another spelling, or is an IPv6 address that is
never connected to anyway: `::1`, a link-local `fe80…`, one with a zone (`%eth0`), or a form that carries an IPv4 address
(`::192.168.1.20`). Leave such entries out. An empty or unset value is accepted, and then **the machine's own addresses are
not refused by name**: the private ranges are still refused for hosts no admin has listed, but a listed host that resolves to
one of the machine's own addresses is reached, and on a machine with a public address any site that resolves to it is. Set it
on every install, and again if the machine's addresses change; compose reads it when the container is made
(`docker compose up -d core`). Under compose, set `MESHSTEAD_HOST_ADDRESSES`: a `Meshstead__Egress__HostAddresses` line in
`deploy/.env` is overridden by compose's own `environment:` value and has no effect. Running the core outside compose (bare
metal), leave `FloorFromInterfaces` off, which is its default: the core's interfaces there include the LAN, and the whole LAN
would count as the core's own network. There the key is read directly, so set `Meshstead__Egress__HostAddresses` to the same
list instead.

**When agents speak in shared rooms.** In a private room the agent answers everything. In a shared
room an agent answers when someone names it (`@carlos` must be answered; a plain "Carlos" may be
passed), then listens in that conversation until someone presses **Send away** (naming it again brings it back for new messages), nobody involves it
for an hour, or 15 people-messages go by without it. While listening it stays quiet unless it
has something to say. In a room with several agents, each is told its own role and who the others
are (name, id, the role an admin gave each, and their tools; never a persona) and, when it may pass,
what the others already did with the message, so it can leave a question to the agent it fits.
If you are the only person in a shared room, a message that names nobody is for the agents: each gets a turn and starts listening (not one you sent away; name it to bring it back)
(a lone agent must answer; with several, they settle who does, so "Hey guys" is answered by each and a question for
one role by the agent it fits). With several agents each of those turns is a listening turn with its full tools, so more
than one may act on the same message: name one with `@` when only one should. Agents' own messages never start another agent's turn: name an agent with @ to bring it in.

An agent someone has named keeps working with the group, not only answering it:
- An untagged follow-up from anyone gets the agent its full tools, and its approval cards go to whoever wrote that message.
  The old "mention me with @ to change things" refusal is gone. The agent is told to stay quiet unless a message is
  for it (and, when the last messages were between people, that they may be talking to each other), but that is
  guidance to a model, not a guarantee: naming an agent with `@` is how you make sure it acts.
- **"Always allow" rules apply only when you name the agent with `@`.** A bare name, or no name, gets a card (except in a
  private room, or when you are the only person there and one agent answers: those are named turns). "Always allow"
  pressed on such a card makes a rule that only `@`-named turns use.
- **Send away** (on the listening chip, on the agent's working bubble, or on its approval card) stops work that an untagged
  or bare-name message started, at its next step, and withdraws its cards. Naming the agent afterwards brings it back for
  new messages, not for the job you sent it away from: that job still stops. A job you named the agent for with `@` finishes; Send away
  only ends its listening. Work it already did shows in the undo card. A command already running is not killed.
  Sending away an agent that is not listening keeps it out of a lone person's untagged messages until someone names it again;
  it does nothing in a private room.
- Once a listening agent has a message to work on, later messages from other people are not shown to that job (use Send
  away to stop it); later words from the person it is working for are. This holds from the message on, so a listener is not
  told when someone else has since answered it ("Carlos, when's pickup?", then "Amanda, it's at 3": Carlos does not see the
  answer), and may reply anyway.
- A listening agent that works and then has nothing to say stays quiet, as long as it has tool steps left, and its undo card
  shows what changed. One that uses all its tool steps without answering, even by choosing to stay quiet, fails visibly ("couldn't answer just now") instead of passing silently. Any
  failure of a listening agent's turn, this one included, is now shown to everyone who sees its bubble (unless the agent was
  sent away: then it ends silently); before, only admins were told. If its listening lapses while it works, it finishes and posts its reply.
- **Alone in a shared room with one agent**, an untagged message is a direct request: it works as a named turn, Send away
  does not stop it, and "always allow" rules apply.
- After 60 minutes idle, or 15 people's messages that don't involve it, an agent stops listening, but a job it has started
  finishes.

The timings are settings (env form shown):

```bash
Meshstead__Engagement__IdleMinutes=60      # listening ends after this long without the agent being named or posting
Meshstead__Engagement__DriftMessages=15    # ...or after this many people-messages in a row that don't involve it
Meshstead__Engagement__DebounceSeconds=3   # a burst of messages within this window gets one optional turn
```

**How long a model may take.** Each model call a turn makes (one per step, and one per summary) is
cancelled after `Meshstead:Turns:TimeoutSeconds` (default 120), and the turn fails with a `timeout:`
reason. The limit is per call, not per turn: a turn with several tool steps may run for longer in all.
Wolverine's own execution timeout for the step handler is set 30 seconds above it, so it never cuts a
call short first; if it does fire, the step is not retried: its message goes to the error queue, nothing is
written, and the turn is closed as interrupted when its lease runs out. The value
must be at least 91: an ordinary tool call may start up to 60 seconds after the step that asked for it
and run for 90, and it has to end inside the turn's lease (the timeout plus a minute). Meshstead will not
start with a smaller one. A long call (a command, up to the agent's command time plus 30 seconds) needs
no room here: the step that sends it records when it must end, and the lease runs at least that long.

```bash
Meshstead__Turns__TimeoutSeconds=120       # one model call that takes longer than this fails the turn
```

**A database blip does not fail a turn.** A dropped connection, a timed-out command or a deadlock before a step
calls the model runs the whole step again (after a quarter of a second, a second, then 5 and 30 seconds); a step
still failing after those four retries goes to the error queue, and the turn is closed as interrupted when its lease
runs out. Once the model has answered, only the save is tried again (for a little over seven seconds), so a reply is
never paid for twice; a save still failing after that fails the turn ("could not save the reply"). A failure a step
does not handle itself and that is not a blip (a broken constraint, a bug) is not retried: like a timed-out step, it
goes to the error queue at once, and the turn is closed as interrupted when its lease runs out. Wolverine logs every
failed attempt of a message as a warning, whether or not it is retried, and a message that reaches the error queue
as an error.

**Tools, approvals, model keys and long conversations.**

- *Tools.* An agent uses only the tools ticked for it in Admin → Agents. The first ones are
  `current_time`, `web_fetch`, `list_read`, `list_add`, `list_done` and `list_clear`. `web_fetch`
  refuses addresses on your own network unless the host is listed in
  `Meshstead__Tools__WebFetch__AllowHosts__0`.
- *Approvals.* A tool that can't be undone, or that changes something other people can see from a
  private conversation, waits for an approval in the app. Who may give it follows what the action
  acts on. Your own things: only you; an admin can decline for you but never approve. A room's
  things: whoever asked, or an admin who is in that room. Nobody sees an approval they couldn't
  otherwise see, and when an admin decides for you, you are told. Saying “yes” in chat approves
  nothing. An approval nobody gives expires after `Meshstead__Approvals__ExpireHours` (default 24).
- *Model keys.* Admin → Model keys stores a provider's address and key in the database, encrypted
  with the keys in the data volume. A stored key must be at least 8 characters. A key is never shown
  again; only its last four characters are. A local server that needs no key (llama.cpp's
  `llama-server` started without `--api-key`, or Ollama) ignores the key it is sent, so enter any
  placeholder of 8 or more characters, such as `no-key-needed`.
  A provider set in configuration (`Meshstead__Providers__<name>__...`) wins and can't be edited in
  the app. `backup.sh` saves the data volume's key ring (`/data/keys`) beside each database dump;
  without it, stored keys cannot be read after a restore and must be entered again.
- *Long conversations.* When a conversation nears 75% of the model's context window, the older part
  is replaced by a summary. Meshstead uses the window the provider reports for the model, and
  lowers it if the provider later says the real limit is smaller. Set it per agent (Admin → Agents) to
  override what the provider reports; a smaller limit the provider states when it refuses a prompt still
  wins over the setting until a restart. If the provider reports nothing, Meshstead assumes 32,000 tokens. A summary is only ever used for the people it was written for.
- *Usage.* Admin → Usage shows the tokens each agent used per day.

```bash
Meshstead__Turns__MaxSteps=60              # tool steps one message may take
Meshstead__Approvals__ExpireHours=24       # an approval nobody gives is declined after this
Meshstead__Compaction__Threshold=0.75      # summarize at this share of the context window
Meshstead__Compaction__AssumedWindow=32000 # used when neither the agent nor the provider gives a window
```

**Running more than one instance.** Meshstead is built and supported as a single instance, and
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

**Upgrading an install from before `Meshstead:PublicUrl` existed?** Follow "Upgrading an install
from before the public address" below instead of the general steps: the new image will not start
(and, with `restart: unless-stopped`, crash-loops) until `deploy/.env` has the public address. Do steps 1
and 2 of "Upgrading an existing install to this version" before it: without the sandbox settings, no
`docker compose` command runs, `backup.sh` included.

**Upgrades apply database changes at startup** (Identity migrations and the Marten schema). Take a
backup first:

```bash
./deploy/backup.sh                     # pg_dump and the key ring to backups/ in the checkout, keeps MESHSTEAD_BACKUP_DAYS days (14 unless set)
sudo deploy/setup.sh                   # then the upgrade, as in "Upgrading" above
docker compose --project-directory deploy up -d
```

`backup.sh` writes three files a day: `meshstead-<date>.dump` (the database),
`meshstead-keys-<date>.tar.gz` (the Data Protection key ring from the data volume, which encrypts
stored model keys and sign-in cookies; it is readable only by the backup's owner; it is **not** the secrets key of
connections, which no backup holds: see "Connections and the secrets key" below), and
`meshstead-artifacts-<date>.tar.gz` (the shared files, which live in the data volume at `/data/artifacts`). It
writes to `MESHSTEAD_BACKUP_DIR` if set, and also copies all three off the box when `MESHSTEAD_BACKUP_OFFBOX`
is set to an rsync destination: set it in `deploy/.env`, which both the app and `backup.sh` read (the app uses it
to say, in the delete dialogs, that copies you keep elsewhere are yours to remove). Backups are kept
`MESHSTEAD_BACKUP_DAYS` days (14 unless set; a whole number from 1 to 365): deleted chats
and rooms leave the backups within `MESHSTEAD_BACKUP_DAYS` days, and off-box copies are the operator's to
remove; dead letters expire on the same number. The app and `backup.sh` read it from `deploy/.env` (the
environment wins when `backup.sh` finds it set there); `backup-workspaces.sh` runs as another user who cannot read that file, so
set the same value in its crontab line when it isn't 14. Both scripts keep the last N nightly sets and delete
older ones. The scripts' retention is tested by `bash tests/deploy/backup_retention_test.sh`. Run it nightly from cron. It asks the postgres container
for its database and user, so it works under whatever names the install uses. Keep the files of one date together:
the key ring is a secret, as the database is. Restore them, while the app is stopped: the dump, the
key ring, and the shared files by unpacking the artifacts archive into `/data`:

```bash
cd deploy
docker compose stop core
sudo ./keys.sh restore                 # on a new machine only: paste the recovery key, then Enter (see below)
docker compose exec -T postgres sh -c 'pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --clean' < file.dump
docker compose run --rm --no-deps -T --entrypoint tar core -C /data -xzf - < meshstead-keys-<date>.tar.gz
docker compose run --rm --no-deps -T --entrypoint tar core -C /data -xzf - < meshstead-artifacts-<date>.tar.gz
docker compose start core
```

Restoring a backup brings back chats and rooms deleted after it was taken.

**Connections and the secrets key.** When a person connects a service, the token they give is stored encrypted: each
token under a data key of its own, and every data key under the secrets key, 32 random bytes in `/etc/meshstead/keys/kek`
on the host. The key is outside the data volume and outside every backup, so a backup on its own holds no usable token;
core reads it, read-only, at `/run/meshstead-keys`. `sudo deploy/setup.sh` makes it when there is none and prints its recovery
key, once, straight to the terminal. To make it by hand, once, as root, from the repo root (restart core if it was already running):

```bash
sudo deploy/keys.sh init               # makes the key and prints its recovery key, once
docker compose --project-directory deploy restart core
docker compose --project-directory deploy exec core test -r /run/meshstead-keys/kek && echo readable
```

Keep the printed recovery key (14 groups of four characters; the last group checks the other 13) in a password manager,
never beside the backups: the key and a backup together open every token. `keys.sh init` refuses when a key is already
there. On a new machine, or after the folder is lost, `sudo deploy/keys.sh restore` reads the recovery key from stdin
(paste it, then Enter; it is not shown, and it is never given as an argument), refuses one with a typo, and writes the
same key back; `--replace` puts it in place of a key that is there and keeps that one as `kek.replaced`. Without the key,
stored connections can't be read, and people connect them again. Core reads the key once at start, so restart it after
either command. It uses the key only when the file is exactly 32 bytes, readable by its owner only, and not under the
data folder; otherwise core starts with connections off and logs one warning that says why. The folder and the uid core
runs as are `MESHSTEAD_KEY_DIR` (an absolute path; default `/etc/meshstead/keys`) and `MESHSTEAD_CORE_UID` (default 1654, the image's
`app` user), from the environment or `deploy/.env`. So there are two sets of keys: the Data Protection key ring in the
data volume (`/data/keys`: sign-ins and model keys), which `backup.sh` saves as `meshstead-keys-<date>.tar.gz`, and the
secrets key, which nothing backs up. The script is tested by `bash tests/deploy/keys_test.sh`.

How much an agent may share is set, with defaults, by `Meshstead:Artifacts:MaxFileBytes` (26,214,400 bytes, 25 MB,
per file), `Meshstead:Artifacts:MaxFilesPerTurn` (10 files per turn) and `Meshstead:Artifacts:MaxThreadBytes`
(524,288,000 bytes, 500 MB, per chat).

**Workspace backups (microVMs).** They are done by the sandbox service itself; nothing to install. Every night at
`MESHSTEAD_WORKSPACE_BACKUP_HOUR`:30 (default 03:30, the host's local time, read from its `/etc/localtime`: a host without
that file does not start the sandbox, so link it to your zone first) it copies each person's and each room's workspace
disk, one at a time, the way an undo point is taken: a machine that is awake at that hour has `/workspace` frozen for its copy
(up to `MESHSTEAD_WORKSPACE_BACKUP_SECONDS`, default 600 s; its agent's writes wait meanwhile), a sleeping one is copied as it
is. Each copy is compressed with zstd into `$MESHSTEAD_SANDBOX_DIR/vm/backups/YYYY-MM-DD/<id16>.img.zst`, beside a
`manifest.json` that lists each workspace by its key (never a chat's title or a person's name). A workspace whose disk has not
changed since the night before costs nothing (a hard link to that night's file). `MESHSTEAD_BACKUP_DAYS` nights are kept
(14 unless set), but never a workspace's last copy, however old. A copy is skipped when it would leave less than 5 GB free.
While a machine's copy is being taken (seconds to a few minutes at 03:30), a stop, delete or undo of that one workspace can be
refused with "try again". Admin → Sandbox shows the last night and warns when one failed, skipped a workspace, or none has
finished for 36 hours. The copies stay on this machine: sending them elsewhere (rsync of that folder, as root or as the sandbox's number)
is for whoever runs the install to set up. They cover `/workspace` only, like an undo, not what was installed around it.

To restore one workspace from a night:

1. Find its key in that night's `manifest.json`: a person's own workspace with an agent is `p-<person id>-<agent id>`, a room's
   `r-<room id>` (ids as 32 hex digits without dashes; they are in the app's URLs). The entry's `id16` is the file's name.
2. Stop the sandbox: `docker compose stop sandbox`, from `deploy/`.
3. As the sandbox's number, with zstd on the host (`sudo apt install zstd`), decompress next to the workspace and move it over. The
   number has no account, so run each command with `sudo setpriv --reuid=<uid> --regid=<gid> --clear-groups` (the values of
   `MESHSTEAD_SANDBOX_UID` and `MESHSTEAD_SANDBOX_GID` in `deploy/.env`; 10002 on a new install):

   ```bash
   uid=10002 gid=10002                  # MESHSTEAD_SANDBOX_UID and MESHSTEAD_SANDBOX_GID
   vm=/var/lib/meshstead/sandbox/vm     # $MESHSTEAD_SANDBOX_DIR/vm
   disk=$vm/k/<id16>/disks
   as_sandbox() { sudo setpriv --reuid=$uid --regid=$gid --clear-groups "$@"; }
   as_sandbox rm -f $disk/workspace.img.restore
   as_sandbox zstd -d --sparse -o $disk/workspace.img.restore $vm/backups/<night>/<id16>.img.zst \
     && as_sandbox sync $disk/workspace.img.restore \
     && as_sandbox mv $disk/workspace.img.restore $disk/workspace.img \
     || { echo "restore failed: workspace.img is unchanged"; as_sandbox rm -f $disk/workspace.img.restore; }
   ```

   The move happens only after a whole, synced decompression, and a leftover from an earlier try is removed first. Never
   decompress straight onto `workspace.img`: an undo's redo point can share that file until the next undo. Check first that the
   archive is there: an old night keeps only the archives that were a workspace's newest when it was pruned.
4. Start the sandbox: `docker compose up -d sandbox`, from `deploy/`. The workspace's undo points
   are then newer than its files; undoing one brings back that point, not tonight's.

**Workspaces with the container backend** (frozen: see "The container backend (frozen)" below) are backed up by a second script,
which the sandbox user's own crontab runs from an installed copy — that user cannot read `deploy/`. Once, and again after an upgrade that changes the script:

```bash
sudo install -o meshstead-sandbox -g meshstead-sandbox -m 700 deploy/backup-workspaces.sh \
  ~meshstead-sandbox/backup-workspaces.sh
```

Then edit that user's crontab with `sudo crontab -u meshstead-sandbox -e` (the user has `nologin`) and point the
line at the copy: `30 3 * * *  ~/backup-workspaces.sh >> ~/backup.log 2>&1`. Undo copies are not backed up, and
neither is a person's machine around `/workspace` (what was installed in it): backups, like an undo, cover `/workspace` only.

**Upgrading an install from before the simple install.** That version replaced the host account, the host's rootless Podman,
the cgroup delegation, the boot unit and `deploy/vm/setup.sh` with `sudo deploy/setup.sh`. Once, in this order, from the repo root:

1. Back up: `./deploy/backup.sh`.
2. Pull the new code and run `sudo deploy/setup.sh`. It keeps every value already in `deploy/.env`: the tokens, the sandbox's number
   (`MESHSTEAD_SANDBOX_UID`, `MESHSTEAD_SANDBOX_GID`), the public address. `MESHSTEAD_EGRESS_DIR` is now `MESHSTEAD_SANDBOX_DIR`:
   when the new name is not set, setup writes it with the old folder, which stays where it is (workspaces and backups do not move), and
   leaves the old line, which nothing reads. It makes `COMPOSE_FILE` as above, so a microVM install keeps `compose.microvm.yaml`.
   **An install that runs the container backend must read the next paragraph before this step.**
3. `cd deploy && docker compose up -d`.
4. Under microVMs the boot unit (`meshstead-sandbox-up.service`) is no longer needed: Docker restarts the sandbox itself, and a
   failed check makes it exit and retry. Disable and remove it, once you have seen the new layout work. The `meshstead-sandbox`
   account and its Podman are unused under microVMs; remove them when you like. An install on the container backend keeps its
   account, its Podman and its boot unit ("The container backend (frozen)").

**An install that runs the container backend.** The default `compose.yaml` no longer mounts Podman's socket, so the container
backend is now an opt-in file, `compose.containers.yaml`. To stay on containers, add it to `COMPOSE_FILE` in `deploy/.env`
(`COMPOSE_FILE=compose.yaml:compose.containers.yaml`). It needs `MESHSTEAD_SANDBOX_UID`, `MESHSTEAD_SANDBOX_GID` and
`MESHSTEAD_PODMAN_DIR`, which an install of that kind already has. Build the image as before, with `deploy/containers/build-runtime.sh`.
On a computer without KVM you may run `sudo deploy/setup.sh` as well: it keeps that file in `COMPOSE_FILE`. On a computer with KVM
setup refuses a `COMPOSE_FILE` that names it, before it writes anything, because it would add `compose.microvm.yaml` beside it and the
two cannot be used together. So there, do not run setup: run compose yourself, and set `MESHSTEAD_SANDBOX_DIR` in `deploy/.env` to
your old `MESHSTEAD_EGRESS_DIR` folder, since only setup copies the old name across and compose reads only the new one (without it the
sandbox looks for `/var/lib/meshstead/sandbox` and fails to start). An old container install on a computer with KVM that runs
`sudo deploy/setup.sh` without adding the file is moved to microVMs instead: its container workspaces do not come along (they are not
migrated), and new workspaces are microVMs.

The notes below are older. They name the old layout: `deploy/build-runtime.sh` is now `deploy/containers/build-runtime.sh` (frozen,
container backend only; `sudo deploy/setup.sh` rebuilds everything for microVMs), `MESHSTEAD_EGRESS_DIR` is now
`MESHSTEAD_SANDBOX_DIR`, and `deploy/vm/setup.sh` is now a stub that runs `deploy/setup.sh`.

**Upgrading to the version where shared rooms have sudo.** Rebuild the images (`sudo deploy/setup.sh`; on the container backend, `deploy/containers/build-runtime.sh`), then deploy the core and the sandbox. Every workspace's machine, a person's too, is replaced once at its
next command: what was installed outside `/workspace` goes, `/workspace` stays. With microVMs a shared room's machine then has sudo,
as a person's does (see "sudo" below for what that means). To turn it off for the installation, put
`MESHSTEAD_SANDBOX_ROOM_ROOT=false` in `deploy/.env` and recreate the sandbox container (`docker compose up -d sandbox`; a restart keeps
the old value): each room's machine is then replaced by one with no sudo. A room's container never has sudo.

**Upgrading to the version with `gh` in the workspace.** Rebuild the images with
`sudo deploy/setup.sh` (on the container backend, `deploy/containers/build-runtime.sh`); then start the core and the sandbox together (`docker compose up -d` with both): they speak protocol 7, and a
core of 7 refuses a connected person's command on an older sandbox rather than run it without the connection. A GitHub connection made
before this keeps working for Git and for `gh`'s API calls; connect it again for release uploads and for the commit identity. Going back
to an older version, a connection made or made again on this one can't be read until it is connected again.

**Upgrading to the version where a room's machine is kept.** It ships with the version below it, where the system belongs to
root: follow that note's steps. This change on its own replaces no machine; the runtime image rebuild those steps ask for replaces
every machine once, at its next command (what was installed outside `/workspace`, nested container images included, is gone;
`/workspace` stays). A shared room's machine now sleeps and wakes like a person's, with what was left in it; a restart of the
sandbox service and an undo keep it too; archiving a room removes its machine, and deleting it removes the machine and its
files. The core now sends the room's container flag with every request for a room's workspace: on when any agent of the room has
the containers box ticked. With an older sandbox, rooms keep the old rule. **Untick every agent that is in a shared room before
downgrading the core below this version:** an older core sends no flag for a room, so a room's machine with containers would
keep them. Before deploying, check whether any agent with the box ticked is in a shared room: those rooms become machines with
containers at their next command. Rooms now keep their machines' layers on disk: watch the disk warning (Admin → Sandbox).

**Upgrading to the version where the system belongs to root.** Deploy the sandbox with the core (`docker compose up -d
--build`) first, then rebuild the runtime image (`sudo deploy/setup.sh`; on the container backend, step 4 of "The container backend (frozen)"), then run `docker compose restart sandbox`. The new
image no longer lets the agent change `/usr/local/bin` or Python's system package folder: every system path in it belongs to
root, and it says so with the label `meshstead.system-paths=root`. The sandbox gives those two folders to the agent each time it
starts a person's own workspace, so `pip install` there still works as typed. On the new image a shared room's workspace gets
a writable root whose system belongs to root (see "The workspace"); until the image is rebuilt, rooms keep their read-only
root. The rebuild replaces every person's machine once, at its next command (its image id changed), and every room's
machine at its next command: files in `/workspace` stay; what was installed outside it (pip packages, apt packages not in the
package list, a machine's nested container images) is gone and must be installed again. If you rebuild the image before updating the sandbox, `pip install` in a
person's own workspace fails with "Permission denied" until the sandbox is updated; `sudo pip install` still works, but the
agent then needs `sudo` to upgrade what it installed that way.

**Upgrading to the version where a person's machine sleeps.** Nothing to do. A person's own workspace machine is now
stopped when idle, and started again at its next command with what was installed in it, instead of being removed; a
restart of the sandbox service and an undo keep it too. `Sandbox:KeepStopped=false` brings back the old behaviour, but
the agent's prompt still says the machine is kept (it assumes the default). Optionally set `MESHSTEAD_SANDBOX_MEMORY_MB` in
`deploy/.env` (see "Memory" below). Compose now sets `Sandbox:MemoryMb` from `MESHSTEAD_SANDBOX_MACHINE_MB` (2048 when unset),
which overrides a `MemoryMb` set in a mounted appsettings file: if you changed it there, set the variable instead. A
rebuild of the runtime image that changes its id (any change to its files, or a `--no-cache` or `--pull` build) replaces
every person's machine at its next command, and then only `/workspace` is kept.

**Upgrading to the version where an agent's container flag reaches the sandbox.** Nothing to do, and nothing changes for
anyone: no agent can have containers inside its machine until the checkbox that turns them on exists, and no machine is
replaced by this upgrade. The core now sends the agent's setting with every request for a person's workspace (the
`Meshstead-Machine` header; the sandbox API is protocol 3), and each machine the sandbox makes from now on carries it as a
label, `meshstead.machine`; a machine made before has no label, which counts as off. Update the core and the sandbox
together. If they are not, nothing breaks: a sandbox that gets no header from an older core leaves machines as they are and
makes new ones with the setting off, and an older sandbox ignores the header, which a newer core sends anyway. A core that
cannot read an agent's settings sends nothing and fails the request with `The agent's settings could not be read; nothing
was run.`

**Upgrading to the version with the containers checkbox.** Nothing to do, and nothing changes until an admin ticks an agent's
box: every agent has it off, and no machine is replaced by this upgrade. To be able to tick it, the runtime image must be
one built from this version's `deploy/sandbox-runtime.Dockerfile` (it carries the label `meshstead.containers=1`); an older
one is refused with a sentence that says so. See "Containers in an agent's machine" below.

**Upgrading to the version with workspace network sockets.** Compose now refuses to start, and names the missing one,
until `deploy/.env` has `MESHSTEAD_EGRESS_TOKEN` and `MESHSTEAD_EGRESS_DIR`, and the folder exists. Before the deploy,
from the repo root (the commands write the token without printing it; run them as the account that owns `deploy/.env`). The
third line ends the file's last line first, if it has no line end, so the new keys never join it:

```bash
sudo -u meshstead-sandbox install -d -m 0700 /home/meshstead-sandbox/.local/share/meshstead/egress
sudo -u meshstead-sandbox stat -c '%U %a' /home/meshstead-sandbox/.local/share/meshstead/egress   # meshstead-sandbox 700
[ -z "$(tail -c1 deploy/.env)" ] || echo >> deploy/.env
printf 'MESHSTEAD_EGRESS_TOKEN=%s\n' "$(openssl rand -hex 32)" >> deploy/.env
printf 'MESHSTEAD_EGRESS_DIR=%s\n' /home/meshstead-sandbox/.local/share/meshstead/egress >> deploy/.env
stat -c %a deploy/.env                                    # must print 600; if not: chmod 600 deploy/.env
docker compose --project-directory deploy config -q && echo ok
```

Then deploy as usual (`docker compose up -d --build`). Nothing is opened by this alone: no workspace mounts its socket
until the version after it. To roll back, the folder and the two keys can stay: an older version ignores them.

**Upgrading to the version where workspaces have network.** A person's and a room's workspace container now runs the
image's network forwarder and mounts its own socket's folder, so **rebuild the runtime image first** (`sudo deploy/setup.sh`; on the container backend, step 4 of "The container backend (frozen)", as the
sandbox user), then deploy. Until the image is rebuilt, the admin Sandbox page says the image has no
network forwarder, and every command in those workspaces fails. Every workspace container is replaced once, at its next command
(files in `/workspace` stay; what `sudo` changed outside it does not). After any later rebuild of the runtime image, restart
the sandbox service (`docker compose restart sandbox`): the seal compares the image by name only, so without a restart a
busy workspace's container can keep the old image indefinitely. Set `MESHSTEAD_HOST_ADDRESSES` first if the machine
has a public address (see "The connector floor" above): workspaces reach the internet through the same floor.

**Upgrading to the version where shared rooms have network.** After this update, a shared room's commands reach the internet
whenever Workspace network is on (Admin → Sandbox), as a private chat's do: the one switch governs both, and it is on unless an
admin turned it off. Nothing is asked of you at the deploy, and no room is told. At that version a room's workspace still had no `sudo` and a
read-only system. An agent in a shared room that reads a hostile page can be made to send the room's messages and files, other
people's words included, to any site. If that is not what you want for your org, turn Workspace network off before you deploy.

**Upgrading to the version that shares any workspace file.** Deploy the sandbox with the core (`docker compose up -d
--build`): `share_file` now takes any path inside the workspace, and the sandbox's export route reads its path from the
workspace's root, no longer from `outputs/`. A core and a sandbox of different versions share no file or the wrong one, always
from the same workspace. No other step is needed.

**Upgrading to the version without guests.** Guests are gone. An org has admins and members. No rebuild is needed.

**Upgrading to the version where pip requires a venv in a shared room.** In a shared room's workspace (and a scheduled check's
scratch one), whose system is read-only, pip now stops outside a venv instead of letting `pip install --user` report a success
that cannot be imported. Deploy as usual (`docker compose up -d --build`); like every sandbox restart it replaces every workspace
container (files in `/workspace` stay). A person's own workspace is unchanged. No rebuild of the runtime image is needed.

**Upgrading to the version with chat and room lifecycle.** This version lets people delete a chat or a room, download
what is in it first, and leave a room. Once, from the repo root, in this order:

1. **Reinstall the workspace backup script**: `~meshstead-sandbox/backup-workspaces.sh` changed in this release
   (see "Workspaces are backed up by a second script" above for the `install` command). A stale copy keeps 14 days
   whatever you set and ignores `MESHSTEAD_BACKUP_DAYS`, so deleted workspaces would stay in your backups longer than
   the delete dialog says.
2. **Set `MESHSTEAD_BACKUP_DAYS`** if it is not 14: in `deploy/.env` (the app and `deploy/backup.sh` read it there;
   `backup.sh` takes it from there when it isn't in cron's environment) and in the sandbox user's crontab line for
   `backup-workspaces.sh`, which cannot read `deploy/.env`: `30 3 * * *  MESHSTEAD_BACKUP_DAYS=<n> ~/backup-workspaces.sh >> ~/backup.log 2>&1`.
   It must be a whole number from 1 to 365; the app refuses to start on anything else.
3. **If you copy backups off the box, set `MESHSTEAD_BACKUP_OFFBOX` in `deploy/.env`** (an rsync destination), not
   only in cron's environment: the app reads it there to add "Copies you keep elsewhere are yours to remove." to the
   delete dialogs. Without it the dialogs claim the data is out of backups within N days while your copies keep it. Compose reads `deploy/.env` when it creates the container, so do this before the deploy in the next item (or finish it with `docker compose --project-directory deploy up -d core`).
4. **Deploy the sandbox with the core, or before it** (the sandbox protocol is now 2). Against an older sandbox,
   deleting a chat or room cannot remove its workspace: the removal is retried for a day and then goes to the error
   queue (each failed try is logged as a warning, and only the last, as it goes to the error queue, as an error), and the delete dialogs' workspace sizes and the zip download show as unavailable. Once the sandbox is updated,
   deleting the chat or room again starts its erase again (at most once every 24 h 11 min, the length of its retries).

No new volume or database step is needed: the new document types and the chat-closing event are created or read at
startup, and a chat or room deleted now erases itself in the background and then answers as finished.

**Upgrading to the version with shared files.** Deploy the sandbox with the core, or before it: a sandbox older
than the core answers `share_file` with "The sandbox is older than the core: update it to share files." Give an
agent `share_file` in its tools to use it. Nothing else is needed: no new volume, no new setting.

**Upgrading an existing install to this version.** This version adds the sandbox: workspaces where an agent
runs commands and keeps files, with undo. Once, in this order, from the repo root.

**Coming from an older version, do steps 1 and 2 here first, whatever else you follow.** Today `deploy/compose.yaml`
refuses to run without `MESHSTEAD_SANDBOX_TOKEN`, `MESHSTEAD_EGRESS_TOKEN` and `POSTGRES_PASSWORD` (the sandbox's number and
folder have defaults), and every older note below runs `docker compose` (through `backup.sh` or directly). So: steps 1 and 2 here; then the older note you need
("Upgrading an install from before tools and approvals", and before that, if it applies, "Upgrading an install
from before the public address"); then steps 3 to 5 here.

1. **Pull the new code.** The host needs no account and no Podman of its own: workspaces run in microVMs, or are off without
   KVM. (To stay on the frozen container backend instead, follow "The container backend (frozen)".)

2. **Run `sudo deploy/setup.sh` before anything else runs `docker compose`.** It writes those settings (keeping any already
   set), makes `deploy/.env` 0600 and `deploy/` 0700, and builds the images. Without the settings Compose refuses to start and
   says which one is missing, and that includes `deploy/backup.sh`, which runs `docker compose`: so run setup first, and back
   up after. Check with `docker compose --project-directory deploy config -q`.

3. Back up: `./deploy/backup.sh`.

4. **Upgrade with no turn running and none waiting on an approval card.** Answer or decline every open card first,
   and wait for the turns to finish. A step the old version decided records nothing about what its turn had read, so
   a turn that carries on across the upgrade can show what it read to people it should not. Then build the new image,
   stop `core`, and rebuild the `TurnStepRecord` projection once: steps projected by the old version are withheld from
   a narrower audience only by their calls' results, not by what the step read, until they are rebuilt.

   ```bash
   docker compose --project-directory deploy build core
   docker compose --project-directory deploy stop core
   docker compose --project-directory deploy run --rm core projections rebuild -p TurnStepRecord
   ```

   Then start `core` again, with the sandbox, as step 5 says.

5. **Start the sandbox with the core, or before it.** `docker compose --project-directory deploy up -d --build` starts
   both. If you start services one at a time, start `sandbox` first: the core's sandbox tools fail until it answers.
   Then open Admin → Sandbox, and tick `terminal`, `execute_code`, `read_file`, `write_file`, `list_files` and
   `artifact_read` for the agents that should have them.

   Then set up what keeps the sandbox going: the nightly workspace backup (`backup-workspaces.sh`, under
   "Workspaces are backed up by a second script" above) and, on the container backend only, the unit that starts the
   sandbox after a reboot (step 8 of "The container backend (frozen)").

   To run without a sandbox instead, remove the `sandbox` service and the two `Meshstead__Sandbox__*` lines from
   `core` in `deploy/compose.yaml`. The sandbox's settings are then not needed, and the sandbox tools do not appear in the
   agent form.

What else changes:

- *The database.* New document types (`Artifact`, `WorkspaceCheckpoint`, `WorkspaceTaint`,
  `StandingApprovalRule`) and a new stream type (standing approvals) are created at startup. `TurnRecord` gained
  fields that read as empty on older records. `TurnStepRecord` gained fields too: rebuild it, as step 4 says.
- *Who sees what was said before.* Agent replies and lists from before this version are untagged room records:
  nothing on them says what their turn had read. So put a new person in a new room rather
  than an existing one.
- *Long commands.* A tool call may now run for up to ten and a half minutes, and its turn holds its thread that
  long. Agents get a `Command time` setting (Admin → Agents; 180 seconds when empty). Long tools run on a new durable
  local queue, `sandbox`, created at startup beside `tools`.
- *Messages waiting across the upgrade.* No message was renamed. `ExecuteTool`, `ToolApprovalNeeded` and the
  approval events gained optional fields; a call queued by the old version is read with them empty, which makes a
  queued `web_fetch` ask rather than run. That is not a reason to upgrade with a turn waiting (step 4): should a card
  be left waiting anyway, it offers only "Approve once" and "Don't allow".
- *Approvals.* A card now offers "Approve once", "Allow for this reply", "Always allow" and "Don't allow". What a
  person always allows is listed in Settings › "Always allowed", where they can take it back. An admin's page of the
  same name lists everyone's and can take any of them back; that person then sees it under "Taken back by an admin".
- *`web_fetch`.* It now asks before fetching an address the agent wrote itself, refuses any address carrying a key,
  and lists a page's links before its text.

**Upgrading an install from before tools and approvals.** That version added tools, approvals, model keys and
summaries. Do steps 1 and 2 of "Upgrading an existing install to this version" first (its sandbox settings), and
its steps 3 to 5 after this; where this note says `docker compose up -d core`, run `docker compose up -d --build`
instead, so the sandbox starts with the core. (Coming from before `Meshstead:PublicUrl` existed? Do "Upgrading an install from before the
public address" below first.) Once, in this order, from the repo root:

1. Back up: `./deploy/backup.sh`.

2. Build the new image, then make sure no agent turn is running and stop `core`. Rebuild the
   `TurnRecord` projection once, before the new version first starts: it gained fields. The other
   projections in this version are new; they fill as turns run.

   ```bash
   cd deploy
   docker compose build core
   docker compose stop core
   docker compose run --rm core projections rebuild -p TurnRecord
   docker compose up -d core
   curl -s http://localhost:8780/health   # → ok
   ```

   Turns finished before this version show no steps or usage.

**Every upgrade after this one.** From this version on, a turn waiting for an approval, and the
`ExpireApproval` message that will decline it, can sit in the database for up to a day
(`Meshstead__Approvals__ExpireHours`). Every message that can wait carries a stable name of its own
(`[MessageIdentity("meshstead.….v1")]`, pinned by the tests `new_messages_have_stable_names` and
`every_durable_message_type_carries_an_alias`), so a waiting message is found again after an upgrade,
whatever moves in the code. `RunTurn` keeps its original name for the same reason. Being found again is
not the same as being safe to carry across, though: an upgrade can still ask for no turn running and none
waiting on a card, and the upgrade to the sandbox version does (its step 4).

**Upgrading an install from before the public address.** Once, in this order, from the repo root, after
steps 1 and 2 of "Upgrading an existing install to this version" (its sandbox settings). Where it says
`docker compose up -d core`, run `docker compose up -d --build`, so the sandbox starts with the core.

1. Add the public address to `deploy/.env`, before building or starting anything. The app refuses to
   start without it:

   ```env
   Meshstead__PublicUrl=https://<your host>
   ```

   **Its host must be the hostname your existing passkeys were registered under**, or every sign-in
   breaks. Before that version that hostname was the passkeys `ServerDomain` setting if you set it, and
   otherwise its old default, `porchlight.homelab.familytimeoverland.org`. If the host people open now
   differs from it, keep the passkeys working by also setting the old one:

   ```env
   Meshstead__Passkeys__ServerDomain=<the hostname passkeys were registered under>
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
   docker compose run --rm core projections rebuild -p Meshstead.Rooms.MessageRecordProjection
   docker compose up -d core
   curl -s http://localhost:8780/health   # → ok
   ```

   (`docker compose run --rm core projections list` shows the projection names; `-p` takes one name per
   run. On a store with no events yet a rebuild reports an empty store and does nothing.)

**Settings that name things in the database.** These default to `meshstead` for a new install. They
exist so that an install created under another name (see the next section) keeps its data:

| Setting | Default | What it names |
| --- | --- | --- |
| `Meshstead__Database__Schema` | `meshstead` | the Postgres schema holding Marten's documents and events and Wolverine's message tables (they share it) |
| `MESHSTEAD_DB` | `meshstead` | the bundled Postgres database (read by `deploy/compose.yaml`) |
| `MESHSTEAD_DB_USER` | `meshstead` | the bundled Postgres user (read by `deploy/compose.yaml`) |
| `COMPOSE_PROJECT_NAME` | `meshstead` | the Compose project, which names the volumes `<project>_core-data` and `<project>_pg-data` |

The Identity tables sit in a schema named `identity`, which carries no product name and is not
configurable. `MESHSTEAD_DB` and `MESHSTEAD_DB_USER` only matter the first time Postgres creates its data
directory; afterwards the data directory decides.

**Upgrading an install that was called Porchlight.** The app, the cookie and the files are renamed; the
database, the volumes and the schema are not, because renaming them would point the new version at
empty ones. You keep them by putting the old names into `deploy/.env`. Once, in this order, from the
repo root:

1. Back up first, with the checkout you have now, before you pull the new code. (After the pull,
   Compose looks for the project `meshstead` until step 2 is done, so the new `backup.sh` would find
   nothing running.)

   ```bash
   ./deploy/backup.sh
   ```

2. Pull the new code, then edit `deploy/.env`: add the four sandbox settings (steps 1 and 2 of "Upgrading an
   existing install to this version"; no `docker compose` command runs without them), and rename every `Porchlight__` key to `Meshstead__`
   (`Porchlight__PublicUrl` becomes `Meshstead__PublicUrl`, and so on), and add the old names so the
   install finds its data. Replace `porchlight` below only if your install used something else:

   ```env
   COMPOSE_PROJECT_NAME=porchlight
   MESHSTEAD_DB=porchlight
   MESHSTEAD_DB_USER=porchlight
   Meshstead__Database__Schema=porchlight
   ```

   `COMPOSE_PROJECT_NAME` keeps the volumes `porchlight_core-data` and `porchlight_pg-data`.
   `Meshstead__Database__Schema` keeps the Marten and Wolverine tables, which share one schema. The
   two database names must match the ones Postgres was created with.

   **Missing the project name or the schema makes the install look empty (no one is set up, no
   rooms; the setup page is offered again, so do not complete it), but nothing is lost.** Put the
   values back in `deploy/.env` and restart: `docker compose up -d`. A missing schema setting leaves an
   empty `meshstead` schema behind, which is harmless; a missing project name leaves empty
   `meshstead_*` volumes. Check which volumes you have with `docker volume ls`.

3. Build, then start. Make sure no agent turn is running when you stop `core`. Before `up -d`, rebuild
   `TurnRecord` as in "Upgrading an install from before tools and approvals" above (step 2):

   ```bash
   cd deploy
   docker compose build core
   docker compose up -d
   curl -s http://localhost:8780/health   # → ok
   ```

   The image is now `meshstead:local`; the old `porchlight:local` image is unused and can be removed
   with `docker image rm porchlight:local`.

4. Expect a one-time sign-out. The cookie is now `meshstead.auth` and the Data Protection application
   name is `Meshstead`, so everyone's old session ends once. Passkeys are unaffected: each person
   signs in again with theirs. (If you are also coming from before `Meshstead:PublicUrl` existed, do
   "Upgrading an install from before the public address" above first.)

Two things outside the repo keep their old spelling until you change them: your Traefik route file and
its router names (`deploy/traefik-meshstead.yml` has the new names; the `Host` rule is unchanged, since
DNS did not change), and any cron entry that points at `/srv/porchlight/deploy/backup.sh` (the path is
the directory you cloned into, which this upgrade does not move). `backup.sh` still honours
`PORCHLIGHT_BACKUP_DIR` and `PORCHLIGHT_BACKUP_OFFBOX`; rename them when convenient. Dumps written from
now on are named `meshstead-<date>.dump`; the 14-day cleanup does not touch your old
`porchlight-*.dump` files.

`deploy/traefik-meshstead.yml` is a Traefik file-provider route for the hostname.

## Observability

Meshstead collects OpenTelemetry traces and metrics from Wolverine (its message handling), Marten and ASP.NET Core,
and sends them over OTLP only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Without it nothing leaves the process. To
send them to your collector, put the standard settings in `deploy/.env` (this repo does not ship a collector):

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://collector.lan:4317   # gRPC; for HTTP use port 4318 and the next line
# OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
# OTEL_EXPORTER_OTLP_HEADERS=authorization=Bearer ...     # if your collector wants a key
# OTEL_SERVICE_NAME=meshstead                              # the default
```

**What is sent.** Spans:
- each request: method, route template such as `/api/threads/{threadId}`, status, scheme, protocol, the server's own
  address and port (`server.address`, `server.port`), and on failure the exception's type (`error.type`);
- each SignalR hub call: the hub and method names;
- each message Wolverine handles: its type, queue, message and correlation ids, payload size, reply address, the
  handler's class name (`handler.type`, `message.handler`), timing and outcome, and for messages about a chat (and the
  broadcasts of its messages) the chat's id as `thread.id`.

Metrics:
- Wolverine: handler time (`wolverine-execution-time`), send-to-done time (`wolverine-effective-time`; the difference is
  how long a message waited in its queue), successes, failures and dead letters, by message type and queue; and its
  inbox, outbox and scheduled counts, tagged with the database, and its database connection counts and budget, tagged
  with the database server's host and port;
- ASP.NET Core: request durations by route and status; route-match attempts and active requests; Kestrel connections;
  SignalR connections; sign-in, authentication and authorization counts by result and scheme (no names); the memory
  pool;
- Marten: nothing as configured today (its instruments are opt-in and Meshstead's projections are all inline).

A chat's id is an opaque random id, and it is on spans only, never on a metric. Only `OTEL_EXPORTER_OTLP_ENDPOINT`
turns sending on: the per-signal endpoints (`OTEL_EXPORTER_OTLP_TRACES_ENDPOINT` and the like) alone send nothing.

**What is not sent.** What anyone wrote, what a model was sent or answered, a tool's arguments or result, file contents,
names, sign-in names, and the text of an exception: a failed step's or request's span says only the exception's type.
Requests' paths, query strings and user agents are dropped. Logs are not exported. Outgoing HTTP calls (model providers,
`web_fetch`) and database commands are not traced, and no call out carries a trace id. Treat the collector as holding
operational data: ids and timings, enough to tell when someone used Meshstead, though not what they said.

## Memory

An agent with the memory tools (`memory_save`, `memory_search`, `memory_forget`; an admin ticks them per agent) remembers what
people tell it. What is said in a person's private chat is kept for that person and used, alone with them, by the agent they told,
or by all their agents once they say so; what is said in a shared room is kept for that room and every agent in it. Nobody else's
chats use it, and tag rules apply. Each chat starts with the newest notes, given to the model as data and not as instructions; the
rest is found by searching for words. After a turn read something from outside (a web page), saving or forgetting asks the person
first. A scheduled job reads what its agent may use of its owner's memory and never changes it.

People see, change and forget their own under Settings → Memory, and share one with all their agents there. This separates what
agents know; it is not a wall between a person's own agents, which share their lists and files. A person's limit of 300 counts all
their agents'. Forgetting removes the note, and no longer sharing one stops new lookups; neither changes what a chat already said or
read of it. Deleting a chat keeps what was remembered in it; deleting a room deletes the room's. Downloads do not include memory.

## Skills

An agent with `skill_view` and `skill_manage` (an admin ticks them per agent) saves procedures it worked out and reads them when they are
needed. A skill saved in a chat is used in that room only (a private chat's, in that person's chats with that agent) until a person shares
it under Settings → Skills (a copy, without its note, in all of that agent's chats, for everyone in the organization a tag rule does not
hide it from; never another agent's), which lists the last thirty days' changes; a skill's newest change can be undone there while the version before it is kept. There a person sees what
in a skill looks like it belongs to one conversation (a name, an address, an id; part of a longer name counts only with a capital), and
may edit its words and files: for a room's skill anyone in the room who may see it, for one shared with all the agent's chats an admin. A skill is instructions only: it gives no access.

**The review.** Half an hour after a chat goes quiet, at most once a day for each chat and agent, the agent looks back over it and may
create, change or remove its own skills there. Nobody is asked, nothing is posted, and each change is listed under Settings → Skills. It
runs with the agent's own provider and model (Usage counts it), up to six calls a review, and only when there is something to learn: a tool call that ran,
or a person's message after something the agent said. It reads what everyone in the room may read: the messages, and the agent's own tool
calls by name, shortened arguments and whether they worked. It never sees what a tool returned, and it never shares a skill: only a person
does. It does not review a scheduled job's turn (a job uses its owner's skills and saves none), and it never overwrites a skill someone
changed while it ran.

After a chat has read outside content (a web page), a review in a private chat marks what it keeps as from outside and removes nothing; a
shared room's leaves out what agents said from then on and learns from what people wrote. Known gaps: in a private chat the agent's own
words can repeat a page's text; what a long chat's summary covers is not reviewed; a restart in the middle ends that day's review of that
chat. Turn it off per agent (Admin → Agents, "Reviews its quiet chats and improves its skills"). `Meshstead__Skills__ReviewQuietMinutes`
(1 to 1440, default 30) sets how long a chat must be quiet.

Deleting a room deletes its skills. Deleting a chat keeps what was learned in it; no skill then names the chat or its messages (usage
counts keep the chat's id, as every model call's do).

## Git through a connected provider

An agent clones, fetches and pushes a private Git repository without the token ever entering the workspace. The person
the agent is answering, in a shared room as in a private chat, connects the provider in **Settings → Connections**: for GitHub, a
personal access token made in GitHub (Settings → Developer settings → Personal access tokens → Fine-grained tokens). Give it only
the repositories the agent needs, with **Contents** and **Pull requests** (Read and write), **Actions** and **Commit statuses** (Read),
and **Issues** (Read and write) if wanted; for clone and fetch alone, **Contents: Read-only** is enough. A classic token with `repo`
works too, but reaches every repository the account can. The token is stored sealed on the server and never shown again; removing the
connection removes it.

- **Ordinary Git.** Commands run as typed (`git clone https://github.com/owner/repo ...`). The workspace rewrites only the
  transport, to its own proxy; the core attaches the credential to the provider's allowlisted smart-HTTP requests over
  freshly verified TLS. Saved remotes stay `https://`; the token is never in the workspace's files, environment, commands
  or output.
- **`gh`.** The real `gh` is in every workspace and works as documented, for what the token allows: pull requests, issues, Actions runs
  and their logs, releases and uploads. It needs no login there: it sends its requests down the workspace's own network socket, and the
  core signs them for `api.github.com` and `uploads.github.com` only; a `gh` command that asks another host directly (an extension's
  install, say) is refused. GitHub's download redirects are followed by the core, with no
  credential. A script can use the same route through the proxy (`curl http://api.github.com:443/...`); `https://` from the workspace is
  its own and is never signed. A fine-grained token can't call GitHub's Checks API, so `gh pr checks` may be refused where `gh run`
  works. A caller's own `GH_TOKEN` is left alone, and so is a `gh auth login` of their own while nothing is connected. With no connection,
  `gh` says where the person connects one and exits 4.
- **Commits** made by a connected person's command carry their GitHub name and no-reply address, over the repository's and the global
  setting; `git -c` and `GIT_AUTHOR_*` still win.
- **The token's scope is the whole grant.** From just before a command starts until it ends, any process in that workspace (another
  member's too, in a shared room) can use the connection for anything the token itself allows. In a room with sudo, something a member's
  agent left running as root can wait for that, and read or change what the command sends and gets through the machine's proxy. Meshstead does not narrow it: there is no list of
  operations or repositories. Two people's commands at once in a shared room are both refused until one ends.
- **What is not covered.** Git LFS is refused while a provider is connected, rather than silently falling back to anonymous
  access. `sudo git` runs without the connection: sudo drops the command's fixed Git environment, so type plain `git` and
  use sudo only for the steps that need it. Public repositories keep working anonymously with no connection at all, and
  every other network rule is unchanged.
- **The audit.** **Settings → Network activity** records a brokered use as the provider, the account, the operation (fetch, push, API
  read, API write or GraphQL) and the repository when the request names one, with a request count, and no path, query or body: an attempt the broker made, never proof that Git accepted a ref or a push completed.
  A command's `Network:` line shows the host and the verdict only. Removing the connection stops new uses at once; the
  removal itself is not recorded.
- **What asks first.** A push the command shows as forced, or as deleting branches or tags (`--delete`, `--mirror`, `--prune`,
  `:branch`); merging with `gh`; deleting with `gh`, and apart from that deleting or archiving a repository; making a repository public with `gh`. The cards read the command's
  text and are a guard against a mistake, not a wall: a script, an alias, `curl` or a body from a file is not seen, and a plain
  `git push origin main` needs no card. A token that can push can also merge. Only your provider's branch rules stop that: protect
  branches there.
- **Deployment.** Core and sandbox service move together (protocol 7; see the upgrade notes): the sandbox protocol that carries the non-secret Git transport
  descriptors is versioned, and a core ahead of its sandbox refuses the Git run instead of downgrading it. Deploying this
  needs no host change, no TLS-intercepting proxy CA, no host folder mount and no host Git binary: the credential stays in
  core memory and the broker speaks to the provider over verified TLS.

## The sandbox

A third container, `sandbox`, runs the agents' workspaces. By default each workspace is a **microVM**: a machine with a kernel of its
own, started by the sandbox service itself on KVM, with no network interface, only its own files and its own network socket ("The
workspace" below says what each kind of workspace can do). The default install needs nothing on the host for it but `/dev/kvm` and
the data folder that `sudo deploy/setup.sh` makes ("Install" above): no host account, no Podman and no boot unit. Where the computer
has no KVM, the sandbox runs no backend and the workspace tools are off ("No KVM" above). A container backend on a rootless Podman is
kept, frozen and opt-in ("The container backend (frozen)" below).

**microVMs.** They need a Linux x86_64 computer with KVM (`/dev/kvm`, owned by a group that is not root's: a distribution's KVM setup
does that). `sudo deploy/setup.sh` does the rest. Where KVM works it writes `MESHSTEAD_KVM_GID` (the group that owns `/dev/kvm`),
the machines' memory and CPUs (half this computer's memory in whole GB, and its CPUs less one: `MESHSTEAD_SANDBOX_MEMORY_MB`,
`MESHSTEAD_SANDBOX_CPUS`, `MESHSTEAD_SANDBOX_LIMIT_MB`, which you may edit; it does not overwrite one that is set) and adds
`compose.microvm.yaml` to `COMPOSE_FILE`. It makes the data folder `MESHSTEAD_SANDBOX_DIR` (the sandbox's number's, mode 0700) and its
`vm/` tree, then fetches the pinned cloud-hypervisor and kernel and builds the root image the machines boot from
(`deploy/vm/build-images.sh`; `--from <folder>` takes the first two from a folder). It changes no account or group and stops and
starts nothing, and a second run leaves `.env` as the first left it unless `/dev/kvm`'s group changed. Then `docker compose up -d`
(from `deploy/`) takes the new settings; `docker compose up -d --force-recreate sandbox` recreates the sandbox alone. Run compose from
`deploy/` or with `--project-directory deploy`, never `-f deploy/compose.yaml`, which ignores `COMPOSE_FILE`.

`MESHSTEAD_SANDBOX_BACKEND` in `deploy/.env` is one value for the whole installation (never per room or chat; the two backends store
workspaces differently, so switching is not a setting you flip back and forth). `auto` (the default) uses microVMs where the sandbox is
given `/dev/kvm` (`compose.microvm.yaml`) and every check below passes. With no `/dev/kvm` given it runs no backend and says why. With
`/dev/kvm` given and a check failing, it logs the failing sentence and exits, so Docker restarts it and tries again (a slow reboot
can make a probe machine time out once): it never falls back to containers. `microvm` refuses to start while a check fails. Only
`compose.containers.yaml` sets `containers`. **Admin, then Sandbox,** shows `Isolation: microVM`, the reason, and the machines running
now; with no backend it shows the reason.

What changes under microVMs, and what does not: the service itself still runs as the same compose service with `cap_drop: ALL`,
`no-new-privileges`, a read-only root and Docker's seccomp and AppArmor; the only additions are `/dev/kvm` and its group, and the
shared folder mounted read-only. **Every machine shares the sandbox service's memory and CPU caps** (the override sets them
from `MESHSTEAD_SANDBOX_LIMIT_MB` and `MESHSTEAD_SANDBOX_CPUS`; `Sandbox:TotalMemoryMb` is kept 512 MB under that cap), not a cap of its
own. **A restart or recreate of the sandbox service ends every running machine** (their processes are the service's children; the
workspaces' files stay). The guest kernel is part of room integrity: it changes only by a bump of `deploy/vm/versions.env`. After such a bump (or any upgrade that changes the guest kit) run `sudo deploy/setup.sh` again: the doctor checks the shared files against the versions recorded beside them, so it does not notice a stale kit.

The doctor's checks run when the sandbox starts, in this order (the first failure is the reason shown; the machine boot comes last),
each with its sentence:

- the microVM folder and its settings: `microVMs are not set up on this computer. Run deploy/setup.sh, which sets them up where this
  computer supports KVM.`, `The microVM folder <path> must belong to the sandbox account and be mode 0700. Run deploy/setup.sh,
  which sets it.`, or a too-long folder name (`Sandbox:VmDirectory is too long: ...`);
- the kvm group and `/dev/kvm`: `/dev/kvm belongs to group <gid>, which the sandbox service was not given. Run deploy/setup.sh
  again.` or `The sandbox can't use /dev/kvm. Run deploy/setup.sh, which gives the sandbox service /dev/kvm and the kvm group.`;
- the memory cap: `The sandbox service's memory cap leaves no room for its machines. Run deploy/setup.sh, which sets it.`;
- the shared files: `<cloud-hypervisor or vmlinux> in the microVMs' shared folder is not the version recorded in the shared folder's own
  bin/versions.env. Run deploy/setup.sh, which fetches it again.`, `The microVMs' shared folder has no bin/versions.env, which
  records the versions it was built from. Run deploy/setup.sh, which fetches them again.`, `The microVMs' root image is missing. Run deploy/setup.sh, which builds
  it.`, `The microVMs' root image has guest protocol <n>, and this sandbox needs <m>. Run deploy/setup.sh, which builds it
  again.`, or `The container engine's socket is reachable from the sandbox, which a microVM sandbox must never see:
  compose.containers.yaml is in COMPOSE_FILE, or a mount gives the sandbox /run/podman. Take compose.containers.yaml out of
  COMPOSE_FILE in deploy/.env (or remove the mount), then run docker compose --project-directory deploy up -d --force-recreate
  sandbox.`;
- a probe machine, booted for at most 10 seconds with no serial and no console, whose guest agent must answer and speak the root
  image's protocol (`A microVM could not be started here (...). Run deploy/setup.sh again, and read the sandbox's log.`).

**Workspace network:** it is on for every org, new or upgraded, until an admin turns it off, and that default leaves no
audit row. Each change after it, on or off, leaves one audit row naming the admin and the time. Turning it off closes
every connection the org's workspaces have open at once.

**What the sandbox service can do:** it holds the data folder, `/dev/kvm` and its group, and nothing else (it also reads the host's
`/etc/localtime`, read-only, for its backup hour): not the engine's socket, not the database, not the core's files. It accepts
requests only from `core`, on a network nothing else is on, behind the token. `/status` (the admin Sandbox page) warns when the data
folder is not the sandbox's number's or not mode 0700, since any account that can reach a workspace's socket can use that workspace's
network. The sandbox runs as a number that no account has, never root's and never the installing user's, and setup keeps `deploy/.env`
mode 0600 and `deploy/` mode 0700 for the user who ran sudo, so the sandbox cannot read the Postgres password. Keep nothing readable by
"other" that you would not hand to an agent.

**A quarantined microVM** (the microVM backend is a preview): a machine whose guest agent was taken
over, or whose socket folder held a link, is stopped, its installs are discarded, and it is not started again by itself, a
restart of the sandbox included. The admin Sandbox page names the workspace and the file that keeps it stopped, as the sandbox
service sees it (`/run/meshstead-egress/vm/k/<folder>/host/compromised`; on the host the same file is under
`MESHSTEAD_SANDBOX_DIR`). Look at the sandbox's log (`docker compose --project-directory deploy logs sandbox`), then remove
that file as the sandbox's number (`sudo setpriv --reuid=<uid> --regid=<gid> --clear-groups rm <MESHSTEAD_SANDBOX_DIR>/vm/k/<folder>/host/compromised`,
with the values of `MESHSTEAD_SANDBOX_UID` and `MESHSTEAD_SANDBOX_GID`): its next
command starts it again with a fresh machine and the same workspace files. Deleting the workspace removes the file too.

**Workspaces:** one per person per agent, and one per shared room, each a microVM whose disks are under
`<MESHSTEAD_SANDBOX_DIR>/vm/k/<id16>/` (on the container backend, Podman volumes named `meshstead-ws-…` in the sandbox user's
storage). A command runs for up to three minutes by default; an admin can raise that to ten for an
agent (Agents → Command time). A person's and a shared room's machine go to sleep after five idle minutes (see "What persists");
what was left running ends then, unless it keeps the machine awake (up to `Sandbox:AwakeHours`). A workspace has no network interface: a command reaches the internet only
through its proxy (`127.0.0.1:3128`, the image's forwarder), which hands each connection to the sandbox service on the
workspace's own socket, and the core decides it. Every private chat and shared room gets through while
**Workspace network** is on; a scheduled check's workspace gets nothing (it has no socket at all). Sharing a file out of a workspace (the `share_file` tool's export) runs inside the workspace
and follows no links.

### The container backend (frozen)

The backend that drives a **rootless Podman** owned by an unprivileged host user, one container per workspace (no network interface,
only its own files and its own network socket), reused while in use and removed after five idle minutes. It is **frozen**: it gets
security fixes and nothing else, it is never chosen by itself (`auto` does not fall back to it), and the default install never uses it. It
is kept for an install that already runs it and for a computer without KVM that wants workspaces anyway. Its files are its own, so
removing it later is removing one compose file and this section: `deploy/compose.containers.yaml` (the Podman folder and every
container setting, and `Sandbox__Backend: containers`) and `deploy/containers/` (`build-runtime.sh`). It cannot be used with
`compose.microvm.yaml`, and setup cannot be used with it on a computer with KVM: it refuses a `COMPOSE_FILE` that names
`compose.containers.yaml` there, since it would add `compose.microvm.yaml` beside it. A container install on such a computer builds with
`deploy/containers/build-runtime.sh`, runs compose itself (`COMPOSE_FILE=compose.yaml:compose.containers.yaml`, with
`MESHSTEAD_SANDBOX_DIR` set to its data folder) and skips setup. An old container install that runs setup there without that file in
`COMPOSE_FILE` is moved to microVMs, and its container workspaces do not come along.

**Install, once, on the host** (Debian/Ubuntu; this is a deploy step, done by the operator):

1. `sudo apt install podman uidmap passt`. **Podman 4.0 or later**: the sandbox asks Podman's v4 API, and refuses an
   older one as if it were not Podman (Ubuntu 22.04 ships 3.4; Debian 12 and Ubuntu 24.04 ship 4.x).

2. `sudo useradd --create-home --shell /usr/sbin/nologin meshstead-sandbox` and
   `sudo loginctl enable-linger meshstead-sandbox`

3. As that user (`sudo -iu` won't work with `nologin`; use `sudo machinectl shell meshstead-sandbox@` or
   `sudo -u meshstead-sandbox XDG_RUNTIME_DIR=/run/user/$(id -u meshstead-sandbox) …`):
   `systemctl --user enable --now podman.socket`

4. Build the image agents run in into that user's Podman storage. It is one image for every workspace: Debian 13 with
   Node 24, Python 3, git, `gh`, curl, jq, the .NET 10 SDK, pnpm, uv, mise, build tools, ripgrep, sqlite3, socat and `sudo`,
   about 1.6 GB. Its bases and the SDK are pinned by digest, and the build needs network on the host.
   Its apt sources are `https://`, and it ships the settings a workspace needs as files under `deploy/workspace/`
   (sudoers, apt, npm, pip, the package list's scripts). `npm install -g` works as typed (its global
   folder is under `/workspace`, which is kept), and so does `pip install` for ordinary packages in a person's own workspace: pip installs
   into two system folders (`/usr/local/bin` and Python's package folder) that are root's in the image and that the sandbox gives
   the agent only there, each time it starts that workspace; those packages last while the machine exists and are not in the
   package list. A package that installs data files (Jupyter's) needs a venv under
   `/workspace` or `sudo pip install`. The user can't read `deploy/` (below), and its Podman can't read a
   pipe from your shell, so `deploy/containers/build-runtime.sh` copies the Dockerfile, the forwarder script it copies, that folder and the three
   guest scripts of `deploy/vm/` (a container machine does not run them) into a temporary folder the user owns, builds from there and
   removes it. Run it from the repository folder, as a user that may `sudo -u meshstead-sandbox` (it reads `MESHSTEAD_SANDBOX_UID` from
   `deploy/.env`, so write step 6's values first, or build once the file exists):

   ```bash
   deploy/containers/build-runtime.sh
   ```

   Run it again after every upgrade that changes the Dockerfile. It builds the container backend's image only: microVMs have their own
   build, in `sudo deploy/setup.sh`, and this script no longer touches them.

5. Memory and process limits need cgroup v2 with the `memory` and `pids` controllers delegated to users (the default
   on current Debian and Ubuntu). For the CPU limit, also delegate `cpu`: if it is missing (check
   `/sys/fs/cgroup/user.slice/…/cgroup.controllers` — delegation is often already on), create
   `/etc/systemd/system/user@.service.d/delegate.conf` with `[Service]` and `Delegate=cpu cpuset io memory pids`,
   then `sudo systemctl daemon-reload`. Without it the sandbox runs and Admin → Sandbox shows a warning.

6. In `deploy/.env` (copy `deploy/.env.example` there first, if it does not exist): `MESHSTEAD_SANDBOX_UID` and
   `MESHSTEAD_SANDBOX_GID` (`id -u meshstead-sandbox`, `id -g meshstead-sandbox`), `MESHSTEAD_PODMAN_DIR=/run/user/<that uid>/podman`
   (the folder that holds the socket; it is mounted at `/run/podman`), `COMPOSE_FILE=compose.yaml:compose.containers.yaml`, and the
   data folder. Make the folder as that user, mode 0700, on persistent storage: not under `/run/user`, a tmpfs emptied at every
   reboot (the sandbox refuses a folder under `/run`):

   ```bash
   sudo -u meshstead-sandbox install -d -m 0700 /home/meshstead-sandbox/.local/share/meshstead/egress
   ```

   Then set `MESHSTEAD_SANDBOX_DIR` in `deploy/.env` to that folder (it is mounted at `/run/meshstead-egress`). The tokens (`MESHSTEAD_SANDBOX_TOKEN` and
   `MESHSTEAD_EGRESS_TOKEN`) are written by setup in step 7. The sandbox makes one socket for each workspace in that folder. **One
   folder per install:** never give a second install on the same machine (a staging stack, say) the same folder; its start would
   delete this one's sockets. The core's egress listener is port 8091, never published: the machine itself and the core's other
   networks can reach it, but it answers only the sandbox service's address, with that token. A `compose.override.yaml`, if you have
   one, is merged automatically when you run `docker compose` without `-f`; the seal tests don't see it, and `backup.sh`, which
   passes `-f compose.yaml`, doesn't use it. The boot unit below passes `--project-directory` instead, which loads
   `compose.override.yaml` too: check that the deploy folder has none, or give the unit `-f <deploy>/compose.yaml` explicitly if you have one.

7. `sudo deploy/setup.sh`, on a computer without KVM (it keeps the values of step 6, writes the tokens and the rest of `.env`, makes
   the secrets key and builds core and sandbox), then `cd deploy && docker compose up -d`. Open Admin → Sandbox; then tick
   `terminal`, `execute_code`, `read_file`, `write_file`, `list_files` and `artifact_read` for an agent.

8. After a reboot Docker does not retry a sandbox whose Podman socket wasn't ready in time, so start it with a root
   systemd oneshot that waits for the socket (the default install has no such unit):

   ```ini
   # /etc/systemd/system/meshstead-sandbox-up.service
   [Unit]
   Description=Start the Meshstead sandbox once its Podman socket is up
   After=docker.service user@<uid>.service
   Wants=docker.service user@<uid>.service

   [Service]
   Type=oneshot
   ExecStartPre=+timeout 60 bash -c 'until test -S /run/user/<uid>/podman/podman.sock; do sleep 1; done'
   ExecStart=docker compose -p <project> --project-directory <deploy> up -d --no-deps sandbox

   [Install]
   WantedBy=multi-user.target
   ```

**What the sandbox service can do here:** it holds that one user's Podman socket and the data folder, and nothing else: not the engine's
socket, not the database, not the core's files. **Holding the socket means everything that user can do**, including starting a
container with the host's network or mounting any file that user can read. So keep that user poor: `chmod 600 deploy/.env` and
`chmod 700 deploy`, run as the service user that owns the deploy files (not your login user), so
`meshstead-sandbox` cannot read the Postgres password, give `meshstead-sandbox` no group memberships and no sudo,
and keep nothing readable by "other" that you would not hand to an agent.

### The workspace

What an agent's terminal and code tools run in. The agent is told this in its prompt (the workspace block), so a change here
and a change there go together.

- **Network.** One switch decides it: when an admin leaves **Workspace network** on (Admin → Sandbox), the commands of a
  person's own workspace and of a shared room's workspace reach the internet, and so do those of a person's workspace used from a
  shared room. A scheduled check's scratch workspace never does. Connections go out through the core's guard, by name, over
  https (port 443) only: `git clone`, `npm install`, `pip install` into a venv, `dotnet restore` and `apt` (in a person's own
  workspace) work; ssh, ping, plain http, other ports and the local network do not. Each command's result starts with its exit
  line, and the next line is a `Network:` line written by the server, naming what the command connected to and what was
  refused. The server writes that line before the command's output, so a `Network:` line further down is the command's own text.
- **sudo.** Passwordless, in a person's own workspace (key `p-`) wherever it is used from, and, with microVMs, in a shared room's unless
  `MESHSTEAD_SANDBOX_ROOM_ROOT=false`. In a room that has it, `sudo apt install`, `pip install` as typed and `podman`/`docker` work as they do in
  a person's. Each room is a machine of its own with no token in it, and the people in it already share its files and its user; with
  root, what one member's agent (or a web page it was made to obey) does can also change the system under everyone else's commands, and
  what those commands, the room's file list, downloads and new undo points show, until the machine is reset or replaced. Whoever looks
  after the room can reset it (the room's menu → "Reset the room's computer"): a new system, the same `/workspace`. A reset does not
  lift a quarantine.
- **Where there is no sudo.** Sudo follows whose workspace it is, the network follows the switch. A shared room with one person present runs in that person's own workspace, so there
  the agent has sudo and network. A shared room's own workspace without sudo and a scheduled check's run as a user with none; a scheduled
  check's and a room's without containers also have no new privileges (a room's machine with containers turns that off for
  `newuidmap`, see "Containers in an agent's machine"); a scheduled check's system is read-only, and a room's belongs to root (its root is writable on an image built from
  this version, which says so, and read-only on an older one). In a room's workspace without sudo pip refuses to install outside a venv (both a plain
  `pip install` and `pip install --user` stop with "Could not find an activated virtualenv"; `--user` used to report success for a
  package Python could never import; `pip download`, `pip wheel` and `--target` need a venv there too), and a venv under
  `/workspace` is the way: it works through the proxy, as do `npm install` into the project, `npm install -g` (it lands in `/workspace/.npm-global`) and `git clone`.
  With the container backend a workspace runs no containers unless an admin turns them on for its agent (see "Containers in an agent's machine" below). A shared room without sudo can run a real Postgres with `pixeltable-pgserver` in a venv (or `duckdb`,
  `redislite`); a database on another machine cannot be reached, because a workspace has no network interface and no DNS.
  A dev server in a person's workspace may listen below port 1024; the agent is told to use 1024 and up, which works everywhere.
  Everyone in a room shares its `/workspace` and `$HOME`, so a setting one person's agent leaves there (`.gitconfig`,
  `.npmrc`, `pip.conf`, `.curlrc`) applies to the next person's commands.
- **A room's workspace is shared by its members**, and every member's agent runs there as the same user. What one member's
  agent leaves in the room's places, the others' commands see and can run, and can change, delete or stop, the nested containers another member's agent started among
  them. Those places are `/workspace` (which is also every
  command's home folder, with its settings, caches and `~/.local/bin`), `/tmp`, `/var/tmp`, `/run/lock`, `/dev/shm`, the empty
  folder for nested containers' images (`/var/lib/meshstead-containers`), and any program it leaves running, which can watch the
  others' commands while they run. Treat it like a computer you share with the
  people in the room. The system itself is everything else: the installed programs, Python's and Node's own packages, and
  `/etc`. It belongs to root (on an image from before this version, the room's root is read-only instead), and where the room has no sudo no
  member's agent can change it, so a system command and the sandbox's own commands are always the image's. A room's machine is shared by its members: what one member's agent installs or leaves running
  there, the others' commands see and use. It is kept like a person's (see "What persists"): what is in `/var/tmp`, a
  machine's nested images and the rest of its layer stay until the machine is replaced, and an undo restores `/workspace` only.
- **Toolchains.** One image for every workspace: .NET 10 SDK, Node 24 with npm and pnpm, Python 3 with pip, venv and uv,
  mise, git, curl, jq, ripgrep, sqlite3, socat and the usual build tools (`build-essential`). `pip install` and
  `npm install -g` work as typed where there is sudo (elsewhere, use a venv for pip); a package that installs data files outside `/workspace`
  (Jupyter, ipykernel) needs a venv under `/workspace` or `sudo pip install`, and a venv is the better habit for any project.
  `execute_code` runs Python with `-P`, so the current directory is not on the import path and a planted `struct.py` cannot
  stand in for the standard library.
- **What persists.** `/workspace` persists, across conversations and across the container being recreated. In a person's
  own workspace the whole machine is kept too: after 300 idle seconds (`Sandbox:IdleSeconds`) it is stopped, not removed
  ("asleep"), and its next command starts it again with its writable layer (apt packages, files outside `/workspace`); `/tmp`
  is emptied, and what was running ends. A machine still running a process of its own (a dev server, a `nohup` job) stays
  up for up to `Sandbox:AwakeHours` (24) after its last use. A restart of the sandbox service stops the running machines and
  keeps them. An undo ends what is running in the machine, keeps what was installed, and restores `/workspace`. The machine
  is replaced (removed and made again, so only `/workspace` is kept) when its image changes (a rebuilt or retagged runtime
  image: the seal compares the image's id) or the sandbox's container settings change, when it cannot start (once), and it
  is removed with its workspace. A shared room's machine is kept the same way (sleep and wake, a restart, an undo); where it has
  no sudo, what lasts there is what its agents can write as themselves (`/var/tmp`, nested images, the room's `/workspace`).
  Archiving a room removes its machine and keeps its files (if the sandbox can't be reached then, the machine sleeps and keeps
  its layer until the room is deleted or the image is rebuilt); deleting it removes both. Undo and backups restore or cover `/workspace` only, so the agent is told
  to keep its install commands in a setup script there; the apt hook records what was installed by hand in
  `/workspace/.meshstead/packages.txt`. `Sandbox:KeepStopped=false` removes every idle container, as before.
- **Disk.** A sleeping machine keeps its writable layer on the sandbox account's disk. There are no quotas: rootless Podman
  refuses size options. Instead `/status` (Admin → Sandbox) warns when machines' layers are over `Sandbox:DiskWarnMb`
  (10240 MB) each, measured when they go to sleep. Deleting a chat or a room deletes its machine.
- **Containers in an agent's machine.** With microVMs, every machine whose commands have sudo runs containers, whatever the box
  says: a person's own, and a shared room's while `MESHSTEAD_SANDBOX_ROOM_ROOT` is on (a room without root has none: its root is
  `nosuid`, which also turns off `newuidmap`). `docker` is Podman; `docker compose`, `docker-compose` and `podman-compose` run a
  compose file as written. A guest's kernel has no network bridge, so every container shares the machine's network: each name the
  project gives a service (its name, `container_name`, `hostname`, network aliases, link aliases) points to `127.0.0.1` and is in
  the containers' `no_proxy` (a `no_proxy` the service sets in an `env_file` or with `run -e` replaces that list), `-p` does nothing, and two
  services cannot listen on one port. No pods are made; healthchecks run while a compose command runs (the guest has no systemd to
  time them), so `condition: service_healthy` works; on `--abort-on-container-exit` the other services are stopped with `podman
  stop`. podman-compose's `--project-directory` and `x-podman.rootfs` are refused with a sentence. Pulls, builds and pushes go
  through the workspace's proxy and the guard like any command. Images use the overlay store, in folders of the machine's layer
  disk (the agent's and root's), so an undo keeps them and a reset or a new runtime image removes them. With the
  container backend: off for every agent until an admin ticks it on that agent (the agent's
  `containers` setting; only an admin can change it, and each change leaves an audit row with who and when). Then that
  agent's commands in a person's own workspace can build and run containers with `podman` and `podman-compose` (every
  service on `network_mode: host`; `-p` publishing is ignored), and so can every command in a shared room whose agents include
  one with the box ticked: the room's machine has containers when any of its agents has them, for everyone in the room. A
  room's owner (an admin or not) who adds an agent with the box ticked turns them on for the room; taking the room's last such
  agent out, or unticking it, turns them off at once (its machine is stopped and made again without them at its next command). A
  room's machine still has no sudo and gives no one root: it is made as root with only `SETUID`, `SETGID` and `SYS_CHROOT`
  (what `newuidmap` and a build's `COPY` need) and no no-new-privileges, while every command runs as the agent's own user with
  no capability; `sudo` cannot even be run there (an empty file is bound over it, and over the image's rule), the image has no
  other setuid or setgid program, and the system's files stay root's. Its
  root is writable only on a runtime image whose system paths belong to root (on an older one it stays read-only, and nested
  containers cannot store images). What the box opens:
  that machine may make user namespaces (with mount namespaces), and inside one the agent holds every capability over the
  namespaces it makes, so it can mount file systems and `pivot_root` there (`mount`, `pivot_root`, `setns`); its `/proc`
  is not masked, so it can read more of the host kernel's own status files, though not kernel memory, and it still cannot
  change the host's kernel settings. Those are the kernel interfaces most Linux privilege-escalation bugs of recent years
  went through, so the wall between the agent and this computer is thinner: **keep the host kernel patched**, and tick the
  box only for an agent whose work needs containers. What stays: a new cgroup or network namespace is refused (nested
  containers share the machine's), so the agent cannot raise its machine's memory, process or CPU limits and has no network
  stack of its own to configure; the machine has no network interface (builds and pulls go through the workspace's proxy,
  the guard and the network switch), no `SYS_ADMIN` or `NET_ADMIN` over the machine itself, no device, and the same
  memory, process and CPU limits for everything inside it (a nested container's own `--memory` is
  not enforced; the machine's cap is); the kernel keyring, `bpf`, `io_uring` and the new mount API stay refused. Nested
  images live in the machine's writable layer with the `vfs` driver, which stores every layer whole (a 250 MB image can take
  about 900 MB), so watch the disk warning; an undo keeps them, a replacement of the machine removes them. Files a nested
  container writes into `/workspace` as a non-root user are owned by a high uid (20000 and up); a folder of such files can be
  removed only with `podman unshare rm -r`, also in a room. Unticking ends what runs in that agent's machines at once (in a
  person's own workspaces, and in each room's machine that has no other agent with the box ticked); each is made again with the normal seal at its next command (only `/workspace` is kept). If
  the sandbox can't be reached at that moment, the stop is not retried: a machine still running something (a nested
  `podman run -d`) stays up until its next command, a restart of the sandbox, or `Sandbox:AwakeHours`; and a command
  already on its way when the box is unticked can make a machine with containers that keeps them until that workspace's next
  request. Machines also share the sandbox account's host-wide quotas of user and mount namespaces, so a runaway machine can
  use them up (a count the kernel keeps, not a limit raised).
  Untick the box before downgrading the core below this version: an older core sends no flag, so a machine with containers
  would keep them. The box is refused while the sandbox cannot be reached, is older than its protocol 3, or runs a runtime
  image built before containers (`The sandbox's runtime image is from before containers; rebuild it (see the README) to
  turn them on.`): rebuild the runtime image (`sudo deploy/setup.sh`; on the container backend, step 4 of "The container backend (frozen)") and
  restart the sandbox service. Nothing else is needed: no new setting, account or install step.
- **Limits.** 2 GB of memory, 2 CPUs, 1024 processes and a 512 MB `/tmp` per container (see "Memory" below). A command
  runs for up to 180 seconds by default. An admin can raise an agent's command time (Agents → Command time, `CommandSeconds`,
  30 to 600 seconds) for a first `dotnet restore` or a large `apt install`; the call itself is given 30 seconds more, 630 at most.

**A person's own workspace has `sudo`.** Its commands still run as the user `agent` (uid 10001) with no capability,
but `sudo` works without a password, so the agent can `sudo apt install`, edit `/etc` or run a service. Shared rooms'
containers and scheduled checks' scratch workspaces have no `sudo` (a shared room's microVM has: see "sudo" above): their agent can write no system path (a scratch
workspace's root filesystem is read-only; a room's system paths belong to root, and its root filesystem is read-only on an
image from before the system-paths label), and their commands hold no capability. In a scheduled check's and a room's
workspace without containers no process can gain privileges; in a room's machine with containers `sudo` cannot be run and no
other program of the image is setuid or setgid, so only `newuidmap` and `newgidmap` gain a privilege there (to map the agent's own
range of ids). Root in a person's workspace holds seven capabilities (owning,
reading and writing any file, changing users, and signalling processes) and nothing more. It still cannot make a user
namespace or a mount, add a network interface or address (there is none but loopback, so unsetting a proxy setting
reaches nothing), raise its own memory or process limit, write `/etc/hosts`, `/etc/hostname` or `/run/.containerenv`
(read-only copies of fixed files: Podman's own are writable files on the sandbox account's shared runtime tmpfs, which root
could fill for every workspace), or change its network socket's folder (`/run/meshstead`, read-only: on the host the folder
is the sandbox account's, and a writable one would let root swap the socket for a link). A dev server there may listen on any
port, 80 included (the agent is told to use 1024 and up, which works in every workspace).

- **Container root is the sandbox account on the host** (the container backend only; a microVM's root is the guest's). A break out of the container runtime (runc, conmon, the kernel)
  from a person's workspace, or from a room's machine with containers (its init and its forwarder are container root), would land
  as `meshstead-sandbox`, which owns every workspace's volume and the Podman socket. As uid 10001 it would have landed on an
  unprivileged sub-uid, as it still would from a room's workspace without containers. Keep Podman, runc and the kernel patched. This is accepted
  for a single-owner install; separating container root from the sandbox account is planned before a public release.
- **The programs the sandbox runs inside a person's workspace are the agent's to replace** (with `sudo`, any of them): the
  command timeout, the kill of what is left of a command, the file listings, the undo check of whether a turn changed files,
  and the download zip. There they are cooperative, and what holds the agent is the container's limits and its removal: a
  turn's undo may say nothing changed when it did, and a download is what the agent's tools made. This is acceptable only
  because the workspace has one person; a shared room's container has no `sudo`, and its system belongs to root. In a shared room's
  microVM with sudo the same holds between its members.
- **The machine is kept, `/workspace` is what is safe.** What `sudo` changes outside `/workspace` (installed packages,
  `/etc`) lasts while the machine exists: it sleeps and wakes with it, and an undo or a restart of the sandbox service keeps
  it, but a new runtime image, a change to the sandbox's container settings, a machine that cannot start, or deleting the
  workspace replaces or removes the machine and discards it. Backups do not cover it. Prefer installs under `/workspace`.
- **Files root makes in `/workspace`** belong to root and may be setuid; a `podman volume export` backup holds them as
  they are. Extract such a backup without restoring owners (`tar --no-same-owner`).

**Memory:** each workspace container may use up to 2 GB (`Sandbox:MemoryMb`, `MESHSTEAD_SANDBOX_MACHINE_MB` in
`deploy/.env`; a ceiling, not a reservation), 2 CPUs and 1024 processes, with a 512 MB `/tmp`; checkpoint helpers keep 1 GB
and 256 processes. By default nothing limits how many workspaces run at once (one per person per agent). Set
`MESHSTEAD_SANDBOX_MEMORY_MB` (`Sandbox:TotalMemoryMb`) to the sandbox account's systemd memory cap below, less 1 GB, and
the sandbox refuses to start a machine that would take the running ones past it: the agent is told `This machine can't start
now: ...` and the machine can start once another goes to sleep. A sleeping machine holds no memory. On a 28 GB host, after Postgres, the core, the sandbox service and the system, about
20 GB is left for workspaces: ten at 2 GB. So that an overrun is stopped inside the sandbox account and never reaches
Postgres, cap the account's total with a drop-in for its user manager (`sudo systemctl edit user@<uid>.service`):

```ini
[Service]
MemoryMax=20G
MemorySwapMax=0
```

then check that it took with `systemctl show user@<uid>.service -p MemoryMax` (the workspaces' cgroups sit under that
unit, so its limit bounds them all).

Every workspace and helper container runs under Meshstead's own seccomp profile, which ships with the sandbox: no user
namespaces, no kernel keyring, no `bpf`, `userfaultfd`, perf events or mount calls. The service writes it into the
Podman socket's folder as `seccomp-<hash>.json` when it starts; there is nothing to install. Tools that sandbox
themselves with user namespaces (a browser's own sandbox, `bwrap`) need their no-sandbox option; rootless Podman or
Docker inside a workspace does not work.

**Undo and the danger check:** before a turn first changes a workspace, a copy is kept (the newest 10, for 7 days)
where the agent cannot reach it, and the person can undo that turn's changes from the conversation, and redo them.
Undoing an older turn also undoes the later ones, which are named first; in a shared room, undoing past someone
else's turn takes an admin. When the turn ends, the sandbox checks whether its files actually changed (a fingerprint
of every entry's name, size, times and mode, not its contents): a turn that only looked offers no undo and is in no
one's way. When that can't be checked (more than 200,000 entries, it takes over 10 seconds, or a folder in the workspace can't
be read), the card says the agent ran commands rather than that it changed files.

**Tags:** what an agent writes into a workspace keeps the tags of what it had read. A room's files that once
received tagged material are withheld from conversations that include someone the tag hides it from. This does not
wear off. Commands that match a short list of destructive patterns ask first. That list is a seatbelt: code in
Python or Node is not read by it.

**Not enforced yet:** a workspace has no disk quota, and each undo copy is a full copy. Keep the sandbox user's home
(Podman's storage) on a filesystem whose filling does not stop Postgres, or watch `podman system df -v` as that user.

**Known limits:** the zip a person downloads of a workspace is made inside the workspace's own container, by a script that
follows no links and takes only regular files. That holds for the script's own output, but not against a hostile agent process
in the same container (same user): it can open the zip wrapper's `/proc/<pid>/fd/1` or stop and resume the wrapper and so inject
bytes into the stream. It cannot reach anything outside the workspace it already controls, but a downloaded zip from a workspace an agent
has used should be treated as the agent's files, not as trusted output. This is a recorded and accepted threat; closing it would
mean running the zip in a fresh helper container with the workspace mounted read-only.

**Approvals:** a card can be answered Approve once, Allow for this reply, or Always allow. "Always" makes a rule that
belongs to the person who asked, covers only the one thing the card named, and applies only when that person is
asking and names the agent with `@` (or is in a private room, or is the only person there and one agent answers); it is listed under "Always allowed" and can be taken back there. Things only an admin may grant, and things
that are refused outright, never offer it.

**`web_fetch`:** an address carrying a key is always refused. An address the agent wrote itself asks first in a shared
room; in a person's own private chat with the agent, and in their own
jobs, it is fetched without asking. Known and accepted: a hostile page can still steer which of its links is followed.

**For contributors:** the seal suite needs rootless Podman for your own user — `sudo apt install podman uidmap
passt`, then `systemctl --user enable --now podman.socket` (on WSL, `[boot] systemd=true` in `/etc/wsl.conf`
first). It builds the runtime image on first run (a few minutes: the image is about 1.6 GB). Postgres for the tests still comes from Docker
or `MESHSTEAD_TEST_PG`, as before.

The profile workload tests are skipped unless `MESHSTEAD_TEST_NETWORK=1`. They need the internet (the npm registry, PyPI, Debian's mirror, NuGet, mcr.microsoft.com) and pull the .NET SDK image once (about 930 MB). A change to the seccomp profile (`src/Meshstead.Sandbox.Containers/Seccomp/`) or to `deploy/sandbox-runtime.Dockerfile` requires a passing network run:

```
MESHSTEAD_TEST_NETWORK=1 dotnet test --project tests/Meshstead.Sandbox.Containers.Tests --filter-class "*ProfileWorkload*"
```

Paste the run's summary line (total, failed, succeeded, skipped) into the pull request.
