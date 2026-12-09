## What this changes, and why

<!-- One short paragraph: what a person or an operator will notice. -->

## Idiom Checklist

### Wolverine & Marten
- [ ] **A-Frame & concrete returns:** Endpoints/handlers use `LoadAsync` -> `Validate` -> sync `Handle`, returning concrete types (`IStorageAction<T>`, `IMartenOp`, `CreationResponse`, `AcceptResponse`, `[EmptyResponse]`, `OutgoingMessages`).
- [ ] **Session & transaction hygiene:** No manual `SaveChangesAsync()` when `IDocumentSession` is injected; read-only endpoints/handlers use `IQuerySession` (or `[NonTransactional]`); manual sessions publishing messages enroll `IMartenOutbox`.
- [ ] **Concurrency & messaging:** Sagas and mutable documents enable `.UseOptimisticConcurrency(true)`; thread writes use `FetchForExclusiveWriting<ConversationThread>`; durable messages carry `[MessageIdentity("meshstead.*.v1")]`; HTTP endpoints use `OutgoingMessages` instead of `IMessageBus`.

### Vue 3.5 & Frontend
- [ ] **Vue 3.5 & reactivity:** `<script setup lang="ts">`, type-based `defineProps`/`defineEmits`, Vue 3.5 macros (`defineModel`, `useTemplateRef`, `onWatcherCleanup`, `useId`), `shallowRef` for immutable collections, `@vueuse/core` over hand-rolled browser APIs.
- [ ] **CSS tokens & TanStack Query:** Semantic CSS tokens only (no raw Tailwind palette classes); query keys in `keys.ts` and invalidation via `useQueryClient()` (no direct `@/shared/query/client` imports in `features/**`).
- [ ] **Mobile & touch UX:** No hover-only actions (`pointer-coarse:opacity-100` or tap/long-press); popovers viewport-safe on both alignments.

### Idiom Deviations (write `None` if none)
<!-- Every departure must have an inline `// Idiom deviation: <why>` comment in code and a row below. -->

| Where (file:line) | What we do instead | Why it has to be |
|---|---|---|
| | | |

## Tests

<!-- Counts from the suites at head commit (architecture tests, `codegen test`, Core/Web tests, `pnpm -C web lint/typecheck/test/build`). -->

## Deploy notes

<!-- Prompt-head change? Settings or `.env` keys? Migrations? Rollback notes. -->
