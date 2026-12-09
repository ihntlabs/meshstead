---
name: meshstead-verification
description: >-
  Use when verifying backend, frontend, architecture, or UI changes before
  committing or opening a pull request.
---

# Meshstead Verification Checklist

Run the checks matching the scope of your changes before committing.

## 1. Backend Architecture & Unit Suites (No Container Runtime Needed)
- DB-less architecture & idiom guards:
  `dotnet test --project tests/Meshstead.Web.Tests -- --filter-class "*IdiomGuardTests" --filter-class "*ReadPathTests" --filter-class "*AdminAnswerTests" --filter-class "*LayoutTests" --filter-class "*ChannelBoundaryTests" --filter-class "*NotBodyTests"`
- Wolverine codegen verification:
  `dotnet run --project src/Meshstead.Web -- codegen test`
- Core & Sandbox unit suites:
  `dotnet test --project tests/Meshstead.Core.Tests`
  `dotnet test --project tests/Meshstead.Sandbox.Tests`

## 2. Backend Integration Suite (Requires Container Runtime / Testcontainers)
- Targeted Web tests (fast iteration on changed slice):
  `dotnet test --project tests/Meshstead.Web.Tests -- --filter-class "*<YourSpec>"`
- Full Web integration suite:
  `dotnet test --project tests/Meshstead.Web.Tests`

## 3. Frontend (`web/`)
- Lint, typecheck, Vitest, and production Vite 8 build:
  `pnpm --dir web lint && pnpm --dir web typecheck && pnpm --dir web test && pnpm --dir web build`
- For interactive UI changes in `web/`, also verify in a real browser (Playwright) at both mobile touch (`390x844`, `hasTouch: true`) and desktop (`1280x800`) viewports per `.agents/rules/mobile-ui-verification.md`.
