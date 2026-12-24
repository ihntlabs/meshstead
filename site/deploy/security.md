# Security Model

Meshstead treats prompt injection, compromised workspace packages, and curious room members as expected realities — not edge cases to wish away in a system prompt. Security is enforced structurally across **three walls** in separate code paths, processes, and storage boundaries.

![Mobile approval card in Garden Dark theme](/screenshots/mobile-chat-approval-garden-dark.png)

## Wall 1 — Identity & Scope (`core`)

Enforced on every endpoint, SignalR hub, tool invocation, and background job:

- **Per-person authentication:** WebAuthn passkeys, rate-limited passwords, and OIDC/SSO (Entra ID, Okta, Google, Authentik, Pocket ID).
- **Audience scoping:** Private 1-on-1 rooms, learned memories (`MemoryLearner`), knowledge entries, scheduled jobs, persistent browser profiles, and `session_search` are strictly scoped to their owner or room.
- **Per-person `ApprovalAuthority`:** Sensitive tool calls, credentialed actions, and destructive MCP tools pause behind inline approval cards.
- **Hard-blocked private-room-only tools:** Paired `meshstead-node` tools (`device_*`), local MCP apps (`device_mcp_*`), and durable browser profiles are hard-blocked from shared rooms, unattended jobs, board cards, webhooks, and `delegate_task` subagents.
- **Isolated auth schemes:** Device tokens (`msn_...`) use `NodeDevice` auth and cannot access `/api/*` or `/hubs/chat`. Deactivating a person immediately blocks channels, notifications, jobs, and active SignalR sessions.

## Wall 2 — Execution Isolation (`sandbox` & `meshstead-node`)

Agent commands never run inside `core` or with host credentials:

- **MicroVM tier (`deploy/compose.microvm.yaml`):** Dedicated Cloud Hypervisor kernel per workspace on Linux `x86_64` with `/dev/kvm`. Guests have **no network interface**; egress flows over a per-workspace Unix socket through `core:8091`.
- **Container tier (`deploy/compose.quickstart.yaml` / fallback):** Unprivileged `sandbox` container running with `cap_drop: [ALL]`, `no-new-privileges:true`, and `read_only: true`, isolating each workspace directory with hardlink checkpoints.
- **`meshstead-node --clone`:** Clones local Git repositories (`git clone --no-hardlinks --local`) into `~/.local/share/meshstead-node/clones/<slug>` and hard-refuses direct folder or worktree access, keeping your live working tree untouched.
- **Local `policy.json`:** `0600` inside a `0700` directory on the user's machine (fails closed to `Off` if permissions are loosened). Defaults: `files: Ask`, `shell: Off`, `screen: Off`, `cua: Off`. Credential stores (`~/.ssh`, `~/.aws`, `~/.gnupg`, `~/.kube`, OS keychains), dotfiles (`.env*`, `.netrc`), and persistence hooks (`.git/hooks/**`, shell rc files, `systemd`/`LaunchAgents`) are hard-denied.
- **Unattended guard floor:** Scheduled jobs, Kanban dispatches, and webhook runs block pushes to default/protected branches, PR merges, releases, and repo-write API calls by default — even with YOLO mode enabled — unless explicitly opted in.

## Wall 3 — Credential Custody (`core`)

Secrets never enter agent workspaces, tool arguments, or LLM context:

- **Envelope encryption (`SecretBox`):** Every secret is encrypted with its own data key wrapped by a 256-bit key-encryption key (`kek`). In hardened deployments, `/etc/meshstead/keys/kek` is mounted read-only outside `/data` and excluded from backups.
- **Host-bound placeholder injection (`meshstead_sec_*`):** Commands inside sandboxes receive opaque placeholders. `SecretHttpBroker` and `GitHttpBroker` substitute real secrets **only** on outbound HTTPS requests matching pinned host(s), refusing cross-host attempts (`SecretHostMismatch`) and disabling redirects.
- **Lazy single-flight OAuth refresh (`ConnectionTokenRefresher`):** Expired OAuth tokens refresh strictly *after* host-pinning checks pass, so a mismatched host can never trigger a refresh or read a token.
- **Output & classifier scrubbing:** `IKnownSecrets` scrubbing runs across tool outputs, `ui-card` payloads, Record-to-Skill captures, `meshstead-node` responses, and `DecisionInputScrubber` inputs before leaving their boundary.

## Network & protocol defenses

- **SSRF egress floor:** Blocks loopback, link-local, cloud metadata, container bridge subnets, and `MESHSTEAD_HOST_ADDRESSES` across `web_fetch`, workspace egress, SSH targets, A2A connectors, and `bridge-v1` outbound URLs (with explicit opt-in required for private/LAN `bridge-v1` URLs).
- **Signed `bridge-v1` & webhooks:** HMAC-SHA256 signatures with `±300s` replay window, constant-time verification, deduplication, and uniform `401` responses on unknown bridge slugs.
- **Sandboxed `mcp-app` iframes:** Opaque `sandbox="allow-scripts"` iframes with char-0 CSP injection, dual-origin sanitization, and click-to-load shields on untrusted servers.
- **Architecture guard tests:** Automated `ChannelBoundaryTests`, `IdiomGuardTests`, `ReadPathTests`, `AdminAnswerTests`, `LayoutTests`, and `NotBodyTests` run on every CI build.
