# Contributing & Testing

Meshstead is open source under `AGPL-3.0-only`. Contributions are welcome across backend handlers, sandbox drivers, Vue UI, `meshstead-node`, `bridge-v1` templates, and documentation.

## Prerequisites

- **.NET SDK 10.0.300+**
- **Node 24** with **`pnpm`**
- **Docker or Podman** (for Testcontainers PostgreSQL during full Web tests), or set `MESHSTEAD_TEST_PG`

## Local development

### Backend (.NET)

```bash
dotnet build Meshstead.slnx
dotnet test --project tests/Meshstead.Core.Tests
dotnet test --project tests/Meshstead.Sandbox.Tests
dotnet test --project tests/Meshstead.Web.Tests
```

Run fast DB-less architecture & idiom guard tests:

```bash
dotnet test --project tests/Meshstead.Web.Tests -- \
  --filter-class "*IdiomGuardTests" \
  --filter-class "*ReadPathTests" \
  --filter-class "*AdminAnswerTests" \
  --filter-class "*LayoutTests" \
  --filter-class "*ChannelBoundaryTests" \
  --filter-class "*NotBodyTests"
```

Verify Wolverine codegen:

```bash
dotnet run --project src/Meshstead.Web -- codegen test
```

### Web frontend (`web/`)

```bash
pnpm -C web install
pnpm -C web dev        # Vite on :5173 (proxies /api and /hubs to :5000)
pnpm -C web lint
pnpm -C web typecheck
pnpm -C web test
pnpm -C web build      # emits to src/Meshstead.Web/wwwroot
```

### Documentation & landing site (`site/`)

```bash
pnpm -C site install
pnpm -C site dev
VITEPRESS_BASE=/ pnpm -C site build
VITEPRESS_BASE=/meshstead/ pnpm -C site build
```

## Full local CI parity

Run the repository CI script before opening or merging a pull request:

```bash
./scripts/check-ci.sh
```

Supports `--backend`, `--frontend`, and `--no-restore`.

## Testing conventions (Bobcat specs)

Web tests (`tests/Meshstead.Web.Tests`) boot the real host once per run with Alba against real PostgreSQL (`pgvector`). Only external edges (`FakeChatClient`, `TestSearch`, `TestWebFetch`, `FakeSandbox`, `TestClock`) are replaced — nothing mocks Wolverine or Marten.

New behaviour tests are written as **Bobcat** specifications (`[BobcatFeature]`, `[BobcatSpec]`, Given / When / Then comments) deriving from `MeshsteadSpec`. See `docs/testing.md` in the repository for the full reviewer checklist and trap mitigations.

## Engineering guardrails

- **Wolverine & Marten:** A-Frame `LoadAsync` → `Validate` → synchronous handler; zero manual `SaveChangesAsync()` on injected `IDocumentSession`; `IQuerySession` on read-only paths; `FetchForExclusiveWriting<ConversationThread>` for thread writes; `.UseOptimisticConcurrency(true)` on mutable documents; `[MessageIdentity("meshstead.<area>.<name>.v1")]` on durable messages.
- **Vue 3.5:** `<script setup lang="ts">`, type-based props/emits, Vue 3.5 macros (`defineModel`, `useTemplateRef`, `onWatcherCleanup`, `useId`), `shallowRef` for immutable collections, semantic Garden/Dusk CSS tokens only (raw Tailwind palette classes emit dead CSS), and TanStack Query keys in `web/src/shared/query/keys.ts`.
- **Self-hoster ergonomics:** Keep `http://localhost` working out of the box with zero extra containers, DNS records, or mandatory environment variables.
