# Roadmap

Written 2026-11-20. Order matters: take the first item that is not done. Sizes are rough token costs for the whole item
(implementation, review, one fix round), because the owner's budget is tight; "strong" means the strongest model you have.

## State

- Code on origin/dev: `2e3c7e35`. Live is deploy 39 (`c4c34da`: basic and private memories, PR #244, and everything before it). Merged
  but **not deployed**: provider fallback (PR #247, `46f8d28`); PR #248 is docs only.
- Live on APPSVR2: see "Live" at the end of this page (updated at each deploy).
- Test accounts and hosts: see `deployment-reference.md`.

### What exists in the microVM backend (merged, behind `Sandbox:Backend`)

Seam (`IMachineBackend`, `IWorkspaceStore`, `IEgressPlacement`, neutral `SandboxRunner`), `MicroVmBackend` (cloud-hypervisor
children of the service, block-device root plus a per-workspace sparse ext4 image, own guest agent over vsock), `MicroVmDoctor`
and `BackendSelection`, `deploy/setup.sh` (it was `deploy/vm/setup.sh` + `deploy/build-runtime.sh`) + `deploy/compose.microvm.yaml`, takeover and
quarantine of a compromised guest, egress over hybrid vsock with a forwarder in the guest, and crash-safe workspace undo/redo.
Not built: sleep/wake beyond what exists, nested containers in a guest, migration and backups (backups are built since; see T13). Read the plan
for the why.

## Work, in order

### 1. First microVM deploy: DONE and verified 2026-11-20

Deployed (details under "Live"). The sandbox reports `Isolation: microVM`, "Every microVM check passed", and the hardening checks
passed. The remaining checks are now done:

- A real UI turn as the test person "Claude" in a private Bill chat ran three separate terminal calls. All exited 0: a file was
  written and read, `curl` reached `https://example.com/` through `example.com:443`, and a later call read the same file and
  reported guest kernel `6.16.9+`. This proves the allowed egress path and persistence across calls, not only the refused path.
- The refused checkpoint is visible through the API with `canUndo: false`, `canRedo: false`, `whyNot: null` and
  `changedFiles: false`; the current `WorkspaceUndo` component renders no card for it. Item 3 must add the intended no-undo
  changed-files card rather than assume a no-button variant already exists.
- Jeff approved pinning the installation. `.env` now has `MESHSTEAD_SANDBOX_BACKEND=microvm`; the recreated sandbox is healthy
  and still reports `isolation: microvm` with every check passed. The configured semantics are to refuse to start rather than
  fall back to containers; that refusal path was not exercised.
- The preview warning was corrected in PR #175 and deployed in deploy 15: it now says "microVM preview: no undo yet."

### 2. Small product fixes (each under 0.3M)

- DONE, PR #173 and deploy 15: P-1 retries `PodmanBackend.InspectAsync`, `RemoveContainerAsync` and
  `PodmanExecSession.ExitCodeAsync` once when an idle-exiting `podman.socket` drops the request with `HttpRequestException`.
  Other errors are not retried; persistent transport failures stay failure-closed.
- DONE, PR #174 and deploy 15: `DatabaseBlipTests` waits for the error-queue Error log line because Wolverine records the
  tracked-session event just before writing that line. The full Web suite is green.
- DONE, PR #175 and deploy 15: `MicroVmBackend.PreviewWarning` is now "microVM preview: no undo yet."
- mise `curl` timeout in the runtime image (a PR was started; check the branch list).
- README threat-model read-through against what is now built.

### 3. What a turn changed, and a files panel: DONE and deployed 2026-11-22

Design: `docs/superpowers/specs/2026-11-20-workspace-changes-design.md`. Plan PR #177; implementation PRs #178-#181. The
manifest baseline/diff and changed-files card, three authorized read-only endpoints, desktop/phone files panel and protocol-5
fingerprint retirement are merged and live as deploy 16 (`e71eae1`). Exact-revision backend/frontend gates, real container
Playwright, live microVM manifests and live desktop/phone UI all passed. Core+sandbox deployed together. Item 4 is complete;
the next feature is item 5.

### 4. Undo on microVMs: DONE and deployed 2026-11-22

PR #183 merged as `1d18a17` and shipped in deploy 17. The finished implementation freezes and thaws a running guest, makes a
reflink-or-sparse image copy under the key lock, restores through fsynced partial/atomic renames, keeps the only redo copy safe,
enforces the disk floor and sweeps owned partial files. Independent reviews closed the original Critical/Important findings and
approved the current-dev integration; the exact merge passed the full backend/frontend gate. Jeff confirmed Undo in the real UI
on APPSVR2. PR #184 then added `Undoing…`/`Redoing…` spinner feedback and disabled the controls during a restore; it merged as
`0789a26` and shipped in deploy 18 after another exact-merge full gate. Live Undo and Redo both showed their busy state and
returned to the correct next action.

### 5. Credentials and git without a direct mount: deployed 2026-11-24, accepted on real GitHub

Design `docs/superpowers/specs/2026-11-23-credential-brokered-git-design.md`, plan
`docs/superpowers/plans/2026-11-23-credential-brokered-git.md`. PR #186 (and the undo fix, PR #187) merged and shipped as deploy
19 (`1c7cca8`). The owner ran the acceptance with a disposable private repository and a fine-grained PAT entered only in Settings:

- A real agent turn cloned, committed and pushed; a second clone held the commit. GitHub showed it; Network activity recorded
  3, 2 and 3 brokered requests. A second push followed, and a `git pull` was asked for; the pull's own output was not recorded.
- A branch deletion written over two lines raised the `delete-remote` card; denied, and the branch stayed on GitHub.
- With the connection removed, a private clone failed and a public clone worked; no connection and no sealed secret remained.
- While connected: 141 database columns and both container logs held no token.

Left open: an agent can push but not open a pull request or read checks; another member's overlapping command can refuse a clone
part way in a shared room; the push cards read the command's text, so a push inside a script or Git config is not seen.

### 5a. Next, in this order (owner, 2026-11-24; revised the same day after the spike)

0. DONE: the one-day microsandbox spike. Decided: stay on cloud-hypervisor. The install steps that hurt come from rootless Podman
   on the host, which cloud-hypervisor does not need to run, so changing the VM tool would not remove them; microsandbox's own
   process has no confinement, and about 2,000 of our lines would go, not 5,000. Undo was equal, large writes 3 to 4 times slower.
   Not tested: a clean-VM install, Docker and its AppArmor profile, macOS, Windows. (Kata and gVisor were tried 2026-11-17 to 19.)
1. DONE: `gh` in the workspace, protocol 7 (PR #193, deploy 20). Proven on real GitHub: the owner's agent Scout opened a pull request for him (owner, 2026-11-28). Below is what was decided.
   The GitHub loop: open a pull request, read its checks, a commit identity, and a clear message when GitHub is not connected.
   Agents should not be limited in what they can do there (owner): the direction is `gh` in the workspace with the core signing its
   requests, not a few fixed tools. Found before the design: GitHub lists the Checks API as a gap of fine-grained tokens (Actions
   runs and commit statuses work); merging needs Contents write, which a token that pushes already has. Not tried with a real token.
   Design approved and merged (PR #191): `docs/superpowers/specs/2026-11-24-github-gh-design.md`; it is an exception to the freeze.
   Plan: `docs/superpowers/plans/2026-11-24-github-gh.md`. Merging asks first (owner).
   Later, not now (owner's idea): a GitHub App per installation, so an agent can have an identity of its own (its pull requests can
   then be approved by a person, and branch rules can stop it and not the person) and people can sign in instead of making a token.
   Working as the person stays the default. Open: who may use an agent's own identity in a shared room. Not checked against GitHub.
2. T12: containers inside a VM: BUILT 2026-11-27 (branch `design/t12-nested-containers`; spec `2026-11-27-containers-in-microvms-design.md`, plan of the same date). Every microVM workspace with sudo runs containers: the overlay store on folders of the layer disk, `docker` as Podman, and compose files as written through `deploy/vm/meshstead-compose` (podman-compose 1.3.0 patched in process: every service on the machine's network, its names on 127.0.0.1, no pods, healthchecks run while compose runs). Left for later: containers in a room without root (its root is nosuid, so newuidmap has no capability), and real container networks with `-p` (a guest kernel with a bridge and netfilter: Debian's cloud kernel, not tried).
3. DEPLOYED 2026-11-29 (PR #237, deploy 37; spec `2026-11-28-simple-install-design.md`, plan of the same date): the simple install. `sudo deploy/setup.sh` (safe to run again: secrets, the sandbox's number and folder, KVM, the images, the secrets
   key), then `docker compose up -d`; no host account, host Podman, cgroup delegation or boot unit. microVMs by default (T14): `auto`
   runs them where the sandbox is given KVM and otherwise runs no backend, and Admin says why; it never falls back to containers.
   The container backend is frozen behind `compose.containers.yaml`. HTTPS by `--domain` (`compose.https.yaml`, Caddy), your own proxy
   or `tailscale serve`. Docker or rootful Podman (rootless is a follow-up: its blockers are in the spec). The images build with the
   engine, in setup, and compose no longer needs the sandbox settings on a server without KVM. Left: Task 8 of the plan, the owner's
   merge, then this host's move to the layout (its `.env` keeps its number 1002 and its folder as `MESHSTEAD_SANDBOX_DIR`; the boot
   unit is removed with the owner's yes), and the clean-VM install on Docker and on Podman, still to be run.
   An exception to the freeze.
   Sign-in with a name and password: BUILT 2026-11-29 (branch `design/password-sign-in`; spec `2026-11-29-password-sign-in-design.md`,
   plan of the same date). Asked for by the owner 2026-11-28: some of the people who will use Meshstead have no device that does
   passkeys well, so it is a first-class way in. An invite link offers a passkey or a name and password; Settings → Sign-in adds or
   changes a password; an admin resets one with a new link (People → "New sign-in link"), and People shows how each person signs in.
   Five wrong tries lock the password for 15 minutes, never the passkey; 10 tries a minute per address. Left: the owner's merge and
   the deploy (this host's `.env` names Traefik in `Meshstead__Proxy__KnownProxies__0`, checked 2026-11-29).
4. Home Assistant: the plugin has no tools and no way to connect it.
5. Memory: DONE 2026-11-25 (PR #200, deploy 22), in Postgres with search by words. Next for it: a one-time import of Hermes's memories (5b item 10; owner, 2026-11-30: no Hindsight provider), memory in
   downloads. Sandbox features are otherwise frozen. SSH to a person's own machines is drafted (branch `feat/ssh-hosts`, reviewed by
   Codex) and waits for the owner: which cards, and whether the Meshstead machine itself may be a host (recommended: no).
   Skills: the page says what the specifics check found, and a person may edit a skill (plan `2026-11-25-skill-fixes.md`).
   The skills reviewer is built (plan `2026-11-25-skills-reviewer.md`); reviews of scheduled jobs' turns are left for later (owner).
   Memory is separate per agent by default, as the owner ruled 2026-11-25, with a person's own switch to share one with all their agents
   (plan `2026-11-25-memory-levels.md`). Memory in shared rooms and labels are one later design; that plan lists what it must answer.
   Wanted (owner, 2026-11-25): memory by how sensitive it is. A memory saved in a private chat is never used in a shared room, so an agent
   does not know there what its person told it alone ("it breaks the 'one person' thing a bit"). Not designed.
   Wanted (owner, 2026-11-25): commands reaching an outside service such as a database, host and port, behind an approval. The gate takes
   a list of allowed destinations already (`EgressDecision`) and is always given none; `InternalDestination` and its admin page exist for connections.
6. A wider cut of unnecessary tests (owner, 2026-11-24), as a plan of its own; the owner decides which go. Keep those that guard
   credentials, privacy, authorization, persistence, concurrency or money.
7. Credentials added by the guard (owner, 2026-11-27, from DigitalOcean's MicroVMs, GA 2026-11-17): for a short list of exact
   hosts, the egress guard puts a stored token into the `Authorization` header itself, so the workspace never holds it. First use:
   pushing images to a registry from an agent's containers (T12 leaves registry logins to a token typed into the workspace). A
   general form of the core signing `gh` requests. DigitalOcean does it by terminating HTTPS with its own certificate authority;
   clients that pin certificates then fail. Also there: a per-workspace list of allowed hosts (up to 50, default deny), a step
   beyond our one network switch. Not designed.
8. A hosted sandbox for servers without KVM (owner, 2026-11-27): a backend that runs workspaces on a cloud microVM service
   (DigitalOcean's has create, exec, console, pause on idle and resume, and memory-and-disk checkpoints; about $4 a month for 2 vCPU
   and 4 GB used 44 hours), while Meshstead runs at home. Would give Windows (WSL without KVM) and macOS installs the workspace
   tools. Costs money, sends workspace files to a cloud, and needs its own design (the guard, undo, sleeping, and who holds the
   provider's token). Not designed.

**No KVM (owner, 2026-11-24).** A server without KVM runs all of Meshstead but the workspace tools, and Admin says why. It never
falls back to a weaker wall by itself: `auto` no longer picks containers (built with item 3). The container
backend stays as an advanced opt-in, frozen (security fixes only) and out of the main instructions, until VMs have T12 and T13
(migration and backups); then it is deleted unless a real installation needs it. A sandbox on a second machine with KVM is a later
option: the core can already be given another address, but the compose file hardcodes it, the egress link between them is plain
TCP with a token (so it would need a private network), and none of it is tested. Rejected: giving the service the Docker socket
(root on the host), gVisor (probed earlier), software emulation, two equal backends.

Ride along with the next sandbox PR: `nested=off` in `VmmArgv`'s `--cpus`, for other people's installs (no urgency here).

### 5b. Replacing Hermes, in order (owner, 2026-11-30)

From an audit of everything the owner uses Hermes for (2026-11-30; the report is kept outside the repository because it names the
homelab). Rulings that day: **0.1.0 does not ship first**, so these come before a public release (section 8); **Hermes's memories
are imported once into Meshstead's own memory**, to test it on real data, and no Hindsight provider is built; **agent collaboration
and the work board go together**, as one item.

Where things live: **the contract is core, the outside service is a plugin.** Core is what enforces a promise (who is speaking, who
may see what, approvals, delivery and quiet hours) and the contracts plugins attach to. A plugin covers one outside service, as
`Meshstead.Plugins.GitHub` and `Meshstead.Plugins.HomeAssistant` do (in-tree, `IMeshsteadPlugin`). A channel is a plugin on the
channel contract, which can also run out of process. Small outside services are skills and scripts in a workspace, not plugins.

This list replaces the order of 5a's open items 4, 5 (its next steps) and 7. 5a's items 6 (the test cut) and 8 (a hosted sandbox),
and SSH hosts, are taken when the owner asks. Section 2's two open small fixes ride along with any PR and block nothing. Take the
first not done. Items 2 (S2) and 7 (S3) have a design, `2026-11-16-scheduling-design.md`, and item 3 has dev workspaces
D4; the rest have none yet. Fallback goes before S2, which that spec had as next. "Both" means the owner's own use and any
install; "product" means any install; "owner" means this deployment only.

**Where to pick up (end of the 2026-11-30 session).** Item 1 is merged (PR #247), not deployed. Before item 2 is built:

- **A. Access follows the speaker (new, owner, 2026-11-30; design next, before item 2's build).** The owner: "we are crippling
  this product with privacy barriers." Today what an agent can reach depends on the room: a person's skills, lists, memories and
  workspace work only in their private chat with that agent (`Workspaces.For`, `ListStore.HomeScope`, `Skill.PrivateTo`). The
  example: an invoice-hours skill keeping a SQLite file in the owner's workspace must answer when he asks in a group chat. Decided:
  **your things follow you**: when you speak, the agent may use your things in any room, and the answer shows where you asked.
  Others in the room cannot reach your things through the agent, **except people you share with**: sharing is whole-person
  ("she can if she asks"; no areas until someone needs them). Fully open (the Hermes model) was rejected: guests, children and
  clients join rooms. Proposed and not yet confirmed by the owner (approach 1 of 3, the others being a bridge to private things
  and an install-wide open switch): one check, "the speaker's things plus those of anyone who shares with the speaker", replacing
  the room test in every store; sharing is one-way and set by the sharer; sharing covers changes, and anything that needs the
  owner's approval still asks the owner; each agent's things stay with that agent (memories stay separate per agent); what is
  said in a room stays the room's; another person's message can never make the agent use or show your things, even in your
  turn (the main risk to design for). Write the design (brainstorming, builder check), get the owner's yes, then plan and Codex.
  Item 2's "who gets told" rules depend on it.
- **B. Item 2 part 1 (web push) design is written, awaiting the owner:** `docs/superpowers/specs/2026-11-30-delivery-web-push-design.md`.
  The owner said "the push proposal is fine"; one question is open (in its "Calls made"): is a job's Notify set on the Jobs page
  only (proposed) or proposed on the job card with "this can wake you during quiet hours" (scheduling §3/§7A)? Re-read it after A.
  Item 2 is split: part 1 core delivery and web push; part 1b job yolo (no yolo exists anywhere; build the yolo core from
  `2026-11-16-approval-modes-design.md` §1-3 and §5; chat `/yolo` only if asked); part 2 the channel contract, link codes and
  Telegram; part 3 one shadowed Hermes watcher for 3 days. Scheduling §7C (OnCard wait or skip) was never built: the owner places it.
- **C. microVM workspace disks are not backed up.** `deploy/backup-workspaces.sh` exports Podman volumes only, the live install
  runs `microvm`, and the sandbox account has no crontab and no backups folder (checked 2026-11-30). Everything agents keep in
  their workspaces (the invoice-hours database, for one) is lost with the disk. Proposed: a microVM version of the script,
  scheduled, with a restore drill. Plan and Codex first.
- **D. The owner's:** deploy #247; the failed Hermes restore drill on the Hermes host; the old Hermes VM's cron ticker.

1. **Provider fallback chain** (core; both; small; merged PR #247, not deployed). When a provider fails, the turn moves to the next one in the agent's chain.
   Hermes falls back to another model; Meshstead has nothing (parity M1d).
2. **Delivery to a person** (core, then a plugin; both; large). Scheduling S2: delivery to a person, quiet hours, delivery classes,
   job yolo and one shadowed job. Web push notifications (the main design's "web push later" for the PWA), so delivery needs no
   channel. Then the
   channel contract and link codes (core) and Telegram as the first channel (an in-tree plugin).
3. **Live preview of a workspace's web app** (core; both; medium to large). An agent can build a whole web app in its workspace,
   but nobody can open it: the microVM takes no inbound IP connection, and a shared HTML file is never run. Designed as dev
   workspaces slice D4 (`2026-11-12-dev-workspaces-design.md` §7, reconciliation C11): people who may see the room open the app
   on its own preview host, under a domain that is a different site from Meshstead's, with Meshstead's cookies kept out of the
   app's requests, a ticket, an interstitial and declared ports only. It needs D3's declared servers first. Neither is built, and
   both were written for containers, so they are re-read for microVMs before planning. An install other than a local one needs
   that second domain, with a wildcard record and certificate. A static build published as files, served while the VM sleeps,
   can follow. Not a tunnel out, and not an opening into the VM (owner, 2026-11-30).
4. **Outside services on an allow-list, with the guard adding credentials** (core; both; medium). 5a item 5's "commands reaching an
   outside service" and 5a item 7, together. This is what lets small services (notes, recipes, a printer, DNS filtering) be skills
   and scripts instead of plugins.
5. **Mail and calendar** (plugins; both; large). Standards first, JMAP and IMAP, then CalDAV; Google's own APIs after, since a
   self-hoster cannot easily get a Google OAuth app approved. Core gains a general "something arrived" trigger for jobs (S4's
   `new_mail`, made general). Then the morning brief, mail triage and the mail sweep are ported as jobs.
6. **Home Assistant tools** (plugin; both; small to medium). Was 5a item 4: the plugin has no tools and no way to connect it.
7. **Shared-room jobs** (core; both; medium). Scheduling S3: a job that posts to a shared room, read in the web app (password
   sign-in made that workable for people without passkeys).
8. **MCP client, then a browser over it** (the client is core, the browser an MCP server; product; medium each). The browser's
   approvals and per-person browser profiles live in core (release plan, 0.3).
9. **Search past conversations** (core; product; small to medium). Through the read path, so it finds only what the audience may see.
   Hermes has `session_search`; Meshstead has none.
10. **Import Hermes's memories** (owner; small to medium). A one-time import of the Hindsight banks and the MEMORY.md and USER notes
   into Meshstead's memory, each as its agent's own, to test our memory on real data.
11. **Agent teams and the work board, together** (core, with plugins on top; product; large). Agents hand work to each other through
    cards. The card names the person whose authority it runs under (approval cards go to them), carries a budget and a record of who
    handled it (so a card bouncing between agents stops), and belongs to a room (the visibility rule holds). Delegation, with each
    result returned exactly once. Issue-tracker and coding-agent dispatch are plugins on top (parity M4). Today an agent's message
    never starts another agent's turn; only a person brings one in.
12. **The owner's tail** (owner; last). Devices on an OpenAI-compatible endpoint, each linked to a person, and voice; a Teams adapter; an invoicing connection (money, so approval cards); the agent's own mailbox (needs a fresh
    design; the 2026-11-15 one is archived); porting the skills once the tools they need exist. Host scripts stay host cron, not
    Meshstead.

Later, product, not ordered: plugin loading and the published SDK (when a plugin from outside is wanted; first-party plugins work
without it); more channels (Discord, Matrix, Slack) over the out-of-process protocol; vision input (core) and image generation (a
plugin); the secrets-provider contract (core) with a Bitwarden plugin; result cards (0.2) in place of the desktop app's panes and widgets.

### 6. microVM deferred work (do only when needed or asked)

- T6a: measure discard/io_uring disk growth (optional; the decision to accept growth is already made).
- T7 remainder: wire the rest of the shared contract suite to microVMs.
- T11: sleep/wake/memory beyond what exists. T12: rooms and nested containers in a guest (a room VM has root again by the owner's ruling of 2026-11-25, `MESHSTEAD_SANDBOX_ROOM_ROOT`); now item
  2 of 5a. One test proves the mechanism (`BootHarnessTests.nested_podman_runs_in_the_stock_kernel`, host network only).
- T13: backups BUILT 2026-11-28 (branch `design/t13-backups-history`; spec `2026-11-28-workspace-backups-and-history-design.md`):
  nightly frozen copies of every workspace disk, compressed, kept on this machine, with a history list of undo points in the files
  panel. Migration of container workspaces is not done, by the owner's choice (no install needs it). The original T13 line:
  migration (with the service stopped and verified) and backups (freeze, copy, thaw, compressed); it measures the
  undo/backup disk cost the owner asked to see before the default flips.
- T14: `auto` picks microVM where KVM is usable (x86_64 only); see "No KVM" in 5a. One-way door: once workspaces live in
  microVMs, a failing doctor under `auto` makes the sandbox refuse to run rather than fall back to stale volumes.
- Doctor check 5 (memory cap) limit: an upgrade must re-run `sudo deploy/setup.sh`.

### 7. Housekeeping

- Remove merged worktrees by exact name only (`git worktree list`; never glob): `microvm-t3` .. `microvm-t9`, `t6-1`, `t6-2`,
  `t8`, and old remote-test folders under `~/remote-tests` on APPSVR2 and the test account.
- Push the microVM plan branch (`docs/microvm-plan`, local) through the PR recipe so the plan is in the repository.
- `loginctl disable-linger meshstead-vmtest` when the test account is no longer needed (host change: needs the owner's yes).
- Update the architecture artifact (`https://claude.ai/artifact/HvUhreksGh9UuGeJykk3sa`, reflects plan revision 3).

### 8. Before a public release

After 5b: 0.1.0 does not ship first (owner, 2026-11-30).

Hidden-Unicode scan, secret scan of history, strip internal docs (`docs/handoff/` names the homelab), decide on CI (there is
none), licences, the open design items in `docs/superpowers`, and a review at each milestone.

## Live

Updated at each deploy by whoever deploys.

- 2026-11-30 deploy 39: revision `c4c34da` (basic and private memories, PR #244). Gate on `c4c34da`: Core 2510, Web 3126, Sandbox 518,
  Containers 466 + 6 skipped, MicroVm 329 + 7 skipped, Vue 814, typecheck clean. Core, sandbox and `sudo deploy/setup.sh` (new
  `root.img`); `.env` byte-identical to `deploy/.env.bak-3bfa597`. Rollback: `meshstead:3bfa597`, `meshstead-sandbox:3bfa597`,
  `meshstead-guest-root:3bfa597`, `meshstead-sandbox-runtime:3bfa597`, `~/rollback/vm-shared-3bfa597`, `~/rollback/porchlight-3bfa597`,
  `backups/meshstead-pre-c4c34da.dump` (354 entries). Checked: `/` and `/healthz` 200; `/api/rooms`, `/api/jobs`, `/api/me/known`,
  `/api/threads/{id}/remembered` and `PUT /api/me/known/{id}/basic` 401; restarts 0 on all three; dead letters 0; people 4 and rooms 7;
  jobs-tick started; no core errors; sandbox `Seccomp: 2`. Not checked here: a memory marked live (the owner's to try).

- 2026-11-30 deploy 38: revision `3bfa597` (password sign-in, PR #240; one invite redeems once and a reset closes chats opened on an
  old cookie, PR #242; setup's socket check, PR #239; number checks in the deploy scripts, PR #241). Gate: every suite green on `1b5be62`
  (Core 2510, Web 3114, Sandbox 518, Containers 466 + 6 skipped, MicroVm 328 + 7 skipped); #241 and #242 then merged, each green on its
  own tree over `1b5be62` (Web 3117, Playwright 8/8 with `MESHSTEAD_E2E_SANDBOX_PORT=5291` since an unrelated app holds 5190 here;
  the deploy shell test 303/303 and DeployScriptTests under `en_US.UTF-8`), and they touch disjoint files. Core, sandbox and
  `sudo deploy/setup.sh` (new `root.img`, 2308 MiB); `.env` per key against `deploy/.env.bak-c40d82d`: the same. Setup no longer prints
  the false docker.sock line. Rollback: `meshstead:c40d82d`, `meshstead-sandbox:c40d82d`, `meshstead-guest-root:c40d82d`,
  `meshstead-sandbox-runtime:c40d82d` (in Docker), `~/rollback/vm-shared-c40d82d`, `~/rollback/porchlight-c40d82d`,
  `backups/meshstead-pre-3bfa597.dump` (354 entries). Checked: `/` and `/healthz` 200; `/api/rooms`, `/api/jobs`, `/api/me/sign-in`,
  `/api/admin/people/sign-in` 401; a wrong name and password 401; restarts 0 on all three; dead letters 0; people 4 and rooms 7;
  jobs-tick started; no core errors; sandbox `Seccomp: 2`, `/dev/kvm` present. Not checked here: signing in with a password through
  the UI (the owner's to try).

- 2026-11-29 deploy 37: revision `c40d82d` (the simple install, PR #237): this host moved to the new layout. Gate: the tree is
  `9b9f061`'s; every suite was green on `4859ab7` (PR #237) and after it only scripts, Vue and tests changed, re-run green (the deploy
  classes 57/58 with shellcheck clean by hand, Vue 803/803). Core, sandbox and `sudo deploy/setup.sh` (runtime, guest and microVM root
  images in Docker; new `root.img`, 2308 MiB); `.env` per key against `deploy/.env.bak-be34bfb`: only `MESHSTEAD_ENGINE` and
  `MESHSTEAD_SANDBOX_DIR` added, 28 the same. The boot unit is disabled and removed (copy `~/rollback/meshstead-sandbox-up.service.be34bfb`);
  both containers restart `unless-stopped`; not rebooted. Rollback: `meshstead:be34bfb`, `meshstead-sandbox:be34bfb`,
  `localhost/meshstead-sandbox-runtime:be34bfb` and `localhost/meshstead-guest-root:be34bfb` in the sandbox account's Podman,
  `~/rollback/vm-shared-be34bfb` (the old `root.img` and binaries), `~/rollback/porchlight-be34bfb`,
  `backups/meshstead-pre-c40d82d.dump` (354 entries). Checked: `/` and `/healthz` 200, `/api/rooms`, `/api/jobs` and
  `/api/admin/sandbox` 401, restarts 0 on all three, dead letters 0, people 4 and rooms 7, jobs-tick started, no core errors;
  sandbox `Seccomp: 2`, PID 1 the dotnet process, `/dev/kvm` present, no `/run/podman`; status `isolation: microvm` ("Every microVM
  check passed"), image present, no warnings, last night's backups 5 copied; a throwaway workspace ran a command (`gh` 2.105.0) and its
  network was refused `NoCommand` by the core, as it is for a run the core did not start (a chat turn's network not tried).
  **Found:** setup said `jeff cannot use /var/run/docker.sock without sudo` though jeff is in `docker`: under `setpriv --init-groups`,
  `/usr/bin/test -w` on the socket fails where the shell's builtin passes. Wrong advice only; a follow-up.

- 2026-11-28 deploy 36: revision `9439f56` (roadmap items 7 and 8, PR #231; containers in microVMs, PR #232; nightly workspace
  backups and the undo history list, PR #233; the time-zone bind under the compose seal, PR #234). Core, sandbox and the microVM
  root (`sudo build-runtime.sh`: new `root.img`, 2308 MiB, guest label `meshstead.guest-compose=1`); the sandbox was recreated, which
  ended the machines running then. Gate: on `8ae5307` Core 2509, Web 3087, Sandbox 514, Vue 801 (typecheck clean), MicroVm 292 + 7
  skipped + 1 timing flake (`idle_connections_do_not_delay_a_command`, 3/3 alone), MicroVm network rows 16/16; Containers failed the
  seal test on the new bind, so the deploy stopped and PR #234 fixed it (Containers 463/469, 6 skipped). Rollback: `meshstead:d395c5d`,
  `meshstead-sandbox:d395c5d`, `localhost/meshstead-sandbox-runtime:d395c5d` and `localhost/meshstead-guest-root:d395c5d` in the
  sandbox account's Podman, `<vm>/shared/root.img.d395c5d` and `root.json.d395c5d`, `~/rollback/porchlight-d395c5d`,
  `backups/meshstead-pre-8ae5307.dump` (354 entries). Checked: `/` and `/healthz` 200, `/api/rooms`, `/api/jobs` and
  `/api/admin/sandbox` 401, restarts 0 on all three, dead letters 0, people 4 and rooms 7, jobs-tick started, no core errors,
  sandbox `Seccomp: 2`, zstd in the sandbox image, the merged compose gives the sandbox four mounts with `/etc/localtime`
  read-only. **Found live:** the sandbox logged `Workspace backups run nightly at 03:30 (UTC)`. The base image's `/etc/localtime`
  is a symlink naming UTC, so the bind landed on the file it points to and .NET answered UTC (a probe container confirmed it):
  the first night would have run at 22:30 local. Fixed in the next PR (the image removes its own `/etc/localtime`).
- 2026-11-28 deploy 36b: revision `be34bfb` (the sandbox image removes its own `/etc/localtime`, PR #235). Sandbox only: image
  rebuilt and the sandbox recreated (ending the machines running then); core and the microVM root unchanged. Containers 464/470 (6
  skipped) on the fix. Rollback: `meshstead-sandbox:9439f56` (core tagged `meshstead:9439f56` too). Checked: a throwaway container
  of the new image with the same bind reports `America/New_York`, -05:00 in January and -04:00 in July; the sandbox logs
  `Workspace backups run nightly at 03:30 (America/New_York)`; `/` and `/healthz` 200, `/api/rooms` and `/api/admin/sandbox` 401,
  restarts 0 on all three, `Seccomp: 2`, no `fail`/`crit` lines. The first night runs at 03:30 on 2026-11-29; not yet seen.

- 2026-11-26 deploy 27: revision `c3a9555` (off the record, PR #212; learned memory, PR #213), deployed by the Gemini/antigravity
  session; its suites and checks were not recorded here. Afterwards (Claude): `deploy/.env` gained a `halo` provider
  (`http://10.0.0.10:8090/v1`, the Halo's llama-swap key) and `Meshstead__Memory__Embeddings__Provider=halo`, `__Model=embed-gemma:300m`
  (the always-on NPU model, 768-d, ~0.4 s warm, ~7 s on the first call); backup `deploy/.env.bak-20261126-pre-embeddings`; core
  recreated. Found live: every learning run failed, DeepSeek's thinking mode answering 400 "Thinking mode does not support this
  tool_choice" to the learner's forced call.
- 2026-11-26 deploy 28: revision `86dfcdc` (the learner lets the model call its tool, PR #214). Core only. On `86dfcdc`: Core 2487,
  Web 3038 + 1 telemetry timing flake that passed alone; Vue, Sandbox, MicroVm and Containers not run. Rollback: image
  `meshstead:c3a9555` (sandbox tagged `c3a9555` too), tree `~/rollback/porchlight-c3a9555`, dump
  `/srv/porchlight/backups/meshstead-pre-86dfcdc.dump` (350 entries). Checked: `/` and `/healthz` 200, `/api/rooms` and
  `/api/me/learned` 401, restarts 0, dead letters 0, no core errors. Then live: a quiet private chat with bill learned 4 facts
  (embedded, marked about the owner) and the owner saw them recalled in a new conversation.
- 2026-11-26 deploys 29-32 (Claude, core only each; recorded after the fact from the rollback artefacts; each PR body has its
  suite runs; each followed the deploy routine):
  - 29: `17ae2ac` (learning waits at most so long, PR #216; rooms that share people, PR #217). Rollback `meshstead:86dfcdc`,
    `~/rollback/porchlight-86dfcdc`, `backups/meshstead-pre-17ae2ac.dump`.
  - 30: `617fa32` (how far a memory reaches, PR #218). Rollback `meshstead:17ae2ac`, `~/rollback/porchlight-17ae2ac`,
    `backups/meshstead-pre-617fa32.dump`.
  - 31: `cb3d986` (facts kept after a delete, PR #219). Rollback `meshstead:617fa32`, `~/rollback/porchlight-617fa32`,
    `backups/meshstead-pre-cb3d986.dump`.
  - 32: `7e65698` (one memory page, PR #220). Rollback `meshstead:cb3d986`, `~/rollback/porchlight-cb3d986`,
    `backups/meshstead-pre-7e65698.dump` (350 entries). Checked: `/` and `/healthz` 200, `/api/rooms`, `/api/jobs`,
    `/api/me/known` 401, restarts 0, dead letters 0.
- 2026-11-26 deploy 33: revision `4ed4fc5` (turns that loop: reasoning back within a turn, narration vs reply, a Stop button,
  PR #222; a busy host no longer adds specifics findings to a large clean file, PR #221). Core only. On the deployed tree: Core
  2490/2490, Web 3062/3062, Vue 771/776 with 5 load failures (load average 27) in files the change does not touch, all 122 of
  those passing alone. Rollback: `meshstead:7e65698` (sandbox tagged too), `~/rollback/porchlight-7e65698`,
  `backups/meshstead-pre-4ed4fc5.dump` (350 entries). Checked: `/` and `/healthz` 200, `/api/rooms`, `/api/jobs`, `/api/me/known`
  and the new stop route 401, restarts 0, dead letters 0; the only log line, `libgssapi_krb5.so.2` missing, is the database
  driver probing for Kerberos and the old image lacks it too. Live, as the test member "Claude-y" (an Admin invited for live
  checks) in the archived room "Stop test (Claude)": scout (deepseek-flash) ran a three-tool turn one call at a time and replied
  once, DeepSeek accepting the replayed `reasoning_content` (no 400); then a `list_clear` card was stopped: the card was
  withdrawn ("stopped"), no further model call, the turn passed `stopped`, and a second Stop was a 204 no-op.
- 2026-11-27 deploy 34: revision `def73b2` (ChatGPT-account provider, PR #225; deferred minors in issue #226). Core only: no
  file under `deploy/` or of the sandbox changed, and the sandbox was not restarted. On `1f1ee95` (the PR head, same tree as
  `def73b2`), on APPSVR2: Core 2505/2505, Web 3084/3084, Vue 778/778; Sandbox, MicroVm and Containers not run. Rollback:
  `meshstead:4ed4fc5` (sandbox tagged too), `~/rollback/porchlight-4ed4fc5`, `backups/meshstead-pre-def73b2.dump` (350
  entries). The sync excluded `deploy/.env.bak-*`, which a plain `--delete` would have removed. Checked: `/` and `/healthz` 200,
  `/api/rooms`, `/api/jobs` and the new `POST /api/admin/providers/{name}/chatgpt-sign-in` 401, restarts 0, dead letters 0,
  table `mt_doc_chatgptaccounttokens` created, people 4 and rooms 7, jobs-tick started, no core errors (only the libgssapi
  line). Not checked live: a sign-in from the Providers page (needs the owner's passkey and ChatGPT approval).
- 2026-11-27 deploy 35: revision `d395c5d` (the agent is told its model and provider, PR #228; provider presets, the name
  hint and an agent's model following its provider, PR #229; deploy 34 record, PR #227). Core only: no file under `deploy/` or
  of the sandbox changed, and the sandbox was not restarted. On `d395c5d` itself, on APPSVR2: Core 2506/2506, Web 3086/3086,
  Vue 794/794, typecheck clean; Sandbox, MicroVm and Containers not run. Rollback: `meshstead:def73b2` (sandbox tagged too),
  `~/rollback/porchlight-def73b2`, `backups/meshstead-pre-d395c5d.dump` (354 entries). Checked: `/` and `/healthz` 200,
  `/api/rooms`, `/api/jobs` and `/api/admin/providers` 401 (no new route), restarts 0 on all three, dead letters 0, providers 1
  and agents 2, jobs-tick started, no `fail`/`crit` lines in the core log. The owner then tested it live and reported it good
  (the Providers page drop-down and an agent naming its model).
- 2026-11-25 after deploy 26: revision `5e8f597` (memory per agent, PR #208; what the skills check found, editing a skill and the name
  rule, PR #209; what sharing a skill does, PR #210; records, PR #207). Core only; no file under `deploy/` or of the sandbox changed,
  and the sandbox was not restarted. On `5e8f597`: Core 2481, Web 3006, Vue 759; Sandbox, MicroVm and Containers not run. Rollback:
  image `meshstead:7e1c6b5` (sandbox, runtime and guest root tagged `7e1c6b5` too), tree `~/rollback/porchlight-7e1c6b5`, dump
  `/srv/porchlight/backups/meshstead-pre-5e8f597.dump` (335 entries, taken just before the restart). Checked: `/` and `/healthz` 200,
  `/api/rooms`, `/api/jobs`, `/api/me/memories`, `/api/skills/unread`, `/api/me/git/connections` and the new `PUT /api/skills/{id}`
  401, restarts 0, dead letters 0, people 3, agents 2, rooms 4, skills 7 and 2 memories unchanged across the restart, jobs-tick
  started, sandbox `Seccomp: 2`, no new core errors. A person's memories are now the saving agent's alone until shared in Settings.
  NOT checked: the pages in a browser, a chat with a real model.
- 2026-11-25 after deploy 25: revision `7e1c6b5` (the agents page, PR #206; network wording, PR #205; records, PR #203). Core only; no
  file under `deploy/` or of the sandbox changed, and the sandbox was not restarted. On `7e1c6b5`: Web 2988, Vue 746; Core 2474 on
  `a363110`, the same tree; Sandbox, MicroVm and Containers not run. Rollback: image `meshstead:c43642a` (sandbox, runtime and guest root
  tagged `c43642a` too), tree `~/rollback/porchlight-c43642a`, dump `/srv/porchlight/backups/meshstead-pre-7e1c6b5.dump` (335 entries).
  Checked: `/` and `/healthz` 200, `/api/rooms`, `/api/jobs`, `/api/me/memories`, `/api/skills/unread` and `/api/me/git/connections`
  401, restarts 0, dead letters 0, people 3, agents 2, rooms 4 and one memory unchanged, jobs-tick started, sandbox `Seccomp: 2`, no new
  core errors. Skills went from 4 to 6 in between: the owner shared two private ones (his word) on the old core (19:33 UTC), after
  the dump and before the restart (19:34:13), so the dump does not hold the shared copies. No route was added, so none was tried. NOT checked: the pages in a browser.
- 2026-11-25 after deploy 24: revision `c43642a` (the skills reviewer, PR #204). Core only; the sandbox, runtime image and VM root are
  deploy 23's. Same tree as `6051ae9`: Web 2988 there; Core 2474 and Vue 739 on `5d74ae1`, one test file earlier; MicroVm, Sandbox and
  Containers not run (no sandbox code changed). Rollback: image `meshstead:941165f`, tree `~/rollback/porchlight-941165f`, dump
  `/srv/porchlight/backups/meshstead-pre-c43642a.dump` (330 entries), `.env` as it was at `~/rollback/env-before-c43642a`; an older core does not know the message
  `meshstead.skills.review.v1` (look at the dead letters). Checked: `/` and `/healthz` 200, `/api/rooms`, `/api/jobs`,
  `/api/me/memories`, `/api/skills/unread` and the new seen route 401, restarts 0, dead letters 0, counts unchanged at 3/4/38 and 2
  skills, `mt_doc_skillreview` there (0 rows), jobs-tick started, no new core errors. No skill of a deleted room existed.
  `Meshstead__Skills__ReviewQuietMinutes=2` is in `deploy/.env` for the owner's try-out: remove it after (the default is 30). NOT
  checked: a review with a real model, the pages in a browser.
- 2026-11-25 after deploy 23: revision `941165f` (root in shared rooms, with a reset, PR #202, the owner's ruling; reverses PR #199's
  default). Core, sandbox, runtime image and VM root (`build-runtime.sh` as `jeff`). Same tree as `de05be6`. On `6261d8e`: Sandbox 512,
  MicroVm 280 + 3 skips, Core 2467, Web 2958 and 1 failed (`TelemetryEndpointHostTests`, a flake: 1 of 29 alone on `f3ce02b`, 4 of 21
  alone on the branch, cause not found); on `de05be6`: Vue 736; Containers not run. Rollback: images `meshstead:f3ce02b` and
  `meshstead-sandbox:f3ce02b`, runtime and guest root tags `f3ce02b`, tree `~/rollback/porchlight-f3ce02b`, dump
  `/srv/porchlight/backups/meshstead-pre-941165f.dump` (330 entries). Checked: `/` and `/healthz` 200, `/api/rooms`, `/api/jobs`,
  `/api/me/memories`, `/api/me/git/connections` and the reset route 401, restarts 0, dead letters 0, counts unchanged at 3/4/38,
  jobs-tick started, sandbox protocol 7, microvm, no warnings. In throwaway workspaces, since deleted: a room's `sudo` is root,
  `sudo apt-get install` of a local package works, the two pip folders are writable, a container was built and run with podman, and
  the sandbox's stop (what a reset asks) gave a new system and kept a file written moments before; a person's `sudo` and pip folders
  too. NOT checked: an install over the network, the reset button in a browser, a real chat turn.
- 2026-11-25 after deploy 22: revision `f3ce02b` (the first test cut, PR #197; Settings → Skills, PR #198; no root in a room's VM, PR
  #199; memory, PR #200). Core, sandbox, runtime image and VM root; `build-runtime.sh` ran as `jeff` and built the root. On `f3ce02b`:
  Sandbox 512, MicroVm 280 + 3 skips, Vue 734; Core 2466 and Web 2956 on `c84b655`, the same tree; Containers not run. Rollback:
  images `meshstead:31a5625` and `meshstead-sandbox:31a5625`, runtime `localhost/meshstead-sandbox-runtime:31a5625`, guest root
  `localhost/meshstead-guest-root:31a5625`, tree `~/rollback/porchlight-31a5625`, dump
  `/srv/porchlight/backups/meshstead-pre-f3ce02b.dump` (326 entries). Checked: `/` and `/healthz` 200, `/api/rooms`, `/api/jobs`,
  `/api/me/memories` and `/api/me/git/connections` 401, restarts 0, dead letters 0, counts unchanged at 3/4/38, jobs-tick started, no
  new core errors, sandbox protocol 7, microvm, no warnings. In throwaway workspaces, since deleted: a room's `sudo` is refused and
  `NoNewPrivs` is 1; a person's `sudo` is root; files persist; `gh` 2.105.0. NOT checked: memory and the skills page with a real model
  and a browser, real GitHub, a networked command. Before this deploy a room's VM on the microVM backend gave root (found
  2026-11-25 on this server; since the first microVM deploy, 2026-11-20).
- 2026-11-24 after deploy 21: revision `31a5625` (the review findings on `gh` in the workspace, PR #195; docs, PR #194). Core alone was
  rebuilt and restarted; sandbox, runtime image and VM root are deploy 20's. Gate on `08c3d1b`, from which the merge differs by three
  docs: Core 2761, Sandbox 548, MicroVm 283 + 3 skips, Web 3062; Containers and Vue not re-run (nothing they test changed).
  Rollback: images `meshstead:753fc10` and `meshstead-sandbox:753fc10`, runtime `localhost/meshstead-sandbox-runtime:753fc10`, guest
  root `localhost/meshstead-guest-root:753fc10` (unchanged by this deploy), tree `~/rollback/porchlight-753fc10`, dump
  `/srv/porchlight/backups/meshstead-pre-31a5625.dump` (326 entries). Checked: `/` and `/healthz` 200, `/api/rooms`, `/api/jobs` and
  `/api/me/git/connections` 401, restarts 0, dead letters 0, counts unchanged at 3/4/38, jobs-tick started, no new core errors,
  sandbox status protocol 7, microvm, no warnings. NOT checked: an approval card in a real chat turn, a networked command, real
  GitHub, and `build-runtime.sh`, which this deploy did not run. No boot-unit change and no reboot.
- 2026-11-24 after deploy 20: revision `753fc10` (`gh` in the workspace, PR #193; the calmer approval card, PR #189), protocol 7,
  core+sandbox deployed together, runtime image and VM root rebuilt, sandbox still on microVMs. Gate: on `318d074`, whose tree is the
  merge's, Core 2756, Sandbox 548, Web 3062, MicroVm 282 + 3 skips; Containers 463 + 6 skips on `c94fd22`, one comment line earlier;
  web 725 on `72befe1`, nothing under `web/` changed since. Two independent reviews before the last fixes; those were not re-reviewed.
  Playwright not re-run. Rollback: images `meshstead:1c7cca8` and `meshstead-sandbox:1c7cca8`, runtime
  `localhost/meshstead-sandbox-runtime:1c7cca8`, guest root `localhost/meshstead-guest-root:1c7cca8` (the old `root.img`
  was replaced: tag the runtime image back to `:local`, then, not run yet:
  `cd / && sudo -u meshstead-sandbox XDG_RUNTIME_DIR=/run/user/1002 bash /srv/porchlight/deploy/vm/build-root.sh localhost/meshstead-guest-root:1c7cca8 /home/meshstead-sandbox/.local/share/meshstead/egress/vm`
  ), tree `~/rollback/porchlight-1c7cca8`, dump
  `/srv/porchlight/backups/meshstead-pre-753fc10.dump` (326 entries). Checked: `/` and `/healthz` 200, `/api/rooms`, `/api/jobs` and
  `/api/me/git/connections` 401, restarts 0, dead letters 0, counts unchanged at 3/4/38, jobs-tick started, sandbox status protocol 7,
  microvm, no warnings; in a throwaway workspace, since deleted, `gh --version` says 2.105.0, unconnected `gh pr list` is refused
  with the sentence, a file persists between commands and no token is in the environment. NOT checked: real GitHub, a chat turn and
  networked commands on the live server. No boot-unit change and no reboot.
- 2026-11-24 after deploy 19: revision `1c7cca8` (credential-brokered Git, PR #186; undo image sync, PR #187), protocol 6,
  core+sandbox deployed together, sandbox still pinned to microVMs. Gate on the exact merged commit: Core 2370/2370, Sandbox
  491/491, Containers 458 + 6 expected skips, Web 3005/3005, MicroVm 266 + 3 expected skips, web 717/717; Playwright not re-run.
  Copilot reviewed both PRs; its two findings were fixed. Rollback: images `meshstead:0789a26` and `meshstead-sandbox:0789a26`,
  runtime `localhost/meshstead-sandbox-runtime:0789a26`, tree `~/rollback/porchlight-0789a26`, dump
  `/srv/porchlight/backups/meshstead-pre-1c7cca8.dump` (326 entries). Checked: `/` and `/healthz` 200, `/api/rooms`, `/api/jobs`
  and `/api/me/git/connections` 401, restarts 0, dead letters 0, counts unchanged at 3/4/34, jobs-tick started, sandbox status
  protocol 6, microvm, no warnings. Host change by the owner: `deploy/keys.sh init` (this install had no secrets key, so
  connections were off) and a core restart.
- 2026-11-22 after deploy 18: revision `0789a26` (Undo/Redo busy feedback, PR #184), sandbox still pinned to microVMs with the
  same 14 GB / 23 CPU shared cap. Core+sandbox built and deployed together. Gate on the exact merged commit: Core 2086/2086,
  Sandbox 439/439, Sandbox.Containers 456 pass + 6 expected skips, Web 2932/2932, MicroVm 259 pass + 3 expected skips, web
  690/690 and typecheck clean. Independent Pro review found no Critical, Important or Minor issues. Rollback: images
  `meshstead:1d18a17` and `meshstead-sandbox:1d18a17`, sandbox-account runtime
  `localhost/meshstead-sandbox-runtime:1d18a17`, tree `~/rollback/porchlight-1d18a17`, dump
  `/srv/porchlight/backups/meshstead-pre-0789a26.dump` (326 entries, 832K). Checked: `/` and `/healthz` 200, `/api/rooms` and
  `/api/jobs` 401; all three containers healthy with restarts 0; dead letters 0; people/rooms/checkpoints counts unchanged at
  3/4/29; jobs-tick and turn-baseline-expiry started; no new core errors beyond the known harmless libgssapi_krb5 line. Sandbox
  status says protocol 5, `isolation: microvm`, every check passed and `warnings: []`. Through the real UI as test person Claude
  in the existing private Bill deployment-test conversation, Undo showed `Undoing…`, a visible spinner, disabled Undo changes
  and disabled Keep, then returned to Redo; Redo showed `Redoing…`, a visible spinner and a disabled button, then returned to
  Undo. The test file and conversation remain in that private test workspace. No route, schema or boot-unit change and no reboot.
- 2026-11-22 after deploy 17: revision `1d18a17` (microVM workspace undo/redo, PR #183). Core+sandbox deployed together after
  the exact merged commit passed Core 2086/2086, Sandbox 439/439, Sandbox.Containers 456 pass + 6 expected skips, Web
  2932/2932, MicroVm 259 pass + 3 expected skips, web 690/690 and typecheck. Rollback: images `meshstead:e71eae1` and
  `meshstead-sandbox:e71eae1`, sandbox-account runtime `localhost/meshstead-sandbox-runtime:e71eae1`, tree
  `~/rollback/porchlight-e71eae1`, dump `/srv/porchlight/backups/meshstead-pre-1d18a17.dump` (326 entries, 822K). The
  containers were healthy, sandbox status had no preview warning, and Jeff confirmed that Undo works on APPSVR2. Deploy 18's
  real UI check subsequently proved both Undo and Redo with their busy feedback. No schema/boot-unit change and no reboot.
- 2026-11-22 after deploy 16: revision `e71eae1` (workspace changes/files panel and protocol 5, PRs #178-#181), sandbox still
  pinned to microVMs with the same 14 GB / 23 CPU shared cap. Core+sandbox built and deployed together. Gate on the exact merged
  commit: Core 2086/2086, Sandbox 439/439, Sandbox.Containers 456 pass + 6 expected skips, Web 2932/2932, MicroVm 232 pass + 3
  expected skips, web 690/690 and typecheck clean; all nine reviewed goldens verified. Real container-host Playwright 6/6 passed
  on the merged revision. Rollback: images `meshstead:123e7f2`, `meshstead-sandbox:123e7f2`, sandbox-account runtime
  `localhost/meshstead-sandbox-runtime:123e7f2`, tree `~/rollback/porchlight-123e7f2`, dump
  `/srv/porchlight/backups/meshstead-pre-e71eae1.dump` (323 entries, 802K). Checked: `/` and `/healthz` 200, `/api/rooms` and
  `/api/jobs` 401, the new thread-workspaces route 401 rather than 404; all three containers healthy with restarts 0; dead
  letters 0; people/rooms/checkpoints counts 3/4/23; `mt_doc_turnbaseline` exists; jobs-tick started; current core logs clean.
  Sandbox status says protocol 5, `isolation: microvm`, every check passed and the warning remains exactly
  `microVM preview: no undo yet.` A throwaway live microVM workspace proved manifest add/read/modify/delete and was deleted
  (204). Through the real UI as test person Claude in a private Bill chat, one write turn produced "Bill changed 1 file:
  deploy-e71eae1.txt"; the Files panel showed its Changed badge and current text with no download link at 1280px and in a
  full-width 360px phone sheet. The test file remains in that private test workspace. No schema/boot-unit change and no reboot.
  Compose exec/up were run from `/srv/porchlight/deploy` with `--project-directory`; invoking them from `/home/jeff` with the
  flag alone failed to find compose.yaml, so use the proven working-directory form below.
  Always run compose from `/srv/porchlight/deploy` with `--project-directory /srv/porchlight/deploy` here.
- 2026-11-21 after deploy 15: revision `123e7f2` (PRs #173-#175), sandbox still pinned to microVMs with the same 14 GB / 23 CPU
  shared cap. Gate on the exact deployed commit: Core 2061/2061, Sandbox 402/402, Sandbox.Containers 468 pass + 6 skipped,
  Web 2861/2861, MicroVm 227 pass + 3 skipped. All failures were 0; the skips are the existing network/environment-gated rows.
  Rollback: images `meshstead:6d5eaca`, `meshstead-sandbox:6d5eaca`, runtime
  `localhost/meshstead-sandbox-runtime:6d5eaca` (in the sandbox account's Podman), tree
  `~/rollback/porchlight-6d5eaca`, dump `/srv/porchlight/backups/meshstead-pre-123e7f2.dump` (323 entries).
  Checked: `/` and `/healthz` 200, `/api/rooms` and `/api/jobs` 401; core and sandbox healthy; restarts 0; dead letters 0;
  `wolverine-recurring-timer:///jobs-tick` started; sandbox status says `isolation: microvm`, every check passed and the warning
  is now exactly `microVM preview: no undo yet.` A throwaway guest command exited 0 and returned kernel `6.16.9+` and
  `deploy15-ok`; its workspace was then deleted. No schema or boot-unit change; reboot remains untested.
  Always run compose with `--project-directory /srv/porchlight/deploy` here.
- 2026-11-20 after deploy 14: revision `6d5eaca` (code of dev `cba68e8`, which adds only docs), sandbox pinned to microVMs with
  `MESHSTEAD_SANDBOX_BACKEND=microvm` (shared by the whole installation; machines share a 14 GB / 23 CPU cap chosen by `setup.sh`:
  `.env` has `MESHSTEAD_SANDBOX_MEMORY_MB=14336`, `MESHSTEAD_SANDBOX_CPUS=23`, `MESHSTEAD_SANDBOX_LIMIT_MB=14848`).
  Gate: Core 2061/2061, Sandbox 402/402, Sandbox.Containers 458 pass + 6 skipped, MicroVm 227 pass + 3 skipped, Web all pass
  except `DatabaseBlipTests`, which failed in the full run and passed 23/23 alone (known flake).
  Rollback: images `meshstead:ec81395`, `meshstead-sandbox:ec81395`, runtime `localhost/meshstead-sandbox-runtime:ec81395` (in
  the sandbox account's Podman), tree `~/rollback/porchlight-ec81395`, dump `/srv/porchlight/backups/meshstead-pre-6d5eaca.dump`
  (323 entries), original boot unit `~/rollback/meshstead-sandbox-up.service.pre-microvm`.
  Checked: smoke list, sandbox status, a real command in a guest (kernel 6.16.9, file persisted across runs, cold boot 0.5 s),
  PID 1 is the service, `/run/podman` empty and read-only, no engine socket, `/proc/1/environ` unreadable, read-only root, all caps
  dropped, restarts 0. The boot unit now uses `--project-directory`; a reboot was NOT tested (do not reboot the host to test it).
  After the UI verification and Jeff's approval, the sandbox was recreated with the `microvm` pin: it came back healthy, its status
  still said `isolation: microvm` and "Every microVM check passed on this computer", and `/`, `/healthz`, `/api/rooms` and
  `/api/jobs` answered 200, 200, 401 and 401. The stale preview warning still says "no network and no undo yet".
  Always run compose with `--project-directory /srv/porchlight/deploy` here.
- 2026-11-20 before: revision `ec81395` (deploy 13), sandbox on containers.
