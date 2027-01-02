# Contributing to Meshstead

Thank you for contributing to Meshstead!

## Prerequisites

- **.NET SDK 10.0** (matching [`global.json`](global.json))
- **Node.js 24+** and **pnpm 10.x** (matching `packageManager` in [`web/package.json`](web/package.json))
- **Docker** or **Podman** (for running PostgreSQL and integration tests in `Meshstead.Web.Tests`)

## Local Development Setup

1. **Restore and build the backend:**
   ```bash
   dotnet restore Meshstead.slnx
   dotnet build Meshstead.slnx
   ```

2. **Install frontend dependencies:**
   ```bash
   pnpm -C web install --frozen-lockfile
   ```

3. **Run the frontend dev server (with hot reload):**
   ```bash
   pnpm -C web dev
   ```

4. **Link local Critter Stack skills (optional, for AI coding assistants):**
   ```bash
   python3 ~/.agents/skills/critterstack-router/scripts/sync-critterstack.py --link-project . --preset marten-wolverine
   ```
   This links the `marten-wolverine` skill preset into `.agents/skills/` (kept untracked via `.git/info/exclude`). See [`AGENTS.md`](AGENTS.md) for the project's Wolverine, Marten, and Vue 3.5 non-negotiables.

## Running Tests & Checks

### Backend (.NET)

```bash
# Unit & core tests (no container runtime required)
dotnet test --project tests/Meshstead.Core.Tests/Meshstead.Core.Tests.csproj
dotnet test --project tests/Meshstead.Sandbox.Tests/Meshstead.Sandbox.Tests.csproj

# Integration tests (requires Docker or Podman for PostgreSQL Testcontainers)
dotnet test --project tests/Meshstead.Web.Tests/Meshstead.Web.Tests.csproj
```

### Frontend (Vue 3 + TypeScript)

```bash
pnpm -C web exec vue-tsc --noEmit
pnpm -C web exec vitest run
pnpm -C web build
```

### Deploy Script Tests

```bash
bash tests/deploy/backup_retention_test.sh
bash tests/deploy/quickstart_backup_test.sh
bash tests/deploy/keys_test.sh
```

## Pull Request Conventions

- Target the `dev` branch for feature and bug-fix pull requests.
- Keep pull requests focused and scoped to a single change.
- Use clear, conventional commit titles (e.g. `feat(chat): ...`, `fix(sandbox): ...`, `docs: ...`).
- Ensure `dotnet build`, `Meshstead.Core.Tests`, `Meshstead.Sandbox.Tests`, `vue-tsc --noEmit`, `vitest run`, and `pnpm -C web build` pass before requesting review.
- Never commit secrets, API keys, or local `.env` files.
