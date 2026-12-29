# Meshstead Codebase Map & Coupling Traps

A quick-reference index of what lives where across `src/`, `web/src/`, and `tests/`, plus the cross-cutting invariants ("if you touch X, also check Y") enforced by unit and architecture tests.

> For runtime security walls and quickstart internals, see [docs/architecture.md](architecture.md). For Wolverine/Marten and Vue coding rules, see [AGENTS.md](../AGENTS.md).

---

## 1. Solution Project Map (`src/`)

### Contracts & Wire Protocols

| Project | Responsibility & Key Contents | Boundary / Rule |
|---|---|---|
| `Meshstead.Abstractions` | Shared strongly-typed IDs (`OrgId`, `PersonId`, `RoomId`, `ThreadId`, `TurnId`, `AgentId`), `TurnContext`, `Initiators` (`IsInteractivePerson`, `IsUnattended`, `ByJob`, `ByBoardCard`), `Scope`, `Visibility`, `Secrets`, channel/plugin/tool contracts | Shared contract layer; no heavy runtime deps |
| `Meshstead.Messages` | Durable Wolverine message records (`ExecuteTool`, `RunTurn`, `ClaimJob`, `InboundWebhookReceived`, `SendChannelDelivery`, etc.) | Every durable message must carry `[MessageIdentity("meshstead.<area>.<name>.v1")]` (`MessageNameTests`) |
| `Meshstead.SandboxProtocol` | Core ↔ Sandbox wire protocol (`EgressWire`, `EgressRefusal`, `SandboxContracts`, `WorkspaceKey`, `GitHost`, `EditPatch`, `CommitIdentity`) | Zero DB/Marten/Wolverine refs (`LayoutTests`) |
| `Meshstead.GuestProtocol` | Host ↔ MicroVM guest vsock frames (`Frames`, `BootSecret`, `GuestLimits`, `GuestPorts`) | Zero DB/Marten/Wolverine refs (`LayoutTests`) |

### Core Domain, Agent, Tools & Host

| Project | Responsibility & Key Contents |
|---|---|
| `Meshstead.Core` | Marten document models, stores, crypto custody (`SecretBox`, `KnownSecrets`), and domain services (`Agents`, `ApiKeys`, `Artifacts`, `Auth`, `Boards`, `Channels`, `Connections`, `Delivery`, `Gifs`, `ImageGen`, `Jobs`, `Knowledge`, `MailCalendar`, `Mcp`, `Memories`, `Orgs`, `Product`, `Rooms`, `Search`, `Secrets`, `Skills`, `Subagents`, `SystemMail`, `Vault`, `Visibility`, `Voice`, `Webhooks`) |
| `Meshstead.Identity` | EF Core ASP.NET Identity (`MeshsteadUser`, `IdentityDb`, migrations) for passwords and WebAuthn passkeys |
| `Meshstead.Agent` | LLM providers, turn engine (`Turns/`, `PromptBuilder`), addressing, board/job/subagent turn loops, memory/knowledge/skill prompt assembly |
| `Meshstead.Tools` | `ToolRegistry`, `ExecuteToolHandler`, `DangerousCommands`, built-in tools (`Admin`, `Artifacts`, `Boards`, `BuiltIn`, `Connections`, `ImageGen`, `Jobs`, `Knowledge`, `Lists`, `MailCalendar`, `Mcp`, `Memories`, `Network`, `Outputs`, `Plugins`, `Sandbox`, `Search`, `Secrets`, `Skills`, `Subagents`, `SystemMail`), egress & Git credential brokers (`Egress/EgressWindows`, `Egress/EgressDecision`, `Git/GitHttpBroker`, `Git/UnattendedGitGuard`, `Git/GitBrokerAccess`) |
| `Meshstead.Web` | Composition root (`Program.cs`), Wolverine HTTP endpoints, SignalR hubs, OAuth / MCP OAuth / Webhook receivers, startup migrations (`RoomUpgrade`, etc.), Marten & Wolverine wiring, and serves built SPA from `wwwroot/` |

### Sandbox & MicroVM Runtime

| Project | Responsibility & Key Contents | Boundary / Rule |
|---|---|---|
| `Meshstead.Sandbox.Abstractions` | `Exec`, `MachineProfile`, `SandboxSettings`, `IRunnerDelays` | Zero DB/Marten/Wolverine refs (`LayoutTests`) |
| `Meshstead.Sandbox` | Sandbox HTTP daemon (`SandboxApi`, `SandboxHost`), container & microVM runners, egress proxy, checkpoints, git proxy | Zero DB refs (`LayoutTests`, `BackendLayoutTests`) |
| `Meshstead.Sandbox.MicroVm` | Cloud Hypervisor MicroVM host, vsock client, root image & workspace store | Zero DB refs (`LayoutTests`, `EngineLayoutTests`) |
| `Meshstead.GuestAgent` | In-VM vsock exec and TCP tunnel daemon | Runs inside MicroVM guest |

### Isolated Channels & Plugins

| Projects | Responsibility | Boundary / Rule |
|---|---|---|
| `Meshstead.Channels.Telegram`, `Meshstead.Channels.Discord`, `Meshstead.Channels.Slack` | Outbound/inbound messaging platform adapters | Reference **only** `Meshstead.Abstractions`; referenced **only** by `Meshstead.Web` (`ChannelBoundaryTests`) |
| `Meshstead.Plugins.GitHub`, `Meshstead.Plugins.HomeAssistant` | Isolated connector plugins & tool packs | Reference **only** `Meshstead.Abstractions`; referenced **only** by `Meshstead.Web` (`PluginBoundaryTests`) |

---

## 2. Frontend Map (`web/src/`)

- **`app/`**: Shell, routing, navigation, and global chrome (`App.vue`, `AppShell.vue`, `AppSidebar.vue`, `router.ts`, `nav.ts`, `settingsNav.ts`, `QuickJumpDialog.vue`, `ThemeMenu.vue`).
- **`features/`**: Feature slices (`admin`, `auth`, `boards`, `chat`, `knowledge`, `lists`, `settings`, `setup`, `voice`).
- **`shared/`**:
  - `api/` — typed HTTP clients per feature
  - `query/keys.ts` — canonical TanStack Query keys (invalidate via `useQueryClient()`, never import `@/shared/query/client` in `features/**`)
  - `realtime/` — SignalR client and live event wiring
  - `styles/main.css` — semantic CSS tokens (default Tailwind palette is reset; never use raw palette classes like `bg-emerald-500` or `bg-black/40`)
  - `ui/` — `shadcn-vue` primitives
  - `lib/`, `push/` — helpers and Web Push

---

## 3. Test Suites (`tests/`)

- **`Meshstead.Core.Tests`** (~2,900 tests, ~15s, DB-less): domain logic, `PromptBuilderTests`, `EgressWireTests`, `UnattendedGitGuardTests`, `ToolContractTests`, webhook verifiers.
- **`Meshstead.Sandbox.Tests`** (~524 tests, ~12s, DB-less): sandbox runner, egress proxy, `BackendLayoutTests`.
- **`Meshstead.Sandbox.MicroVm.Tests`** (DB-less): MicroVM backend & `EngineLayoutTests`.
- **`Meshstead.Web.Tests`**:
  - **DB-less (no container runtime needed):** `Architecture/IdiomGuardTests`, `ReadPathTests`, `AdminAnswerTests`, `ChannelBoundaryTests`, `NotBodyTests`, `LayoutTests`, `Api/MessageNameTests`.
  - **Integration (requires Docker/Podman Testcontainers):** `Architecture/EndpointAuthorizationTests`, `Architecture/CallerMiddlewareTests`, `Architecture/PluginBoundaryTests`, `Api/WireSurfaceTests`, `Authority/*`, `Jobs/*`, `Mcp/*`, `OAuth/*`, `Webhooks/*`, etc.

---

## 4. Coupling Traps ("If you touch X → also check Y")

| If you touch… | Also check / update… |
|---|---|
| `EgressRefusal` (`src/Meshstead.SandboxProtocol/EgressWire.cs`) | `EgressWire.Says(...)` and the exhaustive `answers` table in `tests/Meshstead.Core.Tests/Egress/EgressWireTests.cs` |
| `PromptBuilder` notes (`src/Meshstead.Agent/Turns/PromptBuilder.cs`) | Exact-string assertions in `tests/Meshstead.Core.Tests/PromptBuilderTests.cs` |
| Any HTTP endpoint (`src/Meshstead.Web/**`) | `EndpointAuthorizationTests` route table + `WireSurfaceTests` (if surface/refusal pinned) + DB-less guards (`IdiomGuardTests`, `ReadPathTests`, `AdminAnswerTests`, `NotBodyTests`) + `codegen test` |
| Any durable Wolverine message (`src/Meshstead.Messages/**` or `src/Meshstead.Web/**`) | `[MessageIdentity("meshstead.<area>.<name>.v1")]` + `tests/Meshstead.Web.Tests/Api/MessageNameTests.cs` (or `ToolContractTests.cs` for tool wire messages) |
| `TurnContext` or `Initiators` (`src/Meshstead.Abstractions/`) | `TurnContextWire` round-trip in `tests/Meshstead.Core.Tests/ToolContractTests.cs` |
| `EgressWindows` / `GitHttpBroker` / `UnattendedGitGuard` (`src/Meshstead.Tools/Egress/`, `src/Meshstead.Tools/Git/`) | Concurrent-window guardrail propagation (`UnattendedGuarded`, `AnyGuardedGitLocked`) + `UnattendedGitGuardTests` + `UnattendedGuardrailsTests` |
| Approval / YOLO / unattended rules (`src/Meshstead.Core/Turns/`, `src/Meshstead.Tools/`, `src/Meshstead.Web/Jobs/`) | `Authority/*Tests` + `ApprovalAuthorityTests` + `YoloModeTests` + `UnattendedGuardrailsTests` |
| Inbound webhooks (`src/Meshstead.Core/Webhooks/`, `src/Meshstead.Web/Webhooks/`) | Single-session atomic receipt + payload + outbox, `DocumentAlreadyExistsException` duplicate middleware in `Program.cs`, `InboundWebhookTests` |
| `.csproj` references in Sandbox / Channels / Plugins | `LayoutTests`, `BackendLayoutTests`, `EngineLayoutTests`, `ChannelBoundaryTests`, `PluginBoundaryTests` |
| Persisted Marten document schema (`src/Meshstead.Core/**`) | `.agents/skills/meshstead-marten-migrations/SKILL.md`, `.UseOptimisticConcurrency(true)` (never on `Wolverine.Saga`), idempotent startup upgrade if needed |
| Person-, room-, or thread-keyed Marten document | `PersonDataCatalog` + `ErasePersonHandler` + `DeactivatePerson` (`IdiomGuardTests.person_eraser_covers_every_person_keyed_document`), `DeleteRoomHandler`, or `ThreadEraser` (`IdiomGuardTests.thread_eraser_covers_every_thread_keyed_document`) |
| Frontend settings/admin tabs (`web/src/app/settingsNav.ts`, `web/src/features/admin/`, `web/src/features/settings/`) | `web/tests/consolidatedSettings.spec.ts` + feature specs + `pnpm -C web lint && typecheck && test && build` |

---

## 5. Pre-PR & Merge Discipline

1. **One focused branch & conversation per feature/slice.**
2. **Run `./scripts/check-ci.sh`** before opening a PR (runs Release build, full unfiltered `Meshstead.Core.Tests`, full unfiltered `Meshstead.Sandbox.Tests`, DB-less `Meshstead.Web.Tests` + `MessageNameTests`, `codegen test`, and full frontend lint/typecheck/Vitest/build). Pass `--no-restore` when working offline on WSL.
3. **Run targeted Testcontainers integration tests** (`dotnet test --project tests/Meshstead.Web.Tests -- --filter-class "*<Slice>*"`) whenever you modify `Meshstead.Web` endpoints, handlers, Marten schemas, or auth tables.
4. **Wait for GitHub Actions CI to pass on the PR** before merging to `dev`.
