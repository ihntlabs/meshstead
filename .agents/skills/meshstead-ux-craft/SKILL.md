---
name: meshstead-ux-craft
description: >-
  Use when designing, building, or reviewing Meshstead frontend UX, forms,
  settings/admin pages, confirmation dialogs, modals, or mobile interactions in
  web/src/**.
---

# Meshstead UX Craft Guardrails

Follow these 8 non-negotiable product & interaction rules whenever adding or modifying UI in `web/src/**`. They prevent database-column form dumps, raw native controls, silent edits, and trapped modals from creeping into the app.

## 1. Zero Raw HTML Form Controls
- Never write raw `<select>`, `<input type="checkbox">`, `<input type="radio">`, or `<textarea>` in feature code.
- Always use the shared `shadcn-vue` primitives in `@/shared/ui/{select,checkbox,radio-group,switch,textarea}` so focus rings, keyboard behavior, labels, and semantic theme tokens stay uniform.
- If a picker only has a single valid option, render static text or a `<Badge>` instead of a 1-option dropdown.

## 2. Secrets & Identifier Hygiene
- Every password, API key, signing secret, or bot token input MUST provide an independent per-field Show/Hide `Eye` toggle (`<SecretInput>` once extracted; never bind multiple secret fields to a single shared toggle ref).
- Every technical identifier input (slug, hostname, URL, env var name, CLI arg, model ID, cron expression, OAuth client ID, IANA timezone) MUST set `autocorrect="off" autocapitalize="off" spellcheck="false"` (and `type="url"` or `type="email"` where applicable) so mobile keyboards do not auto-capitalize or autocorrect valid syntax.

## 3. Summary-First for Configured State (No Wall-of-Forms)
- When an integration, provider, bot, or credential is already configured, render a compact **status summary card + `Edit` / `Configure` trigger** (modal or disclosure) rather than leaving live forms open on the page.
- Never stack multiple live `<form>`s or `2 × N` permanently open password inputs on one view (which triggers password-manager autofill storms).
- Never park multi-step onboarding or creation wizards permanently above existing items — show existing items first and open creation behind an explicit `+ Add` / `+ Pair` action.

## 4. Task-First Presets & Progressive Disclosure (≤ 6 Primary Fields)
- Lead with real provider presets that genuinely prefill endpoints, default ports/TLS modes, signature hints, and auth modes — **never ship placebo presets** that leave placeholders contradicting the selection or inject invalid defaults.
- Any form with more than **6 controls** MUST group protocol/tuning knobs (timeouts, timestamp skews, custom base URLs, tool-argument overrides, IANA timezones) behind a collapsed `Advanced options` disclosure.

## 5. No Silent Edits, Dirty-Test Traps, or Missing States
- Sibling controls in the same bar or strip MUST share one save model (all auto-save on change, or all explicit-save via a submit button — never mix an unsaved select between two auto-saving siblings).
- `"Send test"` / `"Verify"` actions MUST account for `isDirty` unsaved edits (either save-and-test atomically or disable with *"Save changes to test"* so admins never silently test stale credentials).
- Every query-driven view MUST render distinct `loading` (`<Skeleton>`), `error` (`<Alert variant="destructive">` or `role="alert"`), `filtered-empty` (showing the active filter chip + `"Clear filter"` CTA), and `true-empty` (`<Empty>`) states.
- Shared chat request/action cards MUST render an explicit waiting state for non-submitters rather than a blank shell.

## 6. Every Destructive Action Uses `<ConfirmDialog>` With `v-model:open` & `:busy`
- Never execute 1-click deletes on credentials, bots, webhooks, devices, bridges, or collections, and never hand-roll bespoke delete `<Dialog>`s.
- Always use `@/shared/ui/ConfirmDialog.vue` bound with `v-model:open` (or `:open` + `@update:open` — `ConfirmDialog` has **no** `@cancel` event and **no** boolean `destructive` prop; use `variant="destructive"`, which is also its default).
- Always pass `:busy="mutation.isPending.value"` (or the component's busy prop) and state the real blast radius clearly in the description (e.g., naming the resource, token deletion, and affected members/jobs).
- Standardize destructive button styling: subtle `outline`/`ghost` with `text-destructive hover:bg-destructive/10` inside dense list rows; solid `variant="destructive"` inside confirmation dialogs and Danger Zones.

## 7. Mobile-First Ergonomics (`pointer-coarse:` ≥ 44px & `90dvh` Modals)
- Every interactive button, chip, or icon control MUST satisfy a `44×44px` minimum hit target on touch devices (`pointer-coarse:min-h-11 pointer-coarse:min-w-11` or `min-h-11 sm:min-h-9`).
- Dense headers MUST collapse secondary actions and diagnostic pills into a single contextual overflow menu on `< md` viewports (never render two identical `⋯` buttons side-by-side).
- Every `<DialogContent>` with dynamic or multi-field content MUST include `max-h-[90dvh] overflow-y-auto` so footer `Save`/`Cancel` buttons never clip off-screen on phones or small laptops.

## 8. Unique IDs (`useId()`), Strict Personal vs. Admin IA & 400-LOC Ceiling
- Never hardcode static string `id="..."` on reusable form components that may mount more than once on a page — always derive element IDs with Vue 3.5 `useId()`.
- Never mix organization-wide Admin tabs inside Personal settings pages, and cap `PageTabs` at **≤ 4 tabs** per page.
- Decompose `.vue` SFCs into focused subcomponents and composables before they cross **400 LOC**.
