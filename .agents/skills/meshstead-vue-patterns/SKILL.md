---
name: meshstead-vue-patterns
description: >-
  Use when adding or modifying Vue 3.5 components, pages, composables, Pinia
  stores, semantic CSS styles, or Vitest specs in web/.
---

# Meshstead Frontend Patterns (Vue 3.5, Vite 8 & TanStack Query)

Follow these canonical patterns enforced by `web/eslint.config.js` and `web/tests/idiomGuard.spec.ts`.

## 1. Thin Pages & Vue 3.5 SFC Idioms
- Keep route pages thin by extracting state, queries, and mutations into a feature composable (canonical example: `web/src/features/boards/pages/BoardsPage.vue` + `web/src/features/boards/composables/useBoards.ts`).
- Always use `<script setup lang="ts">` with type-based `defineProps<...>()` and `defineEmits<...>()`.
- Prefer Vue 3.5 macros: `defineModel()`, `useTemplateRef()`, `onWatcherCleanup()`, and `useId()`.
- Use `shallowRef` for immutable collections and external objects (replace the reference with `[...list, item]` rather than `.push(...)`). Use `v-memo` and precomputed lookup maps on hot streaming lists.
- Lazy-load heavy tab panels/dialogs and route chunks with `defineAsyncComponent(() => import(...))`.

## 2. Semantic CSS Tokens Only
- `web/src/shared/styles/main.css` resets Tailwind's default palette (`--color-*: initial;`).
- Never use raw Tailwind palette classes (`bg-emerald-500`, `text-sky-700`, `bg-black/40`, `text-white/80`, etc.) — they emit dead CSS. Always use semantic tokens (`bg-primary`, `text-muted-foreground`, `bg-status-success`, etc.).
- Follow `.agents/rules/mobile-ui-verification.md` for touch-accessible controls, viewport-safe popovers, and mobile keyboard discipline.

## 3. TanStack Query & `@vueuse/core`
- Define all query keys in `web/src/shared/query/keys.ts`.
- Invalidate and update caches via `useQueryClient()` inside setup/composables — never import `@/shared/query/client` directly inside `web/src/features/**` UI components.
- Prefer `@vueuse/core` (`useLocalStorage`, `useClipboard`, `useEventListener`, `useTimestamp`, `useIntervalFn`, `onClickOutside`, `refDebounced`, `until`) over hand-rolled timers/listeners.

## 4. Vitest Conventions
- Place all specs under `web/tests/` (never `web/src/features/**/__tests__/`).
- Use `web/tests/helpers.ts` (`stubApi`, `testQueryClient`, `queryPlugin`) and `flushPromises()` from `@vue/test-utils` instead of `setTimeout(0)` polling loops.
