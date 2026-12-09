# Meshstead Agent & Contributor Guide

Meshstead is a showcase of idiomatic **Wolverine 6.64 / Marten 9.59 (.NET 10)** and **Vue 3.5 / Vite 8 / Pinia 4 / TanStack Query / VueUse 15**. Keep all changes aligned with these non-negotiables and verify with the architecture/idiom guards before committing.

## 1. Critter Stack (Wolverine & Marten) Non-Negotiables

- **A-Frame handlers & endpoints:** Structure endpoints and handlers as `LoadAsync` -> `Validate` (returning `ProblemDetails` / `WolverineContinue.NoProblems`) -> synchronous `Handle` / endpoint method. Keep classes single-endpoint unless every method consumes the class-level `LoadAsync`/`Validate`/`Before` outputs.
- **Concrete return types:** Return `IStorageAction<T>`, `IMartenOp`, `CreationResponse`, `AcceptResponse`, `[EmptyResponse]`, `OutgoingMessages`, or concrete DTOs/tuples rather than `IResult` + manual persistence.
- **Zero manual `SaveChangesAsync()` on injected `IDocumentSession`:** Wolverine's `AutoApplyTransactions()` commits `IDocumentSession` automatically. Never call `session.SaveChangesAsync()` inside a Wolverine HTTP endpoint or message handler that injects `IDocumentSession`.
- **Read-only paths use `IQuerySession`:** Inject `IQuerySession` (not `IDocumentSession` or write-session stores) on `[WolverineGet]` endpoints and read-only handlers. If `[Entity]`/`[Aggregate]` is used on a GET, mark the endpoint `[NonTransactional]`.
- **Manual sessions & outbox:** When opening a manual `LightweightSession`/`DirtyTrackedSession` outside Wolverine's transaction middleware (e.g. background services, AI tools), enroll `IMartenOutbox` on the session before publishing messages.
- **Thread stream locking:** All `ConversationThread` writes must use `session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct)` (checking `stream.Aggregate is { Closed: false }`), never raw `session.Events.Append(...)`.
- **Optimistic concurrency & durable messages:** Enable `.UseOptimisticConcurrency(true)` on every Marten `Saga` and mutable document. Annotate every durable/queued message with `[MessageIdentity("meshstead.<area>.<name>.v1")]`.
- **No `IMessageBus` in HTTP endpoints:** Return `OutgoingMessages` (or cascaded tuple elements) instead of injecting `IMessageBus`.
- **Intentional exceptions:** Any deliberate departure from these rules requires an inline `// Idiom deviation: <why>` comment and an explicit justification in the PR.
- **Skills:** Consult `critterstack-router` (or `.agents/skills/` when linked via `sync-critterstack.py --preset marten-wolverine`) before writing new Wolverine/Marten shapes.

## 2. Vue 3.5, Vite 8 & Frontend Non-Negotiables

- **SFC & reactivity:** Always use `<script setup lang="ts">` with type-based `defineProps<...>()` / `defineEmits<...>()`. Prefer Vue 3.5 macros (`defineModel()`, `useTemplateRef()`, `onWatcherCleanup()`, `useId()`). Use `shallowRef` for immutable collections and external objects (replace references instead of mutating arrays/sets in place).
- **Semantic CSS tokens only:** `web/src/shared/styles/main.css` resets Tailwind's default palette (`--color-*: initial;`). Never use raw Tailwind palette classes (`bg-emerald-500`, `text-sky-700`, `bg-black/40`, `text-white/80`, etc.) — they emit dead CSS. Always use semantic tokens (`bg-primary`, `text-muted-foreground`, `bg-status-success`, etc.).
- **Server state via TanStack Query:** Define query keys in `web/src/shared/query/keys.ts` and invalidate via `useQueryClient()`. Never import `@/shared/query/client` directly inside `web/src/features/**` UI components.
- **Composables & thin pages:** Use `@vueuse/core` (`useLocalStorage`, `useClipboard`, `useEventListener`, `useTimestamp`, etc.) instead of hand-rolled browser APIs. Keep route pages thin (`BoardsPage.vue` + `useBoards.ts` pattern) and decompose large features into composables + focused subcomponents.

## 3. Product & Self-Hosting Principles

- **Protect self-hoster ergonomics:** Never introduce extra DNS records, wildcard/DNS-01 certs, reverse-proxy rules, extra containers/services, host privileges, required env vars, or manual config-file edits without raising the trade-off and getting a deliberate product decision.
- **Zero-config defaults:** Keep `http://localhost` working out of the box and existing installs working without new prerequisites; pair any advanced tier (e.g. isolated origin) with a low-friction default.
- **Question backward-compatibility layers:** Meshstead is a greenfield, single-install app. Prefer a clean model change plus a small idempotent startup migration (e.g. `RoomUpgrade` / `SkillUpgrade`) over dual-path schemas, wire aliases, or compatibility shims.

## 4. Mobile & Touch-First UI Guardrails

- **No hover-only actions:** Never gate interactive controls solely behind `hover:` or `group-hover:`. Pair with `pointer-coarse:opacity-100` (with compact touch targets) and/or an explicit tap or long-press gesture.
- **Viewport-safe popovers:** Anchor popovers/menus for both left-aligned and right-aligned (`mine`) items (`left-0` vs `right-0`), clamp to `max-w-[calc(100vw-2rem)]`, and use a bottom sheet or centered modal on `< sm`.
- **Mobile keyboard discipline:** Only auto-focus inputs inside popovers/pickers when `(pointer: fine)` matches.
- **Verify beyond jsdom:** Vitest + jsdom cannot catch hover invisibility, CSS overflow, or touch targets. Verify interactive UI changes in Playwright/browser at both mobile touch (`~390x844`, `hasTouch: true`) and desktop (`1280x800`).

## 5. WSL Toolchain Quick Reference (`meshstead-wsl-dev`)

- **.NET SDK:** Always use `/home/jeff/.dotnet/dotnet` (`10.0.300`), not `/usr/bin/dotnet`.
- **Offline NuGet restore:** `HOME=/tmp NUGET_PACKAGES=/home/jeff/.nuget/packages /home/jeff/.dotnet/dotnet restore Meshstead.slnx --source /home/jeff/.nuget/packages`
- **Backend tests:**
  - Core: `timeout 180 /home/jeff/.dotnet/dotnet test --project tests/Meshstead.Core.Tests --no-restore`
  - DB-less architecture guards: `timeout 180 /home/jeff/.dotnet/dotnet test --project tests/Meshstead.Web.Tests --no-restore -- --filter-class "*IdiomGuardTests|*ReadPathTests|*AdminAnswerTests|*LayoutTests|*ChannelBoundaryTests|*NotBodyTests"`
  - Full Web suite (Podman): `DOCKER_HOST=unix:///run/user/1000/podman/podman.sock timeout 300 /home/jeff/.dotnet/dotnet test --project tests/Meshstead.Web.Tests --no-restore`
- **Frontend (`web/`):** Use `/home/jeff/.nvm/versions/node/v24.15.0/bin/pnpm --dir web <lint|typecheck|test|build>` (offline install: `pnpm --dir web install --offline`).
