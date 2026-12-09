---
name: meshstead-marten-migrations
description: >-
  Use when changing persisted Marten document schemas, adding new required
  fields or indexes, or planning startup data backfills in src/.
---

# Meshstead Marten Startup Migrations (`IInitialData`)

Meshstead is a greenfield, single-install application. Prefer a clean model change plus a small idempotent `Marten.Schema.IInitialData` startup migration over dual-path schemas, legacy wire aliases, or compatibility shims (see `.agents/rules/product-principles.md`).

## Pattern
1. Implement `Marten.Schema.IInitialData` (`Task Populate(IDocumentStore store, CancellationToken cancellation)`).
2. Make `Populate` **strictly idempotent** and fast when already migrated (query only documents needing backfill, guard with a quick existence/null check, and exit immediately if nothing needs updating).
3. Register the migration in `src/Meshstead.Web/Program.cs` on `AddMarten(...)` via `.InitializeWith<T>()` (never as a separate `IHostedService`).
4. Ensure `http://localhost` zero-config startup works cleanly on both an empty database and an existing database without manual config edits.

## Canonical Examples
- `src/Meshstead.Web/RoomUpgrade.cs` (`RoomUpgradeInitialData`)
- `src/Meshstead.Web/Skills/SkillUpgrade.cs` (`SkillUpgradeInitialData`)
- `src/Meshstead.Web/Admin/ProviderCallRecordInitialData.cs` (`ProviderCallRecordInitialData`)
