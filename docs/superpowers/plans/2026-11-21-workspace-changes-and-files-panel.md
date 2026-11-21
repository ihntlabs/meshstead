# Workspace Changes and Files Panel Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Show which files each turn added, modified and deleted on both sandbox backends, and let authorized people browse and read workspace files from the chat without requiring an undo point.

**Architecture:** Add one fixed-script manifest route to the shared sandbox API, capture a compressed baseline before a turn's first change, and diff it with a manifest at turn settlement. Store a capped `TurnChanges` on the existing checkpoint, derive authorized workspace references from checkpoint records, and add three read-only Wolverine.HTTP endpoints plus a Vue panel. Retire the fingerprint only after the manifest, card and panel are deployed.

**Tech Stack:** .NET 10, WolverineFx 6.64.0, Marten 9.59.0, xUnit v3/Bobcat 1.0.3, Alba 8.5.3, Vue 3, TypeScript, Vitest and Playwright.

**Spec:** `docs/superpowers/specs/2026-11-20-workspace-changes-design.md`

## Global Constraints

- Four sequential PRs: (A) manifest/baseline/diff/card, (B) panel endpoints, (C) panel UI, (D) fingerprint retirement/protocol 5. Branch each from freshly fetched `origin/dev` after the previous PR merges; never stack feature branches.
- Execution is subagent-driven: Kimi 2.8 Preview (`kimi-for-coding`) implements; a separate Kimi 3.1 Pro reviews the actual diff and evidence. Task B's visibility review is security-grade.
- Read the relevant installed Critter Stack skills and an existing endpoint of the same shape before Wolverine/Marten work. One HTTP endpoint per file; concrete response types; `LoadAsync`/`Validate` guards; no `IResult` for ordinary JSON reads.
- Every new test row is seen RED against the behavior it guards. Full mutation proofs for Task A baseline persistence/cleanup and all Task B authority/privacy rows; sampled proofs for pure diff and rendering.
- No fixed sleep waits. Use real endpoints, real Wolverine handlers and the real Marten store in Web tests. New business-rule tests follow `docs/testing.md` (`MeshsteadSpec`, `WhenRequested(..., answers: n)`).
- Fixed ignore names, never configurable from a request: `node_modules`, `.git`, `.venv`, `__pycache__`, `.cache`, `.npm`, `.nuget`. Ignored directories and their contents are excluded from diffs, including directory add/remove entries.
- Manifest caps: 10,000 entries, 10 seconds and the existing 1 MB output cap. Entry overflow, byte overflow, timeout or unreadable directory means `TooMany`/no baseline or no measurement, never a partial diff presented as complete.
- No host-mounted repository or new workspace-key exposure. Opaque panel references contain only a caller-visible checkpoint's turn id.
- Container golden files are byte pins in Tasks A-C. Task D explicitly permits a reviewed golden change limited to deleting fingerprint-related exec/inspect calls; quote and explain that diff and prove checkpoint creation, restore and command execution are otherwise unchanged.
- Deploy only after the exact merged revision passes the full deployment gate. Update `docs/handoff/roadmap.md` after deployment.

## Review Focus

- A caller presents a valid turn reference belonging to another person's private workspace: Task B proves a 404 after re-resolving the reference, with a mutation of `CheckpointAuthority.CanSee`.
- A workspace's taint cannot be read or hides content from the caller: Task A hides checkpoint filenames/counts without removing undo; Task B proves fail-closed 404 and no sandbox call, with mutations of both taint read failure and `ViewerMayReadAsync`.
- Long paths, more than 10,000 entries, output over 1 MB, timeout, malformed output, nonzero exit or an unreadable directory: Task A proves no partial manifest becomes an empty/unchanged diff.
- Settlement races, an undo before settlement, and a turn that never settles: Task A proves a fresh after-manifest per valid settlement attempt, atomic checkpoint/baseline capture, undo/terminal cleanup and hourly seven-day expiry with no resurrection.
- Symlinks, ignored directories, binary files and `..`/absolute paths: Task A's manifest walker never follows links and ignored entries never become changes; Task B preserves the existing agent file-read symlink semantics without claiming no-follow, describes binary content without text bytes and gives invalid paths the fixed 400 response.

---

### Task A: Manifest, Turn Baseline, Diff and Changed-Files Card

**Files:**
- Create: `src/Meshstead.Sandbox/ManifestArgv.cs`
- Create: `src/Meshstead.Tools/Sandbox/ManifestDiff.cs`
- Create: `src/Meshstead.Tools/Sandbox/TurnBaseline.cs`
- Create: `src/Meshstead.Messages/SweepExpiredTurnBaselines.cs`
- Create: `src/Meshstead.Web/Chat/SweepExpiredTurnBaselinesHandler.cs`
- Modify: `src/Meshstead.Web/Program.cs` (one hourly recurring expiry sweep)
- Modify: `src/Meshstead.SandboxProtocol/SandboxContracts.cs`
- Modify: `src/Meshstead.Sandbox/SandboxApi.cs`
- Modify: `src/Meshstead.Abstractions/Tools/ToolContracts.cs`
- Modify: `src/Meshstead.Tools/Sandbox/ISandboxClient.cs`, `SandboxClient.cs`, `WorkspaceCheckpoint.cs`, `CheckpointStore.cs`, `FileTools.cs`
- Modify: `src/Meshstead.Web/Chat/CheckpointView.cs`, `ListCheckpoints.cs`
- Modify: `web/src/features/chat/components/WorkspaceUndo.vue`, `web/src/features/chat/types.ts`
- Test: `tests/Meshstead.Sandbox.Tests/ManifestArgvTests.cs`, `tests/Shared/SandboxContract/ManifestContract.cs`, `tests/Meshstead.Core.Tests/ManifestDiffTests.cs`, `tests/Meshstead.Web.Tests/Specs/WorkspaceChangeSpecs.cs`, `tests/Meshstead.Web.Tests/Specs/WorkspaceChangePrivacySpecs.cs`, `tests/Meshstead.Web.Tests/Api/MessageNameTests.cs`, tool budget/registry tests, `web/tests/WorkspaceUndo.spec.ts`
- Modify lifecycle cleanup: `DeleteThreadHandler.cs`, `DeleteRoomHandler.cs`, `SweepDeletedThreadHandler.cs`, `ThreadEraser.cs` and their existing tests

**Interfaces:**
- Produces: `ManifestEntry(string Type, long? Size, long MtimeNs, long CtimeNs, uint Mode, string Path, string? LinkTarget)`; `Type` is `file`, `dir`, `link`, `other` or `untracked`.
- Produces: `WorkspaceManifest(IReadOnlyList<ManifestEntry> Entries, bool TooMany)` and `Task<WorkspaceManifest?> ISandboxClient.ManifestAsync(string workspace, CancellationToken ct)`, defaulting to null on a 404 from protocol 4.
- Produces: `TurnBaseline` with `Guid Id`, `byte[] GzipJson`, `DateTimeOffset CreatedAt`; gzip JSON of the complete `WorkspaceManifest`, id = turn id, retained seven days.
- Produces: `TurnChange(string Path, long? Size, ManifestChangeKind Kind)`, `ManifestChangeKind { Added, Modified, Deleted }`, and `TurnChanges` with ordinal-path-sorted `Added`, `Modified`, `Deleted` arrays capped at 200 each plus `AddedTotal`, `ModifiedTotal`, `DeletedTotal` and `Total`.
- Produces: `WorkspaceCheckpoint.TurnChanges { get; set; }`, null until a complete manifest diff is stored.
- Produces: `ManifestDiff.Between(WorkspaceManifest before, WorkspaceManifest after) -> TurnChanges`; renames are delete+add; untracked entries never diff; directories only add/delete; deleted sizes come from before and added/modified sizes from after.
- Produces: `SweepExpiredTurnBaselines(DateTimeOffset Occurrence)` with stable identity `meshstead.workspace.sweep-expired-turn-baselines.v1`, hourly recurring schedule name `turn-baseline-expiry`, and `CheckpointStore.SweepExpiredBaselinesAsync(DateTimeOffset now, CancellationToken ct)`. The sweep deletes `CreatedAt <= now - seven days`; duplicate/early delivery is idempotent and leaves unexpired baselines.
- Produces: `CheckpointView` gains `IReadOnlyList<TurnChange> Changes` (first five, ordered added/modified/deleted then path) and `int ChangeCount`; existing `ChangedFiles` remains for unmeasured fingerprint-era records. `ListCheckpoints` includes these details only when `Workspaces.ViewerMayReadAsync` succeeds for the current viewer; otherwise empty details with the existing generic card/undo affordance preserved.
- Produces: manifest client worst case 15 seconds. `ToolLimits.CallOverheadSeconds = 45`; `ToolLimits.Ordinary` and `FileRun.WriteTimeout` are 75 seconds, keeping `write_file` ordinary while exceeding `SandboxClient.FileWrite` (58 seconds) plus the manifest allowance. Registry tests pin no unrelated tool changes queue/classification.
- Consumes: existing `CheckpointStore.NoteChangeAsync`/`SettleAsync`, `SettleCheckpointHandler`, `HubTurnNotifier.CheckpointsChanged` and `CheckpointAuthority` are preserved.

- [ ] **Step 1: Write the failing pure-diff and manifest-script tests**

Cover add, modify, delete, rename, symlink target/mode changes, directory mtime ignored, ignored-directory add/remove ignored, ordinal ordering, 200-per-kind caps with true totals, and `TooMany` never diffed. Script tests pin the seven ignore names, no symlink following, ctime presence and 10,001st-entry cut. Unlike `UsageArgv`, every non-pruned directory open/read failure must invalidate the manifest; pin unreadable-directory, malformed-output and nonzero-exit cases.

- [ ] **Step 2: Run the pure/script tests RED**

Run the focused Core and Sandbox test classes through the APPSVR2 helpers. Expected: missing `ManifestDiff`, manifest types/script and the named rows fail for those reasons.

- [ ] **Step 3: Add the shared manifest contract row RED**

In `ManifestContract`, create files, a symlink and ignored content; assert identical parsed entries and metadata on either backend, then exceed the entry/output cap and assert no usable manifest. Add both-backend unreadable-directory and timeout rows; each must fail closed rather than skip content or return a partial tree. Run the linked rows in the container and microVM projects before implementation and record the missing-route 404/failure.

- [ ] **Step 4: Implement the manifest wire, fixed script, route and client**

Model `ManifestArgv` on `UsageArgv`'s isolated Python dirfd walk (`python3 -I -S`, `O_NOFOLLOW`, fixed text), but not its skip-on-error policy. Emit `untracked` once for a pruned directory and do not descend. Add `SandboxLimits.MaxManifestEntries = 10_000` and a 10,000 ms manifest bound. Add `GET /v1/workspaces/{key}/manifest` once in `SandboxApi`. Entry/byte overflow returns `TooMany`; timeout, unreadable directory, malformed output and nonzero script exit produce no usable manifest. Implement the 15-second `SandboxClient.ManifestAsync` and `FakeSandbox`; update sandbox route-count pins. Do not bump the protocol yet.

- [ ] **Step 5: Run manifest/diff tests GREEN and prove the backend contract**

Run the focused Core/Sandbox classes and `ManifestContract` on both backends. Expected: all pass; no container golden changes.

- [ ] **Step 6: Write baseline and settlement tests RED**

Using `WorkspaceChangeSpecs`, prove: baseline captured before the first changing sandbox call; checkpoint+baseline commit atomically in one save; a commit fault blocks the changing sandbox call and leaves neither a baseline nor a checkpoint with a leaked `Running` call; no baseline for a read-only turn; missing/404/unavailable/too-many manifest leaves the turn unmeasured but does not block the change; settle stores the exact diff and deletes baseline in the same save; empty diff sets `FileChanges.Unchanged`; undo before settlement deletes the target and every later stamped turn's baseline in the undo transaction; hourly expiry is early-safe, expired, restart-safe and duplicate-idempotent; thread/room/workspace deletion loads affected checkpoint turn ids and deletes those baselines in the same unit of work.

Add a deterministic settlement race: the first after-manifest is followed by a conflicting same-turn call and subsequent file write. The retry must reload state and fetch a new after-manifest before it may write a measurement; reusing the first manifest must make this row RED. Repeated/concurrent terminal cleanup must be idempotent with no resurrection or retained baseline.

- [ ] **Step 7: Implement baseline capture, settlement and cleanup**

In `CheckpointStore.NoteChangeAsync`, hold the existing workspace lock, determine the first change and fetch its manifest before committing anything. Insert the checkpoint and any valid baseline in one Marten session and one `SaveChangesAsync`; there is no post-commit baseline save. An old/404/unavailable/too-many answer inserts the checkpoint alone and continues. A database fault rolls back both records, blocks the change and cannot leave a running-call record. No per-turn cleanup message is scheduled.

In `SettleAsync`, immutable baseline bytes may be loaded/decompressed once, but every attempt that can write a measurement reloads the checkpoint, re-checks `Running`, `EndedAt`, `UndoneAt` and `Changes`, and fetches a fresh after-manifest. On conflict discard that manifest and repeat; never reuse it. A baseline is sufficient to measure regardless of `UndoPoint`, removing the old ready-point/fingerprint precondition for this path. A valid diff stores `WorkspaceCheckpoint.TurnChanges`, sets `Changed` or `Unchanged`, and deletes the baseline in the same Marten save. Failure stays `Unmeasured` and retains the baseline for hourly expiry.

`UndoAsync` deletes baselines for its target and every later record it stamps in the same transaction. Before every checkpoint `DeleteWhere` by thread or workspace, load the affected checkpoint turn ids (not merely `TurnRecord` ids) and delete those baselines in the same unit of work, including room deletion and late sweep records. Register one hourly `SweepExpiredTurnBaselines` recurring schedule in `Program.cs`; no first-change scheduling is required and cleanup delivery is idempotent.

- [ ] **Step 8: Run baseline tests GREEN and mutation-proof persistence**

Run focused Web specs GREEN. One at a time, bypass baseline insertion, split the atomic commit, reuse a stale after-manifest across conflict, skip same-save deletion, omit undo/room cleanup and remove expiry deletion; see the named rows RED, restore with checksum verification and rerun GREEN.

- [ ] **Step 9: Write the changed-files card tests RED**

`WorkspaceChangeSpecs` pins first-five changes and true counts for a normal undoable turn and a microVM-style `UndoPoint.None` turn. `WorkspaceChangePrivacySpecs` proves that a member who passes checkpoint scope authority but fails current workspace taint visibility receives no filenames or count while the generic checkpoint and Undo affordance remain. Vue tests pin "changed N files" with names and no Undo button for the no-undo turn, existing undo/redo variants, and no informative card for unmeasured/no-change records while an undoable unmeasured checkpoint retains its existing "ran commands" card and Undo button.

- [ ] **Step 10: Implement the additive card projection and informative variant**

`ListCheckpointsEndpoint` loads the current org once and checks `ViewerMayReadAsync` for each shown checkpoint before projecting detailed paths/counts (at most ten). Failure hides only details and never removes undo. Fill `CheckpointView` through an explicit include-details argument. In `WorkspaceUndo.vue`, render an informative card when `!undone && !canUndo && changeCount > 0`; show the same change summary on undoable cards. Preserve blocked/redone precedence, generic unmeasured behavior and newest-checkpoint selection.

- [ ] **Step 11: Prove combined manifest/tool deadlines**

Write RED budget tests before changing the constants. A first write using the full 15-second manifest allowance and 58-second client wait must answer within the 75-second ordinary tool timeout; `write_file` remains ordinary and every unrelated tool keeps its existing queue/classification. A default command receives 180 + 45 seconds and the sandbox request retains its existing margins. Run the registry/tool-contract and file-tool tests GREEN, then apply the interface values above.

- [ ] **Step 12: Verify Task A as PR A**

Run focused card/privacy/budget tests, full Core, Sandbox, Containers, Web and MicroVm suites as appropriate, plus `pnpm -C web test` and `pnpm -C web typecheck`. Mutation-test removal of the card taint check and sample one diff rule and the no-Undo informative render. `git diff --check` must pass; Tasks A-C goldens must be unchanged. Commit, obtain independent Pro review, apply one fix round and merge through the standard PR recipe.

### Task B: Authorized Workspace Panel Endpoints

**Files:**
- Create: `src/Meshstead.Web/Chat/ListThreadWorkspaces.cs`
- Create: `src/Meshstead.Web/Chat/ListWorkspaceFiles.cs`
- Create: `src/Meshstead.Web/Chat/ReadWorkspaceFile.cs`
- Create: `src/Meshstead.Web/Chat/WorkspacePanelAccess.cs`
- Create: `src/Meshstead.Web/Chat/WorkspacePanelView.cs`
- Modify: `src/Meshstead.Tools/Sandbox/CheckpointStore.cs`
- Test: new Bobcat feature files under `tests/Meshstead.Web.Tests/Specs/` for workspace listing and file reads
- Modify architecture pins: `EndpointAuthorizationTests.cs`, `WireSurfaceTests.cs`, `CallerMiddlewareTests.cs`, `NotBodyTests.cs`, `LayoutTests.cs` only if its endpoint inventory is explicit
- Extend `FakeSandbox` for nested folder listings as needed

**Interfaces:**
- Consumes: Task A `WorkspaceCheckpoint.TurnChanges`, `TurnId`, `Scope`, `Workspace`, `Agent`, `Speaker`, `LastChangedAt`.
- Produces: `CheckpointStore.VisibleThreadWorkspacesAsync(Guid threadId, PersonId viewer, CancellationToken ct)` returning the latest caller-visible checkpoint per workspace, including `Unchanged` records, ordered by `LastChangedAt` descending. A turn that only calls `read_file`/`list_files` creates no checkpoint and therefore introduces no panel workspace; "touched" here means a turn attempted a changing call.
- Produces: `CheckpointStore.VisibleWorkspaceAsync(Guid threadId, Guid reference, PersonId viewer, CancellationToken ct)` returning only a checkpoint whose `ThreadId`, `TurnId` and current `CanSee` all match.
- Produces: `ThreadWorkspaceView(string Ref, string Label, string Agent, DateTimeOffset LastUsedAt)`; `Ref = TurnId.ToString("N")`; person label from speaker name, room label from the loaded room.
- Produces: `WorkspaceFileEntry(string Name, string Kind, long Size, bool Changed)` and `WorkspaceFolderView(IReadOnlyList<WorkspaceFileEntry> Entries, bool Cut)`.
- Routes: `GET /api/threads/{threadId}/workspaces`; `GET /api/threads/{threadId}/workspaces/{reference}/files?path=`; `GET /api/threads/{threadId}/workspaces/{reference}/file?path=`.

- [ ] **Step 1: Write the happy-path and authority specs RED**

Use nested real/fake workspace entries to prove workspace listing for a private turn, a room turn and a single-addressed turn in a group; only the addressee sees that person workspace. Prove folder listing with badges from the latest measured turn in this thread, text read, binary metadata without text bytes, and a member can still read an archived room.

- [ ] **Step 2: Write the refusal specs RED**

Prove non-member thread 404, another person's private reference 404, a reference from another thread 404, unreadable/hiding taint 404 with no sandbox call, and invalid absolute/`..` paths 400 with the existing fixed problem title. State expected statuses in every `WhenRequested`.

- [ ] **Step 3: Implement checkpoint derivation and shared access checks**

`VisibleThreadWorkspacesAsync` loads the current org once, filters with `CheckpointAuthority.CanSee`, groups by workspace and selects the latest record without dropping `Unchanged`. `VisibleWorkspaceAsync` re-checks the reference and current authority. `WorkspacePanelAccess` parses `Scope.TryParse`; invalid scope fails closed and calls `Workspaces.ViewerMayReadAsync` before any sandbox file operation.

- [ ] **Step 4: Implement the three endpoints idiomatically**

Each endpoint has the same `MemberOfThreadAsync` member gate shape as `ListCheckpoints`. Default omitted path to `.`, normalize with `SandboxPath.TryNormalize`, return concrete DTOs, and map missing/invisible references to the fixed 404 problem. Merge `Changed` only from the selected workspace's latest measured checkpoint in this thread. Return existing `FileContent` for file reads, preserving the current agent tool's file/parent-symlink behavior; no no-follow guarantee is claimed for this endpoint. Do not expose `WorkspaceCheckpoint.Workspace` or accept a workspace key.

- [ ] **Step 5: Register architectural pins and run all endpoint specs GREEN**

Update the three member-audience rows, route/caller inventories and nested `FakeSandbox` behavior. `WireSurfaceTests` moves from 90 to 93 routes and `NotBodyTests.EndpointCount` from 58 to 61; adjust any other exact inventory only for these three endpoints. Run the new features and architecture/layout suites GREEN.

- [ ] **Step 6: Mutation-proof every privacy/authority row**

One at a time remove the member gate, skip `CanSee`, omit the thread-id check, bypass `ViewerMayReadAsync`, and skip path normalization. Observe the exact named spec RED each time, restore/checksum and rerun GREEN. Review the generated endpoint code for all three routes.

- [ ] **Step 7: Verify Task B as PR B**

Run the full Web suite and `git diff --check`. Obtain a security-grade independent Pro review with a concrete failing scenario for every finding, apply one fix round and merge. No UI is required for these endpoints to be independently testable.

### Task C: Read-Only Workspace Files Panel

**Files:**
- Create: `web/src/features/chat/components/WorkspaceFilesPanel.vue`
- Create/adapt: a `FileTextPreview` wrapper or loader prop without breaking existing preview callers
- Modify: `web/src/features/chat/components/Conversation.vue`
- Modify: `web/src/features/chat/pages/ChatPage.vue` (the chat header and Files `NavButton`)
- Modify: `web/src/features/chat/api.ts`, `types.ts`, `store.ts`
- Test: `web/tests/WorkspaceFilesPanel.spec.ts`, `web/tests/Conversation.spec.ts`, `web/e2e/meshstead.spec.ts`

**Interfaces:**
- Consumes: all Task B routes and DTOs; existing `checkpointsChanged` invalidation; existing shared `Sheet` and `FileTextPreview` components.
- Produces: panel state keyed by current thread: open/closed, selected workspace ref, loaded folder path and selected file path. Switching threads clears the selection and outstanding responses cannot populate a newer thread.

- [ ] **Step 1: Write component tests RED**

Cover Files button open/close, workspace selection, lazy folder loading, changed badges, text preview, binary "binary file, N bytes" state, empty/cut folders, API failure, no download/edit affordance, and stale response ignored after thread/reference changes.

- [ ] **Step 2: Implement API/types/store state and the panel**

Add the three typed API calls. Render a right-hand desktop panel and full-screen phone sheet using existing UI primitives. Load folders only on demand, badge `Changed` entries, and reuse `FileTextPreview` for text. Keep the panel read-only.

- [ ] **Step 3: Wire refresh and responsive behavior**

Refresh badges/workspaces on `checkpointsChanged` without discarding the user's current path unnecessarily. Close or revalidate the selected reference when it disappears. Verify keyboard close, focus behavior, 360 px and 1280 px layouts.

- [ ] **Step 4: Run frontend verification and one real Playwright pass**

Run component tests, `pnpm -C web test`, `pnpm -C web typecheck` and the Playwright scenario against the real test host. The scenario runs a turn that adds/modifies/deletes files and checks the panel and badges through the actual API.

- [ ] **Step 5: Verify Task C as PR C**

Sample-mutate the changed badge and stale-thread guard for RED/GREEN proof. Run `git diff --check`, obtain independent Pro review, apply one fix round and merge. Include desktop and phone screenshots in the PR.

### Task D: Retire Fingerprints and Bump Sandbox Protocol to 5

**Files:**
- Delete: `src/Meshstead.Sandbox/Fingerprints.cs`
- Modify: `SandboxApi.cs`, `ISandboxRunner.cs`, `SandboxRunner.cs`, `SandboxContracts.cs`, `SandboxSettings.cs`
- Modify: `ISandboxClient.cs`, `SandboxClient.cs`, `Workspaces.cs`, `CheckpointStore.cs`, `WorkspaceCheckpoint.cs`
- Modify: `CommandRun.cs`, `FileTools.cs` and test fakes to remove fingerprint parameters/results
- Modify: shared contract/API tests and old fingerprint-era Web tests
- Review with exact before/after checksums: `tests/Meshstead.Sandbox.Containers.Tests/Seal/Golden/restore.txt` and any other golden whose only diff is removal of fingerprint exec/inspect calls

**Interfaces:**
- Consumes: Task A manifest diff is now the only turn-change measurement.
- Produces: `SandboxProtocol.Current = 5`; protocol 5 removes `RunResult.Fingerprint`, `WriteFileResult.Fingerprint`, `WorkspaceFingerprint`, the fingerprint route and `WorkspaceCheckpoint.Fingerprint` while retaining manifest and all other protocol-4 status fields.

- [ ] **Step 1: Write the protocol/no-fingerprint guard RED**

Pin protocol 5 and absence of the fingerprint route and fingerprint fields from current run/write contracts. Keep historical Marten JSON fixtures proving old checkpoint documents still deserialize with their now-unknown fingerprint property.

- [ ] **Step 2: Remove the fingerprint path without repurposing unrelated limits**

Delete the route, scripts, result fields and call parameters. Remove `CheckpointStore`'s fingerprint comparison; manifest settlement remains. Keep usage-walk limits explicit instead of accidentally deleting or renaming usage behavior with fingerprint settings. Update `AllRoutes`, fakes and wire tests.

- [ ] **Step 3: Verify compatibility and goldens**

Run focused API/shared-contract/Web rows and historical deserialization tests. Add legacy-wire tests: an old core's fingerprint request to protocol 5 receives 404 and degrades to unmeasured rather than crashing, and a new core's manifest request to protocol 4 receives 404 and also remains unmeasured. Declare core+sandbox a lockstep compose deployment unit and record this temporary mixed-version degradation in the PR/deploy notes.

Compare golden checksums before and after. `restore.txt` is expected to lose exactly the fingerprint exec and its associated inspections; quote that diff and demonstrate checkpoint creation, restore and command execution are otherwise unchanged. Apply only reviewed golden changes with that explanation. Any additional engine-call difference stops the work.

- [ ] **Step 4: Run the complete deployment gate**

Run Core, Sandbox, Containers, Web, MicroVm, frontend tests/typecheck and codegen checks. Confirm `SandboxProtocol.Current == 5`, old checkpoint JSON remains readable and no fingerprint references remain except historical migration/contract documentation.

- [ ] **Step 5: Verify Task D as PR D**

Run `git diff --check`, obtain independent Pro review, apply one fix round and merge. Deploy the exact merged revision with rollback artifacts and verify both backends' manifest behavior, the changed-files card and the files panel on the live site.

## Plan Completion Evidence

Each PR body names its RED rows, GREEN/full-suite totals, mutations and restorations, review findings and anything not verified. The feature is complete only when all four PRs are merged and the final deployment shows: a changed-files card with no Undo button on microVMs, an unchanged container undo flow, authorized workspace browsing/reading on desktop and phone, no private/tainted cross-read, and protocol 5 with only the reviewed fingerprint-removal golden changes.
