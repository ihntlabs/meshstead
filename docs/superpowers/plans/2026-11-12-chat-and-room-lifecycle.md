# Chat and Room Lifecycle Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A person can delete their own chat and know it is erased; a shared room has one owner who can rename it, change its people and agents, hand it on, archive it, restore it and delete it; and nobody loses a workspace by accident, because the confirm dialog counts what goes and offers a download first.

**Architecture:** `Room` stays a plain Marten document and gains `Owner`, `JoinedAt`, `ArchivedAt`/`ArchivedBy` and `DeletingAt`. Managing a room goes through a second gate, `RoomAccess.ManagedRoomAsync` (owner or admin, no membership, no content); reading stays behind `MemberRoomAsync`. Deleting a chat is two commits: a **close** under the thread lock (`ThreadClosed`, running turns ended, audit record, `DeleteThread` in the outbox), then an **erase** in one unit of work (`session.Events.TombstoneStream` with every document projected from the stream). Deleting a room repeats that per chat, then removes the room's own documents and the `Room` last. The sandbox gains five routes (usage, zip, stop, delete workspace, delete checkpoints); everything the core asks of it during a delete travels as a durable message that carries its own ids, so a sandbox that is down never blocks the database erasure.

**Tech Stack:** .NET 10, WolverineFx 6.64 + Marten 9.59, ASP.NET Core minimal APIs and rootless Podman (sandbox service), Python 3 from the runtime image (inside workspace containers only), xunit.v3 + Alba + Testcontainers, Vue 3 + Pinia + Vue Query + shadcn-vue + Vitest.

**Spec:** `docs/superpowers/specs/2026-11-12-chat-and-room-lifecycle-design.md` (binding; §10 rulings and the corrected "Current state"). It amends and requires `docs/superpowers/specs/2026-11-12-event-retention-design.md` §6 and the Deletion tests of its §7. Executors read both.

## Scope

**In:** everything in the lifecycle design §1–§7 and §10; all of retention §6 as amended (close, `DeleteThread`, Hide for me, `ThreadDeletion`, the hub's `threadDeleted`, dead letters expiring with the backups).

**Out:** "Forget what was learned" (M1d; the option is not shown and `ThreadDeletion.ForgotLearned` is always false). Per-turn streams and payload retention (retention §1–5). Removing a person or changing a role (§10.4: only `RoomOwnership.HandOn` and its tests). Search. The shelf. A page for the audit lists (endpoints only).

## Rulings (Claude's call, for the owner to overrule)

1. **The sandbox needs five routes, not four.** §10.2 lists zip, delete workspace, delete checkpoints and usage, and then requires "archive stops the container at once", which none of the four does. `POST /v1/workspaces/{key}/stop` is added: it removes the container and keeps both volumes, exactly what the idle reaper does. *Cost if wrong:* one small route to remove.
2. **"Protocol version" is a new number.** There is none today (`SandboxStatus.Version` is the build's version text; export detects an old sandbox by its 404). `SandboxProtocol.Current = 2` is added and reported as trailing `SandboxStatus.Protocol` (a sandbox without it reads as 1). Each new client call still treats a 404 without the sandbox's own title as "older than the core", as export does. *Cost if wrong:* a number nobody reads.
3. **The download is one zip with the workspace as `workspace.zip` inside it.** The core writes the outer zip (shared files by chat, lists as Markdown) and copies the sandbox's zip stream into one stored entry without parsing it. *Why:* the core never interprets bytes an agent produced, and the sandbox never sees chat files. Merging would mean the core parsing an agent-controlled archive and re-validating every name. *Cost if wrong:* people unzip twice; changing it later touches the core only.
4. **The sandbox is asked through durable messages that carry their ids** (`RemoveCheckpointFiles`, `RemoveWorkspace`, `StopWorkspace`), published in the same commit as the database change. Retention §6 step 3 says "outside the database first, while the database still says what it is"; the message is what still says it. Files on the core's own disk (`IArtifactFileStore.DeleteThreadAsync`) are still deleted inline, before the tombstone. *Why:* a sandbox outage must not leave a chat's text in Postgres. *Cost if wrong:* a workspace tarball outlives its chat until the sandbox is back (it is retried for 24 hours, then dead-lettered and logged).
5. **A deleted chat's open command is not killed** (retention §6 step 2 allows it: "it ends at its own limit and its result is dropped"). Stopping a container would kill other chats' commands in the same workspace. Instead: a call not yet started is refused at the tools module, and a **sweep** 12 minutes after the erase deletes anything a late finisher wrote (`ToolRun.Reply`, a spilled `Artifact`, shared-file bytes). *Cost if wrong:* content written by a call that was mid-flight at the delete survives up to 12 minutes, unreachable by any route.
6. **Late writes are refused in `TurnWriter`, the one write path:** a thread whose snapshot is missing or closed gets nothing appended. Without it, an append to a tombstoned stream id would start the stream again.
7. **A starter who has left the room can't delete their chat; the owner or an admin can.** This answers retention §8.3. The starter's right is checked behind `MemberThreadAsync`.
8. **An admin who is not a member picks a chat from a list with no titles:** `GET /api/admin/rooms/{roomId}/threads` answers id, start time, starter and message count. The design gives admins the right and no way to name a chat without reading. *Cost if wrong:* one endpoint.
9. **A member who is not allowed gets 403; anyone else gets 404; a private room is 404 to the managed gate.** §8 fixes the member's 403. The 400 `SetRoomPeople` gives an admin for a private room today becomes 404.
10. **"Earliest-created admin" needs a date `Person` doesn't have.** `Person.CreatedAt` (nullable) is added and set on create; people from before it sort first, ties by id. *Cost if wrong:* on an install with several older admins the fallback owner is a fixed but arbitrary one of them; any admin can transfer.
11. **`Room` gets optimistic concurrency.** Leave, the people endpoint and a transfer can race, and last-write-wins could put a removed person back. The loser gets the existing 409 (`MapMartenConcurrencyFailuresToConflict`).
12. **Typing the name is a guard in the page, not the API.** The server can't know the workspace's size when the sandbox is down, and delete must still work then. The page requires the name unless it knows the workspace is empty.
13. **A non-member admin's dialog shows no counts and no download** (§10.1: download reads content). It always asks for the typed name.
14. **A running turn in an archived room ends as `TurnFailed("room-archived")` at its next step**, through the existing "cannot run" path, so people see the usual one-line failure. Tool calls already sent finish; nothing new starts.
15. **`ThreadDeletion.OrgId`** where retention §6 says `CircleId` (the old word for the same thing).
16. **One retention number.** `MESHSTEAD_BACKUP_DAYS` (default 14) drives both backup scripts, `Meshstead:Backup:Days`, the dialog sentence and dead-letter expiry.
17. **Rooms are listed once, archived ones included,** with `ArchivedAt` on the view; the page files them under "Archived". No second route.

## Global Constraints

- **Test-first, with a mutation proof per guarded line.** Write the test and watch it fail for the stated reason. Implement, watch it pass. Then break the one line each test with a control guards (drop the owner check, skip the `ClosedAt` test, skip a `DeleteWhere`, drop `O_NOFOLLOW`), see that test go red while its control stays green, and restore it. Name the line you broke in the task report. **A test that cannot fail on the bug it is named for is a finding, not a nit.**
- **Where tests run, always in the foreground.** Web and Sandbox suites: `.superpowers/remote-test.sh <worktree> tests/Meshstead.Web.Tests --filter-class "*Name*"` (also `tests/Meshstead.Sandbox.Tests`). Core: `dotnet test --project tests/Meshstead.Core.Tests`. Web app: `cd web && pnpm test` (judge by the exit code). Never background a test run and wait on it. Seal tests need rootless Podman and are never skipped.
- **Never push, merge or deploy.** Commit on the working branch only.
- **One Wolverine HTTP endpoint per file** (`LayoutTests`). After a task that adds a handler or endpoint: `cd src/Meshstead.Web && dotnet run -- codegen write` → exit 0.
- **The visibility rule is unchanged and fails closed.** Reading goes through `MemberRoomAsync` / `MemberThreadAsync` and the existing stores (`ChatArtifactStore`, `ListStore`, `Workspaces`, `CheckpointStore`), which decide with `VisibilityPolicy.CanSee` against the org as it is now. `ManagedRoomAsync` never returns content: no title, message, file name or count of them. Archiving changes no read. An unreadable scope, a missing taint record that can't be loaded, and a sandbox that can't answer all mean "not included", never "included".
- **The sandbox seal is unchanged.** The service still never opens a workspace file on its own filesystem. The zip and the usage count run **inside the workspace container**; their argv is fixed text plus numbers, **never a shell string**; they follow **no link** (every open is `O_NOFOLLOW` relative to the directory opened before it). `Meshstead.Sandbox` gains no package reference and no way to the database.
- **Wire compatibility.** New stored event: `ThreadClosed`, stored name `thread_closed`, forever. New messages carry `[MessageIdentity("meshstead.….v1")]` as listed in their task. New fields on stored documents and on `SandboxStatus` are trailing and optional; a document or answer without them reads as the old meaning. `SandboxProtocol.Current` goes from 1 to **2**. The core must work against a protocol-1 sandbox for everything it does today.
- **Limits.** Zip: **2,147,483,648** bytes (2 GiB) of input and **600** seconds. Usage: `SandboxLimits.MaxFingerprintEntries` entries and `FileOperationSeconds`. Checkpoint ids per request: **500**. Sweep delay: **720** seconds. Backups and dead letters: **14** days unless `MESHSTEAD_BACKUP_DAYS` says otherwise.
- **Exact copy** (verbatim; `{…}` are filled in, and a count of one reads "1 file", "1 chat"):
  - `Delete this chat for everyone in it? It is gone now, and out of backups within {days} days.`
  - `It is gone now, and out of backups within {days} days.` (the room dialog's backup sentence)
  - `Copies you keep elsewhere are yours to remove.` (only with an off-box copy configured)
  - `This room's workspace has {n} files ({size}), and {m} files were shared in its {k} chats.`
  - `Files shared only with other people aren't counted or included.` (always shown, in both dialogs)
  - `This room is archived` (the 409's title)
  - `Archived by {name} on {day} {month}. Read-only.`
  - `{name} now looks after this room` · `{name} archived this room`
  - Menu and buttons: `Rename`, `People`, `Hand this room to…`, `Archive`, `Restore`, `Leave`, `Delete`, `Delete this chat`, `Hide for me`, `Unhide`, `Archived`, `Hidden`, `Archive instead`, `Download everything`, `Also clear the workspace`.
- **Audit and notice records hold ids only.** No name, title, text or file name in `ThreadDeletion`, `RoomDeletion`, `RoomAudit` or `RoomNotice`. Never log a title, a name or a path; log ids, counts and exit codes.
- **Module rule:** `Meshstead.Agent` and `Meshstead.Tools` never reference each other. Handlers that need both live in `Meshstead.Web`.
- **Read the Critter Stack skill before the API:** `marten-aggregate-handler-workflow` and `marten-projections-single-stream` (Tasks 7–8), `wolverine-messaging-message-routing` and `wolverine-handlers-fundamentals` (Tasks 6, 8, 11), `wolverine-http-fundamentals` (every endpoint), `wolverine-testing-integration-marten` (tests). `TombstoneStream` is not in the skills: it is `IEventStoreOperations.TombstoneStream` in Marten 9.59 (`Marten.xml`, marten#5673), a hard delete of the stream, its events and tag rows that leaves projected documents in place.
- No new NuGet or npm package. No personal names in code, tests or copy: tests say owner, member, admin, guest.
- **Implementer marks are binding.** A **[Pi]** task is followed literally and copies its named pattern file; if it needs a decision this plan doesn't make, stop and report. **Review is sized to risk:** Tasks 2, 5, 8, 11 and 12 get the deepest review (gate, seal, erasure, visibility); Tasks 4, 6, 7 and 10 a deep one; Pi tasks a diff read and the gates re-run.

## Review Focus

1. **A tool call in flight when its chat is deleted.** A call queued but not started; a ten-minute command that finishes after the erase and stores its reply, a spilled result or a shared file. Expected: the first never runs, and nothing the second wrote exists after the sweep. → Task 7 `a_tool_call_queued_before_the_close_never_runs`; Task 8 `what_a_late_tool_wrote_after_the_erase_is_swept`.
2. **Two changes to one room at once.** Leave racing the people endpoint; two admins transferring; a chat started in the instant the room's delete commits. Expected: nobody removed comes back, one transfer wins and the other gets 409, and the late chat goes with the room. → Task 2 `a_stale_people_change_is_refused_not_merged`; Task 11 `a_chat_started_as_the_room_is_deleted_goes_with_it`.
3. **The sandbox down, or older than the core, at each new call.** Expected: a chat or room delete still erases everything in Postgres and retries the workspace; archive still archives; the counts say the workspace is unknown and the page asks for the typed name; the download says why it can't include the workspace. → Task 6 `a_sandbox_without_the_route_says_it_is_older`; Task 8 `a_chat_is_erased_while_the_sandbox_is_down`; Task 10 `archiving_succeeds_when_the_container_cannot_be_stopped`; Task 12 `counts_say_unknown_when_the_sandbox_cannot_answer`.
4. **Names that become paths.** A chat titled `../../x`, two files with one title, a list named `a/b`, a 300-character title, a title of only dots. Expected: every zip entry stays inside its folder, is unique and is at most 120 characters. → Task 12 `zip_entry_names_cannot_leave_their_folder`.
5. **A workspace the sandbox can't walk cleanly.** A link to `/etc`, a link loop, a FIFO, a file that grows past 2 GiB mid-zip, 300,000 files. Expected: links and non-files are left out, the answer comes within the budget, and an overrun breaks the transfer (never a zip that looks whole). → Task 5 `a_fifo_is_left_out_not_a_hang`, `a_zip_that_overruns_is_cut_off_not_finished`; Task 4 `usage_stops_counting_at_the_cap_and_says_so`.
6. **Ownership at its edges.** Transfer to a guest or to someone not in the room; the only two members both guests; an owner whose record is gone. Expected: refused with a sentence, or the fallback admin owns it. → Task 1 `a_guest_is_never_chosen`; Task 2 `ownership_cannot_be_handed_to_a_guest_or_a_non_member`.

## Known gaps, accepted

- **The design's workspace rule is not quite the code's.** `Workspaces.For` picks the person+agent workspace whenever a turn's audience is one person, in a shared room too. So "also clear the workspace" on a private chat also clears what that person and agent built while alone in a shared room, and deleting a shared room removes only `r-<room>`. Both follow the code; the dialog's count is of the workspace actually cleared.
- **A post that commits in the instant before an archive** is kept, and its turn ends at its first step.
- **`RemoveWorkspace` dead-lettered after 24 hours** leaves a workspace volume with no room. It is logged with the workspace key; the nightly workspace backup drops it after `MESHSTEAD_BACKUP_DAYS`.
- **Restoring a backup brings back chats deleted after it was taken** (README says so, Task 13).

## File Structure

```
src/Meshstead.Core/Rooms/      Room.cs (+fields)  RoomOwnership.cs  RoomRecords.cs (RoomNotice, RoomAudit, RoomEventKind)
                               ThreadEvents.cs (+ThreadClosed)  ConversationThread.cs (+StartedBy, ClosedAt)  ThreadCloser.cs
                               ThreadDeletion.cs  RoomDeletion.cs  HiddenThread.cs
src/Meshstead.Core/Orgs/Person.cs (+CreatedAt)
src/Meshstead.SandboxProtocol/SandboxContracts.cs  (+SandboxProtocol, WorkspaceUsage, DeleteCheckpointsRequest, limits, LifecycleProblems)
src/Meshstead.Sandbox/         UsageArgv.cs  ZipArgv.cs  ISandboxRunner.cs  PodmanSandboxRunner.cs  WorkspaceContainers.cs  Checkpoints.cs  SandboxApi.cs
src/Meshstead.Tools/           Sandbox/ISandboxClient.cs  SandboxClient.cs  Workspaces.cs  CheckpointStore.cs  Lists/ListStore.cs  Lists/ListMarkdown.cs  ExecuteToolHandler.cs
src/Meshstead.Agent/Turns/     TurnWriter.cs  TurnLoader.cs  RunTurnHandler.cs  ApprovalHandlers.cs
src/Meshstead.Web/Chat/        RoomAccess.cs  RoomView.cs  ThreadView.cs  ListRooms.cs  ListThreads.cs  PostMessage.cs  StartThread.cs  HubRoomNotifier.cs
src/Meshstead.Web/Lifecycle/   (new) one file per endpoint and per handler, named in each task
src/Meshstead.Web/Admin/       CreateSharedRoom.cs  SetRoomPeople.cs  AdminRooms.cs
src/Meshstead.Web/             Program.cs  BackupSettings.cs  RoomUpgrade.cs
deploy/  backup.sh  backup-workspaces.sh  compose.yaml  .env.example     README.md
web/src/features/chat/         types.ts  api.ts  store.ts  components/{DeleteDialog,ChatMenu,RoomMenu,RoomPeopleDialog,HandOnDialog,ArchivedBanner,RoomNotices}.vue  RoomList.vue  ThreadList.vue  pages/ChatPage.vue
web/src/features/admin/        api.ts  pages/RoomsAdminPage.vue        web/src/shared/query/keys.ts
tests/Meshstead.Core.Tests/Rooms/      RoomOwnershipTests.cs  ThreadCloserTests.cs
tests/Meshstead.Sandbox.Tests/         Api/SandboxApiTests.cs (+)  Seal/WorkspaceLifecycleTests.cs  Seal/ZipTests.cs
tests/Meshstead.Web.Tests/Api/         RoomOwnershipApiTests.cs  RoomManageTests.cs  SandboxClientLifecycleTests.cs  ThreadCloseTests.cs  ChatDeleteTests.cs
                                       HideThreadTests.cs  RoomArchiveTests.cs  RoomDeleteTests.cs  DownloadTests.cs     Leak/LifecycleLeakTests.cs
web/tests/  DeleteDialog.spec.ts  ChatMenu.spec.ts  RoomMenu.spec.ts  chatStore.spec.ts (+)  RoomsAdminPage.spec.ts (+)
```

---

### Task 1 [Claude]: Room ownership, succession and the upgrade

**Files:**
- Create: `src/Meshstead.Core/Rooms/RoomOwnership.cs`, `src/Meshstead.Web/RoomUpgrade.cs`
- Modify: `src/Meshstead.Core/Rooms/Room.cs`, `src/Meshstead.Core/Orgs/Person.cs`, `src/Meshstead.Web/Setup/Setup.cs` and `Admin/CreatePerson.cs` (set `CreatedAt`), `src/Meshstead.Web/Program.cs`
- Test: `tests/Meshstead.Core.Tests/Rooms/RoomOwnershipTests.cs`, `tests/Meshstead.Web.Tests/Api/RoomOwnershipApiTests.cs`

**Interfaces:**
- Produces (namespace `Meshstead.Rooms` unless said):
  - `Room` gains `Guid? Owner`, `Dictionary<Guid, DateTimeOffset> JoinedAt = []`, `DateTimeOffset? ArchivedAt`, `Guid? ArchivedBy`, `DateTimeOffset? DeletingAt`, and `bool Archived => ArchivedAt is not null`, `bool Gone => DeletingAt is not null`. A private room's `Owner` is always null.
  - `Person.CreatedAt` (`DateTimeOffset?`, `Meshstead.Orgs`).
  - `static class RoomOwnership`:
    - `void Join(Room room, Guid person, DateTimeOffset at)`: adds to `People` and `JoinedAt` when absent; never moves an existing date.
    - `void Remove(Room room, Guid person)`: removes from both.
    - `Guid? HandOn(Room room, Guid leaving, IReadOnlyDictionary<PersonId, OrgRole> roles, Guid fallbackAdmin)`: when `leaving` is `room.Owner`, sets `Owner` to the member (other than `leaving`) with the earliest `JoinedAt` whose role is not `Guest`, ties by person id ascending; with none, to `fallbackAdmin`, who is **not** added to `People`. Returns the new owner, or null when `leaving` was not the owner. Call it after `Remove`, or with the person still listed when they became a guest.
    - `Guid FallbackAdmin(IEnumerable<Person> orgPeople)`: the admin with the earliest `CreatedAt` (null first), ties by id. Throws `InvalidOperationException` when the org has no admin.
    - `bool CanOwn(Room room, Guid person, IReadOnlyDictionary<PersonId, OrgRole> roles)`: in `People` and not a guest.
  - `static class RoomUpgrade { static Task<int> RunAsync(IDocumentStore store, TimeProvider clock, CancellationToken ct); }` (`Meshstead.Web`), run once at startup by a hosted service registered after Marten: every shared room with no `Owner` gets the first admin in `People` by person id, else `FallbackAdmin` (not added); `JoinedAt` for each listed person is now plus their list index in ticks, so list order is seniority. Returns how many rooms it changed; a second run changes none.
  - `opts.Schema.For<Room>().UseOptimisticConcurrency(true)` (Ruling 11).

- [ ] **Step 1: Write the failing tests.**
  `RoomOwnershipTests`: `the_longest_standing_member_takes_over` (three members joined at t0 < t1 < t2, owner t0 leaves → t1); `a_tie_breaks_by_person_id`; `a_guest_is_never_chosen` (only guests left → fallback, and `People` does not gain the admin); `handing_on_from_someone_who_is_not_the_owner_changes_nothing` (returns null, `Owner` unchanged); `making_the_owner_a_guest_passes_ownership_on` (owner still in `People`, role now `Guest` → next member; control: role `Member` → `CanOwn` true and nothing to hand on); `the_fallback_admin_is_the_earliest_created`.
  `RoomOwnershipApiTests`: `an_upgraded_room_gets_an_admin_owner` (store a shared room with no owner whose people include an admin → that admin; control: no admin member → the org's fallback admin owns it and is not in `People`; `RunAsync` twice returns 0 the second time); `an_upgrade_leaves_private_rooms_without_an_owner`.
- [ ] **Step 2: Run** `dotnet test --project tests/Meshstead.Core.Tests` → FAIL: `RoomOwnership` does not exist.
- [ ] **Step 3: Implement** the signatures above.
- [ ] **Step 4: Run** Core, then `remote-test.sh … --filter-class "*RoomOwnership*"` → PASS. Mutation proof: drop the guest filter → `a_guest_is_never_chosen` red.
- [ ] **Step 5: Commit** `feat(rooms): owner, joined dates and succession; existing rooms get an owner at startup`

---

### Task 2 [Claude]: The ManagedRoom gate; create, people, leave and transfer; notices and audit

**Files:**
- Create: `src/Meshstead.Core/Rooms/RoomRecords.cs`, `src/Meshstead.Web/Lifecycle/LeaveRoom.cs`, `TransferRoom.cs`, `src/Meshstead.Web/Chat/HubRoomNotifier.cs`
- Modify: `src/Meshstead.Web/Chat/RoomAccess.cs`, `RoomView.cs`, `ListRooms.cs`, `LiveMessages.cs`, `src/Meshstead.Web/Admin/CreateSharedRoom.cs`, `SetRoomPeople.cs`, `AdminRooms.cs`, `Program.cs`
- Test: `tests/Meshstead.Web.Tests/Api/RoomManageTests.cs`, `Leak/LifecycleLeakTests.cs`

**Interfaces:**
- Consumes (Task 1): `Room.Owner/JoinedAt/Archived/Gone`, `RoomOwnership.Join/Remove/HandOn/FallbackAdmin/CanOwn`.
- Produces:
  - `enum RoomGate { Allowed, Forbidden, NotFound }` and `static Task<(RoomGate Gate, Room? Room)> ManagedRoomAsync(this IQuerySession session, Guid roomId, Person caller, CancellationToken ct)` in `RoomAccess`. `NotFound` (room null): no such room, another org, a private room, `room.Gone`, or a caller who is neither a member, the owner nor an admin. `Forbidden` (room null): a member who is neither owner nor admin. `Allowed`: the owner, or any admin (member or not). Endpoints map `Forbidden` → 403, `NotFound` → 404.
  - `MemberRoomAsync` additionally answers null when `room.Gone`.
  - `enum RoomEventKind { Created, OwnerChanged, Archived, Restored, AdminJoined, Renamed, PeopleChanged, AgentsChanged, Deleted }`; `sealed class RoomNotice { Guid Id; Guid RoomId; DateTimeOffset At; RoomEventKind Kind; Guid Actor; Guid? Subject; }`; `sealed class RoomAudit { Guid Id; Guid OrgId; Guid RoomId; RoomEventKind Kind; Guid Actor; Guid? Subject; DateTimeOffset At; }` (indexed by `RoomId` and `OrgId`); `static void RoomRecords.Note(IDocumentSession session, Room room, RoomEventKind kind, Guid actor, Guid? subject, DateTimeOffset at)`: always stores a `RoomAudit`; stores a `RoomNotice` too for `OwnerChanged`, `Archived`, `Restored`, `AdminJoined`. `Subject` is the new owner for `OwnerChanged`.
  - `RoomView(Guid Id, RoomKind Kind, string Name, List<string> Agents, List<Guid> People, Guid? Owner = null, bool CanManage = false, DateTimeOffset? ArchivedAt = null, Guid? ArchivedBy = null)` with `static RoomView For(Room room, Person caller)`. Both room lists use it. `GET /api/admin/rooms` leaves out rooms that are `Gone`.
  - `[MessageIdentity("meshstead.lifecycle.notice.v1")] sealed record LifecycleNotice(string Event, Guid RoomId, Guid? ThreadId, List<Guid> People)` and `HubRoomNotifier.Send(LifecycleNotice)`: sends `Event` (`"roomChanged"`, `"roomDeleted"`, `"threadDeleted"`) with `{ roomId, threadId }` to every connection of each listed person (`ConnectionRegistry.ConnectionsOf`). It carries ids only.
  - Routes:
    - `POST /api/rooms` (was admin-only): any non-guest; a guest gets 403. The creator is joined first and is `Owner`; `Note(Created)`.
    - `PUT /api/rooms/{roomId}/people` (gate): replaces the set. Adding anyone while `Archived` → 409 `This room is archived`. The owner calling it without themselves in the list → 409 `Hand this room to someone before you leave.`. Removing the owner (by an admin) calls `HandOn` and `Note(OwnerChanged)`. An admin adding themselves → `Note(AdminJoined)`. Always `Note(PeopleChanged)`, cascades `RoomPeopleChanged` for the removed and `LifecycleNotice("roomChanged")` to everyone before and after.
    - `POST /api/rooms/{roomId}/leave` (`MemberRoomAsync`, shared rooms only, archived or not): the owner → 409 `Hand this room to someone before you leave.`; the last person → 409 `You're the last person here. Delete the room instead.`; otherwise `Remove`, `RoomPeopleChanged`, `roomChanged`. 204.
    - `PUT /api/rooms/{roomId}/owner` body `sealed record TransferRoom(Guid PersonId)` (gate): the target must satisfy `CanOwn`, else 400 `Only someone in the room, who isn't a guest, can look after it.`. `Note(OwnerChanged)`, `roomChanged`. 204.

- [ ] **Step 1: Write the failing tests** (`RoomManageTests`, real Postgres, each with its control):
  `the_creator_owns_a_new_shared_room` (a member creates → 201, is in `People`, is `Owner`; control: a guest gets 403 and no room exists);
  `only_the_owner_or_an_admin_can_change_a_room` (a member's `PUT people` → 403 and the people are unchanged; the owner → 204; an outsider → 404);
  `an_admin_who_is_not_a_member_can_manage_and_reads_nothing` (`PUT people`, `PUT owner` → 204; the same admin's `GET /api/rooms/{id}/threads`, `GET /api/threads/{id}/messages`, `GET …/files` → 404);
  `the_owner_cannot_leave_without_handing_on` (409; control: after `PUT owner` they leave with 204 and lose the room's threads);
  `removing_the_owner_passes_ownership_to_the_longest_standing_member` (control: with no member left, the fallback admin owns it and `People` is empty);
  `the_last_person_cannot_leave`;
  `ownership_cannot_be_handed_to_a_guest_or_a_non_member` (400 each; `Owner` unchanged);
  `a_hand_over_writes_a_notice_and_an_audit_record_with_ids_only` (serialize both documents to JSON and assert no person's display name and no room name occurs);
  `an_admin_joining_is_announced` (`RoomNotice` of kind `AdminJoined`);
  `a_stale_people_change_is_refused_not_merged` (two sessions load the room; one removes a person and saves; the other, saving a list that still holds them, gets 409 and the person stays removed);
  `a_private_room_is_not_manageable` (its own person's `PUT people` → 404).
  `LifecycleLeakTests`: `the_managed_gate_returns_no_room_to_a_member_or_an_outsider` (call `ManagedRoomAsync` directly: `Room` is null for both).
- [ ] **Step 2: Run** `remote-test.sh … --filter-class "*RoomManage*"` → FAIL: 403 where 201 is expected (the admin policy).
- [ ] **Step 3: Implement.** Keep `CreateSharedRoom.cs` and `SetRoomPeople.cs` where they are (one endpoint each); drop their `[Authorize(Policy = Policies.Admin)]`. Fix any existing test that pinned admin-only creation or the private-room 400 (Ruling 9).
- [ ] **Step 4: Run** the class, then the whole Web suite → PASS. Mutation proofs: make the gate return `Allowed` for any member → `only_the_owner_or_an_admin…` red; drop the `Kind == Shared` test → `a_private_room_is_not_manageable` red; drop optimistic concurrency → `a_stale_people_change…` red.
- [ ] **Step 5:** `codegen write` → exit 0. **Commit** `feat(rooms): the owner or an admin manages a room without reading it; members create, leave and hand on`

---

### Task 3 [Pi]: Rename a room, change its agents, list notices and audit

**Pattern to copy:** `src/Meshstead.Web/Admin/SetRoomPeople.cs` as Task 2 left it (gate, validation, `Note`, cascade) for the two writes; `src/Meshstead.Web/Admin/AdminRooms.cs` for the two lists. Tests: copy the arrangement of `RoomManageTests.only_the_owner_or_an_admin_can_change_a_room`.

**Files:**
- Create: `src/Meshstead.Web/Lifecycle/RenameRoom.cs`, `SetRoomAgents.cs`, `ListRoomNotices.cs`, `src/Meshstead.Web/Admin/AdminRoomAudit.cs`
- Test: `tests/Meshstead.Web.Tests/Api/RoomManageTests.cs` (add)

**Interfaces:**
- Consumes (Task 2): `ManagedRoomAsync` and `RoomGate` (403 for `Forbidden`, 404 for `NotFound`), `MemberRoomAsync`, `RoomRecords.Note`, `RoomEventKind.Renamed/AgentsChanged`, `LifecycleNotice("roomChanged", roomId, null, room.People)`, `RoomNotice`, `RoomAudit`, `Names.Invalid`, `RoomRules.CheckAgentsAsync`, `AuthorNames.LoadAsync`.
- Produces:
  - `PUT /api/rooms/{roomId}/name`, body `sealed record RenameRoom(string Name)` (gate). `Names.Invalid` → 400 `A room name is required (up to 100 characters).`. Trims, stores, `Note(Renamed)`, `roomChanged`. 204.
  - `PUT /api/rooms/{roomId}/agents`, body `sealed class RoomAgents : List<string>` (gate). `CheckAgentsAsync` failure → 400 with its sentence. `Note(AgentsChanged)`, `roomChanged`. 204.
  - `GET /api/rooms/{roomId}/notices` (`MemberRoomAsync`, else 404) → newest first, at most 50: `sealed record RoomNoticeView(DateTimeOffset At, RoomEventKind Kind, string ActorName, string? SubjectName)`. Names come from `AuthorNames` at read time; a person no longer in the org reads `Someone`.
  - `GET /api/admin/room-audit` (`[Authorize(Policy = Policies.Admin)]`) → the org's `RoomAudit` rows, newest first, at most 200, as stored (ids only).

- [ ] **Step 1: Write the failing tests:** `the_owner_renames_a_room_and_a_member_cannot` (204 and the new name in `GET /api/rooms`; member 403; a blank name 400); `the_owner_changes_a_rooms_agents` (an unknown agent 400; a known one 204); `a_member_reads_the_rooms_notices_with_names_and_an_outsider_gets_404`; `an_admin_lists_the_audit_and_a_member_cannot` (403).
- [ ] **Step 2: Run** `remote-test.sh … --filter-class "*RoomManage*"` → FAIL: 404 on the new routes.
- [ ] **Step 3: Implement** the four endpoints, one per file.
- [ ] **Step 4: Run** → PASS; `codegen write` → exit 0. Mutation proof: use `MemberRoomAsync` in `RenameRoom` → the member's 403 assertion goes red.
- [ ] **Step 5: Commit** `feat(rooms): rename, agents, notices and the audit list`

---

### Task 4 [Claude]: Sandbox — protocol 2, usage, stop, delete workspace, delete checkpoints

**Files:**
- Create: `src/Meshstead.Sandbox/UsageArgv.cs`
- Modify: `src/Meshstead.SandboxProtocol/SandboxContracts.cs`, `src/Meshstead.Sandbox/ISandboxRunner.cs`, `PodmanSandboxRunner.cs`, `WorkspaceContainers.cs`, `Checkpoints.cs`, `SandboxApi.cs`
- Test: `tests/Meshstead.Sandbox.Tests/Api/SandboxApiTests.cs` (add), `tests/Meshstead.Sandbox.Tests/Seal/WorkspaceLifecycleTests.cs`

**Interfaces:**
- Produces (`Meshstead.Sandbox.Protocol`):
  - `static class SandboxProtocol { const int Current = 2; }`; `SandboxStatus(string Version, bool ImagePresent, IReadOnlyList<string> Warnings, int Protocol = 1)`; the sandbox reports `Current`.
  - `sealed record WorkspaceUsage(long Files, long Bytes, bool Cut)`; `sealed record DeleteCheckpointsRequest(IReadOnlyList<string> Ids)`; `SandboxLimits.MaxZipBytes = 2_147_483_648L`, `ZipSeconds = 600`, `MaxCheckpointIds = 500`.
  - `static class LifecycleProblems { const string TooManyIds = "At most 500 checkpoints can be deleted at once."; const string ZipTooLarge = "The workspace is larger than the most that can be downloaded."; }`.
  - Routes under `/v1/workspaces/{key}` (the existing token; a bad key is the existing 400):
    - `GET /usage` → `WorkspaceUsage`. Regular files only, links never followed or counted, at most `MaxFingerprintEntries` entries (then `Cut = true`). A workspace whose volume does not exist answers `(0, 0, false)` and **creates nothing**.
    - `POST /stop` → 204. Removes the workspace's container; both volumes stay. No container → 204.
    - `DELETE /` → 204. Removes the container, the workspace volume and the checkpoint volume (`SandboxNames`). Any of them missing → still 204. It waits for commands in flight no longer than `WorkspaceContainers.RemoveTimeout`, then preempts.
    - `POST /checkpoints/delete`, body `DeleteCheckpointsRequest` → 204. Every id must pass `CheckpointId.IsValid` (else the existing "not a checkpoint id" 400) and there are at most 500 (else 400 `TooManyIds`). Removes `<id>.tar.gz` for each id from the checkpoint volume through a helper container, as `Checkpoints` does its snapshot; forgets them in `_known`. No volume → 204.
  - `ISandboxRunner` gains `Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct)`, `Task StopAsync(string workspace, CancellationToken ct)`, `Task DeleteWorkspaceAsync(string workspace, CancellationToken ct)`, `Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct)`.
  - `UsageArgv.For() : IReadOnlyList<string>` → `["/usr/bin/python3", "-I", "-S", "-c", Script, "<max entries>"]`. The script walks from the workspace root with `os.scandir` on directory descriptors opened `O_RDONLY | O_DIRECTORY | O_NOFOLLOW` relative to their parent, counts an entry only when `is_file(follow_symlinks=False)`, and prints `files bytes cut` on one line.

- [ ] **Step 1: Write the failing tests.**
  `SandboxApiTests` (fake runner): `status_reports_protocol_2`; `a_bad_key_is_refused_on_each_new_route` (theory over the four); `more_than_500_checkpoint_ids_are_refused`; `a_checkpoint_id_that_is_not_one_is_refused` (`"../x"`); `each_new_route_needs_the_token`.
  `WorkspaceLifecycleTests` (rootless Podman): `usage_counts_regular_files_and_follows_no_link` (three files and a link to `/etc` → `Files == 3`, bytes the sum of the three); `usage_of_a_workspace_never_used_is_zero_and_makes_no_volume`; `usage_stops_counting_at_the_cap_and_says_so`; `stopping_removes_the_container_and_keeps_the_files` (write a file, stop, read it back: the same text; this is the design's `restoring_brings_back_the_workspace_files` at the seal); `deleting_a_workspace_removes_its_container_and_both_volumes` (control: a second workspace's file is still readable); `deleting_a_workspace_twice_is_fine`; `deleted_checkpoints_cannot_be_restored` (restore → 404; control: a checkpoint not named still restores).
- [ ] **Step 2: Run** `remote-test.sh … tests/Meshstead.Sandbox.Tests --filter-class "*SandboxApi*"` → FAIL: 404.
- [ ] **Step 3: Implement.** Reuse `WorkspaceContainers.PreemptAsync` / `RemoveAsync` and the helper-container path in `Checkpoints`; add no second way to remove a container.
- [ ] **Step 4: Run** both classes → PASS. Mutation proofs: count with `follow_symlinks=True` → the link test red; skip the volume-exists check → `…makes_no_volume` red; delete every `*.tar.gz` instead of the named ones → the control in `deleted_checkpoints…` red.
- [ ] **Step 5: Commit** `feat(sandbox): protocol 2: usage, stop, delete a workspace, delete checkpoints`

---

### Task 5 [Claude]: Sandbox — zip a workspace, streamed, following no link

**Files:**
- Create: `src/Meshstead.Sandbox/ZipArgv.cs`
- Modify: `src/Meshstead.Sandbox/ISandboxRunner.cs`, `PodmanSandboxRunner.cs`, `SandboxApi.cs`
- Test: `tests/Meshstead.Sandbox.Tests/Seal/ZipTests.cs`, `Api/SandboxApiTests.cs` (add)

**Interfaces:**
- Consumes (Task 4): `SandboxLimits.MaxZipBytes`, `ZipSeconds`, `LifecycleProblems.ZipTooLarge`.
- Produces:
  - `GET /v1/workspaces/{key}/zip` → `200 application/zip`, chunked, no `Content-Length`. Nothing is buffered beyond one chunk and nothing is written to the service's disk. A failure before the first byte is a problem answer (`ZipTooLarge` → 400; time → the existing `TookTooLong` 500). A failure after the first byte (non-zero exit, overrun, the 600 s budget) **aborts the connection** (`HttpContext.Abort()`), so the client never holds a zip that looks whole. A workspace with no volume answers an empty, valid zip and creates nothing.
  - `ISandboxRunner.RunStreamedAsync(RunSpec spec, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onStdout, CancellationToken ct) : Task<StreamedRunEnd>` with `sealed record StreamedRunEnd(int ExitCode, RunEnd End, long Bytes)`. Stdout chunks go to `onStdout` as they arrive; stderr is discarded; the timeout, group kill and in-flight accounting are `RunToEndAsync`'s.
  - `static class ZipArgv { const int TooLarge = 48; const string Script; static IReadOnlyList<string> For(long maxBytes); }` → `["/usr/bin/python3", "-I", "-S", "-c", Script, "<max>"]`. The script's rules, which the tests pin:
    1. It walks from the workspace root. Each directory is opened `O_RDONLY | O_DIRECTORY | O_NOFOLLOW` with `dir_fd` set to its parent's descriptor; each file `O_RDONLY | O_NOFOLLOW | O_NONBLOCK` the same way, then `fstat`: only `S_ISREG` is written. A link, FIFO, socket or device is left out. There is no path string check to race.
    2. Entry names are the scandir names joined with `/`; entries are written in sorted order with `zipfile.ZipFile(sys.stdout.buffer, "w", ZIP_DEFLATED)` and `force_zip64=True`.
    3. It adds each file's bytes as read to a running total; past `max` it exits 48 at once, without closing the archive.

- [ ] **Step 1: Write the failing tests** (`ZipTests`, rootless Podman; read the answer with `System.IO.Compression.ZipArchive`):
  `the_zip_holds_every_regular_file_with_its_bytes` (nested folders, a dot-file, an empty file);
  `the_zip_follows_no_link` (a link to `/etc/passwd`, a link to a directory outside, a link in a middle segment, a link loop → none present, and no entry holds `root:`; control: the regular file beside each is present);
  `a_fifo_is_left_out_not_a_hang` (answers within 30 s);
  `a_planted_usercustomize_does_not_run` (a `usercustomize.py` in the agent-writable home that would add an entry → no such entry);
  `a_zip_that_overruns_is_cut_off_not_finished` (a runner limit of 1 MiB for the test and 2 MiB of files → the read throws or `ZipArchive` refuses the bytes; never a readable archive);
  `a_workspace_never_used_zips_to_nothing_and_makes_no_volume`;
  `nothing_is_written_to_the_services_disk` (the service's temp directory holds the same entries before and after).
  `SandboxApiTests`: `zip_needs_the_token_and_a_valid_key`.
- [ ] **Step 2: Run** `remote-test.sh … tests/Meshstead.Sandbox.Tests --filter-class "*Zip*"` → FAIL: 404.
- [ ] **Step 3: Implement.** Check usage first (`UsageAsync`): over `MaxZipBytes` is the 400 before any byte.
- [ ] **Step 4: Run** → PASS. Mutation proofs: drop `O_NOFOLLOW` on the file open → `the_zip_follows_no_link` red; drop `-I` → `a_planted_usercustomize…` red; finish the response normally on a non-zero exit → `a_zip_that_overruns…` red.
- [ ] **Step 5: Commit** `feat(sandbox): zip a workspace from inside its container, following no link`

---

### Task 6 [Claude]: The core's sandbox client and the durable workspace messages

**Files:**
- Create: `src/Meshstead.Web/Lifecycle/WorkspaceMessages.cs` (records and their three handlers; no endpoint)
- Modify: `src/Meshstead.Tools/Sandbox/ISandboxClient.cs`, `SandboxClient.cs`, `src/Meshstead.Web/Admin/AdminSandbox.cs`, `Program.cs`, `tests/Meshstead.Web.Tests/FakeSandbox.cs`
- Test: `tests/Meshstead.Web.Tests/Api/SandboxClientLifecycleTests.cs`

**Interfaces:**
- Consumes (Tasks 4–5): the five routes, `WorkspaceUsage`, `DeleteCheckpointsRequest`, `SandboxProtocol.Current`, `SandboxStatus.Protocol`.
- Produces:
  - `ISandboxClient` gains (namespace `Meshstead.Tools`): `Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct)`; `Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct)` with `sealed class SandboxZip(Stream content, IDisposable owner) : IAsyncDisposable { Stream Content }`; `Task StopAsync(string workspace, CancellationToken ct)`; `Task DeleteWorkspaceAsync(string workspace, CancellationToken ct)`; `Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct)` (sends at most 500 ids per request). Each throws `SandboxUnavailableException`; a 404 that is not the sandbox's own problem title throws it with `SandboxClient.LifecycleUnsupported = "The sandbox is older than the core: update it to download, archive or delete workspaces."`; the zip's 400 `ZipTooLarge` throws `WorkspaceTooLargeException : SandboxUnavailableException`.
  - `AdminSandbox` adds `LifecycleUnsupported` to the warnings it returns when `status.Protocol < SandboxProtocol.Current`.
  - Messages (in `Meshstead.Web.Lifecycle`), each handled by calling the client method of the same name: `[MessageIdentity("meshstead.workspace.remove-checkpoints.v1")] sealed record RemoveCheckpointFiles(string Workspace, List<string> Ids)`; `[MessageIdentity("meshstead.workspace.remove.v1")] sealed record RemoveWorkspace(string Workspace)`; `[MessageIdentity("meshstead.workspace.stop.v1")] sealed record StopWorkspace(string Workspace)`. Policy for `RemoveCheckpointFiles` and `RemoveWorkspace` on `SandboxUnavailableException`: `ScheduleRetry` at 1 min, 10 min, 1 h, 6 h, 17 h (24 h in all), then the error queue with a logged error naming the workspace key. `StopWorkspace` is tried once and a failure is logged (the idle reaper removes the container anyway).
  - `FakeSandbox`: `List<string> Stopped`, `List<string> DeletedWorkspaces`, `List<(string Workspace, string Id)> DeletedCheckpoints`, `Dictionary<string, WorkspaceUsage> Usage`, `Dictionary<string, byte[]> Zips`; `Down` makes each new call throw.

- [ ] **Step 1: Write the failing tests** (a stub HTTP handler, as `SandboxClientExportTests`): `usage_reads_the_sandboxs_answer`; `a_sandbox_without_the_route_says_it_is_older` (theory over the five: a bare 404 → `LifecycleUnsupported`); `a_zip_over_the_limit_is_its_own_exception`; `the_zip_stream_is_the_bodys_and_disposing_it_releases_the_response`; `six_hundred_checkpoint_ids_go_in_two_requests`; `removing_a_workspace_is_retried_while_the_sandbox_is_down` (`FakeSandbox.Down`, publish `RemoveWorkspace`, bring it up, advance the clock one minute → `DeletedWorkspaces` holds the key); `an_older_sandbox_is_named_on_the_admin_page` (status with `Protocol` 1 → the warning).
- [ ] **Step 2: Run** `remote-test.sh … --filter-class "*SandboxClientLifecycle*"` → FAIL: members missing.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** → PASS. Mutation proof: treat every 404 as success → `a_sandbox_without_the_route…` red.
- [ ] **Step 5: Commit** `feat(tools): the client for usage, zip, stop and delete; workspace removal as retried messages`

---

### Task 7 [Claude]: Closing a thread, and the guards that make a closed or missing thread unwritable

**Files:**
- Create: `src/Meshstead.Core/Rooms/ThreadCloser.cs`
- Modify: `src/Meshstead.Core/Rooms/ThreadEvents.cs`, `ConversationThread.cs`, `src/Meshstead.Agent/Turns/TurnWriter.cs`, `src/Meshstead.Web/Chat/RoomAccess.cs`, `PostMessage.cs`, `src/Meshstead.Tools/ExecuteToolHandler.cs`, `src/Meshstead.Web/Program.cs` (register the event)
- Test: `tests/Meshstead.Core.Tests/Rooms/ThreadCloserTests.cs`, `tests/Meshstead.Web.Tests/Api/ThreadCloseTests.cs`

**Interfaces:**
- Produces (`Meshstead.Rooms`):
  - `sealed record ThreadClosed(Guid By, DateTimeOffset At)` (stored name `thread_closed`).
  - `ConversationThread` gains `Guid? StartedBy` (from `ThreadStarted`; null on a snapshot from before it), `DateTimeOffset? ClosedAt`, `Guid? ClosedBy`, `bool Closed => ClosedAt is not null`, and `Apply(ThreadClosed)`.
  - `static class ThreadCloser { const string Reason = "chat-deleted"; static bool Close(IEventStream<ConversationThread> stream, Guid by, DateTimeOffset at); }`. Under the caller's exclusive lock it appends, in order: `TurnFailed(turn, Reason)` for `ActiveTurn` and for every other turn named in `PendingApprovals` (parked turns), `TurnSkipped(…, Reason)` for every turn in `Waiting`, then `ThreadClosed`. Returns false and appends nothing when the aggregate is null or already closed.
  - `static async Task<Guid?> ThreadStarter.OfAsync(IQuerySession session, ConversationThread thread, CancellationToken ct)` (same file): `thread.StartedBy`, or the stream's first event when the snapshot predates it.
  - Guards: `TurnWriter.WriteAsync` returns false, writing nothing, when `stream.Aggregate` is null or `Closed`. `MemberThreadAsync` answers null for a closed thread. `PostMessageEndpoint` re-checks `Closed` on the aggregate it got from `FetchForExclusiveWriting` → 404. `ExecuteToolHandler` loads the `ConversationThread` before it inserts the `ToolRun`: missing or closed → it runs nothing, stores nothing and replies nothing.

- [ ] **Step 1: Write the failing tests.**
  `ThreadCloserTests` (aggregate built from events): `closing_fails_the_active_turn_and_parked_turns_and_skips_the_waiting_ones` (exact events, in order); `closing_twice_appends_nothing`.
  `ThreadCloseTests` (close by calling `ThreadCloser.Close` in a session and saving):
  `a_closed_thread_accepts_no_post` (404; control: the thread beside it takes the post);
  `a_post_that_was_waiting_for_the_lock_when_the_thread_closed_is_refused` (hold the lock, start the post, close, release → 404 and no `MessagePosted` on the stream);
  `deleting_a_chat_stops_its_running_turn_and_drops_the_late_result` (a turn waiting on a tool; close; deliver `ToolExecuted` → no `ToolCallCompleted` on the stream, `TurnRecord.Status == Failed`; control: the same reply before the close is appended);
  `a_queued_turn_for_a_closed_thread_never_starts` (`RunTurn` after the close → no `TurnStarted`);
  `a_write_to_a_missing_thread_starts_no_stream` (`TurnWriter.WriteAsync` with a guard that passes, on a random id → false, and `FetchStreamStateAsync` is null);
  `a_tool_call_queued_before_the_close_never_runs` (`ExecuteTool` after the close → the test tool's call count is 0 and no `ToolRun` exists);
  `the_starter_is_read_from_the_first_event_when_the_snapshot_predates_it`.
- [ ] **Step 2: Run** Core, then `remote-test.sh … --filter-class "*ThreadClose*"` → FAIL: `ThreadCloser` does not exist.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the classes, then the whole Web suite (every turn goes through `TurnWriter`) → PASS. Mutation proofs: drop the `Closed` test in `TurnWriter` → `…drops_the_late_result` red; drop the null test → `a_write_to_a_missing_thread…` red; drop the re-check in `PostMessage` → `a_post_that_was_waiting…` red; drop the thread load in `ExecuteToolHandler` → `a_tool_call_queued…` red.
- [ ] **Step 5: Commit** `feat(threads): a thread can be closed; nothing is written to a closed or missing thread`

---

### Task 8 [Claude]: Delete this chat — who may, the erase, the audit record, the sweep

**Files:**
- Create: `src/Meshstead.Core/Rooms/ThreadDeletion.cs`, `src/Meshstead.Web/BackupSettings.cs`, `src/Meshstead.Web/Lifecycle/DeleteThreadEndpoint.cs`, `ThreadDeleteAuthority.cs`, `DeleteThreadHandler.cs`, `ThreadEraser.cs`, `SweepDeletedThreadHandler.cs`, `AdminRoomThreads.cs`, `AdminThreadDeletions.cs`
- Modify: `src/Meshstead.Tools/Sandbox/CheckpointStore.cs`, `Workspaces.cs`, `src/Meshstead.Core/Rooms/IConversationReader.cs`, `MartenConversationReader.cs`, `src/Meshstead.Web/Chat/ThreadView.cs`, `ListThreads.cs`, `Program.cs` (documents, `TurnRecord` index on `ThreadId`, dead letters)
- Test: `tests/Meshstead.Web.Tests/Api/ChatDeleteTests.cs`, `Leak/LifecycleLeakTests.cs` (add)

**Interfaces:**
- Consumes: `ManagedRoomAsync`/`RoomGate`, `LifecycleNotice`, `HubRoomNotifier` (Task 2); `RemoveCheckpointFiles`, `RemoveWorkspace`, `FakeSandbox.DeletedCheckpoints/DeletedWorkspaces/Down` (Task 6); `ThreadCloser.Close`, `ThreadStarter.OfAsync`, `ConversationThread.Closed` (Task 7); `IArtifactFileStore.DeleteThreadAsync`; `ToolRun.IdFor`; `TurnSettings.ToolExecutionLimit`.
- Produces:
  - `sealed class ThreadDeletion { Guid Id /* the thread id */; Guid OrgId; Guid RoomId; Guid RequestedBy; DateTimeOffset RequestedAt; DateTimeOffset? CompletedAt; bool ClearedWorkspace; bool ForgotLearned; int Messages; int Turns; }` (`Meshstead.Rooms`, indexed by `OrgId`).
  - `sealed class BackupSettings { const string Section = "Meshstead:Backup"; int Days = 14; bool OffBox; }`, bound and registered; `opts.Durability.DeadLetterQueueExpirationEnabled = true` and `DeadLetterQueueExpiration = TimeSpan.FromDays(settings.Days)`.
  - `static class ThreadDeleteAuthority { static bool CanDelete(Person caller, Room room, Guid? startedBy); }`: in a **private** room, only a person in `room.People` (never an admin as such); in a **shared** room, the starter while they are in `People`, the owner, or an admin.
  - `DELETE /api/threads/{threadId}?clearWorkspace={bool}` → 202 with `sealed record ThreadDeletionView(Guid ThreadId, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt)`. Order: a `ThreadDeletion` already there answers 202 as before to its requester or an admin of its org, 404 to anyone else. Otherwise load the thread and room; a caller who is neither in the room nor an admin of a shared room → 404; `CanDelete` false → 403; `clearWorkspace` in a shared room → 400 `A room's workspace goes with the room, not with one chat.`. Then, in one commit under `FetchForExclusiveWriting`: `ThreadCloser.Close`, store `ThreadDeletion` (`Turns` counted from `TurnRecord`; `Messages` from a new `IConversationReader.CountMessagesAsync(Guid threadId, CancellationToken ct)`, because `ReadPathTests` lets only `MartenConversationReader` query `MessageRecord`), publish `DeleteThread`.
  - `[MessageIdentity("meshstead.thread.delete.v1")] sealed record DeleteThread(Guid ThreadId) : IThreadMessage`. Its handler, each step safe to repeat:
    1. No `ThreadDeletion`, or one already complete → return.
    2. `IArtifactFileStore.DeleteThreadAsync(threadId)`.
    3. `ThreadEraser.EraseAsync(IDocumentSession session, Guid threadId, CancellationToken ct) : Task<ErasedThread>` with `sealed record ErasedThread(List<Guid> TurnIds, IReadOnlyList<CheckpointFile> Checkpoints)`, staging in the caller's unit of work: `session.Events.TombstoneStream(threadId)`; `DeleteWhere` by `ThreadId` for `MessageRecord`, `TurnRecord`, `TurnStepRecord`, `ThreadSummaryRecord`, `ChatArtifact`, `HiddenThread`, `WorkspaceCheckpoint`; `DeleteWhere` for `ToolRun` and `Artifact` whose id starts with `"{turnId:N}:"`, for each of the thread's turn ids; `Delete<ConversationThread>(threadId)`. `ProviderCallRecord` and standing approvals are left.
    4. In that same commit: set `CompletedAt`; publish `RemoveCheckpointFiles` per workspace (each checkpoint's id and its `CheckpointId.BeforeUndoOf`); when `ClearedWorkspace`, also delete that workspace's `WorkspaceTaint` and every `WorkspaceCheckpoint` of it and publish `RemoveWorkspace`; publish `LifecycleNotice("threadDeleted", roomId, threadId, room people)`; schedule `SweepDeletedThread` 720 seconds on; when the room is `Gone`, publish `DeleteRoom(roomId)` (Task 11's message; until then nothing sets `Gone`).
  - `[MessageIdentity("meshstead.thread.sweep-deleted.v1")] sealed record SweepDeletedThread(Guid ThreadId, List<Guid> TurnIds)`: `DeleteThreadAsync` again; `DeleteWhere` again for `ToolRun`, `Artifact` (by turn-id prefix), `ChatArtifact` and `WorkspaceCheckpoint` (by thread id).
  - `CheckpointStore.FilesOfThreadAsync(Guid threadId, CancellationToken ct) : Task<IReadOnlyList<CheckpointFile>>` with `sealed record CheckpointFile(string Workspace, string CheckpointId)` (the only read of `WorkspaceCheckpoint` the eraser makes; call it before staging the deletes). `Workspaces.OfRoom(Room room) : Workspace`: shared → `WorkspaceKey.ForRoom(room.Id)` with `Scope.Room`; private → `WorkspaceKey.ForPerson(room.People.Single(), room.Agents.Single())` with `Scope.Person`.
  - `ThreadView(Guid Id, string Title, DateTimeOffset StartedAt, IReadOnlyList<Listening> Listening, bool CanDelete = false)`; `ListThreads` fills it and leaves out closed threads.
  - `GET /api/admin/rooms/{roomId}/threads` (admin; shared rooms of the org) → `sealed record AdminThreadRow(Guid Id, DateTimeOffset StartedAt, Guid? StartedBy, int Messages)` (`Messages` from `CountMessagesAsync`): **no title**. `GET /api/admin/thread-deletions` (admin) → the org's `ThreadDeletion` rows, newest first, at most 200.

- [ ] **Step 1: Write the failing tests** (`ChatDeleteTests`; `Drain()` means run the queued messages to the end):
  `a_chat_can_be_deleted_by_its_starter_the_room_owner_or_an_admin_and_nobody_else` (theory: starter, owner, member-admin, non-member admin → 202; another member → 403 and the chat still reads; an outsider → 404);
  `only_the_rooms_person_can_delete_a_private_chat` (an admin → 404; control: the person → 202);
  `a_starter_who_has_left_the_room_cannot_delete` (404; control: the owner can);
  `a_deleted_chat_leaves_no_event_document_or_file` (a chat with messages, a tool step, a spilled `Artifact`, a `ToolRun` with a reply, a shared file, a summary, a hidden mark, a pending approval and a checkpoint; after `Drain()`: `FetchStreamStateAsync` null, zero rows of each of the nine document types for the thread, no folder under the artifact root, `ProviderCallRecord` rows still there; control: the chat beside it in the same room has every one of them, and its file still downloads);
  `deleting_a_chat_keeps_the_workspace_unless_asked` (`DeletedWorkspaces` empty and the `WorkspaceTaint` there; control: `clearWorkspace=true` in a private room → the person+agent key is in `DeletedWorkspaces` and the taint is gone);
  `deleting_a_chat_in_a_shared_room_leaves_the_rooms_workspace` (`clearWorkspace=true` → 400; without it, `DeletedWorkspaces` empty and `DeletedCheckpoints` holds exactly this chat's turn ids);
  `a_delete_interrupted_half_way_finishes_when_run_again` (make the erase's commit fail once with `CommitFailure`; the chat answers 404 meanwhile; redeliver `DeleteThread` → everything gone, `CompletedAt` set);
  `deleting_twice_answers_the_same_and_records_once` (two 202s with the same `RequestedAt`, one `ThreadDeletion`);
  `the_audit_record_holds_no_title_text_or_file_name` (the stored JSON contains none of the chat's title, a message's text, the file's title);
  `a_chat_is_erased_while_the_sandbox_is_down` (`FakeSandbox.Down`: the stream and documents are gone after `Drain()`; bring it up and advance the clock → `DeletedCheckpoints` filled);
  `what_a_late_tool_wrote_after_the_erase_is_swept` (after the erase, store a `ToolRun` with a reply and an `Artifact` for one of the chat's turns and write bytes under the thread's artifact folder; advance 720 s and `Drain()` → all three gone; control: another chat's `ToolRun` stays);
  `connected_members_are_told_the_chat_is_gone` (a member's hub connection not joined to the thread receives `threadDeleted` with the two ids only; a removed member's does not);
  `an_admin_lists_a_rooms_chats_without_titles` (the answer's JSON contains no chat title).
  `LifecycleLeakTests`: `a_deleted_chats_content_is_in_no_table` (a message with a unique marker string; after `Drain()`, `select count(*)` over every `mt_doc_*` and `mt_events` row whose JSON text contains the marker is 0; control: before the delete it is at least 2).
- [ ] **Step 2: Run** `remote-test.sh … --filter-class "*ChatDelete*"` → FAIL: 404 on `DELETE`.
- [ ] **Step 3: Implement.** First a five-line probe test that `session.Events.TombstoneStream(Guid)` compiles and removes a stream while its inline snapshot stays; keep it as `tombstoning_leaves_projected_documents_in_place` (it is why step 3 deletes them).
- [ ] **Step 4: Run** the classes and `ReadPathTests` (the eraser only deletes; it never queries a ruled document) → PASS. Mutation proofs, one per guarded line: drop the private-room branch in `CanDelete` → `only_the_rooms_person…` red; drop any one `DeleteWhere` → `a_deleted_chat_leaves…` red for that type (do it for `ToolRun` and for `ChatArtifact`); drop `TombstoneStream` → `a_deleted_chats_content_is_in_no_table` red; skip the sweep's `ToolRun` delete → the sweep test red.
- [ ] **Step 5:** `codegen write` → exit 0. **Commit** `feat(threads): delete this chat: close, erase in one unit of work, audit record, sweep`

---

### Task 9 [Pi]: Hide for me

**Pattern to copy:** `src/Meshstead.Web/Chat/SendAway.cs` (a thread route behind `MemberThreadAsync`, idempotent, 204) for the two writes; `tests/Meshstead.Web.Tests/Api/ListeningTests.cs` for the test arrangement.

**Files:**
- Create: `src/Meshstead.Core/Rooms/HiddenThread.cs`, `src/Meshstead.Web/Lifecycle/HideThread.cs`, `UnhideThread.cs`
- Modify: `src/Meshstead.Web/Chat/ListThreads.cs`, `Program.cs` (`opts.Schema.For<HiddenThread>().Index(h => h.ThreadId).Index(h => h.PersonId)`)
- Test: `tests/Meshstead.Web.Tests/Api/HideThreadTests.cs`

**Interfaces:**
- Consumes: `MemberThreadAsync`, `MemberRoomAsync`; Task 8's `ThreadEraser` already deletes `HiddenThread` by `ThreadId`.
- Produces: `sealed class HiddenThread { string Id; Guid PersonId; Guid ThreadId; DateTimeOffset At; static string IdFor(Guid person, Guid thread) => $"{person:N}:{thread:N}"; }`. `PUT /api/threads/{threadId}/hidden` → stores it (again is fine), 204. `DELETE /api/threads/{threadId}/hidden` → deletes it, 204. Both 404 for a non-member. `GET /api/rooms/{roomId}/threads` leaves out the caller's hidden threads; with `?hidden=true` it answers only those.

- [ ] **Step 1: Write the failing tests:** `hiding_a_chat_hides_it_for_one_person_and_deletes_nothing` (the hider's list lacks it and `?hidden=true` has it; another member's list still has it; its messages still read for both; its running turn still completes); `unhiding_brings_it_back`; `hiding_twice_is_fine`; `an_outsider_cannot_hide_a_chat` (404, and no `HiddenThread` stored).
- [ ] **Step 2: Run** `remote-test.sh … --filter-class "*HideThread*"` → FAIL: 404/405.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** → PASS; `codegen write` → exit 0. Mutation proof: filter by thread id only (not person) → the "another member's list still has it" assertion red.
- [ ] **Step 5: Commit** `feat(threads): hide a chat for yourself`

---

### Task 10 [Claude]: Archive and restore a room

**Files:**
- Create: `src/Meshstead.Web/Lifecycle/ArchiveRoom.cs`, `RestoreRoom.cs`, `RoomArchivedHandler.cs`
- Modify: `src/Meshstead.Web/Chat/PostMessage.cs`, `StartThread.cs`, `src/Meshstead.Agent/Turns/TurnLoader.cs`, `RunTurnHandler.cs`, `ApprovalHandlers.cs`
- Test: `tests/Meshstead.Web.Tests/Api/RoomArchiveTests.cs`

**Interfaces:**
- Consumes: `ManagedRoomAsync`, `RoomRecords.Note`, `RoomEventKind.Archived/Restored`, `LifecycleNotice("roomChanged")` (Task 2); `StopWorkspace`, `FakeSandbox.Stopped/Down` (Task 6); `Room.Archived`, `Room.Gone` (Task 1); the `PUT people` 409 for adding while archived (Task 2).
- Produces:
  - `POST /api/rooms/{roomId}/archive` and `/restore` (gate) → 204; each is a no-op 204 when already in that state. Archive sets `ArchivedAt`/`ArchivedBy`, notes, and cascades `[MessageIdentity("meshstead.room.archived.v1")] sealed record RoomArchived(Guid RoomId)`, `StopWorkspace(WorkspaceKey.ForRoom(roomId))` and `roomChanged`. Restore clears both fields and notes.
  - `RoomArchivedHandler`: for each thread of the room, under its lock, `TurnSkipped(…, Approvals.RoomArchivedReason)` for every waiting turn, then one `ExpireApproval(thread, turn, call, Approvals.RoomArchivedReason)` per pending approval.
  - `Approvals.RoomArchivedReason = "room-archived"` (`Meshstead.Agent`). `ExpireApprovalHandler` declines for that reason only when the room is archived at that moment (as `OwnerLeftReason` re-checks the owner). `TurnLoader.LoadAsync` throws `TurnCannotRunException(Approvals.RoomArchivedReason)` when the room is archived, and its "The room is gone." when `room.Gone`. `RunTurnHandler` treats an archived or gone room as "cannot run".
  - `POST /api/threads/{threadId}/messages` and `POST /api/rooms/{roomId}/threads` in an archived room → 409 titled `This room is archived`.

- [ ] **Step 1: Write the failing tests:**
  `only_the_owner_or_an_admin_archives_and_restores` (member 403);
  `an_archived_room_accepts_no_post_and_runs_no_turn` (post → 409 with the exact title; a delayed optional `RunTurn` delivered now → no `TurnStarted`; control: restored, the post is 202 and the turn completes);
  `archiving_cancels_waiting_cards_and_lets_a_running_step_finish` (a turn parked on a card and a turn mid-tool: after archive and `Drain()` the card is declined with reason `room-archived`, the tool's `ToolCallCompleted` is on the stream, and the turn then ends `TurnFailed("room-archived")` with no further `TurnStepDecided`);
  `archiving_changes_no_ones_visibility` (for a member, a guest member and an outsider: the bodies of `GET threads`, `GET messages`, `GET files` and one artifact fetch are byte-equal before and after archiving);
  `people_can_leave_an_archived_room_and_cannot_be_added_to_it` (leave 204; remove by the owner 204; add → 409);
  `archiving_stops_the_rooms_container` (`FakeSandbox.Stopped` holds `r-<room>`; restore then a tool turn runs in the same key);
  `archiving_succeeds_when_the_container_cannot_be_stopped` (`Down` → still 204 and archived);
  `archiving_is_announced_and_audited` (a `RoomNotice` and a `RoomAudit` of kind `Archived`, actor the caller).
- [ ] **Step 2: Run** `remote-test.sh … --filter-class "*RoomArchive*"` → FAIL: 404.
- [ ] **Step 3: Implement.** No read path looks at `ArchivedAt`.
- [ ] **Step 4: Run** → PASS. Mutation proofs: drop the archived test in `PostMessage` → the post assertion red while the control stays green; drop it in `TurnLoader` → `…lets_a_running_step_finish` red; make `MemberRoomAsync` refuse archived rooms → `archiving_changes_no_ones_visibility` red.
- [ ] **Step 5:** `codegen write`. **Commit** `feat(rooms): archive and restore: read-only, quiet, nothing hidden from anyone who could read it`

---

### Task 11 [Claude]: Delete a room

**Files:**
- Create: `src/Meshstead.Core/Rooms/RoomDeletion.cs`, `src/Meshstead.Web/Lifecycle/DeleteRoomEndpoint.cs`, `DeleteRoomHandler.cs`
- Modify: `src/Meshstead.Web/Lifecycle/DeleteThreadHandler.cs` (publish `DeleteRoom` when the room is `Gone`), `Program.cs`
- Test: `tests/Meshstead.Web.Tests/Api/RoomDeleteTests.cs`, `Leak/LifecycleLeakTests.cs` (add)

**Interfaces:**
- Consumes: `ManagedRoomAsync` (Task 2; note it answers `NotFound` once `Gone`); `ThreadCloser.Close` (Task 7); `ThreadDeletion`, `DeleteThread`, `ThreadEraser` (Task 8); `RemoveWorkspace`, `FakeSandbox.DeletedWorkspaces` (Task 6); `RoomRecords.Note`, `RoomEventKind.Deleted`, `LifecycleNotice("roomDeleted")`, `RoomNotice` (Task 2); `Room.DeletingAt`.
- Produces:
  - `sealed class RoomDeletion { Guid Id /* the room id */; Guid OrgId; Guid RequestedBy; DateTimeOffset RequestedAt; DateTimeOffset? CompletedAt; int Chats; int Lists; int StandingApprovals; }`.
  - `DELETE /api/rooms/{roomId}` → 202 `sealed record RoomDeletionView(Guid RoomId, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt)`. A `RoomDeletion` already there answers 202 to its requester or an admin of its org, 404 otherwise. Else the gate (archived rooms included); then one commit: `room.DeletingAt = now`, store `RoomDeletion` (`Chats` counted), `Note(Deleted)`, `RoomPeopleChanged(room.Id, room.People)` (so connections leave and the cache is evicted), `LifecycleNotice("roomDeleted", …, room.People)`, `DeleteRoom`.
  - `[MessageIdentity("meshstead.room.delete.v1")] sealed record DeleteRoom(Guid RoomId)`. Handler, safe to repeat: no room → complete the record and return. Take **one** thread of the room: not closed → close it and store its `ThreadDeletion` (`RequestedBy` the room deletion's) and publish `DeleteThread` in that commit; already closed → publish `DeleteThread` again. Return; the thread's erase publishes `DeleteRoom` again. With no thread left, one commit: `DeleteWhere<SharedList>` whose `Scope` is `Scope.Room(roomId).ToString()`; delete `WorkspaceTaint` `r-<room>` and every `WorkspaceCheckpoint` of that workspace; `DeleteWhere<RoomNotice>` by room; for each `StandingApprovalRule` of the org whose `Target` is that room scope text, `TombstoneStream(rule.Id)` and delete the snapshot; set the counts and `CompletedAt`; `Delete<Room>`; publish `RemoveWorkspace(WorkspaceKey.ForRoom(roomId))`. Re-query the room's threads inside this commit's session first: if one appeared, close it and loop instead.
  - Kept: `RoomAudit`, `RoomDeletion`, `ThreadDeletion`, `ProviderCallRecord`, every person, every agent, every person's other standing rules.

- [ ] **Step 1: Write the failing tests:**
  `only_the_owner_or_an_admin_deletes_a_room` (member 403, outsider 404, a non-member admin 202);
  `deleting_a_room_leaves_no_event_document_or_file_of_it` (a room with three chats as in Task 8's big test, two lists, a taint, a notice, a standing rule targeting the room and one of the same person targeting their private scope; after `Drain()`: no `Room`, no thread stream or document of any chat, no list, taint, notice or checkpoint record, the room rule's stream and snapshot gone, `DeletedWorkspaces` holds `r-<room>` only; control: the room beside it, and the person's other rule, people and agents, are untouched);
  `a_room_delete_interrupted_half_way_finishes_when_run_again` (fail the second chat's erase commit once; the room answers 404 throughout and `Room` still exists; redeliver → complete);
  `the_room_deletion_record_holds_no_name_title_or_text` (the JSON of `RoomDeletion` and the `Deleted` `RoomAudit` hold none of the room's name, a chat title, a list name, a message's text);
  `posting_and_reading_answer_404_from_the_first_commit` (before any handler runs: `GET threads`, a post and `PUT people` → 404);
  `an_archived_room_can_be_deleted_directly`;
  `deleting_a_room_twice_answers_the_same_and_records_once`;
  `a_chat_started_as_the_room_is_deleted_goes_with_it` (insert a thread stream for the room after `DeletingAt` is set and before the last step → gone);
  `a_room_is_erased_while_the_sandbox_is_down` (documents gone; the workspace removed once it is back);
  `members_are_told_the_room_is_gone` (`roomDeleted` to each former member's connections).
  `LifecycleLeakTests`: `a_deleted_rooms_content_is_in_no_table` (markers in a message and a list item; the SQL scan of Task 8 → 0).
- [ ] **Step 2: Run** `remote-test.sh … --filter-class "*RoomDelete*"` → FAIL: 405.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** → PASS. Mutation proofs: delete the `Room` before the chats → the interrupted test red; drop the list delete → the big test red; match standing rules by owner instead of target → its control red; drop the re-query → `a_chat_started_as…` red.
- [ ] **Step 5:** `codegen write`. **Commit** `feat(rooms): delete a room: each chat, its lists, its rules, its workspace, the room last`

---

### Task 12 [Claude]: What will be lost, and Download everything

**Files:**
- Create: `src/Meshstead.Web/Lifecycle/LossCounts.cs` (shared reader), `ThreadLoss.cs`, `RoomLoss.cs`, `DownloadThread.cs`, `DownloadRoom.cs`, `DownloadZip.cs` (writer), `src/Meshstead.Tools/Lists/ListMarkdown.cs`
- Modify: `src/Meshstead.Tools/Sandbox/Workspaces.cs`, `src/Meshstead.Tools/Lists/ListStore.cs`
- Test: `tests/Meshstead.Web.Tests/Api/DownloadTests.cs`, `Leak/LifecycleLeakTests.cs` (add)

**Interfaces:**
- Consumes: `MemberRoomAsync`/`MemberThreadAsync`; `ChatArtifactStore.ListForViewerAsync(threadId, viewer, org, ct)`; `IArtifactFileStore.OpenReadAsync`; `ISandboxClient.UsageAsync/ZipAsync`, `WorkspaceTooLargeException`, `FakeSandbox.Usage/Zips/Down` (Task 6); `Workspaces.OfRoom` (Task 8); `BackupSettings` (Task 8); `ArtifactTitles.Clean`; `FileSizes.Text`; `SandboxLimits.MaxZipBytes`.
- Produces:
  - `Workspaces.ViewerMayReadAsync(Workspace workspace, PersonId viewer, OrgSnapshot org, IQuerySession query, CancellationToken ct) : Task<bool>`: false for a guest; false when the taint can't be loaded; otherwise `VisibilityPolicy.CanSee(viewer, <scope + taint tags>, org)`.
  - `ListStore.InRoomForViewerAsync(IQuerySession query, RoomId room, PersonId viewer, OrgSnapshot org, CancellationToken ct) : Task<IReadOnlyList<SharedList>>` (static): the room-scoped lists the viewer passes `VisibilityOf` for, and for a guest only those not `WrittenWithoutGuest`. `ListMarkdown.Render(SharedList list) : string`: `# {name}` then one `- [ ]` / `- [x]` line per item.
  - `sealed record LossView(int Chats, int SharedFiles, long SharedBytes, string Workspace, long? WorkspaceFiles, long? WorkspaceBytes, int BackupDays, bool OffBoxCopy)`; `Workspace` is `"known"`, `"tooLarge"` (known and over 2 GiB), `"unknown"` (sandbox down, older, or the count was cut) or `"hidden"` (the viewer may not read it, or it wasn't asked for). Counts are null unless `known` or `tooLarge`.
  - `GET /api/threads/{threadId}/loss?workspace={bool}` and `GET /api/rooms/{roomId}/loss`: members only (404 otherwise). Shared files are counted through `ListForViewerAsync` only. The room route always considers the room's workspace; the thread route only with `workspace=true` and only in a private room.
  - `GET /api/threads/{threadId}/download?workspace={bool}` and `GET /api/rooms/{roomId}/download?workspace={bool}` (room default true): members only; `200 application/zip`, `Content-Disposition: attachment` with a fixed name (`chat.zip`, `room.zip`), streamed with the async `ZipArchive` API straight to the response, never stored. Layout: `chats/{nn} {title}/{file title}` for each file the viewer may see; `lists/{name}.md` (room only); `workspace.zip` (one stored entry copied from `ZipAsync`) only when `ViewerMayReadAsync`. When the workspace is asked for and can't be included, the zip holds `WORKSPACE-NOT-INCLUDED.txt` with one sentence: `The workspace is too large to download here.` / `The workspace couldn't be reached.` / nothing at all when the viewer may not read it. A sandbox failure after `workspace.zip` has begun aborts the response.
  - `DownloadZip.EntryName(string folder, string title, ISet<string> used) : string`: `ArtifactTitles.Clean`, then any name that is empty or only dots becomes `file`; a repeat gets ` (2)`, ` (3)`…; at most 120 characters; the result never contains `/`, `\`, or a `..` segment.

- [ ] **Step 1: Write the failing tests** (`DownloadTests`):
  `the_download_zip_follows_no_link_and_holds_the_workspace_and_shared_files` (a room with two chats, three shared files, one list and `FakeSandbox.Zips["r-…"]`: the entries are exactly the three files under their chats with their bytes, the list as Markdown, and `workspace.zip` byte-equal to the fake's; the no-link half is Task 5's seal test, named here so the design's test maps to both);
  `the_zip_holds_only_what_the_requester_may_see` (one file shared only with another member, one behind a tag rule the requester is not on, one list written without a guest while the requester is a guest → none of the three is an entry and none of their bytes or names occurs anywhere in the zip; control: the member they were shared with gets all of them);
  `a_requester_who_may_not_read_the_workspace_gets_no_workspace_zip` (a tainted workspace whose tag rule excludes the requester; a guest → no `workspace.zip` and `FakeSandbox` saw no zip call; control: a member on the rule gets it);
  `counts_cover_only_what_the_requester_may_see` (the same fixtures: `SharedFiles` differs between the two people; `Workspace == "hidden"` for the excluded one);
  `counts_say_unknown_when_the_sandbox_cannot_answer` (`Down`, and a `Usage` with `Cut`);
  `a_workspace_over_two_gib_is_too_large_and_the_shared_files_still_download` (`Usage` 3 GiB → `"tooLarge"`; `download?workspace=false` → 200 with the files);
  `only_members_download_or_count` (a non-member admin → 404 on all four routes);
  `a_chats_download_holds_its_files_and_the_workspace_only_when_asked`;
  `zip_entry_names_cannot_leave_their_folder` (theory on `EntryName`: `../../x`, `a/b`, `..`, `…`, 300 characters, the same title twice);
  `the_counts_carry_the_backup_days` (`Meshstead:Backup:Days` 21 → 21).
  `LifecycleLeakTests`: `the_download_decides_per_viewer_against_the_org_now` (a member removed from the room after the files were shared → 404).
- [ ] **Step 2: Run** `remote-test.sh … --filter-class "*Download*"` → FAIL: 404.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the classes and `ReadPathTests` → PASS. Mutation proofs: list files with a plain query instead of `ListForViewerAsync` (in a scratch edit) → `the_zip_holds_only…` red; skip `ViewerMayReadAsync` → the workspace test red; skip the guest line in `InRoomForViewerAsync` → the list assertion red; drop the `..` check → the names theory red.
- [ ] **Step 5:** `codegen write`. **Commit** `feat(lifecycle): count what a delete loses and download it first, only what the requester may see`

---

### Task 13 [Pi]: One retention number in the deploy files, and the README

**Pattern to copy:** how `deploy/backup.sh` already reads `MESHSTEAD_BACKUP_DIR` with a default, and how `deploy/compose.yaml` passes `Meshstead__Sandbox__Token` to `core`.

**Files:** Modify `deploy/backup.sh`, `deploy/backup-workspaces.sh`, `deploy/compose.yaml`, `deploy/.env.example` (if present), `README.md`.

**Interfaces:**
- Consumes (Task 8): the core reads `Meshstead:Backup:Days` (int, default 14) and `Meshstead:Backup:OffBox` (bool).
- Produces: `MESHSTEAD_BACKUP_DAYS` (default 14).

- [ ] **Step 1:** In both scripts add `days="${MESHSTEAD_BACKUP_DAYS:-14}"` beside the other settings, refuse a value that is not a whole number from 1 to 365 (`echo` to stderr, `exit 2`), and replace each `-mtime +14` with `-mtime "+$days"`. Update the header comments ("kept 14 days" → "kept MESHSTEAD_BACKUP_DAYS days, 14 unless set").
- [ ] **Step 2:** In `compose.yaml`, under the `core` service's `environment`, add `Meshstead__Backup__Days: "${MESHSTEAD_BACKUP_DAYS:-14}"` and `Meshstead__Backup__OffBox: "${MESHSTEAD_BACKUP_OFFBOX:+true}"`. Document `MESHSTEAD_BACKUP_DAYS` in `.env.example`.
- [ ] **Step 3:** README, in the backup and restore section, add: that deleted chats and rooms leave the backups within `MESHSTEAD_BACKUP_DAYS` days and off-box copies are the operator's to remove; that **restoring a backup brings back chats and rooms deleted after it was taken**; that dead letters expire on the same number; and, under upgrading, that the sandbox service must be updated with the core (protocol 2) for download, archive and delete to reach workspaces.
- [ ] **Step 4: Verify:** `bash -n deploy/backup.sh deploy/backup-workspaces.sh` → exit 0; `MESHSTEAD_BACKUP_DAYS=abc bash deploy/backup.sh; echo $?` → `2`; `grep -c 'mtime +14' deploy/*.sh` → `0` for each; `docker compose -f deploy/compose.yaml config` with the sample `.env` shows `Meshstead__Backup__Days: "14"` (skip this one command if Docker is absent, and say so).
- [ ] **Step 5: Commit** `chore(deploy): one retention setting for backups, the dialog and dead letters; README on restores`

---

### Task 14 [Pi]: Web — types, API calls, store and hub events

**Pattern to copy:** `web/src/features/chat/api.ts` (one line per route), the `listeningChanged` handler in `web/src/features/chat/store.ts` for hub events, `web/tests/chatStore.spec.ts` for store tests, `web/src/shared/query/keys.ts` for keys.

**Files:** Modify `web/src/features/chat/types.ts`, `api.ts`, `store.ts`, `web/src/shared/query/keys.ts`; Test `web/tests/chatStore.spec.ts` (add).

**Interfaces:**
- Consumes (server): `RoomView` now has `owner: string | null`, `canManage: boolean`, `archivedAt: string | null`, `archivedBy: string | null`; `ThreadView` has `canDelete: boolean`; `LossView` and `RoomNoticeView` as in Tasks 12 and 3; hub events `threadDeleted`, `roomChanged`, `roomDeleted`, each `{ roomId, threadId }`.
- Produces (names later web tasks use):
  - Types `Room` (+ the four fields), `Thread` (+ `canDelete`), `Loss = { chats; sharedFiles; sharedBytes; workspace: 'known' | 'tooLarge' | 'unknown' | 'hidden'; workspaceFiles: number | null; workspaceBytes: number | null; backupDays; offBoxCopy }`, `RoomNotice = { at; kind; actorName; subjectName: string | null }`.
  - API: `deleteThread(threadId, clearWorkspace)`, `hideThread(threadId)`, `unhideThread(threadId)`, `listHiddenThreads(roomId)`, `threadLoss(threadId, workspace)`, `roomLoss(roomId)`, `threadDownloadUrl(threadId, workspace)`, `roomDownloadUrl(roomId, workspace)`, `createRoom(name, people, agents)`, `renameRoom`, `setRoomPeople`, `setRoomAgents`, `transferRoom(roomId, personId)`, `leaveRoom`, `archiveRoom`, `restoreRoom`, `deleteRoom`, `listRoomNotices(roomId)`.
  - Store: `activeRooms` and `archivedRooms` (computed from `rooms` by `archivedAt`); `removeThread(threadId)`; hub handlers: `threadDeleted` removes the thread from `threads` and, when it is the open one, opens the room with no thread; `roomChanged` reloads the directory (and the thread list when it is the open room); `roomDeleted` reloads the directory and, when it is the open room, navigates home.
  - Keys: `keys.lifecycle.threadLoss(id, workspace)`, `keys.lifecycle.roomLoss(id)`, `keys.lifecycle.notices(roomId)`, each under `keys.lifecycle.root()`.

- [ ] **Step 1: Write the failing tests:** `a_deleted_thread_leaves_the_list_and_closes_if_open`; `a_deleted_thread_that_is_not_open_leaves_the_open_one_alone`; `a_changed_room_reloads_the_directory`; `a_deleted_room_that_is_open_sends_you_home`; `archived_rooms_are_listed_apart`.
- [ ] **Step 2: Run** `cd web && pnpm test -- chatStore` → FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `pnpm test` and `pnpm typecheck` → exit 0.
- [ ] **Step 5: Commit** `feat(web): lifecycle types, calls and live events`

---

### Task 15 [Pi]: Web — the delete dialog, and the chat menu

**Pattern to copy:** `web/src/features/chat/components/WorkspaceUndo.vue` (a confirm that states consequences) and `web/tests/WorkspaceUndo.spec.ts`; `web/src/shared/ui/dialog` and `dropdown-menu` for the parts; `RoomsAdminPage.vue` for `useMutation` with a toast on error.

**Files:** Create `web/src/features/chat/components/DeleteDialog.vue`, `ChatMenu.vue`; Modify `ThreadList.vue`; Test `web/tests/DeleteDialog.spec.ts`, `ChatMenu.spec.ts`.

**Interfaces:**
- Consumes (Task 14): `Loss`, `threadLoss`, `threadDownloadUrl`, `deleteThread`, `hideThread`, `unhideThread`, `listHiddenThreads`, `Thread.canDelete`, `keys.lifecycle.*`, `store.removeThread`.
- Produces: `DeleteDialog` props `{ kind: 'chat' | 'room'; name: string; loss: Loss | null; downloadUrl: (workspace: boolean) => string; canClearWorkspace?: boolean; canArchive?: boolean; busy?: boolean }`, emits `confirm(clearWorkspace: boolean)`, `archive`, `cancel`, `update:clearWorkspace(boolean)`. Task 16 uses it for rooms.

**What it shows (exact copy from Global Constraints):**
- Chat: title `Delete this chat for everyone in it? It is gone now, and out of backups within {days} days.` Room: title `Delete {name} for everyone in it?` and beneath it `It is gone now, and out of backups within {days} days.` With `loss.offBoxCopy`: `Copies you keep elsewhere are yours to remove.`
- Counts. Room with `workspace === 'known'`: `This room's workspace has {n} files ({size}), and {m} files were shared in its {k} chats.` Room otherwise: `{m} files were shared in this room's {k} chats.` Chat: `{m} files were shared in this chat.` and, when the box is ticked and known, `The workspace has {n} files ({size}).` `tooLarge` adds `The workspace is too large to download here. You can download the shared files alone.` `unknown` adds `The workspace's size couldn't be read.` With `loss === null` no count line is shown.
- Always: `Files shared only with other people aren't counted or included.`
- `Also clear the workspace` (a checkbox; chat in a private room only; unticked by default).
- `Download everything`: a link (`<a :href download>`) to `downloadUrl(workspace)`, where `workspace` is false when `tooLarge`; hidden when `loss === null`.
- A text field "Type the room's name to confirm" (room only) is required unless `loss?.workspace === 'known' && loss.workspaceFiles === 0`. A chat never asks for it. Delete is disabled until it matches `name` exactly.
- Buttons: `Archive instead` (when `canArchive`), `Cancel`, `Delete`.
- `ChatMenu` (a dropdown on each row of `ThreadList`): `Hide for me` always, and `Delete this chat` as well when `thread.canDelete` (Jeff, 2026-11-13: the creator could not hide their own chat). `ThreadList` gains a `Hidden` filter that lists `listHiddenThreads(roomId)` with `Unhide` on each.

- [ ] **Step 1: Write the failing tests.** `DeleteDialog.spec.ts`: `typing_the_name_is_required_only_when_the_workspace_has_files` (room, known, 0 files → Delete enabled with no field; 214 files → disabled until the name is typed exactly; `unknown`, `hidden`, `tooLarge` and `loss === null` → the field is required); `a_chat_takes_a_plain_confirm`; `the_room_sentence_reads_as_the_design_says` (214 files, 39,845,888 bytes, 12 shared, 9 chats → `This room's workspace has 214 files (38.0 MB), and 12 files were shared in its 9 chats.`); `one_file_and_one_chat_are_singular`; `the_fixed_line_is_always_there` (for every `workspace` state and for `loss === null`); `the_backup_sentence_uses_the_servers_days` (21); `the_off_box_sentence_shows_only_when_configured`; `too_large_offers_the_shared_files_alone` (the link's href is `downloadUrl(false)`); `archive_instead_emits_archive`.
  `ChatMenu.spec.ts`: `the_starter_sees_delete_and_everyone_else_sees_hide`; `deleting_removes_the_chat_from_the_list`; `a_hidden_chat_shows_under_hidden_with_unhide`.
- [ ] **Step 2: Run** `cd web && pnpm test -- DeleteDialog ChatMenu` → FAIL.
- [ ] **Step 3: Implement.** Sizes use the same rule as the server's `FileSizes.Text` (bytes under 1,024; whole KB under 1,048,576; otherwise MB with one decimal).
- [ ] **Step 4: Run** `pnpm test` and `pnpm typecheck` → exit 0.
- [ ] **Step 5: Commit** `feat(web): delete a chat or hide it; the dialog says what goes`

---

### Task 16 [Pi]: Web — the room menu, archive, the banner, notices and deleting a room

**Pattern to copy:** `ChatMenu.vue` and `DeleteDialog.vue` from Task 15; the people checkboxes and `toggle` in `web/src/features/admin/pages/RoomsAdminPage.vue`; `web/tests/RoomsAdminPage.spec.ts`.

**Files:** Create `web/src/features/chat/components/RoomMenu.vue`, `RoomPeopleDialog.vue`, `HandOnDialog.vue`, `ArchivedBanner.vue`, `RoomNotices.vue`; Modify `RoomList.vue`, `pages/ChatPage.vue`, `Composer.vue` (disabled when archived); Test `web/tests/RoomMenu.spec.ts`.

**Interfaces:**
- Consumes (Tasks 14–15): `Room.owner/canManage/archivedAt/archivedBy`, `store.activeRooms/archivedRooms`, `renameRoom`, `setRoomPeople`, `transferRoom`, `leaveRoom`, `archiveRoom`, `restoreRoom`, `deleteRoom`, `roomLoss`, `roomDownloadUrl`, `listRoomNotices`, `keys.lifecycle.*`, `DeleteDialog`.

**What it shows:**
- `RoomMenu` in the room header (shared rooms only), each item only for someone allowed: `Rename`, `People`, `Hand this room to…`, `Archive` or `Restore`, `Delete` for `canManage`; `Leave` for every member. For the owner, `Leave` opens `HandOnDialog` first (pick a member who is not a guest; then leave). An API 409 or 400 is shown as a toast with the server's sentence.
- `Delete` opens `DeleteDialog` (`kind: 'room'`, `canArchive` unless already archived, `loss` from `roomLoss`; when that call 404s — a non-member admin — `loss` is `null`). `Archive instead` calls `archiveRoom`.
- `RoomList`: its sections list `activeRooms`; an `Archived` toggle at the bottom lists `archivedRooms`.
- `ArchivedBanner` above the conversation of an archived room: `Archived by {name} on {day} {month}. Read-only.` (for example "12 November") and a `Restore` button when `canManage`. The composer is disabled.
- `RoomNotices`: the newest notice as one plain line at the end of the open conversation, and all of them under "Activity" in the room menu. `OwnerChanged` → `{subjectName} now looks after this room`; `Archived` → `{actorName} archived this room`; `Restored` → `{actorName} restored this room`; `AdminJoined` → `{actorName} joined to look after this room`. A notice is never rendered as a message and has no author avatar.

- [ ] **Step 1: Write the failing tests** (`RoomMenu.spec.ts`): `a_member_sees_only_leave`; `the_owner_sees_every_item`; `an_owner_who_leaves_is_asked_to_hand_on_first` (no `leaveRoom` call until a person is picked; then `transferRoom` and `leaveRoom` in that order); `an_archived_room_shows_the_banner_and_restore_only_to_a_manager` (exact banner text for a fixed date and name); `archived_rooms_are_listed_under_archived_not_in_the_sidebar`; `the_composer_is_disabled_in_an_archived_room`; `archive_instead_archives_and_does_not_delete`; `a_non_member_admin_gets_no_counts_and_must_type_the_name`; `a_hand_over_notice_reads_as_the_design_says` (`{name} now looks after this room`).
- [ ] **Step 2: Run** `cd web && pnpm test -- RoomMenu` → FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `pnpm test` and `pnpm typecheck` → exit 0.
- [ ] **Step 5: Commit** `feat(web): look after a room: rename, people, hand on, archive, leave, delete`

---

### Task 17 [Pi]: Web — anyone can start a shared room; the admin page manages every room

**Pattern to copy:** the create form and `createRoom` mutation in `web/src/features/admin/pages/RoomsAdminPage.vue`; `web/tests/RoomsAdminPage.spec.ts`.

**Files:** Modify `web/src/features/admin/pages/RoomsAdminPage.vue`, `web/src/features/admin/api.ts`, `web/src/features/chat/components/RoomList.vue`; Create `web/src/features/chat/components/NewRoomDialog.vue`; Test `web/tests/RoomsAdminPage.spec.ts` (add), `web/tests/RoomMenu.spec.ts` (add).

**Interfaces:**
- Consumes: `createRoom`, `RoomMenu`, `DeleteDialog`, `Room.owner/archivedAt` (Tasks 14–16); `GET /api/admin/rooms/{roomId}/threads` → `{ id, startedAt, startedBy, messages }[]` and `deleteThread` (Task 8).
- Produces: `listAdminRoomThreads(roomId)` in the admin API.

**What it shows:**
- `RoomList` "Together" gets a `New shared room` button for anyone whose role is not `Guest`, opening `NewRoomDialog` (name, people, agents; the creator is not offered as a choice, since the server adds them).
- `RoomsAdminPage`: each room row shows its owner's name (or "No one in the room" when the owner is not in `people`) and an `Archived` badge, and carries `RoomMenu` (an admin gets every manage item). A "Chats" disclosure per room lists `listAdminRoomThreads` as "Started {date} by {name}, {n} messages" with `Delete this chat`: no title is shown, because the server sends none.

- [ ] **Step 1: Write the failing tests:** `a_member_can_start_a_shared_room_and_a_guest_sees_no_button`; `the_admin_page_names_each_rooms_owner`; `an_admin_deletes_a_chat_by_its_date_and_starter` (the row's text has no title; `deleteThread` is called with the id).
- [ ] **Step 2: Run** `cd web && pnpm test -- RoomsAdminPage RoomMenu` → FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `pnpm test`, `pnpm typecheck`, `pnpm build` → exit 0.
- [ ] **Step 5: Commit** `feat(web): members start shared rooms; admins manage any room without opening it`

---

## Design tests → tasks

| Design §8 / retention §7 | Task |
|---|---|
| `the_creator_owns_a_new_shared_room`, `only_the_owner_or_an_admin_can_change_a_room`, `the_owner_cannot_leave_without_handing_on`, `removing_the_owner_passes_ownership_to_the_longest_standing_member` | 2 |
| `an_upgraded_room_gets_an_admin_owner`, `making_the_owner_a_guest_passes_ownership_on` | 1 |
| `a_chat_can_be_deleted_by_its_starter_the_room_owner_or_an_admin_and_nobody_else` (replaces `only_the_person_who_started…`), `deleting_a_chat_in_a_shared_room_leaves_the_rooms_workspace`, `a_deleted_chat_leaves_no_event_document_or_file`, `deleting_a_chat_keeps_the_workspace_unless_asked`, `a_delete_interrupted_half_way_finishes_when_run_again`, `deleting_twice_answers_the_same_and_records_once`, `the_audit_record_holds_no_title_text_or_file_name` | 8 |
| `deleting_a_chat_stops_its_running_turn_and_drops_the_late_result` | 7 |
| `hiding_a_chat_hides_it_for_one_person_and_deletes_nothing` | 9 |
| `an_archived_room_accepts_no_post_and_runs_no_turn`, `archiving_cancels_waiting_cards_and_lets_a_running_step_finish`, `archiving_changes_no_ones_visibility`, `people_can_leave_an_archived_room_and_cannot_be_added_to_it` | 10 |
| `restoring_brings_back_the_workspace_files` | 4 (seal: `stopping_removes_the_container_and_keeps_the_files`) and 10 |
| `deleting_a_room_leaves_no_event_document_or_file_of_it`, `a_room_delete_interrupted_half_way_finishes_when_run_again`, `the_room_deletion_record_holds_no_name_title_or_text` | 11 |
| `the_download_zip_follows_no_link_and_holds_the_workspace_and_shared_files` | 5 (no link) and 12 (contents) |
| `typing_the_name_is_required_only_when_the_workspace_has_files` (web) | 15 |
