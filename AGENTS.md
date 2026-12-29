# Meshstead Agent & Contributor Guide

Meshstead is a showcase of idiomatic **Wolverine 6.64 / Marten 9.59 (.NET 10)** and **Vue 3.5 / Vite 8 / Pinia 4 / TanStack Query / VueUse 15**. Keep all changes aligned with these non-negotiables and verify with the architecture/idiom guards before committing.

Before modifying an unfamiliar subsystem, read [docs/codebase-map.md](docs/codebase-map.md) for the project map and cross-cutting coupling traps ("touch X → check Y").

## 1. Critter Stack (Wolverine & Marten) Non-Negotiables

- **A-Frame handlers & endpoints:** Structure endpoints and handlers as `LoadAsync` -> `Validate` (returning `ProblemDetails` / `WolverineContinue.NoProblems`) -> synchronous `Handle` / endpoint method. Use `[Entity]` for unguarded primary-key loads, dedicated stores for documents guarded by `ReadPathTests`, and `LoadAsync` for composed reads or authorization checks. Endpoints that decide a verdict under `FetchForExclusiveWriting` are an established house pattern. Keep classes single-endpoint unless every method consumes the class-level `LoadAsync`/`Validate`/`Before` outputs.
- **Concrete return types:** Return `IStorageAction<T>`, `IMartenOp`, `CreationResponse`, `AcceptResponse`, `[EmptyResponse]`, `OutgoingMessages`, or concrete DTOs/tuples rather than `IResult` + manual persistence.
- **Zero manual `SaveChangesAsync()` on injected `IDocumentSession`:** Wolverine's `AutoApplyTransactions()` commits `IDocumentSession` automatically. Never call `session.SaveChangesAsync()` inside a Wolverine HTTP endpoint or message handler that injects `IDocumentSession`, except when committing before an external non-idempotent side effect that cannot use a durable message (documented with `// Idiom deviation:`).
- **Read-only paths use `IQuerySession`:** Inject `IQuerySession` (not `IDocumentSession` or write-session stores) on `[WolverineGet]` endpoints and read-only handlers. If `[Entity]`/`[Aggregate]` is used on a GET, mark the endpoint `[NonTransactional]`.
- **Manual sessions & outbox:** When opening a manual `LightweightSession`/`DirtyTrackedSession` outside Wolverine's transaction middleware (e.g. background services, AI tools), enroll `IMartenOutbox` on the session before publishing messages.
- **Thread stream locking:** Writes to an existing `ConversationThread` stream must use `session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct)` (checking `stream.Aggregate is { Closed: false }`), never raw `session.Events.Append(...)`. Use `StartStream` when creating a new thread.
- **Deletion & cleanup hygiene:** Any new Marten document with a `ThreadId`, `RoomId`, or `PersonId` must be covered by `ThreadEraser` (enforced by `IdiomGuardTests`), `DeleteRoomHandler`, or `PersonDataCatalog` + `ErasePersonHandler` + `DeactivatePerson` (enforced by `IdiomGuardTests.person_eraser_covers_every_person_keyed_document`), or explicitly allowlisted with a reason. File, sandbox, and upstream cleanups must run via durable post-commit messages with retries.
- **Optimistic concurrency & durable messages:** Enable `.UseOptimisticConcurrency(true)` on mutable documents (`Wolverine.Saga` subclasses inherit `int Version` for numeric-revision optimistic concurrency automatically — do not call `.UseOptimisticConcurrency(true)` on a `Saga`). Annotate every durable/queued message with `[MessageIdentity("meshstead.<area>.<name>.v1")]`.
- **No `IMessageBus` in HTTP endpoints:** Return `OutgoingMessages` (or cascaded tuple elements) instead of injecting `IMessageBus`.
- **Intentional exceptions:** Any deliberate departure from these rules requires an inline `// Idiom deviation: <why>` comment and an explicit justification in the PR.
- **Skills:** Consult the repo-owned `.agents/skills/meshstead-*` skills (and `critterstack-router` / linked Critter Stack skills when installed) before writing new Wolverine/Marten or Vue shapes.

## 2. Vue 3.5, Vite 8 & Frontend Non-Negotiables

- **SFC & reactivity:** Always use `<script setup lang="ts">` with type-based `defineProps<...>()` / `defineEmits<...>()`. Prefer Vue 3.5 macros (`defineModel()`, `useTemplateRef()`, `onWatcherCleanup()`, `useId()`). Use `shallowRef` for immutable collections and external objects (replace references instead of mutating arrays/sets in place).
- **Semantic CSS tokens only:** `web/src/shared/styles/main.css` resets Tailwind's default palette (`--color-*: initial;`). Never use raw Tailwind palette classes (`bg-emerald-500`, `text-sky-700`, `bg-black/40`, `text-white/80`, etc.) — they emit dead CSS. Always use semantic tokens (`bg-primary`, `text-muted-foreground`, `bg-status-success`, etc.).
- **Server state via TanStack Query:** Define query keys in `web/src/shared/query/keys.ts` and invalidate via `useQueryClient()`. Never import `@/shared/query/client` directly inside `web/src/features/**` UI components.
- **Composables & thin pages:** Use `@vueuse/core` (`useLocalStorage`, `useClipboard`, `useEventListener`, `useTimestamp`, etc.) instead of hand-rolled browser APIs. Keep route pages thin (`BoardsPage.vue` + `useBoards.ts` pattern) and decompose large features into composables + focused subcomponents.
- **UX craft guardrails:** Follow [.agents/skills/meshstead-ux-craft/SKILL.md](.agents/skills/meshstead-ux-craft/SKILL.md) (alongside [.agents/skills/meshstead-vue-patterns/SKILL.md](.agents/skills/meshstead-vue-patterns/SKILL.md)) for form controls, secret/identifier hygiene, summary-first settings, `<ConfirmDialog>` safety, mobile ergonomics, and `useId()` / 400-LOC hygiene.

## 3. Product & Self-Hosting Principles

- **Protect self-hoster ergonomics:** Never introduce extra DNS records, wildcard/DNS-01 certs, reverse-proxy rules, extra containers/services, host privileges, required env vars, or manual config-file edits without raising the trade-off and getting a deliberate product decision.
- **Zero-config defaults:** Keep `http://localhost` working out of the box and existing installs working without new prerequisites; pair any advanced tier (e.g. isolated origin) with a low-friction default.
- **Question backward-compatibility layers:** Meshstead is an early-stage (pre-1.0) open-source app. Prefer a clean model change plus a small idempotent startup migration (e.g. `RoomUpgrade` / `SkillUpgrade`) over dual-path schemas, wire aliases, or compatibility shims.

## 4. Mobile & Touch-First UI Guardrails

- **No hover-only actions:** Never gate interactive controls solely behind `hover:` or `group-hover:`. Pair with `pointer-coarse:opacity-100` (with compact touch targets) and/or an explicit tap or long-press gesture.
- **Viewport-safe popovers:** Anchor popovers/menus for both left-aligned and right-aligned (`mine`) items (`left-0` vs `right-0`), clamp to `max-w-[calc(100vw-2rem)]`, and use a bottom sheet or centered modal on `< sm`.
- **Mobile keyboard discipline:** Only auto-focus inputs inside popovers/pickers when `(pointer: fine)` matches.
- **Verify beyond jsdom:** Vitest + jsdom cannot catch hover invisibility, CSS overflow, or touch targets. Verify interactive UI changes in Playwright/browser at both mobile touch (`~390x844`, `hasTouch: true`) and desktop (`1280x800`).

## 5. Verification Quick Reference

- **Full local CI parity (required before opening/merging a PR):** `./scripts/check-ci.sh` (supports `--backend`, `--frontend`, `--no-restore`). Never merge on filtered-only `Meshstead.Core.Tests` / `Meshstead.Sandbox.Tests` runs, and wait for green GitHub Actions CI before merging to `dev`.
- **Backend tests (individual commands):**
  - Core: `dotnet test --project tests/Meshstead.Core.Tests`
  - Sandbox: `dotnet test --project tests/Meshstead.Sandbox.Tests`
  - DB-less architecture & idiom guards: `dotnet test --project tests/Meshstead.Web.Tests -- --filter-class "*IdiomGuardTests" --filter-class "*ReadPathTests" --filter-class "*AdminAnswerTests" --filter-class "*LayoutTests" --filter-class "*ChannelBoundaryTests" --filter-class "*NotBodyTests"`
  - Full Web suite (requires container runtime / Testcontainers): `dotnet test --project tests/Meshstead.Web.Tests`
  - Wolverine codegen: `dotnet run --project src/Meshstead.Web -- codegen test`
- **Frontend (`web/`):** `pnpm --dir web lint && pnpm --dir web typecheck && pnpm --dir web test && pnpm --dir web build`
