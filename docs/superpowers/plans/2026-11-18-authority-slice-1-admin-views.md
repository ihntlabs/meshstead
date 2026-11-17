# Authority and Audience, Slice 1, Admin Views: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer brief and Block 2 into every review prompt.

Revision 2, on `origin/dev` **550e7f2**. It applies the Fable review of revision 1 (verdict: sound with changes) and the owner's
rulings R1 to R3 of 2026-11-18 (see "What changed in revision 2" at the end).

**Goal:** An admin runs the org without reading it. The four admin views that show more than org-level totals are cut down to
them, and an admin gets one narrow table of every job in the org with its operating facts (owner, agent, state, schedule in words,
next run, last run's outcome, tokens today) and none of its content, with Pause and nothing else. The owner of a job an admin paused sees "Paused by an admin." on the job and a notice in Briefs & alerts, and can
resume it at once. The org's switch for all jobs and an admin's pause of one job each leave one audit row.

**Threat model (owner, R1).** This slice protects against the **admin role in the web app**: what an admin can learn or do through
its routes and pages. It does not protect against a person with host or database access, who can read everything, because nothing
is encrypted at rest and there are no separate keys. So nothing here hides data from the server itself; the floors are on what the
app answers.

**Evidence:**
- **Sources.** The spec is `docs/superpowers/specs/2026-11-18-authority-and-audience-design.md`: §0 invariant 8, §1.3 F1, §3.1
  invariant 8, §3.7 (the admin job view), §3.10 example 1, §4.3 (the admin-route test), §4.4 (audit), §5 "Slice 1, the four
  fixes", §7, §8 decisions 5, 6 and 12. Decisions 11 and 13 belong to slices 3 and 4 and are **not** built here. This PR also edits
  the spec: §3.1 invariant 8 and §7 gain the operator statement, §7 gains the groups paragraph, and §3.7 names a job's row by its id.
- **Read on `origin/dev` 550e7f2.** Every path, line and symbol below was read there. The spec's citations (made on 93f8bcf) for
  this slice all still hold: `Web/Lifecycle/AdminRoomThreads.cs:13,40`, `AdminThreadDeletions.cs:14-15,28-32`,
  `Core/Skills/SkillStore.cs:455-466`, `Web/Skills/SkillViews.cs:17,67`, `Web/Chat/HubTurnNotifier.cs:25-28,53-58,90-105`,
  `Web/Admin/PutJobsPaused.cs:39-40`.
- **Found while planning** (not in the spec):
  - The batch `IConversationReader.CountMessagesAsync(IReadOnlyCollection<Guid>, …)` has one caller, the admin chat list. It goes.
  - `ThreadDeletion.Messages` and `.Turns` (`Core/Rooms/ThreadDeletion.cs:22-23`) are read by nothing but the admin row. They go.
  - `SkillViews.List` takes `AuthorNames` only for the hidden rows' person names, so `ListSkillsEndpoint.LoadAsync` stops loading them.
  - The web client has no screen for the deleted-chats list or for the skills list's hidden rows (grep of `web/src`). Only
    `RoomChats.vue` shows an admin row that changes.
  - `JobFailures.Post` (`Agent/Jobs/JobFailures.cs:337-372`) is **not** idempotent on a notice's id: it appends a `MessagePosted` each
    time it is called. So Task 7's handler checks for the stored notice itself.

**Architecture:**
- **Four views become totals.** The admin's list of a room's chats keeps id and start time (decision 12). The deleted-chats list
  becomes one number for the org's last 30 days. The skills list tells an admin one count per agent of skills in places they
  are not in. Turn activity and failure detail go to the turn's audience, not to whoever is in the room now.
- **The job table** is a new admin route. It reads the org's jobs through one new `JobStore` method and maps each to a row of six
  figures. The row carries the job's own id: every route that acts on a job by id still answers only its owner (Task 7 restates the
  test), so the id gives an admin nothing more.
- **The pause** is a second admin route. It loads the job by id in the caller's org, applies the one rule for a pause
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
  - **Order** (the edges are shared files, named in each task):
    - **1 → 6 → 7 → 8.** Tasks 1 and 6 share the three route tables (each would write the pinned route count as 84);
      Task 7 needs Task 1's record and Task 6's route and card.
    - **2 → 3 → 8.** Tasks 2 and 3 share `IConversationReader.cs`, `MartenConversationReader.cs`, `DatabaseBlips.cs`,
      `AdminRoomListsTests.cs` and `LifecycleCallerTests.cs`, and Task 3 removes the overload Task 2 leaves.
    - **4 and 5** share no file with any other task and may run alongside anything.
    - Task 8 starts once 3 and 7 have merged.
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
  audited as `job.id`, `Program.cs:314`, and routed to `jobs`, `Program.cs:345-351`), and is pinned in `MessageNameTests`.
- **Stored shapes.** One new document (`OrgAudit`) and two fields removed from `ThreadDeletion` (Task 3, argued there). Enum
  members are only ever appended. No personal names in code, tests or comments; new tests use the existing fixtures
  (`FamilyAsync`, `SkillWorldAsync`, `SetupOrgAsync`) and add no new names.
- **Product copy.** Neutral words (org, room, person, team, admin, owner), never "household", no first person, plain sentences.
  Every new sentence is listed under "Copy" below; a task may not invent another without adding it there.
- **Review.** Every task gets an Opus review with an **Idiom verdict** in the PR template. Tasks 5 and 7 also get a T3 deep review
  that re-runs every mutation (5 changes who receives a turn's events; 7 adds a handler that writes under a chat's lock and a route
  that pauses another person's job). Green CI is not review.
- **Who implements.** As marked. Pi is not used: every row needs full mutation proofs run on APPSVR2, which a reviewer re-runs.

**Shared files** (merge in task order):
- **`src/Meshstead.Web/Program.cs`:** Task 1 adds `opts.Schema.For<OrgAudit>().Index(a => a.OrgId);` beside `RoomAudit` (`:185`).
- **`tests/Meshstead.Web.Tests/Api/WireSurfaceTests.cs`** (`Routes`, count pinned at `:130`, 83 today): Task 1 adds
  `GET /api/admin/org-audit` (84), Task 6 `GET /api/admin/jobs` (85), Task 7 `POST /api/admin/jobs/{jobId}/pause` (86).
- **`tests/Meshstead.Web.Tests/Architecture/EndpointAuthorizationTests.cs`** (`Audiences`): the same three routes, each
  `Audience.AdminPolicy`. The two changed routes keep their rows (`:67`, `:71`).
- **`tests/Meshstead.Web.Tests/Architecture/CallerMiddlewareTests.cs`** (`Converted`, `:222`): the same three routes.
- **`tests/Meshstead.Web.Tests/Api/MessageNameTests.cs`:** Task 7 adds one row.
- **`web/src/features/admin/api.ts`:** Task 2 changes `AdminThreadRow` (`:51`); Task 6 adds the job list; Task 7 adds the pause.
- **`web/src/features/admin/pages/UsagePage.vue`:** Task 6 adds the Jobs card; Task 7 adds its Pause button.

## Binding points (each binds every task it names)

- **Tasks 6, 7:** an admin job route answers a job's operating facts only (owner, agent, state, schedule in words, next run, last outcome, tokens today:
  decision 5 as the owner revised it 2026-11-17, spec §3.7) and never its name, instruction, check, script, output, error text or chat ids. It may
  carry the job's id: the owner routes and tools answer only the owner whatever id they are given (Task 7's audit of every route
  that takes a job id). The threat model is the admin role in the app (R1); what the server holds in memory is not a floor.
- **Task 7:** a pause goes through `JobChanges.Pause` (`Core/Jobs/JobChanges.cs:14-22`) and nothing else, so the owner's resume
  (`JobChanges.Resume`, `:28-41`) clears it exactly as it clears an owner's pause. **An owner can resume an admin's pause at once.**
  This is decision 5 and spec §3.7, accepted: an admin's pause does not hold against an unwilling owner; the org's switch does
  (`PutJobsPaused.cs:39-40`).
- **Task 7:** a pause never clears `Run` (as `JobChanges.Pause` does not). What that means for a run under way depends on where it
  is: a run whose turn has started finishes; a run not yet started is stopped by `RunJob`'s load, which stops for a job that is not
  on (`Agent/Jobs/RunJobHandler.cs:16-17`); a run still waiting on its check is dropped when the check answers
  (`JobRuns.Checked`, `Agent/Jobs/JobRuns.cs:339-345`: a job no longer on clears its run). The switch is the hard stop.
- **Task 7:** the owner's notice is posted only by `JobFailures.Post` (`Agent/Jobs/JobFailures.cs:337-372`), which posts only into the
  owner's private room with the job's agent, and only when the room is one the job may post in (`JobRuns.WhyPause`).
- **Task 5:** a turn-scoped hub send reaches a connection only when its person is in the room now **and** in the turn's audience
  (`TurnContext.Audience`, `Abstractions/TurnContext.cs:16`), as `Delta` already does (`HubTurnNotifier.cs:43`).
- **All tasks:** an admin route answers no title, text or file name, no schedule except the admin job row's schedule in words (Tasks 6, 7), and no count per chat, per room or per private room
  (spec §3.1 invariant 8). Task 8 makes this a test.

---

### Task 1 [Sonnet]: One audit for an admin's job acts, starting with the switch

Why first: the switch has no audit trail today (`PutJobsPaused.cs:41-45` stores the org and nothing else), and Task 7's pause needs
the same record. Shippable alone: it adds a record and a read route, and changes no answer. Task 6 starts after it (they share the
three route tables, and each would otherwise write the pinned route count as 84).

**Files:**
- Create: `src/Meshstead.Core/Orgs/OrgAudit.cs` (namespace `Meshstead.Orgs`).
- Create: `src/Meshstead.Web/Admin/AdminOrgAudit.cs`.
- Modify: `src/Meshstead.Web/Admin/PutJobsPaused.cs`; `src/Meshstead.Web/Program.cs` (`:185`).
- Test: Web `Api/AdminOrgAuditTests.cs` (new); `WireSurfaceTests`, `EndpointAuthorizationTests`, `CallerMiddlewareTests` (one row each).

**Interfaces:**
- **`enum OrgAuditKind { JobsPaused, JobsResumed, JobPaused }`**, stored as a number; members only appended.
- **`sealed class OrgAudit { Guid Id; Guid OrgId; OrgAuditKind Kind; Guid Actor; Guid? Subject; Guid? JobId; DateTimeOffset At; }`.**
  Its doc says: ids only, never a name, a title or text; `Subject` is whose thing it was done to (a job's owner); `JobId` is the job
  acted on. Kept after a person leaves. A static `OrgAudit.Of(orgId, kind, actor, at, subject = null, jobId = null)` builds one with
  `Guid.NewGuid()` as its id, as `RoomRecords.For` does (`Core/Rooms/RoomRecords.cs:47-51`).
  **Rule for later kinds,** in the doc too: `Subject` and `JobId` are used by one kind (`JobPaused`). A later kind reuses `Subject`
  for whom it touched and adds no more nullable columns; a kind that needs other ids gets its own record.
- **`PutJobsPausedEndpoint.Put(JobsSwitch setting, [NotBody] Organization org, [NotBody] Person caller, TimeProvider clock)
  → (Store<Organization>, IStorageAction<OrgAudit>)`**, still `[EmptyResponse]`, still 204. When the value changes it returns
  `Storage.Insert(OrgAudit.Of(org.Id, paused ? JobsPaused : JobsResumed, caller.Id, now))`; when it is set to what it already is,
  `Storage.Nothing<OrgAudit>()`. `Validate` is unchanged.
- **`GET /api/admin/org-audit`** (`AdminOrgAuditEndpoint.Get([NotBody] Person caller, IQuerySession, CancellationToken)`):
  `[Authorize(Policy = Policies.Admin)]`, the caller's org's rows, newest first, at most 200, as
  `OrgAuditRow(Guid Id, OrgAuditKind Kind, Guid Actor, Guid? Subject, Guid? JobId, DateTimeOffset At)`: the wire's own copy, so a field
  added to the document reaches no client until it is added here (as `RoomAuditRow`, `Web/Admin/AdminRoomAudit.cs:14-17`). No web screen,
  as the room audit has none.

- [ ] **Step 1: Failing tests** in `AdminOrgAuditTests`:
  - `turning_jobs_off_for_everyone_and_on_again_leaves_two_audit_rows_with_who_and_when`: two PUTs under `TestClock`; rows newest first,
    kinds `JobsResumed` then `JobsPaused`, actor the admin, `At` the clock's time, `Subject` and `JobId` null.
  - `setting_the_switch_to_what_it_already_is_leaves_no_row` (control for the change check).
  - `the_org_audit_is_the_callers_org_alone_and_keeps_its_json`: a row of another org is left out; each row has exactly the properties
    `["id","kind","actor","subject","jobId","at"]` in that order; `kind` is written as its name (`"JobsPaused"`), a time as ISO 8601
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

Starts after Task 2 has merged: both edit `IConversationReader.cs`, `MartenConversationReader.cs`, `DatabaseBlips.cs`,
`AdminRoomListsTests.cs` and `LifecycleCallerTests.cs`, and the removal of the last `CountMessagesAsync` below assumes Task 2 already
removed the batch one.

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
- In `ListForViewerAsync`, `HiddenCount = hidden.Count(s => rooms.ContainsKey(RoomReach(s)!.Value))` (as merged, the `org.RoomMembers.ContainsKey` clause is what leaves out
  a room being deleted; the room lookup has no such filter). The doc comment drops "and whose (Ruling 6)" and says "how many, never where or whose".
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
- [ ] **Web check (no code change expected):** a person added mid-turn still gets that turn's reply as `messagePosted`, with a
  `turnId` whose `turnStarted` they never saw (the reply's own visibility decides, `HubTurnNotifier.cs:129-154`). Read how the chat store
  handles a `messagePosted` whose turn it has no bubble for (`web/src/features/chat/store.ts`): it must show the message and leave no
  bubble or "working" state behind. If it does not, add a `chatStore.spec.ts` row and the fix in this task; either way say which in the PR.
- [ ] **Step 2: Run** `*Hub*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** `*Hub*`, `*EngagedWork*`, `*OptionalTurn*`, `*ProviderKey*`, `*ToolTurn*`, `*Listening*` and the full Web suite → PASS.
  Codegen → both exit 0. **Mutation proofs:** drop the audience from `TurnFailed`'s admin arm → `…no_failure_detail` red; drop it from
  `ToolStarted` → `…none_of_its_tool_activity` red; drop it from `TurnCompleted` → the same test red; filter by "in the room when the
  turn was queued" instead of the audience (any rule that also refuses the next turn) → `…before_a_turn…` red.
- [ ] **Step 5: Commit** `fix(hub): a turn's activity and its failure detail go to the people it was speaking to`

**Shapes:** none (SignalR, not Wolverine).

**Delete:** nothing.

---

### Task 6 [Sonnet]: The admin's job table, read only

Starts after Task 1 has merged (the three route tables and their pinned count).

**Files:**
- Modify: `src/Meshstead.Core/Jobs/JobStore.cs` (`InOrgAsync`).
- Create: `src/Meshstead.Web/Admin/AdminJobs.cs` (the endpoint); `src/Meshstead.Web/Admin/AdminJobView.cs` (the rows, pure).
- Create (web): `web/src/features/settings/jobWords.ts`, holding `when`, `span`, `LATE_AFTER` and `OUTCOMES`, moved out of
  `web/src/features/settings/components/JobCard.vue` (`:22-53`) unchanged except that `when` takes the zone as an argument.
- Modify (web): `JobCard.vue` (imports them); `web/src/features/admin/api.ts`; `web/src/shared/query/keys.ts` (`jobs.admin()`, under
  `jobs.root()` so the switch's invalidation at `UsagePage.vue:29` refreshes it); `web/src/features/admin/pages/UsagePage.vue`.
- Test: Web `Api/AdminJobTests.cs` (new), the three route tables; `web/tests/UsagePage.spec.ts`; `web/tests/JobsPage.spec.ts` stays green
  unchanged (it pins the moved words).

**Behaviour:** `GET /api/admin/jobs` lists every job in the caller's org with its operating facts (decision 5, revised by the owner
2026-11-17): whose it is, its agent, its state (on, paused or done, and whether a run is under way), its schedule in words, its next
run, its last run (outcome, when, how late), its tokens today, and whether it can be paused. Never its name, instruction, check,
script, output, the reason it last failed or paused, or which chat it posts in. Most tokens today first, then by owner name, then by
id. The Usage page shows it as a "Jobs" card under the switch, read only until Task 7.

**Interfaces:**
- **`JobStore.InOrgAsync(IQuerySession, Guid org, CancellationToken) → Task<IReadOnlyList<Job>>`**: the org's jobs. Its doc says it is
  for an admin's view of the org only; a person's own request goes through `OwnedAsync` or `MineAsync`. It is the one new read, so
  `ReadPathTests` still holds (`Job` → `JobStore`).
- **`AdminJobRow(Guid Id, Guid Owner, string OwnerName, string Agent, string State, bool Running, string Schedule, string TimeZone,
  DateTimeOffset? NextRunAt, AdminJobLast? Last, long TokensToday, bool CanPause)`** and
  **`AdminJobLast(string Outcome, DateTimeOffset RanAt, int LateSeconds)`**.
- **`AdminJobView.Of(Job job, string ownerName, DateTimeOffset now) → AdminJobRow`** is built from **`JobRowView.Of(job, jobsPaused:
  false, now)`** (`Web/Jobs/JobRowView.cs:32-43`), the owner page's own row, so the schedule in words (`JobTimes.Describe`), the state,
  "running", today's tokens and `CanPause` come from the one place that already computes them. It copies those fields and drops
  `Name`, `PausedWhy`, `ResumeRefusal`, `CanResume`, `CanRunNow` and `Last.Reason` (a stored sentence that can name the job). No second
  formatter. (`jobsPaused` only feeds `CanRunNow`, which the admin row does not carry.)
- **The route** (`AdminJobsEndpoint`, `[Authorize(Policy = Policies.Admin)]`, `[WolverineGet("/api/admin/jobs")]`):
  - `LoadAsync([NotBody] Person caller, IQuerySession, CancellationToken) → (IReadOnlyList<Job>, IReadOnlyDictionary<Guid, string>)`:
    `JobStore.InOrgAsync`, then the owners' names in one `LoadManyAsync<Person>` (as `AdminStandingApprovals.cs:37-39`), "Someone" for
    a person who is gone. `// Idiom deviation:` the jobs are read through `JobStore`, never `[Entity]`/`[All]` (`ReadPathTests`, as
    `JobGate.cs:30-32` explains).
  - `Get([NotBody] IReadOnlyList<Job>, [NotBody] IReadOnlyDictionary<Guid, string>, TimeProvider clock) → IReadOnlyList<AdminJobRow>`:
    pure, through `AdminJobView`.
- **The page:** a `Card` (`@/shared/ui/card`) titled "Jobs" after the switch's card, with the description in "Copy", a table in the
  Usage table's own markup (`UsagePage.vue:76-108`: the scrolling region, `tabular-nums`, header row on `bg-muted/60`). Columns:
  Owner, Agent, State (a `Badge`, worded as `JobCard.vue:42-46`), Schedule, Next run, Last run, Tokens today. Times and the last-run
  line use the moved `when`, `span` and `OUTCOMES`, in the job's zone, exactly as the owner's card shows them. A `Skeleton` while
  loading, an `Empty` when there are no jobs, and a `role="alert"` line with Try again when the read fails (as the switch's, `:47-50`).
  Agent names come from `listAgents`.

- [ ] **Step 1: Failing tests** in `AdminJobTests` (jobs seeded with `JobTestData.Weekly` and `InsertJobsAsync`, the clock with
  `ClockAt`):
  - `the_admin_job_list_holds_the_operating_facts_and_nothing_else`: a weekly job with a last run 3 minutes late, and a done one-shot;
    each row has exactly `["id","owner","ownerName","agent","state","running","schedule","timeZone","nextRunAt","last","tokensToday","canPause"]`
    and `last` exactly `["outcome","ranAt","lateSeconds"]`; `schedule` equals what `GET /api/jobs` gives the owner for the same job
    (one formatter); values on / can pause / 1,200 tokens, and done / cannot pause / `nextRunAt` null.
  - `the_admin_job_list_never_holds_what_a_job_is`: markers in the job's name, instruction, check URL and script, `PausedWhy` and
    `Last.Error`; none is in the body, and neither is the id of the Briefs chat or of the last run's message (`Last.MessageId`).
  - `tokens_from_another_day_read_as_none` (`TokensDay` yesterday in the job's zone → 0).
  - `the_admin_job_list_is_the_callers_org_alone`.
  - `the_list_is_ordered_by_tokens_then_owner`.
  - Web app (`UsagePage.spec.ts`): `the jobs card lists owner, agent, state, schedule, next run, last run and tokens today`, with the
    last-run line as the owner's card words it (`Posted · … · 3 minutes late`); `it has no column for a job's name`;
    `it says so when there are no jobs`.
- [ ] **Step 2: Run** `*AdminJob*`, `*WireSurface*`, `*EndpointAuthorization*`, `*CallerMiddleware*`, `*ReadPath*`, `*Layout*`,
  `*ReturnType*`; `pnpm test` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Job*`, the full Web suite, `pnpm test && pnpm typecheck` → PASS. Codegen → both exit 0. Take Playwright
  screenshots of the Usage page at 360 px and 1280 px, light and dark, for the PR. **Mutation proofs:** add `Name` to the row →
  `…nothing_else` and `…never_holds…` red; copy `Last.Reason` into `AdminJobLast` → `…never_holds…` red (the error marker); drop the org
  filter in `InOrgAsync` → `…callers_org_alone` red; word the schedule separately from `JobRowView` (say, the raw cron) → the
  "equals what the owner gets" check red; drop the day check on tokens → `tokens_from_another_day…` red; drop the policy →
  `EndpointAuthorizationTests` red.
- [ ] **Step 5: Commit** `feat(admin): a table of every job in the org: its operating facts, none of its content`

**Shapes:** wolverine-handlers-a-frame-architecture ("Compound handler for HTTP endpoints"; "Passing loaded values through the pipeline");
wolverine-handlers-pure-functions (`AdminJobView`).

**Delete:** nothing. The words in `JobCard.vue` move, they are not copied.

---

### Task 7 [Opus]: An admin pauses a job; its owner is told and can resume at once

Starts after Tasks 1 and 6 have merged.

**Files:**
- Modify: `src/Meshstead.Core/Jobs/JobChanges.cs` (a constant); `src/Meshstead.Core/Jobs/JobStore.cs` (`InOrgAsync` by id);
  `src/Meshstead.Core/Jobs/JobIds.cs` (`AdminPauseNoticeId`); `src/Meshstead.Agent/Jobs/JobMessages.cs`; `src/Meshstead.Web/Jobs/JobGate.cs`
  (doc only, `:9-15`).
- Create: `src/Meshstead.Agent/Jobs/JobPausedByAdminHandler.cs`; `src/Meshstead.Web/Admin/AdminPauseJob.cs`.
- Modify (web): `web/src/features/admin/api.ts`; `web/src/features/admin/pages/UsagePage.vue`.
- Test: Web `Api/AdminJobTests.cs`, `Api/JobEndpointTests.cs`, `Api/JobToolTests.cs`, `Api/JobRunTests.cs`
  (`the_job_messages_run_on_the_jobs_queue`, `:1265`), `Api/MessageNameTests.cs`, the three route tables; `web/tests/UsagePage.spec.ts`,
  `web/tests/JobsPage.spec.ts`.

**Behaviour:**
- `POST /api/admin/jobs/{jobId}/pause` pauses that job: 204 with no body. An id that names no job in the caller's org is the fixed
  404, byte for byte the same as a job of another org. A job that is not on is a 409 with "The job isn't on." (the existing sentence,
  `JobChanges.cs:16`). A write that loses the version check (a claim or the owner's change committed first) is the app's 409 for a
  lost check (`Program.cs:431-441`, `MapMartenConcurrencyFailuresToConflict`), with no audit row and no notice.
- The job is `Paused`, `PausedBy` the admin, `PausedWhy` "Paused by an admin.". The owner's Jobs page shows that sentence on the job
  (`JobCard.vue:86` already shows `pausedWhy`), with its Resume button as for any paused job.
- The owner's Briefs & alerts chat gets one notice, worded by the job's kind (R2):
  - a repeating job: "An admin paused {name}. It won't run until it's resumed, which can be done on the Jobs page."
  - a one-time job (`Schedule.Once` set): "An admin paused {name}. It can be resumed on the Jobs page. If its time passes while it is
    paused, it won't run; a new one can be made instead."
  No notice when the admin paused their own job, and none when the owner's private chat is not one a job may post in (the owner left
  it, the room is archived: `JobRuns.WhyPause`); the pause and its audit row still happen.
- One `OrgAudit` row: `JobPaused`, actor the admin, subject the owner, `JobId` the job.
- **How it differs from an owner's pause, in the data model:** only in who is in `PausedBy` and the `PausedWhy` sentence. An owner's
  pause stores the owner (`PauseJob.cs:28`, `JobManageTool.cs:272`); a system pause stores null (`JobRuns.cs:259`, `JobFailures.cs:151`);
  an admin's stores the admin. No new field: "paused by an admin" is shown from `PausedWhy`, and nothing decides by it.
- **The owner resumes at once** through the existing routes (`POST /api/jobs/{jobId}/resume`, or `job_manage` resume on its card).
  `JobChanges.Resume` clears `PausedBy` and `PausedWhy`. Accepted (decision 5).
- **Accepted (R2):** a one-time job an admin paused, whose time then passes, cannot be resumed: `JobChanges.Resume` refuses with
  `JobChanges.TimePassed` (`:11`, `:31-32`). The one-time notice says so in advance.

**Every route that takes a job id (R1: the id is now on an admin's screen):**

| Route or tool | How it finds the job | Who it answers |
|---|---|---|
| `POST /api/jobs/{jobId}/pause`, `/resume`, `/run`; `DELETE /api/jobs/{jobId}` | `JobGate.OwnedAsync` → `JobStore.OwnedAsync` (`Web/Jobs/JobGate.cs:33-40`, `Core/Jobs/JobStore.cs:21-25`) | Its owner in its org; everyone else, an admin included, the fixed 404 |
| `job_manage` update, pause, resume, delete | `JobStore.OwnedAsync` plus the agent (`Tools/Jobs/JobManageTool.cs:214-215`) | Its owner with this agent; anyone else "no such job" |
| `jobs_list` | `JobStore.MineAsync` (`Tools/Jobs/JobsListTool.cs:38`) | Takes no id |
| `ClaimJob`, `RunJob`, `JobRunEnded`, `CheckDone` | `JobStore.LoadAsync` from an id the system holds (`ClaimJobHandler.cs:47`, `RunJobHandler.cs:36`, `JobRunEndedHandler.cs:38`, `CheckDoneHandler.cs:34`) | No person sends these |
| `GET /api/admin/jobs`, `POST /api/admin/jobs/{jobId}/pause` (new) | `JobStore.InOrgAsync` | An admin of the job's org; the pause only |

`job_check` takes no job id (it reads the turn's own artifact). Nothing else in `src/` reads a `Job` (`ReadPathTests`).

**Interfaces:**
- `JobChanges.PausedByAdmin = "Paused by an admin."`.
- `JobStore.InOrgAsync(IQuerySession, Guid id, Guid org, CancellationToken) → Task<Job?>`: the job when it is in `org`, else null; no
  owner check, for an admin's pause only (its doc says so, beside `OwnedAsync`).
- `JobIds.AdminPauseNoticeId(Guid jobId, DateTimeOffset at)` = `Derive($"job-admin-pause:{jobId:N}:{at.UtcTicks}")`.
- **`[MessageIdentity("meshstead.job.paused-by-admin.v1")] sealed record JobPausedByAdmin(Guid JobId, Guid By, DateTimeOffset At) : IJobMessage`.**
- **`AdminPauseJobEndpoint`** (`[Authorize(Policy = Policies.Admin)]`, `[WolverinePost("/api/admin/jobs/{jobId}/pause"), EmptyResponse]`):
  - `LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession, CancellationToken) → (ProblemDetails, Job?)`: `JobStore.InOrgAsync`,
    `Refusals.NotFound()` when null. `// Idiom deviation:` as `JobGate.cs:30-32` (no `[Entity]` on `Job`).
  - `Validate([NotBody] Job job, [NotBody] Person caller) → ProblemDetails`: `JobChanges.Pause(job, caller.Id, JobChanges.PausedByAdmin)`;
    a refusal is `Refusals.Conflict(refusal)`. `// Idiom deviation:` Validate applies the transition, for the reason at `PauseJob.cs:23-25`.
  - `Post([NotBody] Job job, [NotBody] Person caller, TimeProvider clock) → (Update<Job>, Insert<OrgAudit>, OutgoingMessages)`: the
    version-checked update, the audit row, and `JobPausedByAdmin(job.Id, caller.Id, now)` unless `job.Owner == caller.Id` (as
    `AdminRevokeStandingApproval.cs:63`). All three commit together or not at all (the outbox).
- **`JobPausedByAdminHandler`** (A-frame, in `Meshstead.Jobs`, on the `jobs` queue by `Program.cs:345-351`):
  - `Configure(HandlerChain)`: retry `ConcurrencyException` and `DocumentAlreadyExistsException` (and inner) three times, as
    `JobRunEndedHandler.Configure` (`:28-31`): the retry finds the Briefs chat another writer made.
  - `LoadAsync(JobPausedByAdmin m, IDocumentSession session, CancellationToken)` → `(Job?, MessageRecord?, JobScene?)`: the job by
    `JobStore.LoadAsync` (it acts for the owner already, from an id it holds); the notice's record by id (`AdminPauseNoticeId`; a load by id,
    which `ReadPathTests` allows for `MessageRecord`); and, only when it will go on, `JobScene.LoadAsync`, which locks the Briefs chat.
  - `Validate → HandlerContinuation`: go on only when the job exists, is `Paused`, `PausedBy == m.By`, and the notice is not already
    stored (`JobFailures.Post` would append it again: it is not idempotent on the id). So a pause the owner already resumed, or a
    message handled twice, posts nothing.
  - `Handle(JobPausedByAdmin m, Job job, JobScene scene, TimeProvider clock) → (IEnumerable<IMartenOp>, OutgoingMessages)` =
    `JobFailures.Post(job, scene.Owner, scene.Agent, scene.Room, scene.Briefs, [(AdminPauseNoticeId(m.JobId, m.At), text)], [], now)`,
    `text` worded by `job.Schedule.Once is null`. It never writes the job.
- **Web:** `pauseAdminJob(jobId)` in `api.ts`; on the Jobs card, rows with `canPause` get an outline `Button` (size `sm`) "Pause", with
  an `aria-label` naming the owner; disabled while it runs. On 204 the toast in "Copy" and a refetch (`keys.jobs.root()`). On 409 (most
  likely a five-minute job whose run was claimed in the same moment, or a job already paused) and on 404, the failure toasts in
  "Copy", and a refetch so the row shows what is true now. No confirm step: a pause only narrows and the owner can undo it.

- [ ] **Step 1: Failing tests** in `AdminJobTests` (messages tracked with `TrackActivity`, as `JobRunTests`):
  - `an_admin_pauses_a_members_job_and_its_owner_is_told`: 204 with an empty body; the job is `Paused` with `PausedBy` the admin and
    `PausedWhy` exactly "Paused by an admin."; the owner's Briefs chat holds exactly one new `Notice` post (`AuthorKind.Job`, `JobPost.Part ==
    Notice`, the room's scope); one `OrgAudit` row (`JobPaused`, actor, subject, job id).
  - `the_notice_is_worded_by_the_kind_of_job` (Theory): a weekly job gets the repeating sentence, a one-shot the one-time sentence, each
    exactly.
  - `the_notice_goes_to_the_owners_briefs_chat_and_nowhere_else`: no message appears in any other room of the org; with no Briefs chat
    yet, one is made in the owner's private room.
  - `a_pause_when_the_owner_has_left_their_private_chat_posts_nothing`: the owner is no longer in their private room (straight into the
    store, as `JobRunTests.an_owner_who_left_the_room_pauses_the_job_with_the_reason`); 204, paused, one audit row, no message anywhere.
  - `a_pause_that_loses_the_version_check_changes_nothing`: `f.JobSaveGate` holds the pause's commit while another write of the job
    commits; the answer is 409, the job is as the other write left it, there is no audit row and no notice.
  - `an_admin_pause_says_nothing_about_a_job_it_cannot_name`: an unknown id and another org's job are each 404 with
    `ProblemBodies.NotFound`; a paused job is 409 "The job isn't on."; a member is 403.
  - `an_admin_pausing_their_own_job_posts_no_notice` (the audit row is still written).
  - `a_pause_the_owner_already_undid_posts_no_notice`: `JobPausedByAdmin` invoked for a job that is on.
  - `a_pause_notice_handled_twice_is_posted_once`: the same message invoked twice.
  - `a_pause_leaves_a_started_run_to_finish`: a job whose run has a turn keeps its `Run`.
  - `the_owner_resumes_an_admin_paused_job_at_once` (in `JobEndpointTests`): `POST /api/jobs/{id}/resume` is 204; the job is `On`,
    `PausedBy` and `PausedWhy` null; the Jobs page row showed `pausedWhy` "Paused by an admin." and `canResume` true before.
  - `a_paused_one_time_job_whose_time_passed_cannot_be_resumed` (in `JobEndpointTests`, accepted, R2): 409 with `JobChanges.TimePassed`.
  - **The id audit, restated beside the new routes:**
    - `an_admin_who_owns_jobs_gets_the_fixed_404_on_another_persons_job_through_every_owner_route` (in `JobEndpointTests`, a Theory over
      pause, resume, run and delete): the admin owns a job of their own and reads the member's job id from `GET /api/admin/jobs`; every
      owner route answers the fixed 404 for it and changes nothing; control: the same route on the admin's own job succeeds. (The existing
      `another_persons_job_is_a_404_with_the_fixed_body`, `:152`, already has an admin row, but that admin owns no job and never saw the id.)
    - `an_admin_cannot_change_another_persons_job_from_chat_with_its_id` (in `JobToolTests`, beside
      `pausing_another_persons_job_is_refused`): in the admin's own private chat, `job_manage` update, pause, resume and delete with the
      member's id are refused as no such job, before any card; control: the admin's own job.
  - `the_job_messages_run_on_the_jobs_queue` gains a `JobPausedByAdmin` row; `MessageNameTests` gains its name.
  - Web app: `UsagePage.spec.ts`: `pause sends the row's id and refreshes the list`; `a paused or done job offers no pause`;
    `a pause answered 409 says so and refreshes`; `a pause answered 404 says so and refreshes`. `JobsPage.spec.ts`:
    `a job paused by an admin says so and offers resume`.
- [ ] **Step 2: Run** `*AdminJob*`, `*JobEndpoint*`, `*JobTool*`, `*JobRun*`, `*MessageName*`, the route tables; `pnpm test` → FAIL.
  **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Job*`, `*Leak*`, the full Web suite, `pnpm test && pnpm typecheck` → PASS. Codegen → both exit 0. Routing is
  checked on the live runtime (the queue test above), never with `describe-routing`. Screenshots as Task 6. **Mutation proofs:** drop the
  org check in `InOrgAsync` → `…cannot_name` red (another org's row); `JobGate` reads through `InOrgAsync` instead of `OwnedAsync` →
  `an_admin_who_owns_jobs_gets_the_fixed_404…` red; `JobManageTool` drops its owner check → `an_admin_cannot_change…from_chat…` red; a
  `PausedWhy` other than the constant → `…its_owner_is_told` red; drop the audit → the same test red; word every notice as the repeating
  one → `…worded_by_the_kind_of_job` red (the one-shot row); send the notice for the admin's own job → `…own_job_posts_no_notice` red;
  write the audit row in a separate commit → `…loses_the_version_check…` red; drop `State == Paused` from `Validate` → `…already_undid…`
  red; drop the stored-notice check → `…handled_twice…` red; clear `Run` on pause → `…started_run_to_finish` red; a resume that refuses an
  admin's pause (any check on `PausedBy`) → `…resumes…at_once` red.
- [ ] **Step 5: Commit** `feat(admin): an admin can pause one job; its owner is told and can resume it`

**Shapes:** wolverine-http-return-types (decision table: refusals from `LoadAsync`/`Validate`, "A fixed success with no body",
"Side effects: a tuple"); wolverine-handlers-declarative-persistence (`Update`, `Insert`; "Combining storage actions with other return types";
"Marten-specific: `IMartenOp`"); wolverine-handlers-a-frame-architecture ("Compound handler with validation (message handler)",
"Stopping processing with HandlerContinuation"); wolverine-messaging-resiliency-policies (the retry); marten-aggregate-handler-workflow
(the Briefs chat's lock, deviation already explained at `JobFailures.cs:40-41`).

**Delete:** nothing. `JobGate`'s doc (`Web/Jobs/JobGate.cs:9-15`) adds one line: an admin's routes are `Web/Admin/AdminJobs.cs` and
`AdminPauseJob.cs`, and the owner's routes stay the owner's alone whatever id they are given.

---

### Task 8 [Sonnet]: A guard: no admin answer carries content or a per-chat count

Spec §4.3, last row. After this task a field like the ones Tasks 2 and 3 removed cannot come back without a reviewed allowlist entry.
Starts after Tasks 3 and 7 have merged.

**Files:**
- Create: `tests/Meshstead.Web.Tests/Architecture/AdminAnswerTests.cs`.

**Interfaces:**
- **Which methods:** found by reflection over `Meshstead.Web`, as `ReturnTypeTests` finds endpoint methods (`IsEndpoint`,
  `Architecture/ReturnTypeTests.cs:69`: a method carrying a `WolverineHttpMethodAttribute`), kept when the method or its class carries
  `[Authorize(Policy = Policies.Admin)]`. **Vacuity check:** the count is pinned and equals the `Audience.AdminPolicy` rows of
  `EndpointAuthorizationTests.Audiences` (24 today, 27 after Tasks 1, 6 and 7), so the two lists cannot drift apart.
- **What is walked:** the method's return type, through `Task<>`, tuples, lists, dictionaries' values and nested records and classes of
  Meshstead's assemblies. Side-effect types are skipped (`IStorageAction<>`, `IMartenOp`, `OutgoingMessages`, messages cascaded from a tuple
  after the first element). An `IResult` cannot be walked: those methods are listed by name (`AgentPlatformPromptEndpoint.Get`,
  `UpdateAgentEndpoint.Put`, the two `ReturnTypeTests` already allows), with "its own tests pin its body".
- **The rule:** no property named (case-insensitive) `Title`, `Text`, `Body`, `Note`, `Instruction`, `Cron`, `Once`, `Check`, `Script`,
  `Reason`, `FileName`, `Path`, `Messages` or `Turns`. (`Schedule` is allowed: the admin job row carries the schedule in words, decision 5
  as revised; `Reason` is listed because the owner's row carries a stored sentence under that name.)
- **The allowlist:** `(type, property, reason)`, exact both ways (an entry that no longer matches fails, as `ReturnTypeTests.Allowed`
  does). Expected entries, each to be confirmed by reading the type: `SoulTemplate.Title` (a template shipped with the product,
  `Web/Admin/SoulTemplates.cs:8`). Anything else found is either removed from the answer or listed with its reason in the PR for review.

- [ ] **Step 1: Write the test.** On `origin/dev` after Tasks 3 and 7 it must pass with the allowlist; check it is not vacuous by
  temporarily putting `Messages` back on `AdminThreadRow`.
- [ ] **Step 2: Run** `*AdminAnswer*`, then the full Web suite → PASS.
- [ ] **Step 3: Mutation proofs:** add `int Messages` to `AdminThreadRow` → red; add `string Instruction` to `AdminJobRow` → red; add
  `string? Reason` to `AdminJobLast` → red (the walk goes into nested types); find no methods → the vacuity check red; leave a stale
  allowlist entry → red.
- [ ] **Step 4: Commit** `test(admin): no admin answer carries a title, text, a job's content or a per-chat count`

**Shapes:** none (reflection over the compiled assembly, as `ReturnTypeTests` reads it).

**Delete:** nothing.

---

## Copy (every new sentence a person reads)

| Where | Text |
|---|---|
| `Job.PausedWhy`, shown on the owner's Jobs page | Paused by an admin. |
| Notice in the owner's Briefs & alerts chat, a repeating job | An admin paused {name}. It won't run until it's resumed, which can be done on the Jobs page. |
| Notice in the owner's Briefs & alerts chat, a one-time job | An admin paused {name}. It can be resumed on the Jobs page. If its time passes while it is paused, it won't run; a new one can be made instead. |
| Usage page, Jobs card title | Jobs |
| Usage page, Jobs card description | Every job in the organization: whose it is, its agent, when it runs and how its last run went, and the tokens it used today. What a job does stays with its owner. Pausing a job tells its owner, who can turn it back on. To stop every job, use the switch above. |
| Columns | Owner · Agent · State · Schedule · Next run · Last run · Tokens today |
| State badge, next-run and last-run words | As the owner's Jobs page words them (`JobCard.vue:42-74`, moved to `jobWords.ts`) |
| Button, and its label for screen readers | Pause · "Pause this job of {owner}" |
| Toast after a pause (any job; whether its owner was told is the server's to know: not when the owner has left their private chat or it is archived; revised in review 1, F5) | Paused. |
| Toast after a 409 | It couldn't be paused just now: it may have just started a run, or already be paused. The list now shows where it stands. |
| Toast after a 404 | That job is no longer there. The list has been updated. |
| Toast after any other failed pause (Task 7) | The server's own sentence, or, with none: It could not be paused. |
| Header of the Jobs card's last column (Task 7, the house pattern: the action's name, as "Take back" on Always allowed) | Pause |
| Empty state | No jobs yet. / When someone sets up a scheduled job, it is listed here. |
| Read failure | The jobs could not be loaded. [Try again] |
| Admin's room chat line | Started {date}, {time} |

## Tests to run

- Per task: the classes named in its Step 2 and Step 4, then the **full Web suite** before every commit. The web app
  (`pnpm test && pnpm typecheck`) for Tasks 2, 6 and 7.
- Always through `remote-test.sh` on APPSVR2, in the foreground. One run at a time per worktree; never start a second copy while one
  is going (check with `ps` before starting, as the "subagents run foreground only" note warns).
- Codegen (`codegen write`, then `codegen test`) on a scratch copy after Tasks 1 to 7, both exit 0.
- A reviewer re-runs every mutation of Tasks 5 and 7 on the reviewer's own copy (T3), and samples the others.

## Deferred (not this slice)

- A web screen for the org audit and the room audit. Both are read routes only.
- Decision 11 (remove `GuestsSeeEarlierFiles`): slice 3. Decision 13 (agent tagging on by default): slice 4.
- The tag rules screen, and the admin's view of room jobs (slice 5 changes `Job`).
- Groups (spec §7): no slice; new slices take lists of people rather than hard-coding them.
- Hub delta's one-second membership cache (spec §1.3, accepted in code).

## What can we delete?

- `AdminThreadRow.StartedBy`, `.Messages`, the per-chat starter read, and the batch message count with its three tests (Task 2).
- `ThreadDeletionRow`, `ThreadDeletion.Messages` and `.Turns`, two count queries per deleted chat, and the last `CountMessagesAsync` (Task 3).
- `HiddenSkills`, `HiddenSkillsRow`, `SkillStore.Counted`, and the `AuthorNames` load on the skills list (Task 4).
- `RoomChats.vue`'s `people` prop.
- Not added: a handle for jobs, a projection or an index for the admin read, a runs-per-day figure, a second schedule formatter, a run
  table, a delete or edit for admins, a second pause type.

## Decided in this plan (default; Jeff can override)

1. **The job table is on the Usage page,** under the switch: one place for what is spending tokens and how to stop it.
2. **Most tokens today first,** so a runaway job is at the top.
3. **One `OrgAudit` document with one read route,** shaped as the room audit, ids only, no web screen yet.
4. **`ThreadDeletion` keeps no counts** (Task 3), because nothing reads them after the list goes.
5. **An admin pausing their own job posts no notice** (as an admin taking back their own standing rule tells nobody).
6. **A pause leaves a started run to finish,** as an owner's pause does. The switch is the hard stop, and the card says so.
7. **All six turn-scoped hub sends go to the audience** (Task 5), not only failure detail and tool activity, so a person added mid-turn
   never sees a bubble for a turn that was not speaking to them.

**Owner rulings this plan applies:** decision 5 as revised 2026-11-17 (operating facts, not content); R1 (the admin role in the app is
the threat model; the plain job id); R2 (a paused one-time job whose time passes is not resumed; the notice says so); R3 (the operator
statement and the groups paragraph in the spec); and, from decision 5, that an owner can resume an admin's pause at once.

## Questions for the owner

None open.

## Risk, and what was not verified

The risk is low and sits in two places. Task 7 adds a route that pauses another person's job and a handler that writes into the
owner's Briefs chat under its lock; it reuses `JobChanges.Pause`, `JobScene.LoadAsync` and `JobFailures.Post` unchanged, its retry and
stored-notice check mirror `JobRunEndedHandler`, and the job ids now on an admin's screen are covered by the restated owner-route and
tool tests. Task 3 removes two stored fields. The job view shows a job's schedule, next run and outcome to admins and none of its
content; a one-time job's date is therefore visible to admins, which is accepted. Not verified, because no code was built or run for
this plan: that Wolverine.HTTP 6.64.0 accepts a three-element side-effect tuple under `[EmptyResponse]` (the repo has two-element ones,
`SetRoomPeople.cs:77`), and that old `ThreadDeletion` rows with the two removed keys load (System.Text.Json's default, not run here).
The web client was read only where it shows a changed row (`RoomChats.vue`, `UsagePage.vue`, `JobCard.vue`, `jobsApi.ts`) and where
a hub message lands (`chat/store.ts`, for Task 5's check); a grep found no other consumer of the changed answers. Hindsight was not
searched before naming the tests: its tools were not available in the sessions that wrote this plan.

## What changed in revision 2

- **Threat model (R1):** stated at the top. Removed: the figures-only SQL projection and its test, the `Job.OrgId` index and its
  `IndexUsageTests` row, the one-way handle and its scan, and the "not in a log line" binding (job messages already tag spans with
  `job.id`, `Program.cs:314`). The admin rows and the pause use the plain job id; Task 7 audits every route that takes one and restates
  the 404 test for an admin who owns jobs. Task 6 is now Sonnet. T3 review is for Tasks 5 and 7 only.
- **Decision 5, revised by the owner 2026-11-17:** the admin row shows the schedule in words, next run and last run (outcome and
  lateness) in place of runs per day, built from the owner page's own row (`JobRowView.Of`) and words (`jobWords.ts`). Runs per day is gone.
- **R2:** the one-time notice wording, its test row, and the accepted `TimePassed` row.
- **Order:** 1 → 6 → 7 and 2 → 3, with 8 last; 4 and 5 run alongside anything.
- **Citations:** `JobChanges.cs` lines corrected (`:14-22`, `:28-41`, `:16`); what happens to a run under way, by where it is.
- **Tests added:** a pause that loses the version check; a pause when the owner has left their private chat; failed-pause web rows and copy.
- **Task 8** finds admin methods by reflection, as `ReturnTypeTests` does, not through endpoint metadata.
- **Task 1:** `OrgAudit.Handle` is `JobId`, with the rule that later kinds add no more nullable columns.
- **Task 5:** a web check for a reply whose turn a late joiner never saw start.
- **Spec:** §0 and §3.1 invariant 8, §3.7's table and id line, §3.10 example 1, §4.3, §6, §7 item 10 and the groups paragraph, §8 decision 5.
