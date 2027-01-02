# Architecture

Meshstead is built as an idiomatic **.NET 10** backend using **Wolverine** and **Marten** on **PostgreSQL + `pgvector`**, paired with a **Vue 3.5 / Vite 8 / Pinia 4 / TanStack Query** progressive web app.

## High-level topology

```text
  Web PWA / Telegram / Discord / Slack / bridge-v1
                         │
                         ▼
        ┌─────────────────────────────────┐
        │         core (Meshstead.Web)    │  Wall 1: Identity, Scope, Approvals
        │  Wolverine + Marten + SignalR   │  Wall 3: SecretBox & HTTP Brokers
        └────────┬───────────────┬────────┘
                 │               │
        PostgreSQL + pgvector    ├──► sandbox (HTTP :8090 / egress :8091)
        (event streams, docs,    │     ├── Cloud Hypervisor KVM microVM (x86_64)
         vectors, outbox)        │     └── Unprivileged container fallback
                                 │
                                 └──► /hubs/node (outbound WebSocket)
                                       ├── meshstead-node (--clone / worktree / CUA / MCP)
                                       ├── --profile lan-bridge (Home Assistant & LAN MCP)
                                       └── --profile workspace-host (org shared workspaces)
```

## Solution layout (`src/`)

| Project | Responsibility |
| --- | --- |
| `Meshstead.Web` | HTTP endpoints (Wolverine HTTP), SignalR hubs, auth, setup, admin, and embedded PWA (`wwwroot`) |
| `Meshstead.Core` | Domain model, rooms, memory, knowledge, extensions, secrets (`SecretBox`), decision classifier, routing |
| `Meshstead.Agent` | Turn execution loop, prompt assembly, tool folding (`tool_search`), verification, compaction |
| `Meshstead.Tools` | Built-in agent tools, browser tool integration, `render_card`, sandbox & file tools |
| `Meshstead.Abstractions` | Minimal shared contracts (only dependency allowed for channel adapters) |
| `Meshstead.Channels.*` | Isolated adapters for `Telegram`, `Discord`, and `Slack` (boundary enforced by `ChannelBoundaryTests`) |
| `Meshstead.Plugins.*` | Opt-in first-party modules (`GitHub`, `HomeAssistant`) with `DefaultEnabled = false` |
| `Meshstead.Sandbox` / `.MicroVm` / `.Abstractions` / `.Protocol` | Container & Cloud Hypervisor microVM runners and egress bridge |
| `Meshstead.GuestAgent` / `.GuestProtocol` | Minimal guest agent running inside microVMs over Unix sockets |
| `Meshstead.Node` / `.NodeProtocol` | Single-binary NativeAOT local device daemon (`--clone`, CUA, local MCP, `lan-bridge`, `workspace-host`) |
| `Meshstead.Identity` / `.Messages` | Auth primitives and durable Wolverine message contracts |

## Key runtime patterns

- **A-Frame Wolverine handlers & endpoints:** `LoadAsync` → `Validate` (`ProblemDetails` / `WolverineContinue.NoProblems`) → synchronous handler/endpoint returning concrete storage actions or DTOs. `AutoApplyTransactions()` commits Marten sessions automatically without manual `SaveChangesAsync()` calls.
- **Event-sourced conversation streams:** `ConversationThread` writes use exclusive stream locking (`FetchForExclusiveWriting<ConversationThread>`) to guarantee consistent turn ordering.
- **Durable orchestration:** Kanban board cards run via Wolverine `CardWorkflowSaga` sagas; scheduled and webhook-triggered jobs persist through Wolverine's PostgreSQL-backed durability agent.
- **Read-path separation:** `[WolverineGet]` endpoints inject `IQuerySession` (never write sessions), verified by `ReadPathTests`.
- **Single-instance runtime:** Runs in `DurabilityMode.Solo` so self-hosters do not need external RabbitMQ or Redis.

For the agent loop itself (compaction, caching, deferred tool folding, verification hooks, routing, and research background), see [Harness Design & Research](/reference/harness-design).

## Quickstart auto-configuration

When `Meshstead:Quickstart=true` (`deploy/compose.quickstart.yaml`):

- `Meshstead:PublicUrl` defaults to `http://localhost:8080` and live previews serve on `http://*.preview.localhost:8080`. Explicit non-localhost URLs still enforce HTTPS.
- If no external `/run/meshstead-keys` mount or `Meshstead:Secrets:KeyDir` is configured, `core` generates and persists a `0400` 32-byte key at `/data/secrets/kek` inside `core-data`.
- Standard Docker volumes (`core-data`, `pg-data`, `sandbox-data`, `quickstart-secrets`) and `internal: true` networks (`db`, `sandbox`) isolate Postgres and the sandbox from external ingress.
