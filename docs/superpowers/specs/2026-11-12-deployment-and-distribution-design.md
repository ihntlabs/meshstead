# Meshstead: deployment and distribution (design)

Date: 2026-11-12. Developer: IHNT Labs. Targets release 0.2 ("installer + doctor" in
`docs/release-0.1.0.md`, "Later") for the self-host half; the hosted half is later and is designed here only
far enough that the self-host work does not have to be redone. Builds on today's deployment (`README.md`,
"Deploying" and "The sandbox"; `deploy/compose.yaml`, `deploy/backup.sh`, `deploy/backup-workspaces.sh`) and
on the dev-workspaces design (`2026-11-12-dev-workspaces-design.md`, "dev design" below). The six-point
direction in "Direction" is the owner's. Everything else is this design's call. Nothing here is built.

## Why

Installing Meshstead today means cloning the repository, building three images, editing `.env` by hand,
creating a host user, enabling linger and a Podman socket, building a fourth image inside that user's storage
through a temporary folder, writing a systemd unit, and reading a log to find the setup link. Upgrading is
a backup script and a rebuild. Every step is documented and each one is a place to stop.

The tools Meshstead is compared with install in one command. For a public tool that is the bar.

The second aim is "Meshstead as a service": some people will want it run for them. The way to offer that
without a second product is to make a hosted customer's Meshstead **the same thing a self-hoster installs**:
same images, same compose shape, same operations. Then every hour spent on install, upgrade, backup and
diagnosis pays twice, and a customer can leave with a backup and restore it on their own box.

## Direction (*owner*)

1. Published, digest-pinned images per release on a registry. Nobody builds.
2. A single-binary `meshstead` CLI: `install`, `doctor`, `upgrade`, `backup`, `restore`.
3. HTTPS built in, through Caddy in the stack; a bring-your-own-reverse-proxy mode.
4. The sandbox is optional. The app works without it.
5. Later: a `.deb`, cloud-init and Proxmox templates.
6. Hosted: one cell per customer, each a normal install; a Postgres cluster with a database per customer;
   sandbox isolation in microVMs; a small control plane that drives the same CLI operations.

## Goals, non-goals, anti-goals

**Goals**

1. From a fresh supported host to a setup link in the terminal: one command, a few questions, under ten
   minutes, no repository, no build, no log reading.
2. An operator who is not a container expert can tell what is wrong and what to do from `doctor` alone.
3. An upgrade either completes or leaves the install as it was, without the operator deciding which.
4. A backup is one set that restores a whole install, on the same host or another.
5. The hosted service runs the released artifact unmodified.

**Non-goals**

- Kubernetes, Helm, or a multi-node core. Meshstead is single-instance by design (`DurabilityMode.Solo`).
- Windows or macOS as a server host. (Local development is unchanged.)
- Managing the operator's DNS, firewall or mail.
- Building the hosted control plane now.

**Anti-goals**

- A hosted fork, or behaviour in the core that checks "am I hosted".
- An installer that changes the host as root without saying what and asking first.
- Telemetry or any call home that the operator did not turn on.
- A CLI that is the only way to run Meshstead: the compose file it writes stays readable and usable by hand.
- Secrets on a command line, in a log, or in a diagnostic bundle.

## Components

### 0. Where things live (Jeff, 2026-11-12)

IHNT Labs is a lab with several products, so Meshstead's public addresses sit under a per-product name on
the lab's developer domain. They are fixed now because installs will call some of them for years.

| What | Address | Rule |
|---|---|---|
| The lab (about, products, contact, legal, later hosted sign-up) | `https://ihntlabs.com` | — |
| Meshstead's docs | `https://meshstead.ihnt.dev` | may move later; old links redirect |
| The installer | `https://get.ihnt.dev/meshstead` | stable |
| The release manifests (§1) and update notices (§8 decision 4) | `https://updates.ihnt.dev/meshstead/` (latest at `manifest.json`, each version at `<version>/manifest.json`) | **never moves**: every install reads it |

Source and packages live under the lab's accounts: the repository at `github.com/ihntlabs/meshstead`, images at
`ghcr.io/ihntlabs/meshstead-<image>`, npm packages under `@ihntlabs/`, and NuGet packages under a reserved
`Meshstead.*` prefix owned by the `ihntlabs` account (prefix reservation to be requested before the first publish).

The CLI and the core take the manifest base from one constant beside `ProductAttribution`, overridable for
forks and air-gapped mirrors. The next product follows the same pattern (`<product>.ihnt.dev`,
`get.ihnt.dev/<product>`, `updates.ihnt.dev/<product>/`).

### 1. Released images and the release manifest

**What.**

- Four images per release: `core`, `sandbox` (the service), `runtime` (what a scratch workspace runs in)
  and `dev` (what a dev workspace runs in). Built in CI for amd64 and arm64, pushed to a public registry,
  signed, each with a software bill of materials.
- A **release manifest** per version: a small signed document listing the four digests, the Postgres and
  Caddy images by digest, the version this release can upgrade from, whether it rebuilds projections,
  whether it needs no turn running, and the schema version of the generated configuration.
- The compose file refers to images by digest, taken from the manifest. A tag is never what runs.
- The `runtime` and `dev` images are pulled into the sandbox user's Podman storage by the CLI. This replaces
  the build-in-a-temporary-folder step.
- Core and sandbox are released together and check each other's version at startup, as they do now.
- Base images in every Dockerfile are pinned by digest, and installers inside them by version and checksum
  (the dev design asks the same of the dev image).

**Why.** Building on the host is the slowest and most fragile part of today's install. A digest is the only
reference that means the same bytes tomorrow, which upgrade and rollback both depend on.

**Cost.** A release pipeline (multi-arch builds, signing, manifest), registry storage, and discipline:
a release is immutable. Air-gapped installs need `meshstead images save` and `load`; cheap to add.

**Tests.**
- CI installs from the published manifest on a clean machine with no source tree.
- A tampered manifest or an image whose digest differs is refused, with the reason.
- The arm64 images pass the same smoke suite as amd64.

### 2. The `meshstead` CLI

One static binary per architecture, with a checksum and signature beside it. It owns four things on the
host: a configuration directory (the generated compose file, the environment file, the installed manifest,
the previous manifest), the systemd units, the backup directory, and nothing else. Every command has
`--json` output and can take its answers from a file, so that templates and the hosted control plane drive
it without a terminal.

It runs as the operator and elevates only for named steps. Before each one it prints the exact change and
asks; `--yes` accepts all for unattended use.

#### `install`

1. **Host checks**, before anything is changed: distribution and version, architecture, cgroup v2, memory
   and disk, a container engine and compose at a supported version, clock, the ports the chosen mode needs,
   and (for a public address) that the name resolves to this host.
2. **Questions**: the public address, the HTTPS mode (component 3), whether to enable the sandbox
   (component 4), where backups go.
3. **One-time root work, after asking**: a service user that owns the configuration; for the sandbox, the
   sandbox user, its sub-uid and sub-gid ranges, linger, its Podman socket, and the cgroup delegation
   drop-in when the CPU controller is missing.
4. **Configuration**: the compose file and the environment file, mode 0600, with generated secrets
   (component 6).
5. **Pull** the images, by digest.
6. **systemd units**: the stack; a boot unit that waits for the Podman socket before starting the sandbox
   (today's hand-written oneshot); a nightly backup timer.
7. **Start**, wait for health, then **print the setup link** (and a QR code), by asking the core for it.

It can be run again: each step checks before it acts, and a half-finished install continues.

#### `doctor`

A list of checks, each a small unit with four parts: what was checked, what was found, why it matters, and
the exact command or setting that fixes it. Plain words, no stack traces. Groups:

- **Host**: engine and versions, cgroup controllers, disk and memory headroom, clock.
- **Stack**: containers running and healthy, image digests match the manifest, restart loops, units enabled.
- **Reachability**: the public address resolves and answers, the certificate and its expiry, forwarded
  headers arrive, WebSocket upgrades pass, the passkey host matches the public address.
- **Database**: reachable, schema at the release's version, projection lag, disk.
- **Sandbox**: user, linger, socket, sub-uid ranges, Podman version, images present, the seal self-test,
  core-to-sandbox token and version; when the sandbox is off, what enabling it involves.
- **Backups**: the last one, its age and size, whether the last verification passed, off-box copy.
- **Configuration**: unknown or missing settings, file modes, secrets readable by the sandbox user.

`doctor --bundle` writes a support archive with secrets and message content removed. Admin → System in the
app shows the same checks that the core can see for itself.

#### `upgrade`

Today's backup-then-rebuild, made a single transaction as far as that is possible. See "Upgrades and
migrations" for the limits.

1. Fetch and verify the target manifest; refuse if the installed version is older than it can upgrade from,
   and name the intermediate release to go through.
2. Preflight: disk for the backup and the images, `doctor`'s blocking checks, and whether the release needs
   no turn running or waiting on an approval.
3. Pull the new images while the old ones still serve.
4. Enter maintenance: the core stops taking new turns and lets running ones finish, to a time limit.
5. Back up (component 5) and keep the current manifest and configuration as the rollback copy.
6. Stop the core; run the new image's **migrate** step as a one-shot; start the new stack.
7. Health gate: the core reports the target version, the schema is current, the sandbox handshake passes,
   and a scripted smoke request succeeds.
8. Pass: leave maintenance, record the new manifest, prune old images later. Fail: **roll back
   automatically** (previous images, previous configuration, the database from step 5), leave maintenance,
   and say what failed.

`backup` and `restore` are component 5.

**Why a CLI and not a script.** The steps have state (what is installed, what was there before), need
versioned configuration migrations, and must be driven by other programs. A shell script is how this
started; it does not carry rollback or a machine-readable result well.

**Cost.** A second shipped artifact with its own release, tests and compatibility promise: a CLI at version
N must upgrade an install from every supported older version. Support burden moves from "the README" to
"the host matrix".

**Tests.**
- Install on fresh virtual machines of each supported distribution, with and without the sandbox, in each
  HTTPS mode, in CI. The setup link works and no source tree is present.
- Running `install` twice changes nothing the second time; killing it at each step and re-running finishes.
- Each `doctor` check has a test that breaks the thing it checks and asserts the finding and the fix text.
- `doctor --bundle` on an install seeded with known secrets contains none of them.
- Every root action appears in the printed plan before it runs; declining one stops with nothing changed.

### 3. HTTPS

Three modes, chosen at install and changeable later.

- **Built in (default for a public address).** Caddy runs in the stack, holds ports 80 and 443, obtains and
  renews certificates by itself, and forwards to the core. The core trusts forwarded headers from Caddy's
  network only.
- **Bring your own reverse proxy.** The core listens on a loopback or chosen address. The operator's proxy
  terminates TLS. The install asks for the proxy's address to trust, and ships tested examples for Caddy,
  Traefik and nginx, including WebSocket and the preview hosts.
- **Local.** `localhost` only, no certificate, for trying it out. Passkeys work on `localhost`.

**Preview hosts** (dev design, component 7) need a certificate for every `<label>.<preview domain>`:

- First: Caddy's on-demand issuance, with the core answering whether a preview host is real before a
  certificate is requested. This needs a wildcard DNS record and no DNS credentials. It is limited by the
  certificate authority's rate limits, so it suits a home install with a handful of previews.
  *(prove first: D1)*
- Later: DNS-01 for one wildcard certificate. This needs DNS provider credentials and a Caddy image built
  with that provider's module; publish an image with a short list of common providers, and document
  building another. This is the workplace and hosted path.

**Why.** Certificates are where self-hosting most often stalls, and passkeys require a secure origin.

**Cost.** Ports 80 and 443 on the host; one more container; a published Caddy image to maintain once DNS-01
arrives. An operator who already runs a proxy is not forced to change.

**Tests.**
- Against a test certificate authority in CI: issuance, renewal, and a failed challenge that `doctor`
  explains.
- In each mode: sign-in with a passkey, a live-update connection, and the client address the core records.
- A forwarded header from outside the trusted network is ignored.
- On-demand: a request for a host the core does not know gets no certificate.

### 4. The sandbox is optional

**What.**

- The sandbox service is a compose profile. Without it the stack is `core`, `postgres` and (optionally)
  Caddy, and no sandbox setting is required. Today every compose command fails until four sandbox values
  exist; that goes.
- The core treats "no sandbox" as a normal state: workspace tools are not offered to agents, Admin →
  Sandbox says it is off and how to turn it on, and nothing logs an error.
- `meshstead sandbox enable` does the root work of install step 3, pulls the workspace images, turns the
  profile on and restarts. `disable` turns it off and keeps the workspaces.
- Later, the same command installs the sandbox half on a **second host**, with the core reaching it over
  an authenticated, encrypted connection. The dev design's storage and capacity limits are the reason some
  installs will want this; the hosted cell needs it too.

**Why.** The sandbox is the hardest part to install and the only part that asks for root. Someone trying
Meshstead for chat should not meet it first.

**Cost.** Two supported shapes to test. Some features (code, files from workspaces, dev rooms) are absent
until enabled, and the app must say so where a person would look for them.

**Tests.**
- A no-sandbox install passes the full suite except workspace tests, with no sandbox error in the logs.
- Enable, use a workspace, disable, enable: the workspace's files are still there.
- An agent whose tools include workspace tools, on a no-sandbox install, is told plainly they are off.

### 5. Backup and restore

**What.** One command makes one dated **backup set**:

- the database dump;
- the Data Protection key ring (without it, stored model keys and sessions cannot be read);
- the shared files;
- workspace volumes (run as the sandbox user, as today's second script does); optional per run;
- the configuration and the installed manifest;
- an index with checksums, sizes and the version that wrote it.

Retention by count and age. An off-box copy to a destination the operator sets, encrypted before it leaves
when a recipient key is configured. `backup --verify` restores the newest set into a throwaway database and
checks it opens at the right version.

`restore <set>` stops the core, restores each part, and starts it. It refuses a set written by a newer
version. Restoring on a new host after `install` is the supported way to **move** an install, and the way a
hosted customer leaves. If the public address changes, it warns that passkeys are bound to the old one.

**Why.** Today the parts are three files, two scripts, two crontabs and a five-command restore. A backup
nobody has test-restored is a hope.

**Cost.** Disk for sets; verification time nightly or weekly; an encryption key the operator must keep.

**Tests.**
- Round trip to a different machine: sign in with an existing passkey (same address), read old messages,
  use a stored model key, open a shared file, find a workspace's files.
- A set with one corrupted part fails verification and names the part.
- Restore of a newer set on an older version is refused before anything is touched.

### 6. Secrets

- **Generated at install**, never chosen by the operator: the database password and the core-to-sandbox
  token. The setup token is generated by the core, as now, and travels only in the link's fragment.
- **Where they live.** One environment file, mode 0600, owned by the service user, in a directory the
  sandbox user cannot enter. The CLI checks this on every run and `doctor` reports any drift.
- **Never shown.** Not on a command line, not in logs, not in `--json` output, not in a bundle.
- **Model keys** stay in the database, encrypted by the key ring, entered in the app.
- **DNS credentials** (for DNS-01 certificates) live in the same environment file and are given to Caddy only.
- **The key ring** is a secret equal to the database and is in every backup set. An option to wrap it with
  a key held outside the data volume (a file on other storage, or a key service) is added for workplace and
  hosted installs.
- **Rotation.** `meshstead secrets rotate` for the database password and the sandbox token: writes the new
  value, updates both sides, restarts, and checks health.
- **Hosted.** Each cell's secrets are created at provisioning and held in the platform's secret store, one
  scope per cell. The control plane can place them; it cannot read a cell's database or key ring in normal
  operation, and operator access to a cell is logged and visible to the customer.

**Tests.** A scan of every CLI output path and log for seeded secret values. The sandbox user cannot read
the environment file or the backup directory. Rotation under load leaves no failed request after restart.

## Upgrades and migrations

What changes in an upgrade, and what each means for rollback:

- **Relational schema (Identity).** Migrations run in the migrate step. Forward only.
- **Marten schema** (document tables, indexes, event store functions). Applied in the migrate step as an
  explicit "apply all configured changes", not lazily on first use, so a failure happens before anything
  serves. Releases keep these changes additive.
- **Events** are append-only and permanent. New code must read every old event; a changed event gets a new
  version and an upcaster, never an edit in place. Old code cannot read events it has never seen.
- **Projections.** A changed projection is rebuilt from events. The manifest says when a release rebuilds
  and roughly how long per million events; the health gate waits for inline projections and reports
  progress on asynchronous ones, which may finish after the gate.
- **Durable messages.** Every durable message type carries an alias (a test enforces it), so a queued
  message is found after an upgrade. A release that cannot carry a waiting turn says so in the manifest and
  preflight makes the operator wait or cancel.
- **Configuration.** The environment and compose files have a schema version. The CLI migrates them and
  keeps the old copy. Operator changes belong in an override file the CLI never writes.
- **Postgres major versions** are never changed by an ordinary upgrade. A separate, explicit command does a
  dump and restore into the new version with its own rollback.

**Rollback limits, stated plainly.**

- *Before the health gate passes*, nothing a person did is in the new database, because the core was in
  maintenance. Rollback restores the pre-upgrade dump and the old images, and loses nothing.
- *After the gate passes*, people are writing events the old version may not understand. There is no
  automatic rollback from here. Going back means restoring the pre-upgrade set and losing what was done
  since; the CLI offers it only with that sentence and a typed confirmation. The better answer is a fixed
  release.
- *Skipping releases* is allowed only as far as each manifest's "upgrades from" reaches; the CLI walks
  through the required stops.
- *The sandbox* upgrades with the core. Workspace containers are replaced when their seal changes (the dev
  design accepts this); workspace files are untouched.

**Tests.**
- For each supported older release: seed data with that release, upgrade, and run the suite.
- Inject a failure at each of steps 6 and 7; the install ends on the old version with the old data and a
  clear message, and a second attempt works.
- A release with a new event version: old streams read correctly; the upcaster has a test per old version.
- An upgrade started with a turn waiting, on a release that forbids it, is refused in preflight.
- Configuration from each older schema version migrates to the current one and the override file is intact.

## Hosted: cells

A **cell** is one customer's Meshstead: a normal install, from the same manifest.

**Shape.**

- **Core and sandbox service** run from the released images with the same compose shape.
- **Database.** A managed Postgres cluster, one database and one role per customer, with connection limits
  and a pooler in front. The cell's connection string is the only thing that differs from a self-host.
- **Sandbox isolation.** Each customer's sandbox half (the service, its rootless Podman, its workspaces)
  runs inside its own microVM. Two customers never share a sandbox account or a kernel. Inside the VM it is
  the same sandbox a self-hoster runs, so the dev design applies unchanged, and its per-org stronger-runtime
  option is unnecessary in hosting.
- **Addresses.** One host name per customer on the service's domain, and that customer's preview hosts on
  a separate registrable domain, with wildcard certificates by DNS-01.
- **Backups.** The same backup set, per cell, to object storage, on the same verify schedule.

**The control plane** is small and separate, with its own database. It keeps a registry of cells (customer,
version, placement, state) and drives the CLI's operations through an agent on each host: provision
(`install` from an answer file), DNS and certificates, `doctor` on a schedule, `upgrade` in waves, per-cell
`backup` and `restore`, suspend, delete. It holds no customer content.

**Upgrade waves.** The developer's own cell first, then a canary ring, then the rest in batches. A failed
health gate rolls that cell back and halts the wave. This is component 2's `upgrade`, run many times.

**Why cells and not one shared multi-tenant core.**

- **One code path.** The hosted product is the released artifact. A shared core would be a second system
  with tenancy in every query, and self-hosters would run code the developer does not operate.
- **The sandbox wall belongs at the hypervisor.** Agents run code. Separating customers by rootless users
  on one kernel is the wrong boundary for strangers; a VM per customer is one that can be reasoned about.
- **Visibility rules do not carry a customer wall.** Meshstead's privacy model decides who in one
  organization may see what. Making the same rules also separate customers means any visibility bug is a
  cross-customer leak. With cells, it cannot be.
- **It matches the design.** The core is single-instance on purpose. Cells scale by adding cells.
- **Operations per customer.** Restore one customer, upgrade in waves, place by region, export by handing
  over a backup set, delete by destroying a cell.

**What it costs.** A fixed footprint per customer, however small (measure the idle core before pricing);
many small databases to migrate; more moving parts for the control plane. Stopping idle cells and waking
them on a request is the later answer to the footprint.

**Hosted-only needs, and where each lives.**

| Need | Where | Note |
|---|---|---|
| Single sign-on | In the core, for everyone | Workplace self-hosters need it too; no hosted-only code |
| Usage metering | Core exposes totals; control plane reads them | Tokens (already counted), sandbox time, storage; numbers only, never content |
| Model keys | Customer's own, as today; or platform keys through a gateway | A platform key is never placed in a cell; the gateway issues a per-cell key with a budget |
| Export my data | `backup`, delivered to the customer | Restores on a self-host: leaving is a supported path |
| Delete my data | Cell teardown after a grace period | Backups expire on a stated schedule; the customer gets a confirmation |
| Egress abuse limits | Per-cell network policy outside the VM | Rate and volume caps, mail ports closed; in addition to the dev design's proxy |
| Status page | Outside the service's own infrastructure | Fed by the control plane's `doctor` results |

**Tests (when built).** A cell from an answer file passes the self-host suite. One cell cannot reach
another's VM, database or address. A wave halts on an injected failure. A cell's backup restores on a plain
self-host. Deleting a cell leaves no volume, database, DNS record or secret.

## Prove first

| # | Claim | Check | If it fails |
|---|---|---|---|
| D1 | On-demand certificates with a core "is this host real" check serve preview hosts within rate limits for a home install | Stand up Caddy against a test authority; open twenty previews; read the issuance count and latency | Previews on public home installs wait for DNS-01; `*.localhost` remains |
| D2 | A static CLI binary runs on every supported distribution and architecture without extra packages | Build it; run `install` in CI on each | Narrow the matrix or change how the binary is built |
| D3 | The Marten schema can be applied in a one-shot step with the core stopped, and the core then starts without applying anything | Run it against a seeded older database; start with schema auto-apply off | Keep apply-at-startup, and make the health gate the failure point |
| D4 | The core can enter and leave a maintenance state that lets running turns finish and holds new ones | Build the smallest version; upgrade under load | Preflight requires no turn running, for every upgrade |
| D5 | The sandbox half runs unchanged inside a microVM with acceptable start time and file performance | Run the seal suite and a dev-workspace build inside one | Use a full VM per customer; revisit cost |
| D6 | One Postgres cluster holds several hundred small Marten databases behind a pooler | Create them; run migrations and idle connections | A cluster per group of cells |

## Order of work

**Self-host first.**

1. Release pipeline: the four images, digests, signing, the manifest. Compose refers to digests.
2. Sandbox as a profile; the core's "no sandbox" state.
3. CLI `install` in bring-your-own-proxy and local modes, with the sandbox root work and the setup link.
4. CLI `backup` and `restore` with the single set and verification.
5. CLI `upgrade` with maintenance, the migrate step, the health gate and automatic rollback.
6. CLI `doctor`, and Admin → System.
7. Built-in HTTPS with Caddy; on-demand certificates for preview hosts after D1.
8. Secrets rotation; key ring wrapping; air-gapped image save and load.
9. `.deb` (installs the CLI and units), then cloud-init and Proxmox templates. Each is a wrapper that runs
   `install` from an answer file; none has its own logic.

**Hosting later.**

10. Sandbox on a second host, over an authenticated connection.
11. DNS-01 and wildcard certificates.
12. Single sign-on in the core.
13. External database support as a first-class install option; D6.
14. The sandbox half in a microVM; D5.
15. The control plane: registry, provisioning, waves, per-cell backup. Then metering, the key gateway,
    export and delete, egress limits, the status page.

## Open decisions for the owner

1. **What the CLI is written in.** A .NET ahead-of-time binary keeps one toolchain and can share
   configuration and manifest types with the core; Go is the usual choice for static binaries.
   *Recommendation:* .NET, subject to D2.
2. **One container engine or two.** Today the stack runs on Docker and the sandbox on rootless Podman, so
   an install needs both. Running the stack on Podman as well would mean one engine and native systemd
   units. *Recommendation:* keep Docker Compose for 0.2 so the installer ships; revisit Podman-only once it
   has.
3. **Supported hosts for 0.2.** *Recommendation:* current Debian and Ubuntu LTS on amd64 and arm64, with
   the sandbox supported only where the distribution's Podman meets the dev design's version. Others get
   a clear "unsupported, may work" from `doctor`.
4. **Update notices.** Whether the app tells an admin a new release exists. *Recommendation:* off by
   default; when on, the core fetches the public manifest and sends nothing about the install. No other
   call home, ever.
5. **What is open.** Whether single sign-on and the control plane are in the open-source project.
   *Recommendation:* everything that runs inside a cell is in the open project, including single sign-on;
   the control plane is a separate repository whose licence is the owner's choice.

## Left to the builder

- The registry, the signing method, and the manifest's exact format.
- The configuration directory layout, unit names, and how the CLI records what it has done.
- The supported minimum versions each host check enforces, and the wording of every `doctor` finding.
- How the core exposes maintenance, version, schema state and the setup link to the CLI.
- The backup set's container format, encryption tool and default retention.
- The smoke request the health gate uses, and its time limits.
- Which DNS providers the published Caddy image includes.
- The answer-file format shared by templates and the control plane.

## Decided (owner, 2026-11-12)
1. The CLI is a .NET native (ahead-of-time) binary, subject to D2.
2. **Podman only.** The installer targets rootless Podman for the stack as well as the sandbox, ideally with Quadlet systemd units, so no Docker. Letting the hoster choose an engine is rejected as too complex. This must be proved first: the whole stack runs as rootless Quadlet units, starts on boot, and keeps its health checks and backups. Fallback, only if that fails: Docker Compose for the stack in 0.2.
3. Supported hosts for now: Debian and Ubuntu LTS on amd64 and arm64.
4. Update notices are off by default. When on, they fetch only the public manifest.
5. Everything inside a cell is open source, single sign-on included. The control plane is a separate repository; its licence is still to be chosen.
