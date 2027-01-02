# Meshstead Architecture & Quickstart Internals

This document covers Meshstead's runtime architecture, isolation boundaries, and the automatic defaults used by [`deploy/compose.quickstart.yaml`](../deploy/compose.quickstart.yaml).

---

## Stack Overview

- **Backend (`core`):** .NET 10 (`Meshstead.Web` + `Meshstead.Core` + `Meshstead.Abstractions`)
- **Sessions & Persistence:** Marten event-sourced sessions and document store on PostgreSQL + `pgvector`
- **Execution & Background Dispatch:** Wolverine durable turn handlers, subagent delegation, Kanban workflow sagas, and scheduled/event-triggered jobs
- **Real-Time Streaming:** SignalR hubs for chat turns, approval cards, board updates, and live agent browser screen sharing
- **Frontend:** Vue 3 + TypeScript + Vite installable PWA (`web/`, built into `src/Meshstead.Web/wwwroot`)

---

## Three Structural Security Walls

1. **Identity & Scope Wall (`core`):**
   - Per-person authentication (WebAuthn passkeys or passwords) and org/role membership.
   - Room, memory, and `session_search` audience scoping so private chats, learned facts, and credentials stay isolated from other people and shared rooms.
   - Per-person `ApprovalAuthority` for sensitive tool calls and credentialed actions.

2. **Execution Isolation Wall (`ISandboxRunner` in `Meshstead.Sandbox`):**
   - Agents never execute commands directly on the host or access Postgres, LLM API keys, or `core` internal state.
   - **MicroVM tier** *(default on Linux `x86_64` when `/dev/kvm` is usable via `Sandbox:Backend=auto`)*: Cloud Hypervisor per-workspace kernel isolation (`deploy/compose.microvm.yaml`).
   - **Container tier** *(explicit default in `compose.quickstart.yaml`, and automatic fallback anywhere `/dev/kvm` is unavailable)*: isolated per-workspace directories inside the `sandbox` container with hardlink checkpoints and loopback port preview.
   - **Paired `meshstead-node` (`--clone` / worktree / direct):** Opt-in local device workspaces with strict symlink/containment enforcement; `meshstead-node run --clone` creates isolated local Git clones under `~/.local/share/meshstead-node/clones/` so the user's live working tree stays untouched.

3. **Credential Custody Wall (`core`):**
   - Platform LLM provider keys, Git Smart-HTTP tokens, and per-user Vault secrets stay inside `core` and are never exposed into shared workspaces.
   - Host-bound `meshstead_sec_*` placeholders and OAuth connections refresh lazily on demand (`ConnectionTokenRefresher`) behind `SecretHttpBroker`, `GitHttpBroker`, and `ConnectionAccess` after host-pinning checks pass.

---

## Channel Adapter Boundary

Messaging channel adapters (`Meshstead.Channels.Telegram`, `Meshstead.Channels.Discord`, `Meshstead.Channels.Slack`) live in isolated `Meshstead.Channels.*` projects that reference **only** `Meshstead.Abstractions` (enforced by `ChannelBoundaryTests`). Only `Meshstead.Web` references and wires channel adapters into inbound processing and delivery routing.

Out-of-process community platforms (Matrix, Signal, WhatsApp, Microsoft Teams, custom HTTP) connect via the HMAC-SHA256 signed `bridge-v1` protocol documented in [docs/channel-bridge-protocol.md](channel-bridge-protocol.md) with org-scoped `ChannelDirectory` isolation and shared `/link` / Wall-1 routing.

---

## Quickstart Auto-Configuration Internals (`deploy/compose.quickstart.yaml`)

- **`Meshstead:Quickstart=true`:** Defaults `Meshstead:PublicUrl` to `http://localhost:8080` and enables live workspace previews on `http://*.preview.localhost:8080`. Explicit `Meshstead:PublicUrl` values still enforce HTTPS for non-localhost hosts.
- **Persistent 256-bit secrets key:** When no external `/run/meshstead-keys` mount or `Meshstead:Secrets:KeyDir` is configured, `core` generates and persists a `0400` 32-byte key at `/data/secrets/kek` inside the `core-data` Docker volume.
- **Volumes & internal networks:** Uses standard Docker named volumes (`core-data`, `pg-data`, `sandbox-data`, `quickstart-secrets`) and default internal tokens on `internal: true` Docker networks. This is intended for local or trusted-LAN use; for internet-facing or multi-tenant deployments, use [docs/hardened-deployment.md](hardened-deployment.md).
