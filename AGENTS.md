# Meshstead — Agent & Contributor Guide

Meshstead is a multi-user, self-hosted AI agent platform built on **.NET 10** (Wolverine + Marten on Postgres), a **Vue 3 + TypeScript** SPA (`web/`), and **microVM workspaces** (`cloud-hypervisor` over `/dev/kvm`).

Two core invariants govern the system:
- **Real identity**: Every turn knows who is speaking from authentication, never from the model.
- **Audience visibility**: `Scope` and `VisibilityPolicy` enforce that a conversation only sees what its entire audience is allowed to see.

## Repository Layout
- `src/Meshstead.Abstractions` — shared contracts (tools, channels, plugins, delivery, visibility, IDs).
- `src/Meshstead.Core` — domain models, Marten aggregates/events, stores, authority and visibility policies.
- `src/Meshstead.Agent` — turn orchestration, prompt building, approval handlers, job execution.
- `src/Meshstead.Tools` — built-in tool implementations and `ExecuteToolHandler`.
- `src/Meshstead.Web` — HTTP endpoints, SignalR hub, inbound channel processors, composition root; serves the built SPA from `wwwroot/`.
- `src/Meshstead.Channels.*` & `src/Meshstead.Plugins.*` — isolated messaging channel adapters and external plugins.
- `src/Meshstead.Sandbox*` & `src/Meshstead.Guest*` — microVM sandbox host and guest agent.
- `tests/` — `Meshstead.Core.Tests` (pure unit tests), `Meshstead.Web.Tests` (full Alba + Wolverine + Marten + Postgres integration & architecture tests), and `Meshstead.Sandbox*.Tests`.
- `web/` — Vue 3 (`<script setup lang="ts">`), Pinia, Vitest, Playwright.

## Workflow & Design Restraint
- Do feature, refactor, and bug-fix work in a fresh `git worktree` on a dedicated branch (`feat/...`, `fix/...`, `refactor/...`) and open a pull request targeting `dev`. Do not commit feature or fix work directly to `dev` unless explicitly asked.
- Keep implementations lean and aligned with the current codebase — preserve real safety floors without adding unrequested ceremony. Treat older notes in `docs/research/` or git history as background context, not binding specs.

## Enforced Architecture Invariants
All of the following are pinned by tests in `tests/Meshstead.Web.Tests/Architecture/`:
- **Endpoint authorization (`EndpointAuthorizationTests`)**: Register every new HTTP endpoint with its authorization policy/gate.
- **Caller middleware (`CallerMiddlewareTests`)**: Authenticated routes receive `Person` via caller middleware/loaders; anonymous routes never accept `Person`.
- **Wolverine binding (`NotBodyTests`)**: Mark endpoint `LoadAsync` and middleware parameters with `[NotBody]`.
- **Scoped read paths (`ReadPathTests`)**: Read protected documents only through their store/reader helpers (`MartenConversationReader`, `JobStore`, `MemoryStore`, `LearnedStore`, `SkillStore`, `ListStore`, `ArtifactStore`, `ChatArtifactStore`, `CheckpointStore`, `ConnectionStore`, `NetworkUseStore`, `InternalDestinations`) — never raw `session.LoadAsync<T>` or `session.Query<T>()`.
- **Plugin & channel boundaries (`PluginBoundaryTests`, `ChannelBoundaryTests`)**: Plugins (`Meshstead.Plugins.*`) and channel adapters (`Meshstead.Channels.*`) may reference only `Meshstead.Abstractions` (no extra packages, frameworks, or direct HTTP clients/sockets) and may be referenced only by `Meshstead.Web`.

## Build & Testing
- **Backend (.NET 10.0.300+)**: `dotnet build` and `dotnet test` (uses Testcontainers Postgres, or point `MESHSTEAD_TEST_PG` at an existing Postgres).
- **Test filtering**: `global.json` uses Microsoft.Testing.Platform — filter with `-- --filter-class "*ClassName"` (not VSTest `--filter`).
- **Behavioral tests**: Write Bobcat specs (Given / When / Then against the real Alba/Wolverine/Marten host) per `docs/testing.md`.
- **Wolverine CLI note**: `dotnet run -- describe` does not start while recurring schedules (`jobs-tick`) are registered; use `codegen write` / `codegen test` and runtime tests instead.
- **Frontend (`web/`)**: `pnpm -C web typecheck`, `pnpm -C web test`, and `pnpm -C web build` (emits into `src/Meshstead.Web/wwwroot`).
