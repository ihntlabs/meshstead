# Authority and Audience, Slice 1, Admin Views: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer brief and Block 2 into every review prompt.

Revision 1, on `origin/dev` **550e7f2**.

**Goal:** An admin runs the org without reading it. The four admin views that show more than org-level totals are cut down to
them, and an admin gets one narrow table of every job in the org: owner, agent, state, runs per day and tokens, with Pause and
nothing else. The owner of a job an admin paused sees "Paused by an admin." on the job and a notice in Briefs & alerts, and can
resume it at once. The org's switch for all jobs and an admin's pause of one job each leave one audit row.

**Evidence:**
- **Sources.** The spec is `docs/superpowers/specs/2026-11-18-authority-and-audience-design.md`: §0 invariant 8, §1.3 F1, §3.1
  invariant 8, §3.7 (the admin job view), §3.10 example 1, §4.3 (the admin-route test), §4.4 (audit), §5 "Slice 1, the four
  fixes", §8 decisions 5, 6 and 12. Decisions 11 and 13 belong to slices 3 and 4 and are **not** built here.
- **Read on `origin/dev` 550e7f2.** Every path, line and symbol below was read there. The spec's citations (made on 93f8bcf) for
  this slice all still hold: `Web/Lifecycle/AdminRoomThreads.cs:13,40`, `AdminThreadDeletions.cs:14-15,28-32`,
  `Core/Skills/SkillStore.cs:455-466`, `Web/Skills/SkillViews.cs:17,67`, `Web/Chat/HubTurnNotifier.cs:25-28,53-58,90-105`,
  `Web/Admin/PutJobsPaused.cs:39-40`, `Web/Admin/AdminStandingApprovals.cs:11-20`.
- **Found while planning** (not in the spec):
  - The batch `IConversationReader.CountMessagesAsync(IReadOnlyCollection<Guid>, …)` has one caller, the admin chat list. It goes.
  - `ThreadDeletion.Messages` and `.Turns` (`Core/Rooms/ThreadDeletion.cs:22-23`) are read by nothing but the admin row. They go.
  - `SkillViews.List` takes `AuthorNames` only for the hidden rows' person names, so `ListSkillsEndpoint.LoadAsync` stops loading them.
  - The web client has no screen for the deleted-chats list or for the skills list's hidden rows (grep of `web/src`). Only
    `RoomChats.vue` shows an admin row that changes.
  - `JobIds` derives a job's trigger, Briefs chat, output and notice ids from the job's id (`Core/Jobs/JobIds.cs:13-33`). That is
    why the admin table must never carry the job id: with it, an admin could compute the ids of the owner's private messages.

**Architecture:**
- **Four views become totals.** The admin's list of a room's chats keeps id and start time (decision 12). The deleted-chats list
  becomes one number for the org's last 30 days. The skills list tells an admin one count per agent of skills in places they
  are not in. Turn activity and failure detail go to the turn's audience, not to whoever is in the room now.
- **The job table** is a new admin route that reads the org's jobs through a new `JobStore` method. That method selects only the
  figures (member accesses only, so Marten builds them in SQL), so a job's name, instruction, check, last result and digest never
  leave the database for this read. The row is named by a handle: a one-way hash of the job's random id, never the id.
- **The pause** is a second admin route. It finds the job by its handle in the caller's org, applies the one rule for a pause
  (`JobChanges.Pause`, with the admin as `PausedBy` and the fixed `PausedWhy` "Paused by an admin."), stores it version-checked,
  writes an audit row, and cascades `JobPausedByAdmin`. A handler on the `jobs` queue posts the notice into the owner's
  Briefs & alerts chat through the existing `JobFailures.Post`, under that chat's lock.
- **The audit** is one small document, `OrgAudit` (ids, a kind, a time; never a name or text), written by the switch and by the
  pause, and read by one admin route shaped as the room audit's.
- **A guard** (last task) walks every admin route's answer type and fails on a field that carries content or a per-chat count.

**Tech Stack:** .NET 10, WolverineFx 6.64.0 (Wolverine.HTTP), Marten 9.59.0, xunit.v3 + Shouldly + Alba on real Postgres;
Vue 3 + Vitest, shadcn-vue components in `web/src/shared/ui`.

## Global Constraints

- **Branches.**
  - Each task gets a worktree from a freshly fetched `origin/dev`, created once its dependencies have merged. Branch
    `feat/authority-s1-<n>`; the PR goes to `dev`. Never stack branches, never push `dev`/`main`, never merge.
  - **Order:** {1, 2, 3, 4, 5, 6} are independent and may run in parallel → 7 (needs 1 and 6) → 8 (needs 2, 3, 6 and 7).
  - Every task ships alone: each leaves the app working and no admin view wider than before.
- **Tests first, with named mutation proofs.**
  - Watch each test fail for the stated reason before writing the code.
  - Break each guarded line. Its named test must go red while its control stays green. Restore the line, and list each break,
    its red test and its green control in the PR.
  - **A test that cannot fail on the bug it is named for is a finding, not a nit.**
  - Every row in this slice guards invariant 8 (others' privacy), so every row gets a full proof. The web rows get sampled ones.
- **Commands** (foreground only; never start a second copy of a run that is still going). `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh`.
  - Core, one class: `$R <wt> tests/Meshstead.Core.Tests --filter-class "*X*"`.
  - Web, one class: `$R <wt> tests/Meshstead.Web.Tests --filter-class "*X*"`. Then the full Web suite before every commit:
    `$R <wt> tests/Meshstead.Web.Tests`.
  - Web app: `cd <wt>/web && pnpm test && pnpm typecheck` (Tasks 2, 6, 7).
  - **Codegen,** after any task that adds or changes an endpoint or a handler (all but Task 8), on a scratch copy so the
    worktree never holds generated code:
    `S=$(mktemp -d)/cg-<n>; rsync -a --delete --exclude bin --exclude obj --exclude node_modules --exclude .git <wt>/ $S/ && cd $S/src/Meshstead.Web && dotnet run -- codegen write && dotnet run -- codegen test`.
    Both must exit 0. Paste both exit codes in the PR. (`describe-routing` cannot be used: WolverineFx 6.64 refuses it once a
    recurring schedule is registered; Task 7 checks routing on the live runtime instead.)
- **Wolverine idiom first.** Every shape names its skill and section. A departure carries `// Idiom deviation: <why>` at the code
  and in the report.
  - One endpoint per file (`LayoutTests`), each taking `[NotBody] Person caller` from the caller middleware.
  - Refusals: `Refusals` `ProblemDetails` from `LoadAsync` or `Validate` (skill wolverine-http-return-types, decision table row 1).
  - Successes: the resource, or `[EmptyResponse]` with side effects returned (`IStorageAction<T>`, `OutgoingMessages`).
  - **No `IResult`.** A diff that touches `ReturnTypeTests`' allowlist is a review finding.
  - **No `[Entity]` on `Job`** (`ReadPathTests.DeclarativelyGuarded`). Every read of a job goes through `JobStore`.
- **Messages.** The one new message is `[MessageIdentity("meshstead.job.paused-by-admin.v1")]`, an `IJobMessage` (so it is
  audited as `job.id` and routed to `jobs` by `Program.cs:345-351`), and is pinned in `MessageNameTests`.
- **Stored shapes.** One new document (`OrgAudit`), one new index (`Job.OrgId`), and two fields removed from `ThreadDeletion`
  (Task 3, argued there). Enum members are only ever appended. No personal names in code, tests or comments; new tests use the
  existing fixtures (`FamilyAsync`, `SkillWorldAsync`, `SetupOrgAsync`) and add no new names.
- **Product copy.** Neutral words (org, room, person, team, admin, owner), never "household", no first person, plain sentences.
  Every new sentence is listed under "Copy" below; a task may not invent another without adding it there.
- **Review.** Every task gets an Opus review with an **Idiom verdict** in the PR template. Tasks 3, 5, 6 and 7 also get a T3 deep
  review that re-runs every mutation (Task 3 removes stored fields; 5, 6 and 7 are privacy rows; 7 adds a handler that writes under a
  chat's lock). Green CI is not review.
- **Who implements.** As marked. Pi is not used: every row needs full mutation proofs run on APPSVR2, which a reviewer re-runs.

**Shared files** (merge in task order):
- **`src/Meshstead.Web/Program.cs`:** Task 1 adds `opts.Schema.For<OrgAudit>().Index(a => a.OrgId);` beside `RoomAudit` (`:185`).
  Task 6 adds `.Index(j => j.OrgId)` to the `Job` line (`:239`).
- **`tests/Meshstead.Web.Tests/Api/WireSurfaceTests.cs`** (`Routes`, count pinned at `:130`, 83 today): Task 1 adds
  `GET /api/admin/org-audit` (84), Task 6 `GET /api/admin/jobs` (85), Task 7 `POST /api/admin/jobs/{handle}/pause` (86).
- **`tests/Meshstead.Web.Tests/Architecture/EndpointAuthorizationTests.cs`** (`Audiences`): the same three routes, each
  `Audience.AdminPolicy`. The two changed routes keep their rows (`:67`, `:71`).
- **`tests/Meshstead.Web.Tests/Architecture/CallerMiddlewareTests.cs`** (`Converted`, `:222`): the same three routes.
- **`tests/Meshstead.Web.Tests/Api/MessageNameTests.cs`:** Task 7 adds one row.
- **`tests/Meshstead.Web.Tests/Api/IndexUsageTests.cs`:** Task 6 adds one row.
- **`web/src/features/admin/api.ts`:** Task 2 changes `AdminThreadRow` (`:51`); Task 6 adds the job list; Task 7 adds the pause.
- **`web/src/features/admin/pages/UsagePage.vue`:** Task 6 adds the Jobs card; Task 7 adds its Pause button.

## Binding points (each binds every task it names)

- **Tasks 6, 7:** the job's id never reaches an admin: not in a row, a body, a header, a log line or an audit row. The handle is
  `JobIds.AdminHandle(job.Id)`, and nothing maps a handle back except `JobStore.ByAdminHandleAsync`, which searches the caller's
  org only.
- **Tasks 6, 7:** the admin table's read never loads `Name`, `Instruction`, `Check`, `Last`, `Digest`, `PausedWhy` or `Run`. The
  pause loads the whole job in the server (it must store it version-checked), but answers only 204, 404 or 409.
- **Task 7:** a pause goes through `JobChanges.Pause` and nothing else, so the owner's resume (`JobChanges.Resume`, `:109-122`)
  clears it exactly as it clears an owner's pause. **An owner can resume an admin's pause at once.** This is decision 5 and spec §3.7,
  accepted: an admin's pause does not hold against an unwilling owner; the org's switch does (`PutJobsPaused.cs:39-40`).
- **Task 7:** a pause never clears `Run` (as `JobChanges.Pause` already does not, `:95-103`): a run under way finishes. The switch is
  the hard stop, and the Usage page says so.
- **Task 7:** the owner's notice is posted only by `JobFailures.Post` (`Agent/Jobs/JobFailures.cs:337-372`), which posts only into the
  owner's private room with the job's agent, and only when the room is one the job may post in (`JobRuns.WhyPause`).
- **Task 5:** a turn-scoped hub send reaches a connection only when its person is in the room now **and** in the turn's audience
  (`TurnContext.Audience`, `Abstractions/TurnContext.cs:16`), as `Delta` already does (`HubTurnNotifier.cs:43`).
- **All tasks:** an admin route answers no title, text, file name or schedule, and no count per chat, per room or per private room
  (spec §3.1 invariant 8). Task 8 makes this a test.

---

### Task 1 [Sonnet]: One audit for an admin's job acts, starting with the switch

Why first: the switch has no audit trail today (`PutJobsPaused.cs:41-45` stores the org and nothing else), and Task 7's pause needs
the same record. Shippable alone: it adds a record and a read route, and changes no answer.

**Files:**
- Create: `src/Meshstead.Core/Orgs/OrgAudit.cs` (namespace `Meshstead.Orgs`).
- Create: `src/Meshstead.Web/Admin/AdminOrgAudit.cs`.
- Modify: `src/Meshstead.Web/Admin/PutJobsPaused.cs`; `src/Meshstead.Web/Program.cs` (`:185`).
- Test: Web `Api/AdminOrgAuditTests.cs` (new); `WireSurfaceTests`, `EndpointAuthorizationTests`, `CallerMiddlewareTests` (one row each).

**Interfaces:**
- **`enum OrgAuditKind { JobsPaused, JobsResumed, JobPaused }`**, stored as a number; members only appended.
- **`sealed class OrgAudit { Guid Id; Guid OrgId; OrgAuditKind Kind; Guid Actor; Guid? Subject; Guid? Handle; DateTimeOffset At; }`.**
  Its doc says: ids only, never a name, a title or text; `Subject` is whose thing it was done to (a job's owner); `Handle` is the
  job's admin handle (Task 6), never its id. Kept after a person leaves. A static `OrgAudit.Of(orgId, kind, actor, at, subject = null,
  handle = null)` builds one with `Guid.NewGuid()` as its id, as `RoomRecords.For` does (`Core/Rooms/RoomRecords.cs:47-51`).
- **`PutJobsPausedEndpoint.Put(JobsSwitch setting, [NotBody] Organization org, [NotBody] Person caller, TimeProvider clock)
  → (Store<Organization>, IStorageAction<OrgAudit>)`**, still `[EmptyResponse]`, still 204. When the value changes it returns
  `Storage.Insert(OrgAudit.Of(org.Id, paused ? JobsPaused : JobsResumed, caller.Id, now))`; when it is set to what it already is,
  `Storage.Nothing<OrgAudit>()`. `Validate` is unchanged.
- **`GET /api/admin/org-audit`** (`AdminOrgAuditEndpoint.Get([NotBody] Person caller, IQuerySession, CancellationToken)`):
  `[Authorize(Policy = Policies.Admin)]`, the caller's org's rows, newest first, at most 200, as
  `OrgAuditRow(Guid Id, OrgAuditKind Kind, Guid Actor, Guid? Subject, Guid? Handle, DateTimeOffset At)`: the wire's own copy, so a field
  added to the document reaches no client until it is added here (as `RoomAuditRow`, `Web/Admin/AdminRoomAudit.cs:14-17`). No web screen,
  as the room audit has none.

- [ ] **Step 1: Failing tests** in `AdminOrgAuditTests`:
  - `turning_jobs_off_for_everyone_and_on_again_leaves_two_audit_rows_with_who_and_when`: two PUTs under `TestClock`; rows newest first,
    kinds `JobsResumed` then `JobsPaused`, actor the admin, `At` the clock's time, `Subject` and `Handle` null.
  - `setting_the_switch_to_what_it_already_is_leaves_no_row` (control for the change check).
  - `the_org_audit_is_the_callers_org_alone_and_keeps_its_json`: a row of another org is left out; each row has exactly the properties
    `["id","kind","actor","subject","handle","at"]` in that order; `kind` is written as its name (`"JobsPaused"`), a time as ISO 8601
    with its offset (as `AdminRoomListsTests.the_audit_list_keeps_its_json`, `:209-244`).
- [ ] **Step 2: Run** `*AdminOrgAudit*`, `*WireSurface*`, `*EndpointAuthorization*`, `*CallerMiddleware*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:** return `Storage.Nothing`
  always → `turning_jobs_off…` red; insert on every PUT → `…what_it_already_is…` red; drop the `OrgId` filter → `…callers_org_alone…`
  red; drop the policy → `EndpointAuthorizationTests.the_middleware_refuses_as_the_table_says` red.
- [ ] **Step 5: Commit** `feat(admin): the jobs switch leaves an audit row; admins can read the org's audit`. Deploy note: one new table
  (`mt_doc_orgaudit`).

**Shapes:** wolverine-handlers-declarative-persistence ("`IStorageAction<T>` return types": `Storage.Insert`, `Storage.Nothing`;
"Combining storage actions with other return types"); wolverine-http-return-types (decision table, "A fixed success with no body");
wolverine-http-fundamentals ("Preferred file layout").

**Delete:** nothing.

---

### Task 2 [Sonnet]: An admin's list of a room's chats: id and start time only

Decision 12. Kept as a list, not a total, because the route exists so an admin can pick a chat to delete without reading it.

**Files:**
- Modify: `src/Meshstead.Web/Lifecycle/AdminRoomThreads.cs`; `src/Meshstead.Core/Rooms/IConversationReader.cs` (`:43-47`);
  `src/Meshstead.Core/Rooms/MartenConversationReader.cs` (`:21-35`); `web/src/features/admin/api.ts` (`:51`);
  `web/src/features/admin/components/RoomChats.vue`; `web/src/features/admin/pages/RoomsAdminPage.vue` (`:153`).
- Test: Web `Api/AdminRoomListsTests.cs`, `Leak/ReaderPrefilterTests.cs`, `DatabaseBlips.cs` (`:80-81`); `web/tests/RoomsAdminPage.spec.ts` (`:228-268`).

**Behaviour:** `GET /api/admin/rooms/{roomId}/threads` answers `AdminThreadRow(Guid Id, DateTimeOffset StartedAt)` per open chat,
newest first. No starter, no message count. The gate and its answers are unchanged (`LoadAsync`, `:24-25`). The web line reads
"Started {date}, {time}" (the date as now, plus the time in the viewer's zone, so two chats of one day can be told apart).

**Interfaces:**
- `AdminRoomThreadsEndpoint.Get([NotBody] Room room, IQuerySession session, CancellationToken ct) → IReadOnlyList<AdminThreadRow>`:
  one query (`Where(t => t.RoomId == room.Id && t.ClosedAt == null).OrderByDescending(t => t.StartedAt)`), then the two fields. No
  `IConversationReader`, no `ThreadStarter.OfAsync`.
- `RoomChats.vue` loses its `people` prop and the starter lookup; its doc comment says "when each started", no "who" or "how many".

- [ ] **Step 1: Failing tests:**
  - `an_admin_lists_a_rooms_chats_by_id_and_start_time_only` (replaces `an_admin_lists_a_rooms_chats_without_titles`, `:36-64`):
    each row has exactly `["id","startedAt"]`; the body holds no title marker and **not the starter's id** (`org.Starter.ToString()`); the
    member 403 and the private-room 404 controls stay.
  - `the_admin_chat_list_holds_only_this_rooms_open_chats_newest_first` (`:66-90`) is unchanged (control).
  - Web: the `RoomsAdminPage.spec.ts` line test expects `Started 12 November 2026, <time>` for both chats, and that no starter's
    name and no "message" appears in the list.
- [ ] **Step 2: Run** `*AdminRoomLists*`, `*LifecycleCaller*`; `pnpm test` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*ReaderPrefilter*`, `*GateLoader*`, the full Web suite, `pnpm test && pnpm typecheck` → PASS. Codegen →
  both exit 0. **Mutation proofs:** put `StartedBy` back on the row → `…start_time_only` red (its exact keys and the starter-id check);
  put `Messages` back → the same test red; web: the line shows the starter → its spec row red.
- [ ] **Step 5: Commit** `fix(admin): an admin's list of a room's chats shows when each started, nothing more`

**Shapes:** none new.

**Delete:**
- The batch `CountMessagesAsync(IReadOnlyCollection<Guid>, CancellationToken)` from `IConversationReader` and `MartenConversationReader`,
  its forward in `DatabaseBlips.cs:80-81`, and its three tests (`ReaderPrefilterTests.counting_many_threads_messages_is_one_query`,
  `counting_the_messages_of_no_threads_asks_the_database_nothing`, `a_thread_named_twice_is_counted_once`). The single-thread overload
  stays until Task 3.
- `AdminThreadRow.StartedBy` and `.Messages`; the per-chat starter read; `RoomChats.vue`'s `people` prop and its `starter` helper.

---

### Task 3 [Sonnet]: Deleted chats: one org total

**Files:**
- Modify: `src/Meshstead.Web/Lifecycle/AdminThreadDeletions.cs`; `src/Meshstead.Core/Rooms/ThreadDeletion.cs` (`:22-23`);
  `src/Meshstead.Web/Lifecycle/ThreadDeletions.cs`; `src/Meshstead.Web/Lifecycle/DeleteThreadEndpoint.cs` (`:94`, `:119`);
  `src/Meshstead.Web/Lifecycle/DeleteRoomHandler.cs` (`:54`, `:61`, `:69`, `:111`, `:121`); `src/Meshstead.Core/Rooms/IConversationReader.cs`,
  `MartenConversationReader.cs` (`:18-19`).
- Test: Web `Api/AdminRoomListsTests.cs` (`:153-207`), `Api/LifecycleCallerTests.cs` (`:143-160`), `Api/ChatDeleteTests.cs` (`:700-725`),
  `DatabaseBlips.cs` (`:78`).

**Behaviour:** `GET /api/admin/thread-deletions` answers one object, `ThreadDeletionTotal(int Days, int Chats)`: how many chats were
deleted in the caller's org in the last 30 days (`Days` is always 30). No rows, no room, no person, no flags, no counts.

**Interfaces:**
- `public const int Days = 30;` on the endpoint. `Get([NotBody] Person caller, IQuerySession session, TimeProvider clock, CancellationToken ct)
  → ThreadDeletionTotal`, one `CountAsync(d => d.OrgId == caller.OrgId && d.RequestedAt >= now.AddDays(-Days))` on the existing `OrgId`
  index (`Program.cs:194`).
- **`ThreadDeletion` loses `Messages` and `Turns`.** After this task nothing reads them; they are counts about a chat that may be in a
  private room, which no admin may see (invariant 8), and keeping them invites a later route to show them again. Rows stored before
  this task keep the two keys in their JSON; Marten's default System.Text.Json serializer ignores members it does not know (no
  serializer option in `Program.cs` changes that), and the existing deletion tests load such records.
- `ThreadDeletions.NewAsync` becomes `ThreadDeletions.New(Guid threadId, Guid orgId, Guid roomId, Guid by, DateTimeOffset at, bool clearWorkspace)`,
  pure: no session, no reader, no two count queries per deleted chat. Its two callers drop the `IConversationReader` parameter only if
  nothing else in them uses it (grep shows nothing else does in either file).
- `IConversationReader.CountMessagesAsync(Guid, CancellationToken)` then has no caller and goes, with its forward in `DatabaseBlips.cs:78`.

- [ ] **Step 1: Failing tests:**
  - `the_deleted_chats_answer_is_one_total_for_the_last_30_days` (replaces `the_deletion_list_keeps_its_json`): records in the caller's
    org at 1 day and 29 days old (one of them a private room's chat), one 31 days old, one of another org; the answer is exactly
    `{"days":30,"chats":2}` (its property names and order pinned), and the body holds no room id and no person id of any record.
  - `the_deleted_chats_total_is_the_signed_in_admins_org_alone` (replaces `the_deleted_chats_list_is_the_signed_in_admins_org_alone`).
  - `ChatDeleteTests.the_audit_record_holds_no_title_text_or_file_name`: drop the two count assertions (`:714-716`); the stored JSON holds
    neither count's key; the admin's total counts the chat; the member's 403 stays.
- [ ] **Step 2: Run** `*AdminRoomLists*`, `*LifecycleCaller*`, `*ChatDelete*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*RoomDelete*`, `*ThreadClose*`, `*GateLoader*` and the full Web suite → PASS. Codegen → both exit 0.
  **Mutation proofs:** drop the org filter → `…last_30_days` red (3) and `…admins_org_alone` red; drop the time filter → `…last_30_days`
  red (3); answer the rows → its exact-JSON check red; keep writing `Messages` on the record → the `ChatDeleteTests` key check red.
- [ ] **Step 5: Commit** `fix(admin): deleted chats are one org total; the deletion record keeps no counts`

**Shapes:** wolverine-http-return-types (decision table, "Data: the record itself").

**Delete:** `ThreadDeletionRow` and `ThreadDeletionRow.Of`; `ThreadDeletion.Messages`, `.Turns`; the two count queries in
`ThreadDeletions`; the last `CountMessagesAsync` overload and its forward.

---

### Task 4 [Sonnet]: Skills in places the admin is not in: one total per agent

**Files:**
- Modify: `src/Meshstead.Core/Skills/SkillReads.cs` (`:12-19`); `src/Meshstead.Core/Skills/SkillStore.cs` (`:442-470`, `:696-699`);
  `src/Meshstead.Web/Skills/SkillViews.cs` (`:16-23`, `:65-68`); `src/Meshstead.Web/Skills/ListSkills.cs`.
- Test: Web `Api/SkillPagesTests.cs` (`:113`, `:133-182`, and `an_admin_is_counted_what_a_tag_rule_hides_in_a_room_they_are_in`).

**Behaviour:** `GET /api/agents/{agentId}/skills` answers, for an admin, `hiddenCount`: how many live skills of this agent sit in
rooms of the org that the admin may not see (the same set as today: room-reach skills the admin cannot see, rooms being deleted left
out). No room, no person's name, no last-change time. A member's `hiddenCount` is always 0. The `skills` and `bundled` parts are unchanged.

**Interfaces:**
- `SkillListing(IReadOnlyList<ListedSkill> Skills, int HiddenCount, IReadOnlyList<BundledSkill> Bundled)`.
- In `ListForViewerAsync`, `HiddenCount = hidden.Count(s => rooms.ContainsKey(RoomReach(s)!.Value))` (the room lookup still leaves out
  a room being deleted). The doc comment drops "and whose (Ruling 6)" and says "how many, never where or whose".
- `SkillsView(IReadOnlyList<SkillRow> Skills, int HiddenCount, IReadOnlyList<BundledRow> Bundled)`; `SkillViews.List(SkillListing, Person)`.
- `ListSkillsEndpoint.LoadAsync → (ProblemDetails, SkillListing?)` and `Get([NotBody] SkillListing, [NotBody] Person)`: no `AuthorNames` load.

- [ ] **Step 1: Failing tests:**
  - `an_admin_outside_a_room_is_told_one_total_and_nothing_per_room` (replaces `an_admin_outside_a_room_gets_a_count_and_no_name`, same
    seed): `hiddenCount` is 3 (two in the members' room, one in member B's private room; the room being deleted is not counted); the body
    holds none of the markers, not "Members' room", not "Member B", **not the id of either room**, and has no `hidden` or `lastChangeAt`
    key. Control: the admin who is in the room is told 1; a member is told 0.
  - The tag-rule test is restated as a total. `…a_member_sees…` (`:113`) reads `hiddenCount` 0.
- [ ] **Step 2: Run** `*SkillPages*`, `*SkillLeak*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Skill*` and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:** answer per-room
  rows again (any shape that carries a room id) → `…one_total…` red; count a room being deleted → `…one_total…` red (4); give a member the
  admin's count → the member control red; count only rooms the admin is in → the "admin in the room is told 1" control red.
- [ ] **Step 5: Commit** `fix(skills): an admin is told how many skills are in places they are not in, never where or whose`

**Shapes:** none new; the loader keeps its A-frame shape (wolverine-handlers-a-frame-architecture, "Compound handler for HTTP endpoints").

**Delete:** `HiddenSkills`, `HiddenSkillsRow`, `SkillStore.Counted`; the `AuthorNames` load in `ListSkillsEndpoint`; skills §7's
"admins see all skills" is already superseded by the spec (§6, "Deleted from other designs").

---

### Task 5 [Opus]: Turn activity and failure detail go to the turn's audience

**Files:**
- Modify: `src/Meshstead.Web/Chat/HubTurnNotifier.cs` (`:13-28`, `:48-58`, `:86-105`).
- Test: Web `Api/HubTests.cs` (new tests beside `turn_failure_detail_reaches_admins_only`, `:193-210`).

**Behaviour:** `turnStarted`, `turnReset`, `toolStarted`, `toolFinished`, `turnCompleted` and both `turnFailed` sends reach a connection
only when its person is in the room now **and** in the turn's audience. Someone added to the room while a turn runs (an admin
included) sees nothing of that turn: no bubble, no tool activity, no failure text, no provider error. They see the next turn as anyone
does. `Delta` already works this way (`:42-43`); `TurnPart`, `MessagePosted` and the approval sends keep their own per-item checks.

**Interfaces:** `SendAsync`'s `canSee` becomes `ctx.Audience.Contains` for the five plain sends; `TurnFailed`'s two arms become
`p => ctx.Audience.Contains(p) && !admins.Contains(p)` and `p => ctx.Audience.Contains(p) && admins.Contains(p)`. The class doc says
turn-scoped sends go to the turn's audience who are still in the room.

- [ ] **Step 1: Failing tests** in `HubTests` (the family fixture; an extra admin from `AddPersonAsync(…, OrgRole.Admin)`; the
  model held with `FakeChatClient.HoldCall(1, reached, release)`; the person added with `f.SetRoomPeopleAsync`, `FileFetchTestData.cs:99`;
  "got nothing" checked after a fence, as `EngagedWorkTests` does with `FencedAsync` and `HubFor`, `:75-90`):
  - `an_admin_added_while_a_turn_runs_gets_no_failure_detail`: the turn starts, the admin is added and joins the chat, the held call
    then throws. The admin gets no `turnFailed`; the room's admin who was in the audience gets it with `detail` (control).
  - `a_person_added_while_a_turn_runs_sees_none_of_its_tool_activity`: the held call returns a tool call (scripted as `ToolTurnTests`
    script one). The added person gets no `toolStarted`, `toolFinished` or `turnCompleted` for that turn; a member in the audience gets all three.
  - `a_person_added_before_a_turn_sees_it_as_anyone_does` (control against "never send to someone who joined"): the next turn, started
    after the join, reaches the added admin with `turnStarted` and, when it fails, `turnFailed` with `detail`.
  - `turn_failure_detail_reaches_admins_only` (`:194`) stays green unchanged.
- [ ] **Step 2: Run** `*Hub*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** `*Hub*`, `*EngagedWork*`, `*OptionalTurn*`, `*ProviderKey*`, `*ToolTurn*`, `*Listening*` and the full Web suite → PASS.
  Codegen → both exit 0. **Mutation proofs:** drop the audience from `TurnFailed`'s admin arm → `…no_failure_detail` red; drop it from
  `ToolStarted` → `…none_of_its_tool_activity` red; drop it from `TurnCompleted` → the same test red; filter by "in the room when the
  turn was queued" instead of the audience (any rule that also refuses the next turn) → `…before_a_turn…` red.
- [ ] **Step 5: Commit** `fix(hub): a turn's activity and its failure detail go to the people it was speaking to`

**Shapes:** none (SignalR, not Wolverine).

**Delete:** nothing.

---

### Task 6 [Opus]: The admin's job table, read only

**Files:**
- Modify: `src/Meshstead.Core/Jobs/JobIds.cs` (`AdminHandle`); `src/Meshstead.Core/Jobs/JobTimes.cs` (`RunsPerDay`);
  `src/Meshstead.Core/Jobs/JobStore.cs` (`JobFigures`, `FiguresAsync`, `FiguresQuery`); `src/Meshstead.Agent/Jobs/JobRuns.cs` (`:398-402`,
  a `Today(string timeZone, DateTimeOffset now)` overload the existing one calls); `src/Meshstead.Web/Program.cs` (`:239`).
- Create: `src/Meshstead.Web/Admin/AdminJobs.cs` (the endpoint); `src/Meshstead.Web/Admin/AdminJobView.cs` (the rows, pure).
- Modify (web): `web/src/features/admin/api.ts`; `web/src/shared/query/keys.ts` (`jobs.admin()`, under `jobs.root()` so the switch's
  invalidation at `UsagePage.vue:29` refreshes it); `web/src/features/admin/pages/UsagePage.vue`.
- Test: Core `Jobs/JobTimesTests` (rows); Web `Api/AdminJobTests.cs` (new), `Api/IndexUsageTests.cs`, the three route tables;
  `web/tests/UsagePage.spec.ts`.

**Behaviour:** `GET /api/admin/jobs` lists every job in the caller's org: whose it is, its agent, `on`/`paused`/`done`, runs per day,
tokens today, and whether it can be paused. Most tokens today first, then most runs per day, then by handle. Nothing else: no name,
schedule, instruction, check, output, last result, reason, next run, chat or job id. The Usage page shows it as a "Jobs" card under
the switch, read only until Task 7.

**Interfaces:**
- **`JobIds.AdminHandle(Guid jobId) → Guid`** = `Derive($"job-admin-handle:{jobId:N}")`. A job's id is random (`Guid.NewGuid()`,
  `Tools/Jobs/JobManageTool.cs:237`) and never shown to an admin, so the handle is random to them and cannot be turned back into the
  id. It is stable, so a row keeps its key, and nothing is stored (see "Decided" 1).
- **`JobTimes.RunsPerDay(JobSchedule schedule, string timeZone, DateTimeOffset now) → double`**: the runs `Next` gives in the seven days
  after `now`, divided by seven, rounded to one decimal place. A five-minute job is 288, daily 1, weekly 0.1; a one-shot is 0.1 when its
  time is within the week, else 0. A week, not a day, so a weekly job's day is not shown (see "Decided" 2). Bounded: at the five-minute
  floor (`JobLimits.Floor`) the count stops at 2,016.
- **`JobStore`:**
  - `sealed class JobFigures { Guid Id; Guid Owner; string Agent; JobState State; JobSchedule Schedule; string TimeZone; long TokensToday; DateOnly? TokensDay; }`
    (init-only properties).
  - `internal static IQueryable<JobFigures> FiguresQuery(IQuerySession session, Guid org)` =
    `session.Query<Job>().Where(j => j.OrgId == org).Select(j => new JobFigures { Id = j.Id, Owner = j.Owner, … })`: **member accesses
    only**. Anything else in the projection (a method call, a conditional, arithmetic) makes Marten deserialise each whole job and run the
    lambda in the process (skill critterstack-troubleshooting-linq, the Marten line under "Select"), which would read the name and the
    instruction into memory. The test below pins the SQL.
  - `FiguresAsync(IQuerySession, Guid org, CancellationToken) → Task<IReadOnlyList<JobFigures>>`.
  - The doc of `JobStore` (`:5-9`) adds: an admin's read of the org's jobs is figures only; nothing that says what a job does.
- **`Program.cs:239`:** `.Index(j => j.OrgId)` beside the two indexes there. Deploy note: one new index on `mt_doc_job`.
- **The route** (`AdminJobsEndpoint`, `[Authorize(Policy = Policies.Admin)]`, `[WolverineGet("/api/admin/jobs")]`):
  - `LoadAsync([NotBody] Person caller, IQuerySession, CancellationToken) → (IReadOnlyList<JobFigures>, IReadOnlyDictionary<Guid, string>)`:
    the figures, then the owners' names in one `LoadManyAsync<Person>` (as `AdminStandingApprovals.cs:37-39`), "Someone" for a person who is gone.
  - `Get([NotBody] IReadOnlyList<JobFigures>, [NotBody] IReadOnlyDictionary<Guid, string>, TimeProvider clock) → IReadOnlyList<AdminJobRow>`:
    pure, through `AdminJobView.Rows(figures, names, now)`.
  - `AdminJobRow(Guid Handle, Guid Owner, string OwnerName, string Agent, string State, double RunsPerDay, long TokensToday, bool CanPause)`.
    `Agent` is the agent's id (the page shows its name, as the Jobs page does, `jobsApi.ts:20-21`). `TokensToday` is the job's count only
    when `TokensDay == JobRuns.Today(timeZone, now)`, else 0 (as `JobRowView.cs:38`). `CanPause` is `State == On`. `RunsPerDay` is 0 for a
    `Done` job.
- **The page:** a `Card` (`@/shared/ui/card`) titled "Jobs" after the switch's card, with the description in "Copy", a table in the
  Usage table's own markup (`UsagePage.vue:76-108`: the scrolling region, `tabular-nums`, header row on `bg-muted/60`), columns Owner,
  Agent, State (a `Badge`, as `JobCard.vue:80`), Runs a day, Tokens today. A `Skeleton` while loading, an `Empty` when there are no jobs,
  and a `role="alert"` line with Try again when the read fails (as the switch's, `:47-50`). Agent names come from `listAgents`.

- [ ] **Step 1: Failing tests:**
  - Core `JobTimesTests`: `runs_per_day_is_a_weeks_runs_over_seven`, rows `*/5 * * * *` → 288, `0 8 * * *` → 1, `0 8 * * 1` → 0.1, a once
    in three days → 0.1, a once in ten days → 0, a spent once → 0; a row in `America/New_York` across the November clock change → 1.
  - Web `AdminJobTests`:
    - `the_admin_job_list_holds_owner_agent_state_runs_and_tokens_and_nothing_else`: a five-minute job and a done one-shot; each row has
      exactly `["handle","owner","ownerName","agent","state","runsPerDay","tokensToday","canPause"]`; values 288 / 1,200 tokens / on /
      can pause, and 0 / done / cannot.
    - `the_admin_job_list_never_holds_what_a_job_is_or_when_it_runs`: markers in the job's name, instruction, check URL and script,
      `PausedWhy` and `Last.Error`; none is in the body, and neither is the job's id, its cron expression or its zone.
    - `the_admin_job_read_selects_only_the_figures`: `JobStore.FiguresQuery(q, org).ToCommand().CommandText` builds its row with
      `jsonb_build_object` and names none of `Name`, `Instruction`, `Check`, `Last`, `Digest`, `PausedWhy`, `Run`; and does not select the
      document whole (the shape `IndexUsageTests.cs:48` already reads a command from).
    - `tokens_from_another_day_read_as_none` (`TokensDay` yesterday in the job's zone → 0).
    - `the_admin_job_list_is_the_callers_org_alone`.
    - `the_handle_is_not_the_job_id_and_is_the_same_on_every_read`.
    - `the_list_is_ordered_by_tokens_then_runs`.
  - `IndexUsageTests.the_admin_job_figures_query_uses_the_org_index`.
  - Web app (`UsagePage.spec.ts`): `the jobs card lists owner, agent, state, runs a day and tokens today`; `it has no column for what a job is`;
    `it says so when there are no jobs`.
- [ ] **Step 2: Run** Core `*JobTimes*`; Web `*AdminJob*`, `*IndexUsage*`, `*WireSurface*`, `*EndpointAuthorization*`, `*CallerMiddleware*`,
  `*ReadPath*`, `*Layout*`, `*ReturnType*`; `pnpm test` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Job*`, the full Core and Web suites, `pnpm test && pnpm typecheck` → PASS. Codegen → both exit 0. Take
  Playwright screenshots of the Usage page at 360 px and 1280 px, light and dark, for the PR. **Mutation proofs:** read whole jobs and map
  in memory (`ToListAsync()` then `Select`) → `…selects_only_the_figures` red; a non-member projection (`State.ToString()` inside the
  `Select`) → the same test red; add `Name` to the row → `…nothing_else` and `…never_holds…` red; drop the org filter → `…callers_org_alone`
  red; handle = job id → `…not_the_job_id…` red and `…never_holds…` red; count one day, not seven → the weekly row red; drop the day check
  on tokens → `tokens_from_another_day…` red; drop the policy → `EndpointAuthorizationTests` red.
- [ ] **Step 5: Commit** `feat(admin): a table of every job in the org: owner, agent, state, runs a day, tokens; nothing it says`

**Shapes:** wolverine-handlers-a-frame-architecture ("Compound handler for HTTP endpoints"; "Passing loaded values through the pipeline");
wolverine-handlers-pure-functions (`AdminJobView.Rows`); marten-advanced-indexes-and-query-optimization (the index; "`Select()` projections —
fetch only needed fields"); critterstack-troubleshooting-linq (server-side projection). `// Idiom deviation:` at `LoadAsync`: the jobs are
read through `JobStore`, never `[Entity]`/`[All]` (`ReadPathTests`, as `JobGate.cs:30-32` explains).

**Delete:** nothing.

---

### Task 7 [Opus]: An admin pauses a job; its owner is told and can resume at once

**Files:**
- Modify: `src/Meshstead.Core/Jobs/JobChanges.cs` (a constant); `src/Meshstead.Core/Jobs/JobStore.cs` (`ByAdminHandleAsync`);
  `src/Meshstead.Core/Jobs/JobIds.cs` (`AdminPauseNoticeId`); `src/Meshstead.Agent/Jobs/JobMessages.cs`.
- Create: `src/Meshstead.Agent/Jobs/JobPausedByAdminHandler.cs`; `src/Meshstead.Web/Admin/AdminPauseJob.cs`.
- Modify (web): `web/src/features/admin/api.ts`; `web/src/features/admin/pages/UsagePage.vue`.
- Test: Web `Api/AdminJobTests.cs`, `Api/JobEndpointTests.cs`, `Api/JobRunTests.cs` (`the_job_messages_run_on_the_jobs_queue`, `:1265`),
  `Api/MessageNameTests.cs`, the three route tables; `web/tests/UsagePage.spec.ts`, `web/tests/JobsPage.spec.ts`.

**Behaviour:**
- `POST /api/admin/jobs/{handle}/pause` pauses that job: 204 with no body. A handle that names no job in the caller's org is the fixed
  404, byte for byte the same as a job of another org or a job id sent as a handle. A job that is not on is a 409 with
  "The job isn't on." (the existing sentence, `JobChanges.cs:97`), which says no more than the state the admin already sees.
- The job is `Paused`, `PausedBy` the admin, `PausedWhy` "Paused by an admin.". The owner's Jobs page shows that sentence on the job
  (`JobCard.vue:86` already shows `pausedWhy`), with its Resume button as for any paused job.
- The owner's Briefs & alerts chat gets one notice: "An admin paused {name}. It won't run until it's resumed, which can be done on the
  Jobs page." No notice when the admin paused their own job.
- One `OrgAudit` row: `JobPaused`, actor the admin, subject the owner, handle the job's handle.
- **How it differs from an owner's pause, in the data model:** only in who is in `PausedBy` and the `PausedWhy` sentence. An owner's
  pause stores the owner (`PauseJob.cs:28`, `JobManageTool.cs:272`); a system pause stores null (`JobRuns.cs:259`, `JobFailures.cs:151`);
  an admin's stores the admin. No new field: "paused by an admin" is shown from `PausedWhy`, and nothing decides by it.
- **The owner resumes at once** through the existing routes (`POST /api/jobs/{jobId}/resume`, or `job_manage` resume on its card).
  `JobChanges.Resume` clears `PausedBy` and `PausedWhy`. Accepted (decision 5).

**Interfaces:**
- `JobChanges.PausedByAdmin = "Paused by an admin."`.
- `JobStore.ByAdminHandleAsync(IQuerySession, Guid handle, Guid org, CancellationToken) → Task<Job?>`: the org's job ids
  (`Where(j => j.OrgId == org).Select(j => j.Id)`, on Task 6's index), the one whose `AdminHandle` matches, then `LoadAsync`. Null for no
  match. It never matches on the id itself. The scan is the org's job ids; an org's jobs are bounded by its people.
- `JobIds.AdminPauseNoticeId(Guid jobId, DateTimeOffset at)` = `Derive($"job-admin-pause:{jobId:N}:{at.UtcTicks}")`.
- **`[MessageIdentity("meshstead.job.paused-by-admin.v1")] sealed record JobPausedByAdmin(Guid JobId, Guid By, DateTimeOffset At) : IJobMessage`.**
- **`AdminPauseJobEndpoint`** (`[Authorize(Policy = Policies.Admin)]`, `[WolverinePost("/api/admin/jobs/{handle}/pause"), EmptyResponse]`):
  - `LoadAsync(Guid handle, [NotBody] Person caller, IQuerySession, CancellationToken) → (ProblemDetails, Job?)`: `JobStore.ByAdminHandleAsync`,
    `Refusals.NotFound()` when null. `// Idiom deviation:` as `JobGate.cs:30-32` (no `[Entity]` on `Job`).
  - `Validate([NotBody] Job job, [NotBody] Person caller) → ProblemDetails`: `JobChanges.Pause(job, caller.Id, JobChanges.PausedByAdmin)`;
    a refusal is `Refusals.Conflict(refusal)`. `// Idiom deviation:` Validate applies the transition, for the reason at `PauseJob.cs:23-25`.
  - `Post(Guid handle, [NotBody] Job job, [NotBody] Person caller, TimeProvider clock) → (Update<Job>, Insert<OrgAudit>, OutgoingMessages)`:
    the version-checked update (a claim that won meanwhile makes it a 409, as `PauseJob.cs:32`), the audit row, and
    `JobPausedByAdmin(job.Id, caller.Id, now)` unless `job.Owner == caller.Id` (as `AdminRevokeStandingApproval.cs:63`).
- **`JobPausedByAdminHandler`** (A-frame, in `Meshstead.Jobs`, on the `jobs` queue by `Program.cs:345-351`):
  - `Configure(HandlerChain)`: retry `ConcurrencyException` and `DocumentAlreadyExistsException` (and inner) three times, as
    `JobRunEndedHandler.Configure` (`:28-31`): the retry finds the Briefs chat another writer made.
  - `LoadAsync(JobPausedByAdmin m, IDocumentSession session, CancellationToken)` → `(Job?, MessageRecord?, JobScene?)`: the job by
    `JobStore.LoadAsync` (it acts for the owner already, from an id it holds); the notice's record by id (`AdminPauseNoticeId`; a load by id,
    which `ReadPathTests` allows for `MessageRecord`); and, only when it will go on, `JobScene.LoadAsync`, which locks the Briefs chat.
  - `Validate → HandlerContinuation`: go on only when the job exists, is `Paused`, `PausedBy == m.By`, and the notice is not already
    stored. So a pause the owner already resumed, or a redelivered message, posts nothing.
  - `Handle(JobPausedByAdmin m, Job job, JobScene scene, TimeProvider clock) → (IEnumerable<IMartenOp>, OutgoingMessages)` =
    `JobFailures.Post(job, scene.Owner, scene.Agent, scene.Room, scene.Briefs, [(AdminPauseNoticeId(m.JobId, m.At), text)], [], now)`.
    It never writes the job.
- **Web:** `pauseAdminJob(handle)` in `api.ts`; on the Jobs card, rows with `canPause` get an outline `Button` (size `sm`) "Pause", with
  an `aria-label` naming the owner; while it runs it is disabled; on success the toast in "Copy" and the list refetches (`keys.jobs.root()`).
  No confirm step: a pause only narrows and the owner can undo it.

- [ ] **Step 1: Failing tests** in `AdminJobTests` (jobs seeded with `JobTestData.Weekly` and `InsertJobsAsync`; messages tracked with
  `TrackActivity`, as `JobRunTests`):
  - `an_admin_pauses_a_members_job_and_its_owner_is_told`: 204 with an empty body; the job is `Paused` with `PausedBy` the admin and
    `PausedWhy` exactly "Paused by an admin."; the owner's Briefs chat holds exactly one new `Notice` post (`AuthorKind.Job`, `JobPost.Part ==
    Notice`, the room's scope) with exactly the notice sentence; one `OrgAudit` row (`JobPaused`, actor, subject, handle).
  - `the_notice_goes_to_the_owners_briefs_chat_and_nowhere_else`: no message appears in any other room of the org; with no Briefs chat yet,
    one is made in the owner's private room.
  - `the_owner_resumes_an_admin_paused_job_at_once` (in `JobEndpointTests`): `POST /api/jobs/{id}/resume` is 204; the job is `On`, `PausedBy`
    and `PausedWhy` null; the Jobs page row showed `pausedWhy` "Paused by an admin." and `canResume` true before.
  - `an_admin_pause_says_nothing_about_a_job_it_cannot_name`: an unknown handle, another org's job's handle, and the job's own id sent as a
    handle are each 404 with `ProblemBodies.NotFound`; a paused job is 409 "The job isn't on."; a member is 403.
  - `an_admin_pausing_their_own_job_posts_no_notice` (the audit row is still written).
  - `a_pause_the_owner_already_undid_posts_no_notice`: `JobPausedByAdmin` invoked for a job that is on.
  - `a_pause_notice_handled_twice_is_posted_once`: the same message invoked twice.
  - `a_pause_leaves_a_run_under_way_to_finish`: a job with `Run` set keeps it.
  - `the_job_messages_run_on_the_jobs_queue` gains a `JobPausedByAdmin` row; `MessageNameTests` gains its name.
  - Web app: `UsagePage.spec.ts`: `pause sends the row's handle and refreshes the list`; `a paused or done job offers no pause`.
    `JobsPage.spec.ts`: `a job paused by an admin says so and offers resume`.
- [ ] **Step 2: Run** `*AdminJob*`, `*JobEndpoint*`, `*JobRun*`, `*MessageName*`, the route tables; `pnpm test` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Job*`, `*Leak*`, the full Web suite, `pnpm test && pnpm typecheck` → PASS. Codegen → both exit 0. Routing is
  checked on the live runtime (the queue test above), never with `describe-routing`. Screenshots as Task 6. **Mutation proofs:** match the
  handle against the job id too → `…cannot_name` red (the id row); drop the org filter in `ByAdminHandleAsync` → `…cannot_name` red (another
  org's row); a `PausedWhy` other than the constant → `…its_owner_is_told` red; drop the audit → the same test red; send the notice for the
  admin's own job → `…own_job_posts_no_notice` red; drop `State == Paused` from `Validate` → `…already_undid…` red; drop the stored-notice
  check → `…handled_twice…` red; clear `Run` on pause → `…run_under_way…` red; a resume that refuses an admin's pause (any check on
  `PausedBy`) → `…resumes…at_once` red.
- [ ] **Step 5: Commit** `feat(admin): an admin can pause one job; its owner is told and can resume it`

**Shapes:** wolverine-http-return-types (decision table: refusals from `LoadAsync`/`Validate`, "A fixed success with no body",
"Side effects: a tuple"); wolverine-handlers-declarative-persistence (`Update`, `Insert`; "Combining storage actions with other return types";
"Marten-specific: `IMartenOp`"); wolverine-handlers-a-frame-architecture ("Compound handler with validation (message handler)",
"Stopping processing with HandlerContinuation"); wolverine-messaging-resiliency-policies (the retry); marten-aggregate-handler-workflow
(the Briefs chat's lock, deviation already explained at `JobFailures.cs:40-41`).

**Delete:** nothing. `JobGate`'s doc (`Web/Jobs/JobGate.cs:9-15`) adds one line: an admin's routes are `Web/Admin/AdminJobs.cs` and
`AdminPauseJob.cs`, by handle, and the owner's routes stay the owner's alone.

---

### Task 8 [Sonnet]: A guard: no admin answer carries content or a per-chat count

Spec §4.3, last row. After this task a field like the ones Tasks 2 and 3 removed cannot come back without a reviewed allowlist entry.

**Files:**
- Create: `tests/Meshstead.Web.Tests/Architecture/AdminAnswerTests.cs`.

**Interfaces:**
- **Which routes:** every route `EndpointAuthorizationTests.Audiences` classes as `Audience.AdminPolicy` (24 today, 27 after Tasks 1, 6
  and 7), each resolved to its Wolverine chain's method from the app's endpoint metadata. **Vacuity check:** every one of those routes
  resolves to a method, and the count is pinned.
- **What is walked:** the method's return type, through `Task<>`, tuples, lists, dictionaries' values and nested records and classes of
  Meshstead's assemblies. Side-effect types are skipped (`IStorageAction<>`, `IMartenOp`, `OutgoingMessages`, messages cascaded from a tuple
  after the first element). An `IResult` cannot be walked: those routes are listed by name (`AgentPlatformPromptEndpoint.Get`,
  `UpdateAgentEndpoint.Put`, the two `ReturnTypeTests` already allows), with "its own tests pin its body".
- **The rule:** no property named (case-insensitive) `Title`, `Text`, `Body`, `Note`, `Instruction`, `Schedule`, `Cron`, `Once`, `Check`,
  `Script`, `FileName`, `Path`, `Messages` or `Turns`.
- **The allowlist:** `(type, property, reason)`, exact both ways (an entry that no longer matches fails, as `ReturnTypeTests.Allowed`
  does). Expected entries, each to be confirmed by reading the type: `SoulTemplate.Title` (a template shipped with the product,
  `Web/Admin/SoulTemplates.cs:8`). Anything else found is either removed from the answer or listed with its reason in the PR for review.

- [ ] **Step 1: Write the test.** On `origin/dev` after Tasks 2, 3, 6 and 7 it must pass with the allowlist; check it is not vacuous by
  temporarily putting `Messages` back on `AdminThreadRow`.
- [ ] **Step 2: Run** `*AdminAnswer*`, then the full Web suite → PASS.
- [ ] **Step 3: Mutation proofs:** add `int Messages` to `AdminThreadRow` → red; add `string Schedule` to `AdminJobRow` → red; give
  `OrgAuditRow` a nested record with a `Text` property → red (the walk goes into nested types); resolve no routes → the vacuity check red;
  leave a stale allowlist entry → red.
- [ ] **Step 4: Commit** `test(admin): no admin answer carries a title, text, schedule or per-chat count`

**Shapes:** none (reflection over the built app, as `EndpointAuthorizationTests` and `ReturnTypeTests` read it).

**Delete:** nothing.

---

## Copy (every new sentence a person reads)

| Where | Text |
|---|---|
| `Job.PausedWhy`, shown on the owner's Jobs page | Paused by an admin. |
| Notice in the owner's Briefs & alerts chat | An admin paused {name}. It won't run until it's resumed, which can be done on the Jobs page. |
| Usage page, Jobs card title | Jobs |
| Usage page, Jobs card description | Every job in the organization: whose it is, its agent, whether it is on, how often it runs and the tokens it used today. What a job does and when it runs stay with its owner. Pausing a job tells its owner, who can turn it back on. To stop every job, use the switch above. |
| Columns | Owner · Agent · State · Runs a day · Tokens today |
| State badge | On · Paused · Done |
| Button, and its label for screen readers | Pause · "Pause this job of {owner}" |
| Toast after a pause | Paused. Its owner has been told. |
| Toast after a pause of the admin's own job | Paused. |
| Empty state | No jobs yet. / When someone sets up a scheduled job, it is listed here. |
| Read failure | The jobs could not be loaded. [Try again] |
| Admin's room chat line | Started {date}, {time} |

## Tests to run

- Per task: the classes named in its Step 2 and Step 4, then the **full Web suite** before every commit. Core for Task 6. The web app
  (`pnpm test && pnpm typecheck`) for Tasks 2, 6 and 7.
- Always through `remote-test.sh` on APPSVR2, in the foreground. One run at a time per worktree; never start a second copy while one
  is going (check with `ps` before starting, as the "subagents run foreground only" note warns).
- Codegen (`codegen write`, then `codegen test`) on a scratch copy after Tasks 1 to 7, both exit 0.
- A reviewer re-runs every mutation of Tasks 3, 5, 6 and 7 on the reviewer's own copy.

## Deferred (not this slice)

- A web screen for the org audit and the room audit. Both are read routes only.
- Decision 11 (remove `GuestsSeeEarlierFiles`): slice 3. Decision 13 (agent tagging on by default): slice 4.
- The tag rules screen and admin's job view of room jobs (slice 5 changes `Job`; the figures read gains readers then).
- Hub delta's one-second membership cache (spec §1.3, accepted in code).

## What can we delete?

- `AdminThreadRow.StartedBy`, `.Messages`, the per-chat starter read, and the batch message count with its three tests (Task 2).
- `ThreadDeletionRow`, `ThreadDeletion.Messages` and `.Turns`, two count queries per deleted chat, and the last `CountMessagesAsync` (Task 3).
- `HiddenSkills`, `HiddenSkillsRow`, `SkillStore.Counted`, and the `AuthorNames` load on the skills list (Task 4).
- `RoomChats.vue`'s `people` prop.
- Not added: a stored handle field and its backfill, a run table for "runs per day", a delete or edit for admins, a second pause type.

## Decided in this plan (default; Jeff can override)

1. **The handle is a one-way hash of the job's random id,** not a stored random value. To an admin it is random: the id it is made
   from is random and never shown to them. Nothing is stored, so existing jobs need no backfill. The cost is that the pause route
   finds a job by scanning the org's job ids. The alternative, a stored `Guid` set at create, needs a nullable field and a one-time
   backfill of every job made before it.
2. **Runs per day is a week's runs over seven,** so 288 for every five minutes and 0.1 for weekly. A count for the next 24 hours would
   show the day a weekly job runs.
3. **The job table is on the Usage page,** under the switch: one place for what is spending tokens and how to stop it.
4. **Most tokens today first,** so a runaway job is at the top.
5. **One `OrgAudit` document with one read route,** shaped as the room audit, ids only, no web screen yet.
6. **`ThreadDeletion` keeps no counts** (Task 3), because nothing reads them after the list goes.
7. **An admin pausing their own job posts no notice** (as an admin taking back their own standing rule tells nobody).
8. **A pause leaves a run under way to finish,** as an owner's pause does. The switch is the hard stop, and the card says so.
9. **All six turn-scoped hub sends go to the audience** (Task 5), not only failure detail and tool activity, so a person added mid-turn
   never sees a bubble for a turn that was not speaking to them.
10. **Accepted, from decision 5:** an owner can resume an admin's pause at once. An admin's pause is a signal and a brake, not a hold.

## Questions for the owner

None open.

## Risk, and what was not verified

The risk is low and sits in three places. Task 6 depends on Marten turning a member-init `Select` into SQL; if it does not, the job's
name and instruction would be read into the server for an admin's request (never sent), and `the_admin_job_read_selects_only_the_figures`
is written to catch exactly that before merge. Task 7 adds a handler that writes into the owner's Briefs chat under its lock; it reuses
`JobScene.LoadAsync` and `JobFailures.Post` unchanged, and its retry and stored-notice check mirror `JobRunEndedHandler`. Task 3 removes
two stored fields. Not verified, because no code was built or run for this plan: that Marten 9.59.0 translates the member-init projection
into a class (the troubleshooting-linq skill says member-only projections are built in SQL; the class form was not run); that
Wolverine.HTTP 6.64.0 accepts a three-element side-effect tuple under `[EmptyResponse]` (the repo has two-element ones,
`SetRoomPeople.cs:77`); that old `ThreadDeletion` rows with the two removed keys load (System.Text.Json's default, not run here); and
that Task 8 can resolve each admin route's method from endpoint metadata. The web client was read only where it shows a changed row
(`RoomChats.vue`, `UsagePage.vue`, `JobCard.vue`, `jobsApi.ts`); a grep found no other consumer of the changed answers. Hindsight was
not searched before naming the tests: its tools were not available in the session that wrote this plan.
