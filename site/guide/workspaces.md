# Workspaces & Sandbox

Every Meshstead agent runs commands, edits files, and previews web apps inside an isolated workspace — never directly on the host OS or inside `core`.

## Execution tiers

| Tier | Where it runs | Default | Key guarantees |
| --- | --- | --- | --- |
| **Cloud Hypervisor MicroVM** | Linux `x86_64` with `/dev/kvm` | Auto-selected via `Sandbox:Backend=auto` | Dedicated kernel per workspace, no guest NIC (Unix socket egress), nightly zstd+hardlink disk backups |
| **Container Sandbox** | Unprivileged `sandbox` container | Default in `compose.quickstart.yaml`; automatic fallback without `/dev/kvm` | `cap_drop: [ALL]`, `no-new-privileges`, `read_only: true`, per-workspace directories, hardlink checkpoints |
| **Local Git Clone (`--clone`)** | Paired user machine via `meshstead-node` | Opt-in in private 1-on-1 rooms | Isolated clone under `~/.local/share/meshstead-node/clones/<slug>`; live working tree untouched |
| **Git Worktree / Direct Folder** | Paired user machine or `WorkspaceHost` | Opt-in (disabled when `--clone` is active) | Optional Git stash checkpoints, symlink/TOCTOU containment, org kill-switches |
| **SSH Remote Target** | Agentless `ssh://` remote host | Opt-in (`SshWorkspaceTarget`) | In-memory `ssh-agent` socket auth, TOFU `ssh-keyscan` pinning, SSRF `GuardFloor` + DNS pinning, `ssh -W` preview tunnel |

![Local Git Clone workspace switcher](/screenshots/workspace-switcher-clone-garden-light.png)

## Built-in developer workflow

- **Automatic checkpoints & undo/redo** — sandbox workspaces capture checkpoints per turn so you can inspect diffs or roll back cleanly.
- **Persistent background processes** — agents can start dev servers, tests, and watchers without blocking the conversation.
- **Nested `AGENTS.md` discovery** — workspace instructions automatically layer from repository root down to subdirectories.
- **Structured UI cards (`ui-card` v1) & live previews** — dev servers detected inside a workspace automatically expose a `WorkspacePreviewPanel` on desktop and a `44px` **Live Preview** button on mobile.
  - Quickstart previews serve at `http://*.preview.localhost:8080`.
  - Production deployments can configure a dedicated `--preview-domain` via `deploy/setup.sh` (`Caddyfile.preview`).

## Outbound network & credential custody (Wall 3)

Workspaces never hold raw Vault tokens, LLM API keys, or Git credentials:

- **Egress floor** — loopback, link-local, cloud metadata, container bridge subnets, and `MESHSTEAD_HOST_ADDRESSES` are blocked by default.
- **3-tier allow-list & interactive approvals** — when a command tries to reach a blocked host, Meshstead shows an inline chat card with **Allow once (15m)**, **Allow for workspace**, or **Deny**. Revoke grants anytime under **Admin → Infrastructure & Safety**.
- **Host-bound placeholders (`meshstead_sec_*`)** — Vault and OAuth credentials are exposed to sandboxed commands as opaque placeholders. `core`'s `SecretHttpBroker` and `GitHttpBroker` inject the real credential exclusively on HTTPS requests matching pinned host(s), refusing cross-host redirects or mismatches (`SecretHostMismatch`).
- **Lazy OAuth auto-refresh** — expired OAuth tokens refresh once on demand via `ConnectionTokenRefresher` *after* host-pinning checks pass. If a refresh token is revoked, the UI prompts **Reconnect required**.

## Built-in Chromium browser & Record-to-Skill

Meshstead includes a sandboxed Playwright Chromium browser with live screen streaming:

- **Durable scoped browser profiles (opt-in)** — keep authenticated sessions in private 1-on-1 rooms and private scheduled jobs only (shared rooms are hard-denied). Browser contexts hydrate strictly in memory — zero cookies are written to `/workspace` or `/tmp` — and seal at rest with AES-256-GCM (`SecretBox`).
- **Direct `vault_fill`** — fill saved credentials without printing passwords into tool outputs or LLM context.
- **Record-to-Skill** — capture multi-page browser walkthroughs with in-DOM secret masking and fail-closed `IKnownSecrets` scrubbing into editable `agentskills.io` skill drafts.

## Programmatic Tool Calling (Code Mode)

Inside `p-` and `r-` workspaces, scripts (`execute_code`, `terminal`, `skill_run_script`) can discover and batch read-only built-in and trusted read-only MCP calls over the ephemeral virtual-host HTTP bridge:

```text
http://tools.meshstead.internal
```

Traffic routes through `EgressListener` → `CodeModeBroker` with per-command CSPRNG bearer tokens, dual-gate allowlist/denylist, audience visibility checks, strict call/byte/time budgets, and ANSI + invisible-Unicode + secret scrubbing.
