# Authority and Audience, Slice 3, Guest History: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer brief and Block 2 into every review prompt.

Revision 1, on `origin/dev` **12516a3**. Docs only: no code was built or run for it.

**Goal:** A guest reads a shared room's history only from when they joined it. Members see history. There is no switch and no
exception: the org setting that let guests see earlier files is removed. The rule is by kind (spec §3.6): a person's message, a
job's post, a chat's title and a room notice are read by the guest's join time; anything a turn wrote (a reply, a shared file, a
skill notice, a card, a summary) is read by a guest only when the guest was in that turn's audience and has been in the room since
before the turn started. While a guest is listening, the agent is given nothing from before the guest joined, and it is told so in one
fixed line.

**Threat model (owner, R1 of slice 1).** This slice protects against other room members and the guest role **in the web app**: what a
guest can learn through its routes, its hub connection and the agent's replies. It does not protect against a person with host or
database access.

**Evidence:**
- **Sources.** The spec is `docs/superpowers/specs/2026-11-18-authority-and-audience-design.md`: §0 (findings, build order item 3),
  §1.3 F2, §3.5 (the fixed-sentence model), §3.6 (guests, binding), §3.10 example 2, §4.1 row 1, §4.3 ("a guest test per kind",
  "fail closed"), §5 slice 3, §5.1 (the guest flags stay; `GuestsSeeEarlierFiles` is removed here), §7 risk 5, §8 decisions 3 and 11.
- **Read on `origin/dev` 12516a3.** Every path, line and symbol below was read there. The spec's citations for this slice still hold:
  `Core/Artifacts/ChatArtifactStore.cs:77-79`, `Core/Rooms/RoomOwnership.cs:18,24,40`, `Agent/Turns/CompactThreadHandler.cs:143`,
  `Tools/Lists/ListStore.cs:97`, `Core/Skills/SkillReach.cs:118`, `Core/Visibility/VisibilityPolicy.cs:34-38,40-43`,
  `Web/Chat/PostMessage.cs:67`.
- **What the code does today (the finding, confirmed).**
  - A person's message is stored room-scoped (`PostMessage.cs:64-67`), and an agent's reply is stored with the room scope from
    `TurnOutputs.For` (`Agent/Turns/DecideNextHandler.cs:373-379`). `VisibilityPolicy.CanSee` lets every current room member read a
    room-scoped record (`VisibilityPolicy.cs:34-38`), guests included. So `GET /api/threads/{threadId}/messages`
    (`Web/Chat/ReadMessages.cs:23-32`) returns a guest every earlier message, and the hub pushes every new one
    (`Web/Chat/HubTurnNotifier.cs:150`).
  - **The prompt side has the same gap.** A turn's context is read for its whole audience (`DecideNextHandler.cs:193`), and the same
    `UsableFor` test (`MartenConversationReader.cs:45`) passes every earlier room message for a guest. So today, while a guest listens,
    the agent is given the room's full message history, and the earlier tool steps that answer it. Only the summary is held back,
    unless it was built with a guest (`MartenConversationReader.cs:129,135`). This slice changes that through the reader (Task 4); it
    is not only documented.
  - **A turn pinned before the guest joined** keeps its audience (`Agent/Turns/RunTurnHandler.cs:82-83`, `TurnContextBuilder.cs:69`), so
    its reply is written from full history and posted after the join, room-scoped: the guest reads it.
  - **A guest can come back into a running turn.** The audience at each step is the pinned list less anyone not in the room now
    (`TurnContextBuilder.cs:16,69`; `TurnLoader.cs:127-128`). Someone who left and rejoined is back in it. And a guest added after a
    message was posted but before its turn started (the turn waited behind another) is pinned into its audience, though the message is
    from before their join.
  - **The join time.** `Room.JoinedAt` (`Core/Rooms/Room.cs:24`) is stamped by `RoomOwnership.Join` (`RoomOwnership.cs:15-19`) and
    removed by `Remove` (`:21-25`), so leaving and rejoining resets it. `RoomUpgrade` stamped it only for shared rooms that had no owner
    (`Web/RoomUpgrade.cs:24-26`); a private room has none (`Web/Chat/PrivateRoom.cs:26-34`). No route changes an org role.
- **Found while planning** (not in the spec):
  - `Web/Chat/HubTurnNotifier.cs:71-83` sends a file or skill-change part to every room member who passes the file rule, not to the
    turn's audience: a guest who joined mid-turn receives a part the turn wrote from full history.
  - `ThreadCompacted` and `ThreadSummaryRecord` mark only whether a guest was present (`Core/Rooms/TurnStepEvents.cs:169`,
    `ThreadSummaryRecord.cs:22`). A summary built with a guest **before this slice** was built from full history, so the flag alone
    cannot keep it from a guest's turn afterwards. Task 4 adds one field so old ones read as unusable.
  - Chat titles are a person's words, typed when the chat starts (`Web/Chat/StartThread.cs:41,49`), and reach a guest through the chat
    list (`Web/Chat/ListThreads.cs:45`) and as folder names in a download (`Web/Lifecycle/DownloadZip.cs:71,119`).
  - `artifact_read` reads a kept tool result by id for the whole audience (`Tools/Artifacts/ArtifactStore.cs:27-34`); the tools module
    may not see turns (`ToolsModuleTests`), so it cannot apply the turn rule (Task 6 narrows it instead).
  - No notification route and no search route exist. The hub has no catch-up or replay on join (`Web/Chat/ChatHub.cs:32-40`): a page
    re-reads history over HTTP.

**Architecture:**
- **One rule, `GuestHistory`** (new, `src/Meshstead.Core/Visibility/GuestHistory.cs`, namespace `Meshstead`, beside `VisibilityPolicy`).
  Pure. It answers, for one person, one shared room and one thing: may this guest read it? It is called by each document's one reader
  (`ReadPathTests`): the conversation reader, the file store, the skill store's thread notices, the card authority; and by the three room
  reads that have no store (chat titles, room notices, the turn audience). No route decides it for itself.
- **The join times come with the org snapshot.** `MartenOrgSnapshotSource` already loads every live room of the org for each read
  (`Core/Orgs/MartenOrgSnapshotSource.cs:22`). It also copies each shared room's guests' join times into the snapshot. A thread read
  costs no extra query for them.
- **A turn's witness.** For things a turn wrote, the rule needs who the turn spoke to and when it started. Both are on its
  `TurnRecord` (`Core/Rooms/TurnRecord.cs`, `Audience`, `StartedAt`). One loader reads them for a page of records in one
  `LoadManyAsync`, only when someone the read is for is a guest of that room.
- **The audience follows the same rule.** A guest who joined after a turn's message was posted, or rejoined since, is not in that
  turn's audience (Task 3). So a turn a guest hears is always one whose whole context the guest may read, and a reply a guest may read
  was never written from earlier history.
- **The org setting goes.** `Organization.GuestsSeeEarlierFiles`, its two admin routes, its snapshot field, the admin card and its copy
  are deleted (decision 11). Stored org rows that still carry the key load as before.

**Tech Stack:** .NET 10, WolverineFx 6.64.0 (Wolverine.HTTP), Marten 9.59.0, xunit.v3 + Shouldly + Alba on real Postgres;
Vue 3 + Vitest, shadcn-vue components in `web/src/shared/ui`.

## Global Constraints

- **Branches.**
  - Each task gets a worktree from a freshly fetched `origin/dev`, created once its dependencies have merged. Branch
    `feat/authority-s3-<n>`; the PR goes to `dev`. Never stack branches, never push `dev`/`main`, never merge.
  - **Order** (the edges are shared files or behaviour, named in each task):
    - **1 → 3 → 4 → 5.** 3 needs 1's rule; 4's "message before the join, turn after it" tests need 3's audience; 4 and 5 share
      `HubTurnNotifier.cs`; 5 removes the snapshot field 1 sits beside (`OrgSnapshot.cs`, `MartenOrgSnapshotSource.cs`).
    - **2** shares no file with any other task and may run alongside anything; it must merge **before 4**, so no guest in an older
      room loses the messages after the upgrade when 4 ships.
    - **1 → 6 → 7.** 6 needs only 1; 7 (web) reads 6's new `ThreadView` field.
    - **8** starts once 3 to 7 have merged.
  - Every task ships alone: each leaves the app working and no guest read wider than before.
- **Tests first, with named mutation proofs.**
  - Watch each test fail for the stated reason before writing the code.
  - Break each guarded line. Its named test must go red while its control stays green. Restore the line, and list each break, its red
    test and its green control in the PR.
  - **A test that cannot fail on the bug it is named for is a finding, not a nit.** So no line is added that no test can show matters:
    steps and the by-id read follow the message they belong to (Task 4 says why) and get no second check.
  - Every server row guards other people's privacy (spec §0 floors), so every server row gets a full proof. The web rows (Task 7) get
    sampled ones.
- **Test data.** Task 1 adds `tests/Meshstead.Web.Tests/GuestTestData.cs`: `f.AddGuestToRoomAsync(admin, room, guest)` (through
  `PUT /api/rooms/{roomId}/people`, so the join is stamped by the fixture's `TestClock`), `f.PostAsAsync(person, thread, text)` (through
  `POST /api/threads/{threadId}/messages`, stamped by the same clock), and `f.SecondGuestAsync(admin)` (one more guest, named
  "Second guest"). Later tasks use these and the existing fixtures (`FamilyAsync`: an admin, a member, a guest, shared room `G`; the
  `TestClock` and `ClockAt`; `FakeChatClient.HoldCall`; `SetRoomPeopleAsync`). `SeedMessageAsync` stamps the wall clock
  (`RoomTestData.cs`), so a test about join time never mixes it with the fixture clock. No personal names are added.
- **Commands** (foreground only; never start a second copy of a run that is still going). `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh`.
  - Core, one class: `$R <wt> tests/Meshstead.Core.Tests --filter-class "*X*"`.
  - Web, one class: `$R <wt> tests/Meshstead.Web.Tests --filter-class "*X*"`. Then the full Web suite before every commit:
    `$R <wt> tests/Meshstead.Web.Tests`.
  - Web app: `cd <wt>/web && pnpm test && pnpm typecheck` (Tasks 5 and 7).
  - **Codegen,** after any task that adds, removes or changes an endpoint or a handler (3, 4, 5, 6), on a scratch copy so the worktree
    never holds generated code:
    `S=$(mktemp -d)/cg-<n>; rsync -a --delete --exclude bin --exclude obj --exclude node_modules --exclude .git <wt>/ $S/ && cd $S/src/Meshstead.Web && dotnet run -- codegen write && dotnet run -- codegen test`.
    Both must exit 0. Paste both exit codes in the PR. (`describe-routing` cannot be used: WolverineFx 6.64 refuses it once a recurring
    schedule is registered.)
- **Wolverine idiom first.** Every shape names its skill and section. A departure carries `// Idiom deviation: <why>` at the code and in
  the report. This slice adds no endpoint and no handler; it changes pure rules, one reader, one store, one projection's event, and
  deletes two endpoints. One endpoint per file (`LayoutTests`); no `IResult` (a diff that touches `ReturnTypeTests`' allowlist is a
  review finding); no `[Entity]` on a guarded document (`ReadPathTests.DeclarativelyGuarded`).
- **Stored shapes.** One event field appended with a default (`ThreadCompacted.HistoryFromJoin`, Task 4) and its projection's copy; one
  document property removed (`Organization.GuestsSeeEarlierFiles`, Task 5). No index, no new document, no new message type.
- **Product copy.** Neutral words (org, room, person, team, admin, owner, guest, member), never "household", no first person, plain
  sentences. Every new sentence is listed under "Copy" below; a task may not invent another without adding it there.
- **Review.** Every task gets an Opus review with an **Idiom verdict** in the PR template. Tasks 3, 4 and 5 also get a T3 deep review
  that re-runs every mutation (3 changes who a turn speaks to; 4 changes what every history read and every prompt holds and appends a
  stored event field; 5 removes a stored setting). Green CI is not review.
- **Who implements.** As marked. Pi takes Task 7 (web, mechanical, sampled proofs) by the "mechanical work goes to Pi" default; Claude
  reviews its diff and re-runs every gate. Every other task needs full mutation proofs on APPSVR2, which a reviewer re-runs, so Pi is not
  used for them.
- **Hindsight** was not searched before naming the tests: its tools were not available in the session that wrote this plan. Each
  implementer calls `hindsight_search_knowledge_pages` for "guest" and "join time" before writing a test, and says what it found.

**Shared files** (merge in task order):
- **`src/Meshstead.Core/Orgs/OrgSnapshot.cs`, `src/Meshstead.Core/Orgs/MartenOrgSnapshotSource.cs`:** Task 1 adds `GuestJoins`; Task 5
  removes `GuestsSeeEarlierFiles`.
- **`src/Meshstead.Web/Chat/HubTurnNotifier.cs`:** Task 4 changes `MessagePosted` (`:136-165`); Task 5 changes `TurnPart` (`:71-83`).
- **`tests/Meshstead.Web.Tests/Api/WireSurfaceTests.cs`** (`Routes`, count pinned at `:132`, 85 on 12516a3),
  **`Architecture/EndpointAuthorizationTests.cs`** (`:67`, `:77`) and **`Architecture/CallerMiddlewareTests.cs`** (`:284`, `:295`): Task 5
  removes `GET` and `PUT /api/admin/room-settings`, so the count drops by two from whatever `origin/dev` pins when its branch is cut.
  **Slice 1 Task 7** adds a route to the same three tables, and **slice 1 Task 8** pins the number of admin answer methods
  (`AdminAnswerTests`); whichever merges second rebases and restates the numbers.
- **`web/src/features/admin/api.ts`:** Task 5 removes `RoomSettings` (`:76-79`); slice 1 Task 7 adds the admin pause. Either order;
  the second rebases.
- **`tests/Meshstead.Web.Tests/GuestTestData.cs`:** created by Task 1, used by every later task, changed by none.

## Binding points (each binds every task it names)

- **All tasks: the rule, exactly.** For a person `p`, a shared room `r` and a thing posted or made at `at`:
  - `p` is not a guest of `r` (a member, an admin, or `r` is a private room): the rule does not apply; today's checks decide.
  - Otherwise let `since` be `p`'s join time in `r`; **a missing join time is "nothing earlier"**, never the oldest possible
    (`RoomOwnership.cs:40`'s default is not reused).
  - A person's message, a job's post, a chat's title (at the chat's start) and a room notice: readable when `at >= since`.
  - Anything a turn wrote: readable when `p` is in the turn's stored audience **and** `since <= ` the turn's start. A turn with no
    record, no stored audience or no start time is readable by no guest (fail closed).
  - It only ever narrows what `VisibilityPolicy`, the file rule, the card rule and the guest flags already allow. Nothing here widens.
- **Tasks 3, 4: one audience rule.** A guest is in a turn's audience only when their join time in the room is at or before the time its
  message was posted. This holds where the audience is pinned (`RunTurnHandler.cs:82-83`, via `TurnContextBuilder.Build`), at every
  later step (`TurnLoader.cs:70`), in the end notice's context (`TurnLoader.cs:127-128`) and in the running-turns list
  (`ListRunningTurns.cs:72`). Members are unchanged.
- **Tasks 4, 5, 6: per room.** A guest's join time in one room never decides a read in another. A record shared with a guest from
  another room is still read only by someone in that room now (`MartenConversationReader.cs:59-76`, `ChatArtifactStore.cs:61-68`).
- **Task 5: no exceptions.** After it, nothing in `src/` or `web/src/` names `GuestsSeeEarlierFiles` or `guestsSeeEarlierFiles`
  (a grep in the PR), and a stored org row with the key loads.
- **All tasks: the flags stay** (spec §3.6, §5.1). `WrittenWithoutGuest` on lists, workspaces, files and skills, `BuiltWithGuest` on
  cards and summaries, `AudienceHasGuest` on tool calls and `GuestVisible` on org records keep their meaning and their checks. Folding
  them is not scheduled.

---

### Task 1 [Sonnet]: The rule, and the join times in the org snapshot

Why first: every later task calls it. Shippable alone: it adds a pure rule and a snapshot field, and changes no answer.

**Files:**
- Create: `src/Meshstead.Core/Visibility/GuestHistory.cs` (namespace `Meshstead`); `src/Meshstead.Core/Rooms/TurnWitnesses.cs`
  (namespace `Meshstead.Rooms`).
- Modify: `src/Meshstead.Core/Orgs/OrgSnapshot.cs` (`:5-20`); `src/Meshstead.Core/Orgs/MartenOrgSnapshotSource.cs` (`:14-36`).
- Test: Core `GuestHistoryTests.cs` (new, beside `VisibilityPolicyTests.cs`); Web `Leak/GuestSnapshotTests.cs` (new);
  `tests/Meshstead.Web.Tests/GuestTestData.cs` (new, see Global Constraints).

**Interfaces:**
- **`OrgSnapshot`** gains, after `Zones`, `IReadOnlyDictionary<RoomId, IReadOnlyDictionary<PersonId, DateTimeOffset?>>? GuestJoins = null`:
  for each **shared** room, each guest listed in it who is in the org, with their join time, or null when the room has none for them.
  A private room has no entry. Its doc says so, and that a snapshot built without it (`null`) reads every guest as having no join time
  anywhere (fail closed). `GuestsSeeEarlierFiles` stays until Task 5.
- **`MartenOrgSnapshotSource.GetAsync`** fills it from the rooms it already loads (`:22`): `r.Kind == RoomKind.Shared`, people in the
  org whose role is `Guest`, `r.JoinedAt.TryGetValue(p, out var at) ? at : null`. No new query. The unknown-org branch (`:14-17`) passes
  an empty map.
- **`public sealed record TurnWitness(IReadOnlyCollection<Guid>? Audience, DateTimeOffset? From)`** in `GuestHistory.cs`: who a thing's
  turn spoke to, and the moment from which a guest must have been in the room. `public static TurnWitness Unknown { get; } = new(null, null);`
- **`public static class GuestHistory`:**
  - `DateTimeOffset? Since(OrgSnapshot org, RoomId room, PersonId person)`: null when `person` is not a guest of `room` (not a guest
    in the org, or `room` has no entry: a private room, or a room they are not in); otherwise their join time, or
    `DateTimeOffset.MaxValue` when it is missing or `GuestJoins` is null and the person is a guest. (A guest in the org with a null map
    reads as `MaxValue` in every room, a private one included: fail closed for a hand-built snapshot.)
  - `bool MayRead(PersonId viewer, RoomId room, DateTimeOffset at, TurnWitness? writtenBy, OrgSnapshot org)`: the rule of the binding
    point. `writtenBy` null means a person's or a job's thing (by time); otherwise by `writtenBy.Audience` containing `viewer` and
    `since <= writtenBy.From`, and `at >= since`.
  - `bool MayAllRead(IReadOnlySet<PersonId> audience, RoomId room, DateTimeOffset at, TurnWitness? writtenBy, OrgSnapshot org)`:
    every person in it may.
  - `bool Hears(PersonId person, RoomId room, DateTimeOffset messageAt, OrgSnapshot org)`: `Since(...) is not { } s || s <= messageAt`.
  - `bool AnyGuest(IReadOnlySet<PersonId> audience, RoomId room, OrgSnapshot org)`: someone in it has a `Since`.
  - `DateTimeOffset? Earliest(IReadOnlySet<PersonId> audience, RoomId room, OrgSnapshot org)`: the latest `Since` among them, or null
    (what the reader's SQL may narrow by).
- **`public static class TurnWitnesses`** (`TurnWitnesses.cs`):
  - `Task<IReadOnlyDictionary<Guid, TurnWitness>> LoadAsync(IQuerySession q, IEnumerable<Guid> turnIds, CancellationToken ct)`: one
    `LoadManyAsync<TurnRecord>`; each to `new TurnWitness(record.Audience, record.StartedAt)`; an id with no record is absent.
  - `TurnWitness? For(MessageRecord m, IReadOnlyDictionary<Guid, TurnWitness> turns)`: null for `AuthorKind.Person` and
    `AuthorKind.Job`; for `AuthorKind.Agent`, its turn's witness, or `TurnWitness.Unknown` when it has no `TurnId` or no record. The one
    place a message's kind is turned into a writer.

- [ ] **Step 1: Failing tests.**
  - Core `GuestHistoryTests` (a snapshot built by hand, with `GuestJoins`):
    - `a_member_is_never_held_back`: a member of the room, a thing from before anyone's join, both kinds → true.
    - `a_guest_reads_a_persons_message_from_their_join_time_on`: `at = since - 1 tick` false; `at = since` true.
    - `a_guest_reads_nothing_when_their_join_time_is_missing`: entry null → false for `at = DateTimeOffset.MaxValue - 1 day`.
    - `a_guest_reads_a_turns_work_only_if_they_were_in_its_audience`: not in `Audience` → false though `at` is after the join.
    - `a_guest_who_came_back_after_a_turn_started_does_not_read_its_work`: in `Audience`, `From < since` → false; control `From == since` → true.
    - `an_unknown_turn_is_read_by_no_guest`: `TurnWitness.Unknown` → false; a member → true.
    - `a_guests_private_room_is_theirs`: no entry for a private room → `Since` null → true.
    - `join_times_are_per_room`: an early join in room A does not let the guest read room B's earlier message.
    - `a_snapshot_without_join_times_reads_every_guest_as_new`: `GuestJoins` null → false for a guest, true for a member.
    - `a_guest_hears_a_turn_only_for_a_message_from_after_their_join` (`Hears`), with the member control.
  - Web `GuestSnapshotTests`:
    - `the_snapshot_holds_each_shared_rooms_guests_and_when_they_joined`: `FamilyAsync`, the guest added to `G` at a set clock time; the
      snapshot's `GuestJoins[G][guest]` is that time; the admin and the member are not in it; the admin's private room has no entry.
    - `a_guest_who_left_and_came_back_has_the_new_join_time` (`SetRoomPeopleAsync` twice, the clock moved between).
    - `a_guest_listed_without_a_join_time_reads_as_none` (a room stored straight with the guest in `People` and not in `JoinedAt`).
- [ ] **Step 2: Run** `*GuestHistory*`, `*GuestSnapshot*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*VisibilityPolicy*`, `*Leak*` and the full Web suite → PASS. **Mutation proofs:** compare `at > since`
  → `…from_their_join_time_on` red (the `at = since` row); read a missing time as `MinValue` → `…time_is_missing` red; drop the audience
  check → `…were_in_its_audience` red; drop `since <= From` → `…came_back_after…` red; read `Unknown` as a member → `…unknown_turn…` red;
  give private rooms an entry → `…private_room_is_theirs` red; key times by person only → `…per_room` red; treat a null map as "no
  guests" → `…without_join_times…` red; fill members into `GuestJoins` → `…shared_rooms_guests…` red (the member assert).
- [ ] **Step 5: Commit** `feat(guests): one rule for what a guest may read, and their join times in the org snapshot`

**Shapes:** wolverine-handlers-pure-functions ("The design philosophy"; "Return values as testable outputs"): the rule is a pure
function over a snapshot; the one load is a plain Marten `LoadManyAsync` by id, which `ReadPathTests` allows for every document.

**Delete:** nothing.

---

### Task 2 [Sonnet]: Every guest in a shared room gets a join time

The read side treats a missing time as "nothing earlier" (Task 1). This task makes that concrete once, so no guest of an older room is
cut off from what is said after the upgrade. Runs alongside anything; merges before Task 4.

**Files:**
- Modify: `src/Meshstead.Web/RoomUpgrade.cs` (`:8-56`); `src/Meshstead.Core/Rooms/RoomOwnership.cs` (doc `:10-14`);
  `src/Meshstead.Core/Rooms/Room.cs` (doc `:23`).
- Test: Web `Api/RoomOwnershipApiTests.cs` (beside `an_upgrade_leaves_a_room_that_already_has_an_owner_alone`, `:150`).

**Behaviour:** At startup, after the existing owner pass, every **shared** room that lists a **guest** with no `JoinedAt` gets one for
that guest: the upgrade's time. That guest then reads the room from the upgrade on: nothing earlier, as decided. Members without a date
are left alone, so the hand-on order (`RoomOwnership.cs:40`) does not change. Private rooms are left alone. A second run changes nothing.
A room in an org with no admin is still stamped (no owner is needed for this). The log line counts the rooms changed, by id only.

**Interfaces:** `RoomUpgrade.RunAsync` keeps its signature; it returns the rooms changed by either pass. The second pass reads
`Room`s with `Kind == Shared` and `DeletingAt == null`, the org's guests (`Person.Role == Guest`) in one query, and stores only rooms it
changed, in the same session and commit as the owner pass.

- [ ] **Step 1: Failing tests:**
  - `an_upgrade_gives_a_guest_with_no_join_time_the_upgrades_time`: a shared room stored with a guest in `People` and not in `JoinedAt`;
    after `RunAsync` under `ClockAt(t)`, `JoinedAt[guest] == t`.
  - `an_upgrade_leaves_a_members_missing_join_time_alone` (control for "guests only").
  - `an_upgrade_leaves_a_guests_existing_join_time_alone`.
  - `a_second_upgrade_changes_nothing` (returns 0, the time is unchanged).
  - `a_guest_stamped_by_the_upgrade_reads_from_then_on`: after Task 1 is on `dev`: a message posted before the upgrade is not in the
    guest's `GET …/messages` answer once Task 4 is merged. **Until Task 4 merges, this row is written as a snapshot check** (`Since` is
    the upgrade's time); Task 4 adds the HTTP assert.
- [ ] **Step 2: Run** `*RoomOwnershipApi*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same and the full Web suite → PASS. **Mutation proofs:** stamp members too →
  `…members_missing_join_time_alone` red; overwrite an existing time → `…existing_join_time_alone` red; skip rooms that already have an
  owner (as the owner pass does) → `…upgrades_time` red (its room has an owner); stamp on every run → `…second_upgrade…` red.
- [ ] **Step 5: Commit** `fix(rooms): every guest of a shared room has a join time`

**Shapes:** none (a hosted startup routine over a Marten session, as today).

**Delete:** nothing. The doc of `RoomOwnership.Join` (`:10-14`) drops "only reachable before the startup upgrade" for guests and says
a member's missing date still reads as oldest for hand-on only.

---

### Task 3 [Opus]: A guest who joined after a turn's message is not in its audience; the agent is told a guest is listening

**Files:**
- Modify: `src/Meshstead.Agent/Turns/TurnContextBuilder.cs` (`:11-16` `Pins`, `:32-74` `Build`); `src/Meshstead.Agent/Turns/TurnLoader.cs`
  (`:114-132` `NoticeContextAsync`); `src/Meshstead.Web/Chat/ListRunningTurns.cs` (`:63-73`); `src/Meshstead.Agent/Turns/PromptBuilder.cs`
  (the tail); `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (`:216-228`, the `PromptBuilder.Build` call).
- Test: Core `TurnContextBuilderTests.cs`, `PromptBuilderTests.cs`; Web `Leak/TurnAudienceTests.cs`, `Api/RunningTurnsTests.cs`,
  `Api/HubTests.cs`.

**Behaviour:**
- A guest of the room is spoken to by a turn only when their join time in the room is at or before its message's `At`
  (`GuestHistory.Hears`). So: a guest added after the message was posted, even before the turn started, is not in the pinned audience; a
  guest who left and came back, at any point after the message, is not in any later step's audience; a guest with no join time is in
  none. Members are spoken to exactly as today.
- A guest left out this way gets none of the turn's hub sends (they go to `ctx.Audience`, slice 1 Task 5, `HubTurnNotifier.cs:28-112`),
  is not shown it on the running-turns list, and gets no end notice for it.
- **The speaker.** If the person a turn acts for is a guest who left and came back after posting the message, the turn does not run:
  `Build` throws as for a speaker no longer in the room (`:56-57`), and the turn ends with the existing notice for that.
- **What the agent is told.** When the audience holds a guest of the room, the prompt's tail gets one fixed line (Copy). Never in the
  head, so the cached head is unchanged. No other prompt change: what the agent is given is the reader's (Task 4).

**Interfaces:**
- `Build(...)`: the audience line (`:69`) adds `.Where(p => GuestHistory.Hears(new PersonId(p), new RoomId(room.Id), trigger.At, c))`; the
  speaker check (`:56-57`) also refuses a speaker who does not `Hears`.
- `Pins` becomes `Speaks(IReadOnlyCollection<Guid>? pinned, Guid person, RoomId room, DateTimeOffset messageAt, OrgSnapshot org)`:
  `(pinned is null || pinned.Contains(person)) && GuestHistory.Hears(...)`. Its doc: the one rule `Build`, the notice context and the
  running-turns list read the audience by.
- `NoticeContextAsync`: loads the trigger by id (`LoadAsync<MessageRecord>`, allowed) and the org snapshot, and filters with `Speaks`.
  A trigger that is gone: the audience is the members alone (no guest is told of a turn whose message nobody can read).
- `ListRunningTurnsEndpoint.Get`: loads the listed turns' triggers in one `LoadManyAsync<MessageRecord>` and the snapshot
  (`IOrgSnapshotSource`), and lists a turn only when `Speaks`. The gate is unchanged.
- `PromptBuilder.Build(..., bool guestListening = false)`; `DecideNextHandler` passes `GuestHistory.AnyGuest(ctx.Audience, ctx.Room, org)`.

- [ ] **Step 1: Failing tests:**
  - Core `TurnContextBuilderTests`: `a_guest_added_after_the_message_is_not_in_the_audience` (control: added at the message's time is);
    `a_guest_who_came_back_after_the_message_is_not_in_the_audience`; `a_guest_with_no_join_time_is_in_no_audience`;
    `a_member_added_after_the_message_is_spoken_to_as_before` (control: members unchanged);
    `a_turn_for_a_guest_who_came_back_since_posting_does_not_run`.
  - Web `TurnAudienceTests` (the turn held with `HoldCall`; the clock moved with `ClockAt`):
    - `a_guest_added_while_a_message_waits_for_its_turn_is_not_pinned`: the first turn holds the chat, a member posts, the guest is added,
      the first turn is released; the second turn's `TurnStarted.Audience` lacks the guest; the member's next message, after the join,
      starts a turn whose audience has them (control).
    - `a_guest_who_leaves_and_comes_back_during_a_turn_is_not_spoken_to_again`: the guest is in the pinned audience, leaves at step 1,
      comes back; the step-2 context (`f.Model.Calls[1]`) was read for an audience without them (no guest line in the tail), and they get
      no `turnDelta`, `toolStarted` or `turnCompleted` for it (`HubTests` helpers, after a fence).
  - Web `RunningTurnsTests`: `a_guest_added_after_the_message_is_not_shown_its_turn_running` (control: the member is).
  - Web `HubTests`: `a_turn_whose_guest_came_back_ends_without_telling_them` (`turnFailed` from the notice context: the held call throws
    after the guest came back; the guest gets nothing, the member gets the plain message).
  - Core `PromptBuilderTests`: `a_guest_listening_adds_the_fixed_line_to_the_tail_only` (head bytes equal with and without);
    `no_guest_no_line`.
- [ ] **Step 2: Run** `*TurnContextBuilder*`, `*PromptBuilder*`, `*TurnAudience*`, `*RunningTurns*`, `*Hub*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*EngagedWork*`, `*OptionalTurn*`, `*ToolTurn*`, `*Listening*`, `*JobRun*`, `*PlatformPrompt*` and the full
  Web suite → PASS. Codegen → both exit 0. **Mutation proofs:** compare with the turn's start instead of the message's time →
  `…waits_for_its_turn_is_not_pinned` red; drop the rule from the step-time `Build` only (keep it at the pin) →
  `…leaves_and_comes_back…` red; drop it from `ListRunningTurns` → its test red; drop it from `NoticeContextAsync` →
  `…ends_without_telling_them` red; apply it to members too → `a_member_added_after_the_message…` red; let the speaker through →
  `…does_not_run` red; put the line in the head → `…tail_only` red; always add it → `no_guest_no_line` red.
- [ ] **Step 5: Commit** `fix(turns): a guest who joined after a turn's message is not spoken to by it`

**Shapes:** wolverine-handlers-pure-functions (`Build` and `Speaks` stay pure; the loads stay in the loader and the endpoint, as today).
No new endpoint shape; `ListRunningTurnsEndpoint` keeps its gate in `LoadAsync` (wolverine-http-return-types, decision table row 1).

**Delete:** `TurnContextBuilder.Pins` (replaced by `Speaks`; three callers).

---

### Task 4 [Opus]: Messages and summaries through the reader; the hub's message push

The heart of the slice: the one reader of history applies the rule, so the HTTP read, the hub push, the skill page's cited line and every
prompt agree.

**Files:**
- Modify: `src/Meshstead.Core/Rooms/MartenConversationReader.cs` (`:22-57` `ReadAfterAsync`, `:59-76` `ReadByIdsAsync`, `:78-113`
  `ReadContextAsync`, `:122-136` `UsableSummaryAsync`); `src/Meshstead.Core/Rooms/IConversationReader.cs` (docs `:13-35`);
  `src/Meshstead.Core/Rooms/TurnStepEvents.cs` (`ThreadCompacted`, `:155-175`); `src/Meshstead.Core/Rooms/ThreadSummaryRecord.cs`
  (`:6-52`); `src/Meshstead.Agent/Turns/CompactThreadHandler.cs` (`:141-147`); `src/Meshstead.Web/Chat/HubTurnNotifier.cs` (`:136-165`).
- Test: Web `Leak/GuestMessageTests.cs` (new); `Leak/SummaryLeakTests.cs`; `Leak/ReaderPrefilterTests.cs`; `Api/HubTests.cs`;
  `Leak/SkillLeakTests.cs` (the cited line); `Api/RoomOwnershipApiTests.cs` (Task 2's HTTP assert).

**Behaviour:**
- **Messages.** `ReadAsync`, `ReadContextAsync` and `ReadByIdsAsync` keep a message only when `UsableFor` passes (today) **and**
  `GuestHistory.MayAllRead(audience, room, m.At, TurnWitnesses.For(m, turns), org)`. A reply is read by its turn's witness, a person's or
  a job's message by time. So `GET /api/threads/{threadId}/messages`, the skill page's cited line (`Core/Skills/SkillStore.cs:626`) and the
  prompt agree.
- **The prompt.** A turn whose audience holds a guest of the room is given no message, no reply and no step from before the guest joined
  (steps come only with the message they answer, `:95-97`), and no summary unless it passes the summary rule below. When the guest leaves,
  the next turn has the full history again (spec §3.10 example 2).
- **Steps and the by-id read follow their message.** A step is read only for a message kept above (`InReplyTo`, `:94-97`). By Task 3, a
  guest who may read a message was in the audience of every turn that answers it, so no second check is added: no test could show it
  matters (Global Constraints).
- **Summaries.** `ThreadCompacted` gains `bool HistoryFromJoin = false`, appended; `CompactThreadHandler` writes `true`. The projection copies
  it. A summary is used for an audience with a guest of the room only when it was `BuiltWithGuest`, `HistoryFromJoin`, and
  `GuestHistory.MayAllRead(audience, room, s.At, new TurnWitness(s.Audience, s.At), org)`. So a summary built with a guest before this
  slice (from full history) is never used for a guest again, and one built for a guest who has since left and come back is not used for
  them. (The summary's own time stands in for its turn's start: by Task 3 a guest in its audience joined before that turn's message.)
  Summaries are never sent to a client; this is the prompt side only.
- **The hub.** `MessagePosted` sends to a connection only when `VisibilityPolicy.CanSee` passes (today) **and** `GuestHistory.MayRead`, with
  the reply's witness loaded by `TurnWitnesses.LoadAsync` (one load, only for an agent's message). A turn pinned before a guest joined
  posts its reply after the join: members get it, the guest does not, live or on reload.
- **Cost.** The witnesses are loaded once per page of candidates, and only when `GuestHistory.AnyGuest` holds. When it holds, the SQL also
  narrows by `m.At >= GuestHistory.Earliest(...)` (a superset of what the rule keeps: a turn's work is posted after its start, which is after
  the guest's join). When `Earliest` is `MaxValue` (a guest with no join time) the read answers empty without a query.

**Interfaces:**
- `MartenConversationReader`: one private `GuestFilterAsync(IReadOnlyList<MessageRecord> page, IReadOnlySet<PersonId> audience, OrgSnapshot org, CancellationToken)`
  used by `ReadAfterAsync` per page (before counting toward `last`) and by `ReadByIdsAsync`. `ReadAfterAsync` learns the thread's room
  from the page's records (every message of a thread carries its room). The class doc names `GuestHistory` as the second rule after
  `VisibilityPolicy`.
- `ThreadCompacted(..., bool ReadPrivate = false, bool HistoryFromJoin = false)`; `ThreadSummaryRecord.HistoryFromJoin`, doc: "built when a
  guest's history started at their join; false on an event written before".
- `HubTurnNotifier.MessagePosted(MessageRecord record)`: signature unchanged.

- [ ] **Step 1: Failing tests** in `GuestMessageTests` (the guest added with `AddGuestToRoomAsync` at a set time; messages through
  `PostAsAsync`; turns with the echo or the fake provider):
  - `a_guest_never_reads_a_message_from_before_they_joined`: messages 1 and 2 before the join, 3 after; the guest's `GET …/messages`
    holds only 3; the member's holds all three (control).
  - `a_guest_never_reads_a_reply_from_a_turn_pinned_before_they_joined`: a member's message starts a turn held at its model call
    (`HoldCall`); the guest is added; the call is released and the reply is posted after the join. The guest's `GET …/messages` lacks the
    reply; the guest's hub connection got no `messagePosted` for it (after a fence); the member got both (control).
  - `a_guest_reads_replies_of_turns_that_spoke_to_them`: after the join, a member's message and its reply are both read by the guest.
  - `a_guest_who_left_and_came_back_reads_only_from_the_return`: messages before the first join, during the first stay, and after the
    return; only the last are read.
  - `a_guest_who_left_and_came_back_during_a_turn_does_not_read_its_reply` (the turn started while they were in, they left and came back
    before its reply).
  - `a_guests_join_time_in_another_room_does_not_count`: the guest joined room A early and room B late; B's earlier messages stay unread.
  - `a_turn_heard_by_a_guest_is_given_nothing_from_before_they_joined`: earlier messages carry a marker; the guest posts after joining; the
    prompt (`f.Model.Calls`) holds none of the markers, and does hold the guest's message.
  - `when_the_guest_leaves_the_next_turn_has_the_whole_history` (control for the one above).
  - `a_guest_with_no_join_time_reads_nothing_and_the_query_is_skipped` (no `MessageRecord` query issued, as `ReaderPrefilterTests` counts).
  - In `SummaryLeakTests`: `a_summary_built_with_a_guest_before_this_change_is_not_used_for_them` (a `ThreadCompacted` appended straight
    with `BuiltWithGuest: true`, the guest in `Audience`, no `HistoryFromJoin`); `a_summary_built_for_the_guest_now_is_used`;
    `a_summary_built_before_the_guest_came_back_is_not_used`.
  - In `ReaderPrefilterTests`: `a_guests_read_of_a_long_earlier_history_is_one_page` (600 messages before the join, 3 after: one query).
  - In `SkillLeakTests`: `a_skill_page_does_not_quote_a_message_from_before_the_guest_joined` (a skill the guest may see, citing an earlier
    message: the cited line is absent).
  - In `RoomOwnershipApiTests`: Task 2's `a_guest_stamped_by_the_upgrade_reads_from_then_on` gains its HTTP assert.
- [ ] **Step 2: Run** `*GuestMessage*`, `*SummaryLeak*`, `*ReaderPrefilter*`, `*SkillLeak*`, `*RoomOwnershipApi*`, `*Hub*` → FAIL.
  **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*Compaction*`, `*StepTurn*`, `*ToolTurn*`, `*EngagedWork*`, `*Listening*` and the full Web suite →
  PASS. Codegen → both exit 0. **Mutation proofs:** drop the guest filter from `ReadAfterAsync` → `…from_before_they_joined` red; judge a
  reply by time only (witness null for agents) → `…turn_pinned_before…` red (HTTP); drop the rule from the hub only →
  `…turn_pinned_before…` red (hub assert) while the HTTP assert stays green; drop it from `ReadByIdsAsync` → `…does_not_quote…` red; drop
  `HistoryFromJoin` from the summary check → `…before_this_change…` red; drop the summary's witness → `…before_the_guest_came_back…` red;
  narrow SQL by the earliest `Since` instead of the latest → `…long_earlier_history_is_one_page` red; query anyway for `MaxValue` →
  `…query_is_skipped` red; key the rule by the guest's first room → `…another_room…` red; never narrow the prompt (filter only HTTP) →
  `…given_nothing_from_before…` red.
- [ ] **Step 5: Commit** `fix(guests): a guest reads a room's messages, and the agent hears its history, only from when they joined`

**Shapes:** marten-event-versioning-and-upcasting ("Start here: don't change the past"; "Payload changes the serializer can absorb": a new
member with a default reads old events as the default, no upcaster); marten-projections-single-stream (the summary record's `Create`
copies one more field); wolverine-handlers-pure-functions (the rule). The reader stays the one reader of its three documents
(`ReadPathTests`).

**Delete:** `UsableSummaryAsync`'s own `guestPresent` test (`:129`), replaced by `GuestHistory.AnyGuest`, which also counts a person not in
the org (as `:129` does).

---

### Task 5 [Sonnet]: Shared files by the same rule, and the org setting goes

**Files:**
- Modify: `src/Meshstead.Core/Artifacts/ChatArtifactStore.cs` (`:7-15` doc, `:19-34`, `:70-82`); `src/Meshstead.Web/Chat/HubTurnNotifier.cs`
  (`:63-83`); `src/Meshstead.Core/Orgs/OrgSnapshot.cs`; `src/Meshstead.Core/Orgs/MartenOrgSnapshotSource.cs` (`:35`);
  `src/Meshstead.Core/Orgs/Organization.cs` (`:12-18`); `src/Meshstead.Core/Rooms/TurnStepEvents.cs` (doc `:182-184`);
  `src/Meshstead.Core/Artifacts/ChatArtifact.cs` (doc of `WrittenWithoutGuest`).
- Delete: `src/Meshstead.Web/Admin/AdminRoomSettings.cs`; `src/Meshstead.Web/Admin/PutRoomSettings.cs`.
- Modify (web): `web/src/features/admin/api.ts` (`:76-79`); `web/src/features/admin/pages/RoomsAdminPage.vue` (`:18`, `:28`, `:64-74`,
  `:124-138`); `web/src/shared/query/keys.ts` (`:48-49`).
- Test: Web `Leak/FileLeakTests.cs` (`:166-220`); `FileFetchTestData.cs` (`:95-96`); `Api/AdminRoomSettingsTests.cs` (deleted);
  `Api/AdminCallerTests.cs` (`:83-85`); `Api/AdminOrgAuditTests.cs` (`:195-224`); `Api/TurnPartTests.cs`; `Api/DownloadTests.cs`; the three
  route tables; `web/tests/RoomsAdminPage.spec.ts` (`:71-76`, `:170-200`).

**Behaviour:**
- **A shared file is a turn's work.** A file part (`ChatArtifact`, which carries its `TurnId` and `At`) is shown to a guest only when
  `GuestHistory.MayRead(viewer, room, a.At, witness of a.TurnId, org)` passes, on top of today's `CanSee` and `WrittenWithoutGuest` checks.
  This covers `GET /api/threads/{threadId}/files`, `GET /api/threads/{threadId}/artifacts/{id}` (the same fixed 404), the downloads and the
  delete dialog's counts (all through `ChatArtifactStore`, `Web/Lifecycle/DownloadZip.cs:71`, `LossCounts.cs`).
- **The live part.** `HubTurnNotifier.TurnPart` sends a file or skill-change part to a connection only when the file rule passes **and**
  `GuestHistory.MayRead` with the turn's witness (one `TurnWitnesses.LoadAsync` per part). A guest who joined mid-turn gets no part of it.
- **The setting goes, everywhere.** `Organization.GuestsSeeEarlierFiles`, `OrgSnapshot.GuestsSeeEarlierFiles`, `RoomSettings`,
  `GET /api/admin/room-settings`, `PUT /api/admin/room-settings`, the Rooms page's "Guests and earlier files" card, its sentence, its query
  key and its API functions. A file written while no guest was there is hidden from every guest, always.
- **Old rows still load.** A stored `Organization` whose JSON still has the key loads, and the key is dropped the next time the org is
  stored. (Marten's default System.Text.Json serializer ignores members it does not know; `Program.cs` sets no option that changes that.
  The test proves it.)
- `ChatArtifactStore.CanSee(PersonId, Visibility, bool, OrgSnapshot)` loses its org-setting clause:
  `VisibilityPolicy.CanSee(...) && !(writtenWithoutGuest && guest)`.

**Interfaces:**
- `ChatArtifactStore.ForViewerAsync` and `ListForViewerAsync` load the witnesses of the files they would answer (one load), and keep a file
  only when the rule passes. The class doc names `GuestHistory`.
- `HubTurnNotifier.TurnPart(TurnContext ctx, TurnPartAdded part, long seq)`: signature unchanged.
- `AdminOrgAuditTests.an_org_setting_saved_from_an_older_read_cannot_undo_the_switch_behind_its_audit_row` keeps its point with the other
  org write: `PUT /api/org/tag-rules` (`Web/Admin/OrgEndpoints.cs`, which also stores the org); it asserts the rules are unchanged.
- `AdminCallerTests` (`:83-85`): the "settings change" step uses `PUT /api/org/tag-rules` the same way.

- [ ] **Step 1: Failing tests:**
  - `FileLeakTests`:
    - `a_guest_never_sees_a_file_shared_by_a_turn_pinned_before_they_joined`: the turn is held; the guest is added; the turn shares a file
      from a workspace written **with** a guest present (another guest, `SecondGuestAsync`, in the room from the start), so only the new
      rule can hide it. `GET …/files` lacks it for the joined-later guest, `GET …/artifacts/{id}` is the fixed 404, the hub sent no
      `turnPart` to them; the first guest and the member see it (controls).
    - `a_guest_who_was_in_the_turns_audience_sees_its_file` (control).
    - `no_setting_brings_back_an_earlier_file` (replaces `turning_the_option_off_again_hides_the_file_from_the_guest` and the option rows of
      `a_guest_added_later_sees_no_file_from_a_workspace_written_without_a_guest`, `:166-220`): a stored org row with
      `"GuestsSeeEarlierFiles": true` written straight into its JSON; the file written without a guest stays hidden from the guest.
    - `an_org_stored_with_the_removed_setting_still_loads` (the same row: `LoadAsync<Organization>` succeeds; an admin's
      `PUT /api/admin/jobs-paused` still works on it).
  - Route tables: the two routes leave `WireSurfaceTests.Routes` (count down by two), `EndpointAuthorizationTests.Audiences` and
    `CallerMiddlewareTests.Converted`.
  - `DownloadTests`: `a_guests_download_holds_no_file_from_a_turn_pinned_before_they_joined`.
  - Web app (`RoomsAdminPage.spec.ts`): `the rooms page has no guests and earlier files card` and `it never asks for room settings`
    (no request to `/api/admin/room-settings`); the old toggle rows are deleted.
- [ ] **Step 2: Run** `*FileLeak*`, `*TurnPart*`, `*Download*`, `*AdminOrgAudit*`, `*AdminCaller*`, `*WireSurface*`, `*EndpointAuthorization*`,
  `*CallerMiddleware*`; `pnpm test` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*Lifecycle*`, the full Web suite, `pnpm test && pnpm typecheck` → PASS. Codegen → both exit 0.
  `grep -rn "uestsSeeEarlierFiles" src web/src` is empty (paste it). **Mutation proofs:** drop the turn rule from `ListForViewerAsync` →
  `…pinned_before_they_joined` red (the list assert); from `ForViewerAsync` → the same test red (the 404 assert); from the hub's `TurnPart`
  → the same test red (the hub assert) while the HTTP asserts stay green; read the old key back into a setting that still widens → 
  `no_setting_brings_back…` red; drop `WrittenWithoutGuest` from `CanSee` → `a_guest_added_later_sees_no_file_from_a_workspace_written_without_a_guest`
  red; keep the card → its web row red.
- [ ] **Step 5: Commit** `fix(guests): a guest sees a shared file only if its turn spoke to them; the earlier-files setting is removed`.
  Deploy note: no schema change; org rows keep the old key until next stored.

**Shapes:** wolverine-http-fundamentals ("Preferred file layout": two endpoint files deleted, nothing else moves);
marten-event-versioning-and-upcasting ("Payload changes the serializer can absorb", which holds for documents too: a removed member is
ignored on load). No `IResult` is added or removed.

**Delete:** `AdminRoomSettings.cs`, `PutRoomSettings.cs`, `RoomSettings`; `Organization.GuestsSeeEarlierFiles`;
`OrgSnapshot.GuestsSeeEarlierFiles` and its copy in `MartenOrgSnapshotSource`; `FileFetchTestData.SetGuestsSeeEarlierFilesAsync`;
`AdminRoomSettingsTests.cs`; the two FileLeakTests option rows; in the web app `RoomSettings`, `getRoomSettings`, `saveRoomSettings`,
`keys.rooms.settings`, `settingsQuery`, `saveSettings`, `guestsSeeEarlierFiles`, `guestFilesSentence` and the card.

---

### Task 6 [Sonnet]: The room's other reads: chat titles, notices, cards, skill notices, `artifact_read`

**Files:**
- Create: `src/Meshstead.Core/Rooms/ThreadTitles.cs`.
- Modify: `src/Meshstead.Web/Chat/ListThreads.cs` (`:54-82`); `src/Meshstead.Web/Chat/ThreadView.cs`; `src/Meshstead.Web/Lifecycle/DownloadZip.cs`
  (`:61-72`, the plan's chat titles); `src/Meshstead.Web/Lifecycle/ListRoomNotices.cs` (`:23-37`); `src/Meshstead.Core/Rooms/ApprovalAuthority.cs`
  (`:16-33` `CanSeeCard`); `src/Meshstead.Core/Skills/SkillStore.cs` (`:565-583` `ThreadChangesForViewerAsync`);
  `src/Meshstead.Tools/Artifacts/ArtifactStore.cs` (`:27-34` `ReadForAsync`).
- Test: Web `Leak/GuestRoomReadTests.cs` (new); `Leak/ArtifactLeakTests.cs`; `Api/DownloadTests.cs`; Core `ApprovalAuthorityTests.cs`.

**Behaviour:**
- **Chat titles** are a person's words at the chat's start. For a guest, a chat that started before their join time is listed with the
  fixed title "Earlier conversation", and its `ThreadView` says `EarlierHidden: true`. Chats started after the join show their title.
  The same title is used for the chat's folder in a download (`DownloadZip.cs:119`). Every open chat is still listed, so a guest can take
  part in it from now on. A chat's start time is a fact the list already shows; it is not hidden.
- **Room notices** (`GET /api/rooms/{roomId}/notices`) hold, for a guest, only notices at or after their join time.
- **Cards.** `ApprovalAuthority.CanSeeCard` adds, for a guest of the room, `GuestHistory.MayRead(viewer, room, a.RequestedAt,
  new TurnWitness(a.Audience, a.RequestedAt), org)`. By Task 3 a guest in a card's audience joined before its turn's message, so the card's
  own time stands in for the turn's start; what this adds is that a guest who left and came back after the card was made does not see it
  (list, hub and the grant and deny checks all ask `CanSeeCard`). `BuiltWithGuest` stays.
- **Skill notices in a chat** (`GET /api/threads/{threadId}/skill-changes`): each notice comes from a turn (`SkillVersion.TurnId`), so for a
  guest it is kept only when `GuestHistory.MayRead` with that turn's witness passes, on top of `SkillReach.VisibleIfLive` (`:578`). The
  skill itself stays an agent's record with its guest mark (spec §3.6, `SkillReach.cs:118`), unchanged.
- **`artifact_read`.** The tools module may not see turns (`ToolsModuleTests`). So when the turn's audience holds a guest of the room,
  `ArtifactStore.ReadForAsync` answers only an artifact kept by this same turn (`CreatedInTurn == ctx.Turn`); any other answers as missing,
  the same as an id of nothing. A kept result from an earlier turn is not needed: by Task 4 the agent is given no earlier turn's steps
  while a guest listens, so it has no other id to ask for.

**Interfaces:**
- `ThreadTitles.EarlierTitle = "Earlier conversation"`; `ThreadTitles.For(ConversationThread t, PersonId viewer, OrgSnapshot org) → (string Title, bool EarlierHidden)`
  through `GuestHistory.MayRead(viewer, room, t.StartedAt, null, org)`.
- `ThreadView(Guid Id, string Title, DateTimeOffset StartedAt, IReadOnlyList<Listening> Listening, bool CanDelete = false, bool EarlierHidden = false)`
  (trailing and optional, as `CanDelete`).
- `ListThreadsEndpoint.Get` and `DownloadZip.PlanAsync` take the snapshot (`IOrgSnapshotSource`; `PlanAsync` already has `org`).
- `ListRoomNoticesEndpoint.Get` takes the snapshot and filters with `GuestHistory.MayRead(me, room, n.At, null, org)`. Still at most 50, newest first.
- `CanSeeCard(PersonId viewer, PendingApproval approval, RoomId threadRoom, OrgSnapshot org)`: signature unchanged.
- `SkillStore.ThreadChangesForViewerAsync`: loads the witnesses of the versions' turns (one load), only when the viewer is a guest of the room.
- `ArtifactStore.ReadForAsync`: one line after the visibility check; `GuestHistory.AnyGuest(ctx.Audience, ctx.Room, org)`.

- [ ] **Step 1: Failing tests** in `GuestRoomReadTests`:
  - `a_guest_sees_earlier_chats_listed_under_a_fixed_title`: a chat titled with a marker before the join, one after; the guest's
    `GET /api/rooms/{G}/threads` has "Earlier conversation" with `earlierHidden: true` for the first and the real title for the second; the
    body holds no marker; the member sees both titles (control).
  - `a_guest_sees_only_room_notices_from_after_they_joined` (control: the member sees all).
  - `a_guest_who_came_back_after_a_card_was_made_does_not_see_it` (`GET …/approvals`); control: a guest in the card's audience who never left sees it.
  - `a_guest_never_sees_a_skill_notice_from_a_turn_pinned_before_they_joined` (a turn with the first guest in its audience saves a skill
    after the second guest joined; the second guest's `GET …/skill-changes` lacks it; the first guest sees it).
  - `DownloadTests.a_guests_download_names_earlier_chats_by_the_fixed_title` (the zip's folder names).
  - `ArtifactLeakTests.with_a_guest_listening_artifact_read_reads_only_this_turns_results` (an earlier turn's kept result answers as missing;
    this turn's own is read; with no guest, the earlier one is read: control).
  - Core `ApprovalAuthorityTests.a_guest_who_came_back_after_the_card_cannot_see_or_act_on_it` (pure).
  - `a_guest_lists_no_checkpoint` (pins today's `CheckpointAuthority.CanSee` refusal for guests, `Tools/Sandbox/CheckpointAuthority.cs:25-28`; no code change expected).
- [ ] **Step 2: Run** `*GuestRoomRead*`, `*ArtifactLeak*`, `*Download*`, `*ApprovalAuthority*` → FAIL (the checkpoint row passes at once; say so).
  **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*Skill*`, `*Approval*`, `*Lifecycle*` and the full Web suite → PASS. Codegen → both exit 0.
  **Mutation proofs:** list the real title → `…fixed_title` red; set `EarlierHidden` from the wrong side of the join → the same test red;
  drop the notice filter → `…room_notices…` red; drop the card's guest line → `…came_back_after_a_card…` red (both); drop the skill-notice
  witness → `…skill_notice…` red; drop the `artifact_read` line → `…only_this_turns_results` red; apply it with no guest → its control red;
  name the download folders by the real title → `…fixed_title` (download) red.
- [ ] **Step 5: Commit** `fix(guests): chat titles, notices, cards and skill notices from before a guest joined stay with the members`

**Shapes:** wolverine-handlers-pure-functions (`ThreadTitles`, `CanSeeCard`); wolverine-http-return-types (the two endpoints keep their
gates and return the resource, decision table "Data: the record itself"). `ThreadView` gains a trailing optional field, as it did for
`CanDelete`.

**Delete:** nothing.

---

### Task 7 [Pi]: What a guest sees in the app

Web only. Starts after Task 6 has merged (`ThreadView.EarlierHidden`).

**Files:**
- Modify (web): `web/src/features/chat/types.ts` (`:24`, `Thread`); `web/src/features/chat/components/Conversation.vue` (`:128-136`);
  `web/src/features/chat/components/EmptyConversation.vue`; `web/src/features/chat/components/RoomPeopleDialog.vue` (`:26`).
- Test: `web/tests/Conversation.spec.ts`; the spec that mounts `RoomPeopleDialog` (none today: add `web/tests/RoomPeopleDialog.spec.ts`).

**Behaviour:**
- `Thread` gains `earlierHidden?: boolean` (optional, as the server's field is).
- In a chat with `earlierHidden`, one muted line sits above the first message: "Earlier messages in this room aren't shown to guests."
  (Copy). Plain text, `role="note"`, the day-line's muted style; it scrolls with the chat.
- A chat with `earlierHidden` and no message the guest can see shows the guest's empty state (Copy) in place of the fresh-page one, with no
  starters (they would invite asking about what the guest cannot see).
- The people dialog's description gains the second sentence in Copy, for everyone who opens it (owners and admins).
- The chat list needs no change: the server sends the fixed title.

- [ ] **Step 1: Failing tests** (`Conversation.spec.ts`): `a guest's earlier chat says earlier messages aren't shown`;
  `a guest's earlier chat with nothing yet shows the guest's empty state and no starters`; `a member's chat shows neither`
  (control). `RoomPeopleDialog.spec.ts`: `the people dialog says guests see only what's said after they're added`.
- [ ] **Step 2: Run** `pnpm test` → FAIL. **Step 3: Implement.** **Step 4:** `pnpm test && pnpm typecheck` → PASS. Playwright screenshots of
  a guest's earlier chat at 360 px and 1280 px, light and dark, for the PR. **Sampled mutation proofs:** show the line for every chat →
  the member control red; keep the starters → the empty-state row red.
- [ ] **Step 5: Commit** `feat(chat): a guest is told that earlier messages aren't shown to them`

**Shapes:** none (Vue; the shadcn-vue `Empty` parts already used by `EmptyConversation.vue`).

**Delete:** nothing.

---

### Task 8 [Sonnet]: A guard: every read a guest can make is named

After this task, a new route or hub send that a guest can reach fails a test until it is classified.

**Files:**
- Create: `tests/Meshstead.Web.Tests/Architecture/GuestReadTests.cs`.

**Interfaces:**
- **The table** maps every `GET` row of `EndpointAuthorizationTests.Audiences` whose audience is `Member` or `InlineGate`, and every hub
  event in `HubTests.Events`, to one of: **filtered**, with the name of the test that shows a guest who joined later never gets the earlier
  thing by it (the test method must exist, found by reflection over `Meshstead.Web.Tests`, so a renamed test fails); or **holds no room
  history**, with the reason. **Vacuity:** the table's keys equal those route rows and those events exactly, both ways.
- **The classification** (the slice's answer to "what can a guest read"):

| Read | Class | By |
|---|---|---|
| `GET /api/threads/{threadId}/messages` | filtered | `GuestMessageTests.a_guest_never_reads_a_message_from_before_they_joined`, `…turn_pinned_before…` |
| `GET /api/rooms/{roomId}/threads` | filtered (titles) | `GuestRoomReadTests.a_guest_sees_earlier_chats_listed_under_a_fixed_title` |
| `GET /api/threads/{threadId}/files`, `GET /api/threads/{threadId}/artifacts/{id}` | filtered | `FileLeakTests.a_guest_never_sees_a_file_shared_by_a_turn_pinned_before_they_joined` |
| `GET /api/threads/{threadId}/approvals` | filtered | `GuestRoomReadTests.a_guest_who_came_back_after_a_card_was_made_does_not_see_it` |
| `GET /api/threads/{threadId}/turns/running` | filtered | `RunningTurnsTests.a_guest_added_after_the_message_is_not_shown_its_turn_running` |
| `GET /api/threads/{threadId}/skill-changes` | filtered | `GuestRoomReadTests.a_guest_never_sees_a_skill_notice_from_a_turn_pinned_before_they_joined` |
| `GET /api/rooms/{roomId}/notices` | filtered | `GuestRoomReadTests.a_guest_sees_only_room_notices_from_after_they_joined` |
| `GET /api/threads/{threadId}/download`, `GET /api/rooms/{roomId}/download` | filtered (files, folder names); lists by their guest mark | `DownloadTests.a_guests_download_holds_no_file_from_a_turn_pinned_before_they_joined`, `…names_earlier_chats_by_the_fixed_title` |
| `GET /api/threads/{threadId}/loss`, `GET /api/rooms/{roomId}/loss` | holds no room history | counts of chats and of files the viewer may see (files through `ChatArtifactStore`, Task 5) |
| `GET /api/threads/{threadId}/checkpoints` | holds no room history | guests see no checkpoint (`CheckpointAuthority.CanSee`); `GuestRoomReadTests.a_guest_lists_no_checkpoint` |
| `GET /api/skills/{skillId}` (its cited line) | filtered | `SkillLeakTests.a_skill_page_does_not_quote_a_message_from_before_the_guest_joined` |
| `GET /api/agents/{agentId}/skills`, `…/skills/changes`, `/api/skills/unread`, `/api/skills/{skillId}/versions/{number}` | holds no room history | an agent's records, by their guest mark (`SkillReach.cs:118`) |
| `GET /api/rooms`, `/api/people`, `/api/me`, `/api/agents` | holds no room history | room and org facts, no words |
| `GET /api/me/standing-approvals` | holds no room history | a guest holds no stored yes (spec §3.6) |
| `GET /api/jobs` | holds no room history | refused to guests (`Web/Jobs/JobGate.cs:23`) |
| hub `messagePosted` | filtered | `GuestMessageTests.a_guest_never_reads_a_reply_from_a_turn_pinned_before_they_joined` |
| hub `turnPart` | filtered | `FileLeakTests.a_guest_never_sees_a_file_shared_by_a_turn_pinned_before_they_joined` |
| hub `turnStarted`, `turnDelta`, `turnReset`, `toolStarted`, `toolFinished`, `turnCompleted`, `turnFailed` | filtered | `TurnAudienceTests.a_guest_who_leaves_and_comes_back_during_a_turn_is_not_spoken_to_again`, `HubTests.a_turn_whose_guest_came_back_ends_without_telling_them` |
| hub `approvalRequested`, `approvalResolved` | filtered | `ApprovalAuthorityTests.a_guest_who_came_back_after_the_card_cannot_see_or_act_on_it` |
| hub `listeningChanged`, `roomChanged`, `roomDeleted`, `threadDeleted`, `approvalDecidedForYou`, `standingApprovalTakenBack` | holds no room history | ids, agent names and outcomes only; the last two go to one person about their own card or rule |
| the prompt | filtered | `GuestMessageTests.a_turn_heard_by_a_guest_is_given_nothing_from_before_they_joined` |

  `HubTests.Events`' `sentinel` is a test marker, not a send, and is left out by name. `checkpointsChanged` (`HubTurnNotifier.cs:118-119`, a thread id only) is not in `HubTests.Events`; the table lists it as holding no room history and the vacuity check adds it by name. The exact route and event list is whatever `Audiences` and `HubTests.Events` hold when this task's branch is cut; any row above that no
  longer exists is dropped, and any new one is classified in the PR for review.

- [ ] **Step 1: Write the test.** It must pass on `origin/dev` after Tasks 3 to 7. Check it is not vacuous by adding a fake row.
- [ ] **Step 2: Run** `*GuestRead*`, then the full Web suite → PASS.
- [ ] **Step 3: Mutation proofs:** add a `GET` route row to `Audiences` without classifying it → red; rename one named test → red; leave a
  stale row → red; empty the table → the vacuity check red.
- [ ] **Step 4: Commit** `test(guests): every read a guest can make is named, with the test that keeps it to their join time`

**Shapes:** none (reflection over the test assembly and the two pinned tables, as `EndpointAuthorizationTests` reads routes).

**Delete:** nothing.

---

## Copy (every new sentence a person, or the agent, reads)

| Where | Text |
|---|---|
| Chat list and download folder, a chat that started before the guest joined (to that guest only) | Earlier conversation |
| Top of such a chat, above its first message | Earlier messages in this room aren't shown to guests. |
| Empty state of such a chat, title | Earlier messages aren't shown to guests |
| Empty state of such a chat, description | This conversation started before you joined the room. What's said from now on appears here. |
| People dialog, after "Removing someone takes away their access to this room's history right away." | Members see the room's history. Guests see only what's said after they're added. |
| The prompt's tail, when a guest of the room is in the audience (fixed, server-held, spec §2.4) | A guest is in this conversation, so nothing said in this room before they joined is available here. If asked about it, say that it isn't available while a guest is present. |
| Admin Rooms page | The "Guests and earlier files" card and its sentence are removed. Nothing replaces them. |

`artifact_read` answers an artifact it may not read with its existing "not found" answer: no new sentence.

## Tests to run

- Per task: the classes named in its Steps 2 and 4, then the **full Web suite** before every commit. The web app
  (`pnpm test && pnpm typecheck`) for Tasks 5 and 7.
- Always through `remote-test.sh` on APPSVR2, in the foreground. One run at a time per worktree; check with `ps` before starting.
- Codegen (`codegen write`, then `codegen test`) on a scratch copy after Tasks 3 to 6, both exit 0.
- A reviewer re-runs every mutation of Tasks 3, 4 and 5 on the reviewer's own copy (T3), and samples the others.

## Decided in this plan (default; the owner can override)

1. **A guest's audience follows their join time** (Task 3): a guest who joined after a turn's message was posted, or came back since, is
   not spoken to by that turn. Without it, a turn whose message is before the join could be heard by the guest and answer it in a reply
   the guest reads. Members are unchanged.
2. **A turn's work needs the guest in its audience and in the room since before it started.** The second half is what "rejoining resets
   the join time" means for a reply, a file, a card or a summary: what was written while the guest was away is not shown on return.
3. **Chat titles are a person's words**, so a chat from before the join is listed to the guest as "Earlier conversation". It stays listed
   so the guest can take part from now on.
4. **Room notices follow join time** like messages. They name people and acts in the room, which is room history.
5. **The join time lives in the org snapshot**, which every read already builds from the rooms; no extra query, no new document.
6. **A turn's witness is read from its `TurnRecord`**, not stamped onto each message. No new stored field on messages, files or skill
   versions; a record with no turn record, audience or start reads as unknown, and no guest reads it.
7. **One event field, `ThreadCompacted.HistoryFromJoin`**, so a summary built with a guest before this slice is never used for a guest again.
8. **The upgrade stamps guests only** (Task 2), with the upgrade's time: nothing earlier. Members without a date keep none, so the room's
   hand-on order does not move.
9. **A guest's private room has no join rule.** It is theirs alone; its history is theirs.
10. **`artifact_read` with a guest listening reads only this turn's kept results** (the tools module may not see turns).
11. **The agent is told, in one fixed tail line, that a guest is listening** (spec §2.4: the server's wording, handed to the agent), so it
    says plainly that earlier history isn't available rather than guessing.
12. **Lists and workspaces keep their one guest mark.** A list or workspace changed by any turn without a guest is hidden from every
    guest, as today. See risk 2.
13. **A member made a guest keeps their join time**, which is when they joined the room as a member, so they see what they already saw.
    No route changes an org role today; a later one must not reset join times.

**Owner decisions this plan applies:** spec §8 decision 3 (join time only, no switch), decision 11 (the earlier-files setting is removed),
the rule by kind of §3.6, "a missing join time means nothing earlier" (§3.6, §4.3), and "rejoining resets the join time" (§3.6).

## Questions for the owner

None open.

## Risks

1. **The agent forgets while a guest listens** (spec §7 risk 5, accepted). Members may be surprised that the agent cannot use what was
   said an hour ago once a guest is added. The tail line keeps the agent honest about it; the answer is to add the person as a member.
   Follow-up card 1 offers members a line saying so.
2. **The store marks are one flag, not one per guest.** A list or workspace written while one guest was listening is readable by a second
   guest who joined later, and it may hold what was said between the two joins. The spec keeps today's marks for stores (§3.6); the
   exposure is bounded to what the first guest could already read. Follow-up card 2 folds the marks into the turn rule.
3. **Replies now depend on `TurnRecord` staying.** A turn without a record (from before the record existed), without a stored audience or
   without a start time is read by no guest, and if turn records are ever pruned (the event-retention backlog), guests lose the replies of
   those turns. This fails closed. Event retention must keep a turn's audience and start, or stamp them onto what it keeps.
4. **Read cost.** A guest's read of a long room is one extra `LoadManyAsync` per page, and the SQL narrows by join time, so a long earlier
   history is skipped in one query (Task 4 pins it). A member's read is unchanged.
5. **Two numbers move with slice 1.** The route count and the admin answer count are shared with slice 1 Tasks 7 and 8; whichever merges
   second restates them.

## What was not verified

No code was built or run for this plan. Not verified: that Marten's serializer drops `GuestsSeeEarlierFiles` from an old org row without
error (Task 5 tests it first); that `DateTimeOffset.MaxValue` is never sent to Postgres (Task 4 short-circuits before the query; its
test counts the queries); that `HoldCall` can hold a turn across `SetRoomPeopleAsync` in the order the tests need (the same pattern is used
by slice 1 Task 5's `HubTests`). The web client was read where a guest's chat is drawn (`Conversation.vue`, `EmptyConversation.vue`,
`RoomPeopleDialog.vue`, `chat/types.ts`, `chat/api.ts`, `chat/store.ts`'s `openThread`) and where the admin setting lives
(`RoomsAdminPage.vue`, `admin/api.ts`, `query/keys.ts`); a grep found no other consumer of the removed setting. Spec citations were
checked against the files for every line this slice changes.

## Deliberately not built

- A switch, per room or per org, for guests to see earlier history (decision 3; spec §6 deleted the room-owner switch).
- Folding the five guest flags into one (spec §5 "Not scheduled").
- Stamping a turn's audience onto each message, file or skill version (decided 6).
- A line for members saying the agent cannot use earlier history while a guest is here (follow-up card 1).
- A way for a guest to ask a member to share an earlier message. A member can repeat it; that is a person's act, not the system's.
- Search and notifications: neither exists. A future one reads through `IConversationReader` or a store that calls `GuestHistory`, and
  Task 8's guard fails until it is classified.

## Follow-up cards

1. **Members are told when a guest narrows the agent's history.** A muted line in a shared room's chat while a guest is in it:
   "A guest is here, so the agent can't use what was said before they joined." Small; web plus one `RoomView` field.
2. **Store marks by turn, not by flag.** Lists and workspaces record the turns that changed them (or the earliest guest join among their
   writers) so a later guest is held back as for files. Needs a stored-shape change; its own small design.
3. **Event retention keeps what the guest rule reads**: a turn's audience and start time (risk 3). A line in the retention design.
4. **A role-change route, if one is ever added**, keeps join times and is covered by Task 8's guard (decided 13).
5. **Spec amendments**, to be made with Task 1's PR: §3.6 gains the audience rule (decided 1), the "in the room since before the turn
   started" half of the turn rule (decided 2), chat titles and room notices in the by-time row (decided 3, 4), and the tail line (decided 11);
   §4.1 row 1 says the read checks live in `GuestHistory`.

## What is deleted

- `Organization.GuestsSeeEarlierFiles`, `OrgSnapshot.GuestsSeeEarlierFiles`, `RoomSettings`, `AdminRoomSettings.cs`, `PutRoomSettings.cs`,
  two routes, the admin card, its query, its key, its API functions, its sentence, two FileLeakTests rows, `SetGuestsSeeEarlierFilesAsync`
  and `AdminRoomSettingsTests.cs` (Task 5).
- `TurnContextBuilder.Pins`, replaced by `Speaks` (Task 3); the reader's own guest test (Task 4).
- Not added: a stored field on messages, files or skill versions; an index; a new document; a second copy of the rule in any route; a
  separate step check that no test could show matters.

## Order, dependencies and models

| # | Task | Model | Depends on | Shares files with |
|---|---|---|---|---|
| 1 | The rule and the join times | Sonnet | — | 5 (`OrgSnapshot.cs`, `MartenOrgSnapshotSource.cs`) |
| 2 | Every guest has a join time | Sonnet | — (merge before 4) | none |
| 3 | The audience follows join time; the tail line | Opus (T3 review) | 1 | none |
| 4 | Messages and summaries through the reader; the hub push | Opus (T3 review) | 1, 2, 3 | 5 (`HubTurnNotifier.cs`) |
| 5 | Files by the rule; the setting goes | Sonnet (T3 review) | 1, 4 | 1, 4; slice 1 Tasks 7, 8 (route tables, `admin/api.ts`) |
| 6 | Titles, notices, cards, skill notices, `artifact_read` | Sonnet | 1 | none |
| 7 | What a guest sees in the app | Pi | 6 | none |
| 8 | The guard | Sonnet | 3, 4, 5, 6, 7 | none |
