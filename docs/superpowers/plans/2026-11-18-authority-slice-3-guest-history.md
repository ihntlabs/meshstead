# Authority and Audience, Slice 3, Guest History: Implementation Plan

> **Superseded 2026-11-17: the guest role was removed (plan `2026-11-18-remove-guests.md`). Task 1 was merged and is deleted by that plan; Tasks 2 to 7 are not built.**

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer brief and Block 2 into every review prompt.

Revision 2, on `origin/dev` **74af7f2** (its `src/`, `tests/` and `web/` are byte-identical to 12516a3, where revision 1 was read). It applies
the Fable plan review of revision 1 (verdict: sound with changes) and the owner-side data check (see "What changed in revision 2" at the
end). Docs only: no code was built or run for it.

**Goal:** A guest reads a shared room's history only from when they joined it. Members see history. There is no switch and no
exception: the org setting that let guests see earlier files is removed. The rule is by kind (spec §3.6): a person's message, a
job's post, a chat's title and a room notice are read by the guest's join time; anything a turn wrote (a reply, a shared file, a
summary) is read by a guest only when the guest was in that turn's audience and has been in the room since before the turn started.
While a guest is listening, the agent is given nothing from before the guest joined, and it is told so in one fixed line.

**Threat model (owner, R1 of slice 1).** This slice protects against other room members and the guest role **in the web app**: what a
guest can learn through its routes, its hub connection and the agent's replies. It does not protect against a person with host or
database access.

**Two merge groups.**
- **Group A (Tasks 1 to 3) closes the live leak of message text**: what a guest reads over HTTP and the hub, and what the agent is given
  while a guest listens. It ships first and alone.
- **Group B (Tasks 4 to 7)** follows: shared files and the removal of the org setting, chat titles and notices, the running-turns list
  and the end notice, the web copy, and a guard that names every read a guest can make.

**Evidence:**
- **Sources.** The spec is `docs/superpowers/specs/2026-11-18-authority-and-audience-design.md`: §0 (findings, build order item 3),
  §1.3 F2, §2.4 (the server's fixed wording), §3.6 (guests, binding), §3.10 example 2, §4.1 row 1, §4.3 ("a guest test per kind",
  "fail closed"), §5 slice 3, §5.1 (the guest flags stay; `GuestsSeeEarlierFiles` is removed here), §7 risk 5, §8 decisions 3 and 11.
- **Read on `origin/dev` 74af7f2.** Every path, line and symbol below was read there. The spec's citations for this slice still hold:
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
    `UsableFor` test (`Core/Rooms/MartenConversationReader.cs:45`) passes every earlier room message for a guest. So today, while a
    guest listens, the agent is given the room's full message history, and the earlier tool steps that answer it. Only the summary is
    held back, unless it was built with a guest (`MartenConversationReader.cs:129,135`). This slice changes that through the reader
    (Task 3); it is not only documented.
  - **A turn pinned before the guest joined** keeps its audience (`Agent/Turns/RunTurnHandler.cs:82-83`, `TurnContextBuilder.cs:69`), so
    its reply is written from full history and posted after the join, room-scoped: the guest reads it.
  - **A guest can come back into a running turn.** The audience at each step is the pinned list less anyone not in the room now
    (`TurnContextBuilder.cs:16,69`; `TurnLoader.cs:70`). Someone who left and rejoined is back in it. And a guest added after a message
    was posted but before its turn started (the turn waited behind another) is pinned into its audience, though the message is from
    before their join; the reader would then filter that turn's own trigger out of its prompt.
  - **The join time.** `Room.JoinedAt` (`Core/Rooms/Room.cs:24`) is stamped by `RoomOwnership.Join` (`RoomOwnership.cs:15-19`) and
    removed by `Remove` (`:21-25`), so leaving and rejoining resets it. A private room has none (`Web/Chat/PrivateRoom.cs:26-34`). No route
    changes an org role.
  - **The live install** (owner-side read-only check by the coordinator): one shared room, two people, two recorded join times. Every
    person in a shared room has a join time, so no data upgrade is needed.
- **Found while planning** (not in the spec):
  - `HubTurnNotifier.TurnPart` (`:71-83`) sends a file or skill-change part to every room member who passes the file rule, not to the
    turn's audience as every other turn send does (`:28-112`): a guest who joined mid-turn receives a part the turn wrote from full history.
  - `ThreadCompacted` and `ThreadSummaryRecord` mark only whether a guest was present (`Core/Rooms/TurnStepEvents.cs:169`,
    `ThreadSummaryRecord.cs:22`). A summary built with a guest **before this slice** was built from full history; one built **after it**
    covers only what was said since the join, while its `UpToVersion` spans the whole thread (`CompactThreadHandler.cs:112-143`). Task 3
    adds one field and uses each kind only for the audience it fits.
  - Chat titles are a person's words, typed when the chat starts (`Web/Chat/StartThread.cs:41,49`), and reach a guest through the chat
    list (`Web/Chat/ListThreads.cs:45`) and as folder names in a download (`Web/Lifecycle/DownloadZip.cs:71,119`).
  - No notification route and no search route exist. The hub has no catch-up or replay on join (`Web/Chat/ChatHub.cs:32-40`): a page
    re-reads history over HTTP.

**Architecture:**
- **One rule, `GuestHistory`** (new, `src/Meshstead.Core/Visibility/GuestHistory.cs`, namespace `Meshstead`, beside `VisibilityPolicy`).
  Pure. It answers, for one person, one shared room and one thing: may this guest read it? It is called by each document's one reader
  (`ReadPathTests`): the conversation reader and the file store; by the turn builder for the audience; and by the two room reads that have
  no store (chat titles, room notices). No route decides it for itself.
- **The join times come with the org snapshot.** `MartenOrgSnapshotSource` already loads every live room of the org for each read
  (`Core/Orgs/MartenOrgSnapshotSource.cs:22`). It also copies each shared room's guests' join times into the snapshot. A thread read
  costs no extra query for them.
- **A turn's witness.** For things a turn wrote, the rule needs who the turn spoke to and when it started. Both are on its `TurnRecord`
  (`Core/Rooms/TurnRecord.cs`, `Audience`, `StartedAt`). One loader reads them for a page of records in one `LoadManyAsync`, only when
  someone the read is for is a guest of that room.
- **The audience follows the same rule.** A guest who joined after a turn's message was posted, or rejoined since, is not in that turn's
  audience (Task 2). So a turn a guest hears is one whose whole context the guest may read, and a reply a guest may read was never written
  from earlier history.
- **The org setting goes** (Group B). `Organization.GuestsSeeEarlierFiles`, its two admin routes, its snapshot field, the admin card and its
  copy are deleted (decision 11). Stored org rows that still carry the key load as before.

**Tech Stack:** .NET 10, WolverineFx 6.64.0 (Wolverine.HTTP), Marten 9.59.0, xunit.v3 + Shouldly + Alba on real Postgres;
Vue 3 + Vitest, shadcn-vue components in `web/src/shared/ui`.

## Global Constraints

- **Branches.**
  - Each task gets a worktree from a freshly fetched `origin/dev`, created once its dependencies have merged. Branch
    `feat/authority-s3-<n>`; the PR goes to `dev`. Never stack branches, never push `dev`/`main`, never merge.
  - **Order** (edges are shared files or behaviour, named in each task):
    - **Group A: 1 → 2 → 3, in that order.** Task 1 (with its fail-closed default for a missing join time) lands before Task 2, which is
      where a missing join time first bites. Task 3's "message before the join, turn after it" rows need Task 2's audience.
    - **Group B starts once Task 3 has merged.** 4 and 5 may run alongside each other (no shared file); 6 needs 5 (`ThreadView`'s new
      field); 7 needs 4, 5 and 6.
  - Every task ships alone: each leaves the app working and no guest read wider than before. APPSVR2 is deployed per merge, so no task may
    leave the agent told something that is not yet true (the tail line ships with the narrowing, in Task 3).
- **Tests first, with named mutation proofs.**
  - Watch each test fail for the stated reason before writing the code.
  - Break each guarded line. Its named test must go red while its control stays green. Restore the line, and list each break, its red
    test and its green control in the PR.
  - **A test that cannot fail on the bug it is named for is a finding, not a nit.** So no line is added that no test can show matters:
    steps and the by-id read follow the message they belong to (Task 3 says why) and get no second check.
  - Every server row guards other people's privacy (spec §0 floors), so every server row gets a full proof. The web rows (Task 6) get
    sampled ones.
- **Test data.** Task 1 adds `tests/Meshstead.Web.Tests/GuestTestData.cs`: `f.AddGuestToRoomAsync(admin, room, guest)` (through
  `PUT /api/rooms/{roomId}/people`, so the join is stamped by the fixture's `TestClock`), `f.PostAsAsync(person, thread, text)` (through
  `POST /api/threads/{threadId}/messages`, stamped by the same clock), and `f.SecondGuestAsync(admin)` (one more guest, named
  "Second guest"). Later tasks use these and the existing fixtures (`FamilyAsync`: an admin, a member, a guest, shared room `G`; the
  `TestClock` and `ClockAt`; `FakeChatClient.HoldCall` and `BlockNextCall`; `SetRoomPeopleAsync`; `HubTests.SentinelAsync`;
  `SetContextWindowAsync`). `SeedMessageAsync` stamps the wall clock (`RoomTestData.cs`), so a test about join time never mixes it with
  the fixture clock. No personal names are added.
- **Commands** (foreground only; never start a second copy of a run that is still going). `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh`.
  - Core, one class: `$R <wt> tests/Meshstead.Core.Tests --filter-class "*X*"`.
  - Web, one class: `$R <wt> tests/Meshstead.Web.Tests --filter-class "*X*"`. Then the full Web suite before every commit:
    `$R <wt> tests/Meshstead.Web.Tests`.
  - Web app: `cd <wt>/web && pnpm test && pnpm typecheck` (Tasks 4 and 6).
  - **Codegen,** after any task that adds, removes or changes an endpoint or a handler (2, 3, 4, 5), on a scratch copy so the worktree
    never holds generated code:
    `S=$(mktemp -d)/cg-<n>; rsync -a --delete --exclude bin --exclude obj --exclude node_modules --exclude .git <wt>/ $S/ && cd $S/src/Meshstead.Web && dotnet run -- codegen write && dotnet run -- codegen test`.
    Both must exit 0. Paste both exit codes in the PR. (`describe-routing` cannot be used: WolverineFx 6.64 refuses it once a recurring
    schedule is registered.)
- **Wolverine idiom first.** Every shape names its skill and section. A departure carries `// Idiom deviation: <why>` at the code and in
  the report. This slice adds no endpoint and no handler; it changes pure rules, one reader, one store, one event, and deletes two
  endpoints. One endpoint per file (`LayoutTests`); no `IResult` (a diff that touches `ReturnTypeTests`' allowlist is a review finding); no
  `[Entity]` on a guarded document (`ReadPathTests.DeclarativelyGuarded`).
- **Stored shapes.** One event field appended with a default (`ThreadCompacted.HistoryFromJoin`, Task 3) and its projection's copy; one
  document property removed (`Organization.GuestsSeeEarlierFiles`, Task 4). No index, no new document, no new message type, no data upgrade.
- **Product copy.** Neutral words (org, room, person, team, admin, owner, guest, member, agent), never "household", no first person, plain
  sentences. Every new sentence is listed under "Copy" below; a task may not invent another without adding it there.
- **Review.** Every task gets an Opus review with an **Idiom verdict** in the PR template. Tasks 2, 3 and 4 also get a T3 deep review that
  re-runs every mutation (2 changes who a turn speaks to; 3 changes what every history read and every prompt holds and appends a stored
  event field; 4 removes a stored setting). Green CI is not review.
- **Who implements.** As marked. Pi takes Task 6 (web copy, mechanical, sampled proofs) by the "mechanical work goes to Pi" default;
  Claude reviews its diff and re-runs every gate. Every other task needs full mutation proofs on APPSVR2, which a reviewer re-runs, so Pi
  is not used for them.
- **Hindsight** was not searched before naming the tests: its tools were not available in the session that wrote this plan. Each
  implementer calls `hindsight_search_knowledge_pages` for "guest" and "join time" before writing a test, and says what it found.

**Shared files** (merge in the order given; numbers are relative to base 74af7f2):
- **`src/Meshstead.Core/Orgs/OrgSnapshot.cs`, `src/Meshstead.Core/Orgs/MartenOrgSnapshotSource.cs`:** Task 1 adds `GuestJoins`; Task 4
  removes `GuestsSeeEarlierFiles`.
- **`src/Meshstead.Web/Chat/HubTurnNotifier.cs`:** Task 3 changes `MessagePosted` (`:136-165`); Task 4 changes `TurnPart` (`:71-83`).
- **`src/Meshstead.Agent/Turns/TurnContextBuilder.cs`:** Task 2 changes `Build` (`:32-74`); Task 5 replaces `Pins` (`:11-16`).
- **`src/Meshstead.Agent/Turns/DecideNextHandler.cs`, `src/Meshstead.Agent/Turns/PromptBuilder.cs`:** Task 3 passes one flag to
  `PromptBuilder.Build` (`:216-228`) and adds the tail line. The **web search plan** (`2026-11-18-web-search-slice.md`, merged) Task 4 edits
  `DecideNextHandler.cs:125` and `TurnLoader.cs`; whichever merges second rebases (different lines).
- **`src/Meshstead.Core/Rooms/TurnStepEvents.cs`:** Task 3 appends `ThreadCompacted.HistoryFromJoin`. **Slice 2** appends
  `ThreadStarted.OutsideTracked` and `ConversationThread.ReadOutsideAt`: different records, trailing defaults, so a text rebase only and no
  schema collision. Slice 2 leaves `ApprovalAuthority` unchanged, and this slice does not touch it.
- **Route tables:** `tests/Meshstead.Web.Tests/Api/WireSurfaceTests.cs` (`Routes`, count pinned at `:132`, 85 on base),
  `Architecture/EndpointAuthorizationTests.cs` (`:67`, `:77`), `Architecture/CallerMiddlewareTests.cs` (`:284`, `:295`). The pinned count
  moves three ways: **web search Task 2 +2** (`GET`, `PUT /api/admin/search`), **slice 1 Task 7 +1** (`POST /api/admin/jobs/{jobId}/pause`),
  **this slice's Task 4 −2** (`GET`, `PUT /api/admin/room-settings`). Whichever merges later restates the count from `origin/dev`; slice 1
  Task 8 pins the admin answer methods (`AdminAnswerTests`) and restates the same way.
- **`web/src/features/admin/api.ts`, `web/src/shared/query/keys.ts`:** Task 4 removes `RoomSettings` (`api.ts:76-79`) and
  `keys.rooms.settings` (`keys.ts:48-49`); web search Task 2 adds its setting there; slice 1 Task 7 adds the admin pause to `api.ts`. Any
  order; the later one rebases.
- **`tests/Meshstead.Web.Tests/GuestTestData.cs`:** created by Task 1, used by every later task, changed by none.

## Binding points (each binds every task it names)

- **All tasks: the rule, exactly.** For a person `p`, a shared room `r` and a thing posted or made at `at`:
  - `p` is a member or an admin, or `r` is a private room: the rule does not apply; today's checks decide.
  - Otherwise let `since` be `p`'s join time in `r`. **A missing join time is "nothing earlier"**, never the oldest possible
    (`RoomOwnership.cs:40`'s default is not reused). **A person not in the org counts as a guest** (fail closed, as
    `MartenConversationReader.cs:129` and `ApprovalTests.a_card_made_with_someone_the_org_does_not_know_counts_them_as_a_guest` already do).
  - A person's message, a job's post, a chat's title (at the chat's start) and a room notice: readable when `at >= since`.
  - Anything a turn wrote: readable when `p` is in the turn's stored audience **and** `since <=` the turn's start. A turn with no record,
    no stored audience or no start time is readable by no guest (fail closed).
  - It only ever narrows what `VisibilityPolicy`, the file rule, the card rule and the guest flags already allow. Nothing here widens.
- **Tasks 2, 5: one audience rule.** A guest is in a turn's audience only when their join time in the room is at or before the time its
  message was posted (`GuestHistory.Hears`, used in `TurnContextBuilder.Build` only: at the pin, `RunTurnHandler.cs:82-83`, and at every later
  step, `TurnLoader.cs:70`). Where only a turn record is at hand (the running-turns list, the end notice: Task 5), the equivalent test is the
  witness rule: in the pinned audience and joined at or before the turn's start. Members are unchanged.
- **Tasks 3, 4, 5: per room.** A guest's join time in one room never decides a read in another. A record shared with a guest from another
  room is still read only by someone in that room now (`MartenConversationReader.cs:59-76`, `ChatArtifactStore.cs:61-68`).
- **Task 4: no exceptions.** After it, nothing in `src/` or `web/src/` names `GuestsSeeEarlierFiles` or `guestsSeeEarlierFiles` (a grep in
  the PR), and a stored org row with the key loads.
- **All tasks: the flags stay** (spec §3.6, §5.1). `WrittenWithoutGuest` on lists, workspaces, files and skills, `BuiltWithGuest` on cards
  and summaries, `AudienceHasGuest` on tool calls and `GuestVisible` on org records keep their meaning and their checks. Folding them is not
  scheduled.

---

## Group A: the leak of message text

### Task 1 [Sonnet]: The rule, and the join times in the org snapshot

Why first: every later task calls it, and its fail-closed default must be on `dev` before Task 2 makes a missing join time bite.
Shippable alone: it adds a pure rule and a snapshot field, and changes no answer.

**Files:**
- Create: `src/Meshstead.Core/Visibility/GuestHistory.cs` (namespace `Meshstead`); `src/Meshstead.Core/Rooms/TurnWitnesses.cs`
  (namespace `Meshstead.Rooms`).
- Modify: `src/Meshstead.Core/Orgs/OrgSnapshot.cs` (`:5-20`); `src/Meshstead.Core/Orgs/MartenOrgSnapshotSource.cs` (`:14-36`).
- Test: Core `GuestHistoryTests.cs` (new, beside `VisibilityPolicyTests.cs`); Web `Leak/GuestSnapshotTests.cs` (new);
  `tests/Meshstead.Web.Tests/GuestTestData.cs` (new, see Global Constraints).

**Interfaces:**
- **`OrgSnapshot`** gains, after `Zones`, `IReadOnlyDictionary<RoomId, IReadOnlyDictionary<PersonId, DateTimeOffset?>>? GuestJoins = null`:
  for each **shared** room, each guest listed in it who is in the org, with their join time, or null when the room has none for them. A
  private room has no entry. Its doc says so, and that a snapshot built without it (`null`) reads every guest as having no join time
  anywhere (fail closed). `GuestsSeeEarlierFiles` stays until Task 4.
- **`MartenOrgSnapshotSource.GetAsync`** fills it from the rooms it already loads (`:22`): `r.Kind == RoomKind.Shared`, people in the org
  whose role is `Guest`, `r.JoinedAt.TryGetValue(p, out var at) ? at : null`. No new query. The unknown-org branch (`:14-17`) passes an
  empty map.
- **`public sealed record TurnWitness(IReadOnlyCollection<Guid>? Audience, DateTimeOffset? From)`** in `GuestHistory.cs`: who a thing's turn
  spoke to, and the moment from which a guest must have been in the room. `public static TurnWitness Unknown { get; } = new(null, null);`
- **`public static class GuestHistory`:**
  - `DateTimeOffset? Since(OrgSnapshot org, RoomId room, PersonId person)`: null when `person` is a member or an admin of the org, or
    `room` has no entry (a private room); `DateTimeOffset.MaxValue` when `person` is not in the org, or is a guest whose time is missing, or
    `GuestJoins` is null; otherwise the guest's join time.
  - `bool MayRead(PersonId viewer, RoomId room, DateTimeOffset at, TurnWitness? writtenBy, OrgSnapshot org)`: the rule of the binding point.
    `writtenBy` null means a person's or a job's thing (by time); otherwise `writtenBy.Audience` contains `viewer`, `since <= writtenBy.From`,
    and `at >= since`.
  - `bool MayAllRead(IReadOnlySet<PersonId> audience, RoomId room, DateTimeOffset at, TurnWitness? writtenBy, OrgSnapshot org)`: every person in it may.
  - `bool Hears(PersonId person, RoomId room, DateTimeOffset messageAt, OrgSnapshot org)`: `Since(...) is not { } s || s <= messageAt`.
  - `bool AnyGuest(IReadOnlySet<PersonId> audience, RoomId room, OrgSnapshot org)`: someone in it has a `Since` (so a person not in the org
    counts).
  - `DateTimeOffset? LatestSince(IReadOnlySet<PersonId> audience, RoomId room, OrgSnapshot org)`: the latest `Since` among them, or null
    (what the reader's SQL may narrow by).
- **`public static class TurnWitnesses`** (`TurnWitnesses.cs`):
  - `Task<IReadOnlyDictionary<Guid, TurnWitness>> LoadAsync(IQuerySession q, IEnumerable<Guid> turnIds, CancellationToken ct)`: one
    `LoadManyAsync<TurnRecord>`; each to `new TurnWitness(record.Audience, record.StartedAt)`; an id with no record is absent.
  - `TurnWitness? For(MessageRecord m, IReadOnlyDictionary<Guid, TurnWitness> turns)`: null for `AuthorKind.Person` and `AuthorKind.Job`;
    for `AuthorKind.Agent`, its turn's witness, or `TurnWitness.Unknown` when it has no `TurnId` or no record. The one place a message's
    kind is turned into a writer.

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
    - `someone_the_org_does_not_know_counts_as_a_guest`: `AnyGuest` true and `MayRead` false for a person not in `People`; a member alone →
      `AnyGuest` false.
    - `a_guest_hears_a_turn_only_for_a_message_from_after_their_join` (`Hears`), with the member control.
    - `latest_since_is_the_latest_join_of_the_guests` (two guests; null with members only).
  - Web `GuestSnapshotTests`:
    - `the_snapshot_holds_each_shared_rooms_guests_and_when_they_joined`: `FamilyAsync`, the guest added to `G` at a set clock time; the
      snapshot's `GuestJoins[G][guest]` is that time; the admin and the member are not in it; the admin's private room has no entry.
    - `a_guest_who_left_and_came_back_has_the_new_join_time` (`SetRoomPeopleAsync` twice, the clock moved between).
    - `a_guest_listed_without_a_join_time_reads_as_none` (a room stored straight with the guest in `People` and not in `JoinedAt`).
- [ ] **Step 2: Run** `*GuestHistory*`, `*GuestSnapshot*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*VisibilityPolicy*`, `*Leak*` and the full Web suite → PASS. **Mutation proofs:** compare `at > since` →
  `…from_their_join_time_on` red (the `at = since` row); read a missing time as `MinValue` → `…time_is_missing` red; drop the audience check
  → `…were_in_its_audience` red; drop `since <= From` → `…came_back_after…` red; read `Unknown` as a member → `…unknown_turn…` red; give
  private rooms an entry → `…private_room_is_theirs` red; key times by person only → `…per_room` red; treat a null map as "no guests" →
  `…without_join_times…` red; read a person not in the org as a member → `…does_not_know_counts_as_a_guest` red; take the earliest join in
  `LatestSince` → `latest_since…` red; fill members into `GuestJoins` → `…shared_rooms_guests…` red (the member assert).
- [ ] **Step 5: Commit** `feat(guests): one rule for what a guest may read, and their join times in the org snapshot`

**Shapes:** wolverine-handlers-pure-functions ("The design philosophy"; "Return values as testable outputs"): the rule is a pure function
over a snapshot; the one load is a plain Marten `LoadManyAsync` by id, which `ReadPathTests` allows for every document.

**Delete:** nothing.

---

### Task 2 [Opus]: A guest who joined after a turn's message is not in its audience

Without this, a guest added while a message waits for its turn is pinned into a turn whose own trigger the reader (Task 3) then filters out
of its prompt, and a guest who left and came back is spoken to again by a turn that worked without them.

**Files:**
- Modify: `src/Meshstead.Agent/Turns/TurnContextBuilder.cs` (`:32-74` `Build`).
- Test: Core `TurnContextBuilderTests.cs`; Web `Leak/TurnAudienceTests.cs`.

**Behaviour:**
- In `Build`, a guest of the room is in the audience only when `GuestHistory.Hears(person, room, trigger.At, c)`. So: a guest added after
  the message was posted, even before the turn started, is not in the pinned audience (the pin is `Build`'s audience,
  `RunTurnHandler.cs:82-83`); a guest who left and came back, at any point after the message, is not in any later step's audience
  (`TurnLoader.cs:70` calls `Build` at each step); a guest with no join time is in none. Members are spoken to exactly as today.
- A guest left out this way gets none of the turn's hub sends, which go to `ctx.Audience` (`HubTurnNotifier.cs:28-112`, slice 1 Task 5).
- **The speaker.** If the person a turn acts for is a guest whose **known** join time is after the message (they left and came back after
  posting it), `Build` refuses as for a speaker no longer in the room (`:56-57`), and the turn ends with the existing notice for that.
  **A guest with no join time is not refused**: the turn runs for them, they are not in its audience (they `Hears` nothing), and its reply,
  card and hub sends are not shown to them. No install has such a guest today (Decided 8); this row keeps a missing time from becoming a
  failure.

**Interfaces:** `Build(...)` keeps its signature. The audience line (`:69`) adds
`.Where(p => GuestHistory.Hears(new PersonId(p), new RoomId(room.Id), trigger.At, c))`; the speaker check (`:56-57`) adds a refusal when
`GuestHistory.Since(c, room, speaker) is { } s && s != DateTimeOffset.MaxValue && s > trigger.At`. `Pins` (`:16`) is unchanged here
(Task 5 replaces its other two callers).

- [ ] **Step 1: Failing tests:**
  - Core `TurnContextBuilderTests`: `a_guest_added_after_the_message_is_not_in_the_audience` (control: added at the message's time is);
    `a_guest_who_came_back_after_the_message_is_not_in_the_audience`; `a_guest_with_no_join_time_is_in_no_audience`;
    `a_member_added_after_the_message_is_spoken_to_as_before` (control: members unchanged);
    `a_turn_for_a_guest_who_came_back_since_posting_does_not_run`;
    `a_turn_for_a_guest_with_no_join_time_runs_without_them_in_its_audience` (no throw; the audience lacks the speaker).
  - Web `TurnAudienceTests` (the recipe of `a_turn_queued_before_someone_joins_and_started_after_speaks_to_them`, `:130-157`: `BlockNextCall`,
    a second post, `SetPeopleAsync`):
    - `a_guest_added_while_a_message_waits_for_its_turn_is_not_pinned`: the second turn's `TurnStarted.Audience` lacks the guest. The
      existing `:130` test (a member joins) stays green unchanged and is the control.
    - `a_guest_who_leaves_and_comes_back_during_a_turn_is_not_spoken_to_again`: the guest is pinned, leaves during step 1 (in
      `f.Sandbox.OnRun`, as `:68-73`), comes back; after `HubTests.SentinelAsync` the guest's connection received no `turnDelta`,
      `toolStarted`, `toolFinished` or `turnCompleted` for that turn; the member's received them (control). The hub sends alone are the
      probe: they go to the step's `ctx.Audience`.
- [ ] **Step 2: Run** `*TurnContextBuilder*`, `*TurnAudience*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Hub*`, `*EngagedWork*`, `*OptionalTurn*`, `*ToolTurn*`, `*Listening*`, `*JobRun*`, `*RunningTurns*` and the
  full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:** compare with the turn's start instead of the message's time →
  `…waits_for_its_turn_is_not_pinned` red; apply the rule only when the turn starts (pass the pinned list through unfiltered once it is set)
  → `…leaves_and_comes_back…` red; apply it to members too → `a_member_added_after_the_message…` and the `:130` control red; let the
  returning speaker through → `…does_not_run` red; refuse a speaker with no join time → `…runs_without_them…` red.
- [ ] **Step 5: Commit** `fix(turns): a guest who joined after a turn's message is not spoken to by it`

**Shapes:** wolverine-handlers-pure-functions (`Build` stays pure; the snapshot and the trigger are already its arguments).

**Delete:** nothing.

---

### Task 3 [Opus]: Messages and summaries through the reader; the hub's message push; the agent is told

The heart of the slice: the one reader of history applies the rule, so the HTTP read, the hub push, the skill page's cited line and every
prompt agree, and the agent is told why it has no earlier history.

**Files:**
- Modify: `src/Meshstead.Core/Rooms/MartenConversationReader.cs` (`:18-57` `ReadAsync`/`ReadAfterAsync`, `:59-76` `ReadByIdsAsync`, `:78-113`
  `ReadContextAsync`, `:122-136` `UsableSummaryAsync`); `src/Meshstead.Core/Rooms/IConversationReader.cs` (docs `:13-35`);
  `src/Meshstead.Core/Rooms/TurnStepEvents.cs` (`ThreadCompacted`, `:155-175`); `src/Meshstead.Core/Rooms/ThreadSummaryRecord.cs` (`:6-52`);
  `src/Meshstead.Agent/Turns/CompactThreadHandler.cs` (`:141-147`); `src/Meshstead.Web/Chat/HubTurnNotifier.cs` (`:136-165`);
  `src/Meshstead.Agent/Turns/PromptBuilder.cs` (the tail); `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (`:216-228`).
- Test: Web `Leak/GuestMessageTests.cs` (new); `Leak/SummaryLeakTests.cs`; `Leak/ReaderPrefilterTests.cs`; `Api/HubTests.cs`;
  `Leak/SkillLeakTests.cs` (the cited line); Core `PromptBuilderTests.cs`.

**Behaviour:**
- **Messages.** `ReadAsync`, `ReadContextAsync` and `ReadByIdsAsync` keep a message only when `UsableFor` passes (today) **and**
  `GuestHistory.MayAllRead(audience, room, m.At, TurnWitnesses.For(m, turns), org)`. A reply is read by its turn's witness, a person's or a
  job's message by time. So `GET /api/threads/{threadId}/messages`, the skill page's cited line (`Core/Skills/SkillStore.cs:626`) and the
  prompt agree.
- **The prompt.** A turn whose audience holds a guest of the room is given no message, no reply and no step from before the guest joined
  (steps come only with the message they answer, `:95-97`), and only a summary that fits that audience (below). When the guest leaves, the
  next turn has the full history again, summarised or not (spec §3.10 example 2).
- **Steps and the by-id read follow their message.** A step is read only for a message kept above (`InReplyTo`, `:94-97`). By Task 2, a guest
  who may read a message was in the audience of every turn that answers it, so no second check is added: no test could show it matters.
- **Summaries, by the audience they fit.** `ThreadCompacted` gains `bool HistoryFromJoin = false`, appended; `CompactThreadHandler` writes
  `true` when the compacting audience holds a guest of the room (`GuestHistory.AnyGuest`), else `false`. The projection copies it. Then:
  - **An audience with a guest** uses a summary only when it is `BuiltWithGuest`, `HistoryFromJoin`, and
    `GuestHistory.MayAllRead(audience, room, s.At, new TurnWitness(s.Audience, s.At), org)`. So a summary built with a guest before this slice
    (from full history) is never used for a guest again, and one built for a guest who has since left and come back is not used for them.
    (The summary's own time stands in for its turn's start: by Task 2 a guest in its audience joined before that turn's message.)
  - **An audience with no guest** never uses a `HistoryFromJoin` summary: it covers only what was said since a guest joined, while its
    `UpToVersion` spans the thread, so using it would drop everything before the join for good. The reader skips it and takes the newest
    older summary that passes today's checks, or none (then the newest messages, at most `MaxLast`, and the turn compacts again if it must).
  - Summaries are never sent to a client; this is the prompt side only.
- **The hub.** `MessagePosted` sends to a connection only when `VisibilityPolicy.CanSee` passes (today) **and** `GuestHistory.MayRead`, with the
  reply's witness loaded by `TurnWitnesses.LoadAsync` (one load, only for an agent's message). A turn pinned before a guest joined posts its
  reply after the join: members get it, the guest does not, live or on reload.
- **What the agent is told.** When the audience holds a guest of the room, the prompt's tail gets one fixed line (Copy). Never in the head, so
  the cached head is unchanged. It ships in this task because this is the task that makes it true.
- **Cost.** The witnesses are loaded once per page of candidates, and only when `GuestHistory.AnyGuest` holds. When it holds, the SQL also
  narrows by `m.At >= GuestHistory.LatestSince(...)` (a superset of what the rule keeps: a turn's work is posted after its start, which is after
  the guest's join). When `LatestSince` is `MaxValue` the read answers empty without a message query.

**Interfaces:**
- `MartenConversationReader`: one private `GuestFilterAsync(IReadOnlyList<MessageRecord> page, RoomId room, IReadOnlySet<PersonId> audience, OrgSnapshot org, CancellationToken)`
  used by `ReadAfterAsync` per page (before counting toward `last`) and by `ReadByIdsAsync` (per message's own room). **`ReadAfterAsync` needs
  the room before its first query** (for `LatestSince`): `ReadContextAsync` already loads the thread by id (`:85`) and passes the room in;
  `ReadAsync` loads the thread by id the same way, only when someone in the audience is not a member or admin of the org. The class doc names
  `GuestHistory` as the second rule after `VisibilityPolicy`.
- `ThreadCompacted(..., bool ReadPrivate = false, bool HistoryFromJoin = false)`; `ThreadSummaryRecord.HistoryFromJoin`, doc: "built while a
  guest of the room was in its audience, from what was said since their join; false on an event written before this field".
- `HubTurnNotifier.MessagePosted(MessageRecord record)`: signature unchanged.
- `PromptBuilder.Build(..., bool guestListening = false)`; `DecideNextHandler` passes `GuestHistory.AnyGuest(ctx.Audience, ctx.Room, org)`.

- [ ] **Step 1: Failing tests** in `GuestMessageTests` (the guest added with `AddGuestToRoomAsync` at a set time; messages through
  `PostAsAsync`; turns with the echo or the fake provider):
  - `a_guest_never_reads_a_message_from_before_they_joined`: messages 1 and 2 before the join, 3 after; the guest's `GET …/messages` holds only
    3; the member's holds all three (control).
  - `a_guest_never_reads_a_reply_from_a_turn_pinned_before_they_joined`: a member's message starts a turn held at its model call (`HoldCall`);
    the guest is added; the call is released and the reply is posted after the join. The guest's `GET …/messages` lacks the reply; the guest's
    hub connection got no `messagePosted` for it (after `SentinelAsync`); the member got both (control).
  - `a_guest_reads_replies_of_turns_that_spoke_to_them`: after the join, a member's message and its reply are both read by the guest.
  - `a_guest_who_left_and_came_back_reads_only_from_the_return`: messages before the first join, during the first stay, and after the return;
    only the last are read.
  - `a_guest_who_left_and_came_back_during_a_turn_does_not_read_its_reply` (the turn started while they were in; they left and came back before
    its reply).
  - `a_guests_join_time_in_another_room_does_not_count`: the guest joined room A early and room B late; B's earlier messages stay unread.
  - `a_turn_heard_by_a_guest_is_given_nothing_from_before_they_joined`: earlier messages carry a marker; the guest posts after joining; the prompt
    (`f.Model.Calls`) holds none of the markers, does hold the guest's message, and its tail holds the fixed line.
  - `when_the_guest_leaves_the_next_turn_has_the_whole_history` (control for the one above, no compaction; no fixed line).
  - `members_keep_the_earlier_history_after_a_summary_made_while_a_guest_listened`: a pre-join message carries a marker; the guest joins; a
    turn the guest hears compacts (`f.SetContextWindowAsync(1_000)`, as `Api/CompactionTests.cs:27` forces one); the stored `ThreadCompacted` has
    `HistoryFromJoin: true`; the guest leaves; the next member turn's prompt holds the pre-join marker.
  - `a_guest_with_no_join_time_reads_nothing_and_the_query_is_skipped` (no `MessageRecord` query issued, counted as `ReaderPrefilterTests` counts).
  - In `SummaryLeakTests`:
    - `a_summary_built_with_a_guest_before_this_change_is_not_used_for_them`: a `ThreadCompacted` appended straight with `BuiltWithGuest: true`,
      the guest in `Audience`, no `HistoryFromJoin`, and **`At` after the guest's join on the fixture clock** (so the witness passes and only
      `HistoryFromJoin` can hide it).
    - `a_summary_built_for_the_guest_now_is_used`.
    - `a_summary_built_before_the_guest_came_back_is_not_used`: seeded with **`BuiltWithGuest: true` and `HistoryFromJoin: true`**, `At` before the
      return, so only the witness can hide it.
  - In `ReaderPrefilterTests`: `a_guests_read_of_a_long_earlier_history_is_one_page` (600 messages before the join, 3 after: one query).
  - In `SkillLeakTests`: `a_skill_page_does_not_quote_a_message_from_before_the_guest_joined` (a skill the guest may see, citing an earlier
    message: the cited line is absent).
  - Core `PromptBuilderTests`: `a_guest_listening_adds_the_fixed_line_to_the_tail_only` (head bytes equal with and without); `no_guest_no_line`.
- [ ] **Step 2: Run** `*GuestMessage*`, `*SummaryLeak*`, `*ReaderPrefilter*`, `*SkillLeak*`, `*Hub*`, `*PromptBuilder*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*Compaction*`, `*StepTurn*`, `*ToolTurn*`, `*EngagedWork*`, `*Listening*`, `*PlatformPrompt*` and the
  full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:** drop the guest filter from `ReadAfterAsync` → `…from_before_they_joined` red;
  judge a reply by time only (witness null for agents) → `…turn_pinned_before…` red (HTTP); drop the rule from the hub only →
  `…turn_pinned_before…` red (hub assert) while the HTTP assert stays green; drop it from `ReadByIdsAsync` → `…does_not_quote…` red; drop
  `HistoryFromJoin` from the guest-audience check → `…before_this_change…` red; drop the summary's witness → `…before_the_guest_came_back…` red;
  let a no-guest audience use a `HistoryFromJoin` summary → `members_keep_the_earlier_history…` red; write `HistoryFromJoin: false` always →
  `…built_for_the_guest_now_is_used` red; narrow SQL by the earliest `Since` → `…long_earlier_history_is_one_page` red; query anyway for
  `MaxValue` → `…query_is_skipped` red; key the rule by the guest's first room → `…another_room…` red; never narrow the prompt (filter only HTTP)
  → `…given_nothing_from_before…` red; put the line in the head → `…tail_only` red; always add it → `no_guest_no_line` red.
- [ ] **Step 5: Commit** `fix(guests): a guest reads a room's messages, and the agent hears its history, only from when they joined`

**Shapes:** marten-event-versioning-and-upcasting ("Start here: don't change the past"; "Payload changes the serializer can absorb": a new member
with a default reads old events as the default, no upcaster); marten-projections-single-stream (the summary record's `Create` copies one more
field); wolverine-handlers-pure-functions (the rule). The reader stays the one reader of its three documents (`ReadPathTests`).

**Delete:** `UsableSummaryAsync`'s own `guestPresent` test (`:129`), replaced by `GuestHistory.AnyGuest`, which also counts a person not in the
org (as `:129` does).

---

## Group B: files, the setting, room reads, the app and the guard

### Task 4 [Sonnet]: Shared files by the same rule, and the org setting goes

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
  `GuestHistory.MayRead(viewer, room, a.At, witness of a.TurnId, org)` passes, on top of today's `CanSee` and `WrittenWithoutGuest` checks. This
  covers `GET /api/threads/{threadId}/files`, `GET /api/threads/{threadId}/artifacts/{id}` (the same fixed 404), the downloads and the delete
  dialog's counts (all through `ChatArtifactStore`; `Web/Lifecycle/DownloadZip.cs:71`, `LossCounts.cs`).
- **The live part goes to the turn's audience,** as every other turn send does: `HubTurnNotifier.TurnPart` adds `ctx.Audience.Contains(p)` to the
  file rule. By Task 2 that already leaves out a guest who joined late or came back. No witness load. (A member added mid-turn now sees a part on
  reload rather than live, as with every other send of that turn since slice 1 Task 5.)
- **The setting goes, everywhere.** `Organization.GuestsSeeEarlierFiles`, `OrgSnapshot.GuestsSeeEarlierFiles`, `RoomSettings`,
  `GET /api/admin/room-settings`, `PUT /api/admin/room-settings`, the Rooms page's "Guests and earlier files" card, its sentence, its query key and
  its API functions. A file written while no guest was there is hidden from every guest, always.
- **Old rows still load.** A stored `Organization` whose JSON still has the key loads, and the key is dropped the next time the org is stored.
  (Marten's default System.Text.Json serializer ignores members it does not know; `Program.cs` sets no option that changes that. The test proves it.)
- `ChatArtifactStore.CanSee(PersonId, Visibility, bool, OrgSnapshot)` loses its org-setting clause: `VisibilityPolicy.CanSee(...) && !(writtenWithoutGuest && guest)`.

**Interfaces:**
- `ChatArtifactStore.ForViewerAsync` and `ListForViewerAsync` load the witnesses of the files they would answer (one load, only when the viewer is a
  guest of the room), and keep a file only when the rule passes. The class doc names `GuestHistory`.
- `HubTurnNotifier.TurnPart(TurnContext ctx, TurnPartAdded part, long seq)`: signature unchanged.
- `AdminOrgAuditTests.an_org_setting_saved_from_an_older_read_cannot_undo_the_switch_behind_its_audit_row` keeps its point with the other org write:
  `PUT /api/org/tag-rules` (`Web/Admin/OrgEndpoints.cs`, which also stores the org); it asserts the rules are unchanged.
- `AdminCallerTests` (`:83-85`): the "settings change" step uses `PUT /api/org/tag-rules` the same way.

- [ ] **Step 1: Failing tests:**
  - `FileLeakTests`:
    - `a_guest_never_sees_a_file_shared_by_a_turn_pinned_before_they_joined`: the turn is held; the second guest is added; the turn shares a file
      from a workspace written **with** a guest present (the first guest, in the room from the start), so only the new rule can hide it.
      `GET …/files` lacks it for the second guest, `GET …/artifacts/{id}` is the fixed 404, the hub sent no `turnPart` to them; the first guest and
      the member see it (controls).
    - `a_guest_who_was_in_the_turns_audience_sees_its_file` (control).
    - `an_org_stored_with_the_removed_setting_still_loads`: an org row with `"GuestsSeeEarlierFiles": true` written straight into its JSON;
      `LoadAsync<Organization>` succeeds; an admin's `PUT /api/admin/jobs-paused` still works on it; the file written without a guest stays hidden
      from the guest. Replaces `turning_the_option_off_again_hides_the_file_from_the_guest` and the option rows of
      `a_guest_added_later_sees_no_file_from_a_workspace_written_without_a_guest` (`:166-220`), which keeps its no-option rows.
  - Route tables: the two routes leave `WireSurfaceTests.Routes` (count down by two), `EndpointAuthorizationTests.Audiences` and
    `CallerMiddlewareTests.Converted`.
  - `DownloadTests`: `a_guests_download_holds_no_file_from_a_turn_pinned_before_they_joined`.
  - Web app (`RoomsAdminPage.spec.ts`): `the rooms page has no guests and earlier files card` and `it never asks for room settings` (no request to
    `/api/admin/room-settings`); the old toggle rows are deleted.
- [ ] **Step 2: Run** `*FileLeak*`, `*TurnPart*`, `*Download*`, `*AdminOrgAudit*`, `*AdminCaller*`, `*WireSurface*`, `*EndpointAuthorization*`,
  `*CallerMiddleware*`; `pnpm test` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*Lifecycle*`, the full Web suite, `pnpm test && pnpm typecheck` → PASS. Codegen → both exit 0.
  `grep -rn "uestsSeeEarlierFiles" src web/src` is empty (paste it). **Mutation proofs:** drop the turn rule from `ListForViewerAsync` →
  `…pinned_before_they_joined` red (the list assert); from `ForViewerAsync` → the same test red (the 404 assert); drop `ctx.Audience.Contains` from
  `TurnPart` → the same test red (the hub assert) while the HTTP asserts stay green; drop `WrittenWithoutGuest` from `CanSee` →
  `a_guest_added_later_sees_no_file_from_a_workspace_written_without_a_guest` red; keep the card → its web row red.
- [ ] **Step 5: Commit** `fix(guests): a guest sees a shared file only if its turn spoke to them; the earlier-files setting is removed`. Deploy note:
  no schema change; org rows keep the old key until next stored.

**Shapes:** wolverine-http-fundamentals ("Preferred file layout": two endpoint files deleted, nothing else moves); marten-event-versioning-and-upcasting
("Payload changes the serializer can absorb", which holds for documents too: a removed member is ignored on load). No `IResult` is added or removed.

**Delete:** `AdminRoomSettings.cs`, `PutRoomSettings.cs`, `RoomSettings`; `Organization.GuestsSeeEarlierFiles`; `OrgSnapshot.GuestsSeeEarlierFiles` and
its copy in `MartenOrgSnapshotSource`; `FileFetchTestData.SetGuestsSeeEarlierFilesAsync`; `AdminRoomSettingsTests.cs`; the two FileLeakTests option rows;
in the web app `RoomSettings`, `getRoomSettings`, `saveRoomSettings`, `keys.rooms.settings`, `settingsQuery`, `saveSettings`, `guestsSeeEarlierFiles`,
`guestFilesSentence` and the card.

---

### Task 5 [Sonnet]: Chat titles and room notices by join time; the running-turns list and the end notice by the turn's witness

**Files:**
- Create: `src/Meshstead.Core/Rooms/ThreadTitles.cs`.
- Modify: `src/Meshstead.Web/Chat/ListThreads.cs` (`:54-82`); `src/Meshstead.Web/Chat/ThreadView.cs`; `src/Meshstead.Web/Lifecycle/DownloadZip.cs`
  (`:61-72`); `src/Meshstead.Web/Lifecycle/ListRoomNotices.cs` (`:23-37`); `src/Meshstead.Agent/Turns/TurnContextBuilder.cs` (`:11-16` `Pins`);
  `src/Meshstead.Agent/Turns/TurnLoader.cs` (`:114-132` `NoticeContextAsync`); `src/Meshstead.Web/Chat/ListRunningTurns.cs` (`:63-73`).
- Test: Web `Leak/GuestRoomReadTests.cs` (new); `Api/DownloadTests.cs`; `Api/RunningTurnsTests.cs`; `Leak/TurnAudienceTests.cs`.

**Behaviour:**
- **Chat titles** are a person's words at the chat's start. For a guest, a chat that started before their join time is listed with the fixed title
  "Earlier conversation", and its `ThreadView` says `EarlierHidden: true`. Chats started after the join show their title. The same title is used for
  the chat's folder in a download (`DownloadZip.cs:119`). Every open chat is still listed, so a guest can take part in it from now on. A chat's start
  time is a fact the list already shows; it is not hidden.
- **Room notices** (`GET /api/rooms/{roomId}/notices`) hold, for a guest, only notices at or after their join time.
- **The running-turns list and the end notice** list or tell a guest of a turn only when they are in its pinned audience and joined at or before its
  start (the witness rule, equivalent to Task 2's rule for a turn that started after it). So a guest who came back mid-turn is shown no bubble it
  could never clear, and gets no end notice for it. No trigger is loaded.

**Interfaces:**
- `ThreadTitles.EarlierTitle = "Earlier conversation"`; `ThreadTitles.For(ConversationThread t, PersonId viewer, OrgSnapshot org) → (string Title, bool EarlierHidden)`
  through `GuestHistory.MayRead(viewer, room, t.StartedAt, null, org)`.
- `ThreadView(Guid Id, string Title, DateTimeOffset StartedAt, IReadOnlyList<Listening> Listening, bool CanDelete = false, bool EarlierHidden = false)`
  (trailing and optional, as `CanDelete`).
- `ListThreadsEndpoint.Get` takes the snapshot (`IOrgSnapshotSource`); `DownloadZip.PlanAsync` already has `org`.
- `ListRoomNoticesEndpoint.Get` takes the snapshot and filters with `GuestHistory.MayRead(me, room, n.At, null, org)`. Still at most 50, newest first.
- `Pins(pinned, person)` becomes `Speaks(TurnRecord record, Guid person, RoomId room, OrgSnapshot org)`: the pinned test
  (`record.Audience is null || record.Audience.Contains(person)`), and for a guest of the room also
  `GuestHistory.MayRead(person, room, record.StartedAt ?? DateTimeOffset.MinValue, new TurnWitness(record.Audience, record.StartedAt), org)`.
  `NoticeContextAsync` and `ListRunningTurnsEndpoint.Get` take the snapshot and use it.

- [ ] **Step 1: Failing tests** in `GuestRoomReadTests`:
  - `a_guest_sees_earlier_chats_listed_under_a_fixed_title`: a chat titled with a marker before the join, one after; the guest's
    `GET /api/rooms/{G}/threads` has "Earlier conversation" with `earlierHidden: true` for the first and the real title for the second; the body
    holds no marker; the member sees both titles (control).
  - `a_guest_sees_only_room_notices_from_after_they_joined` (control: the member sees all).
  - `a_guest_lists_no_checkpoint` (pins today's refusal, `Tools/Sandbox/CheckpointAuthority.cs:25-28`; it passes at once, and the PR says so; it is
    named by Task 7's guard).
  - `DownloadTests.a_guests_download_names_earlier_chats_by_the_fixed_title` (the zip's folder names).
  - `RunningTurnsTests.a_guest_who_came_back_during_a_turn_is_not_shown_it_running` (control: the member is).
  - `TurnAudienceTests.a_turns_end_notice_leaves_out_a_guest_who_came_back` (`NoticeContextAsync`, as `someone_who_leaves_mid_turn_drops_out_of_it`
    calls it, `:105-127`).
- [ ] **Step 2: Run** `*GuestRoomRead*`, `*Download*`, `*RunningTurns*`, `*TurnAudience*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*Lifecycle*`, `*Hub*` and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:** list the real
  title → `…fixed_title` red; set `EarlierHidden` from the wrong side of the join → the same test red; name the download folders by the real title →
  its test red; drop the notice filter → `…room_notices…` red; drop the witness from `Speaks` (pinned test only) → `…not_shown_it_running` and
  `…end_notice…` red.
- [ ] **Step 5: Commit** `fix(guests): chat titles and room notices from before a guest joined stay with the members`

**Shapes:** wolverine-handlers-pure-functions (`ThreadTitles`, `Speaks`); wolverine-http-return-types (the endpoints keep their gates and return the
resource, decision table "Data: the record itself"). `ThreadView` gains a trailing optional field, as it did for `CanDelete`.

**Delete:** `TurnContextBuilder.Pins` (replaced by `Speaks`; two callers).

---

### Task 6 [Pi]: What the app says about earlier history

Web only. Starts after Task 5 has merged (`ThreadView.EarlierHidden`).

**Files:**
- Modify (web): `web/src/features/chat/types.ts` (`:24`, `Thread`); `web/src/features/chat/components/Conversation.vue` (`:128-136`);
  `web/src/features/chat/components/RoomPeopleDialog.vue` (`:26`).
- Test: `web/tests/Conversation.spec.ts`; `web/tests/RoomPeopleDialog.spec.ts` (new: no spec mounts the dialog today).

**Behaviour:**
- `Thread` gains `earlierHidden?: boolean` (optional, as the server's field is).
- In a chat with `earlierHidden`, one muted line sits at the top of the conversation, above the first message or above the existing empty state:
  "Earlier messages in this room aren't shown to guests." (Copy). Plain text, `role="note"`, the day-line's muted style; it scrolls with the chat.
- The people dialog's description gains the guest sentences of Copy whenever the change being made adds a guest. Owners and admins see it.
- The chat list needs no change: the server sends the fixed title.

- [ ] **Step 1: Failing tests** (`Conversation.spec.ts`): `a guest's earlier chat says earlier messages aren't shown`; `a member's chat does not`
  (control). `RoomPeopleDialog.spec.ts`: `adding a guest says what they will see and what the agent can use`; `adding a member does not`.
- [ ] **Step 2: Run** `pnpm test` → FAIL. **Step 3: Implement.** **Step 4:** `pnpm test && pnpm typecheck` → PASS. Playwright screenshots of a guest's
  earlier chat at 360 px and 1280 px, light and dark, for the PR. **Sampled mutation proofs:** show the line for every chat → the member control red;
  show the dialog sentences always → `adding a member does not` red.
- [ ] **Step 5: Commit** `feat(chat): the app says that guests don't see earlier messages`

**Shapes:** none (Vue).

**Delete:** nothing.

---

### Task 7 [Sonnet]: A guard: every read a guest can make is named

After this task, a new route or hub send that a guest can reach fails a test until it is classified.

**Files:**
- Create: `tests/Meshstead.Web.Tests/Architecture/GuestReadTests.cs`.

**Interfaces:**
- **Routes.** The table classifies **every** row of `EndpointAuthorizationTests.Audiences` whose audience is `Member` or `InlineGate`, whatever its verb
  (a `POST` that answers history is caught too). **Hub.** It also classifies every public method of `HubTurnNotifier` (which implements `ITurnNotifier`
  and adds `ListeningChanged` and `CheckpointsChanged`) and `HubRoomNotifier.Send`, found by reflection over `Meshstead.Web`: those are what send to a
  connection. `HubTests.Events` is the test client's own subscription list and is not used.
- **Each entry** is **filtered**, with the name of the test that shows a guest who joined later never gets the earlier thing by it; or **holds no room
  history**, with the reason. A named test is looked up by reflection over **`Meshstead.Web.Tests`** only, so every name below is a Web test, and a
  renamed test fails. **Vacuity:** the table's keys equal those route rows and those methods exactly, both ways.
- **The classification** (the slice's answer to "what can a guest read"):

| Read | Class | By |
|---|---|---|
| `GET /api/threads/{threadId}/messages` | filtered | `GuestMessageTests.a_guest_never_reads_a_message_from_before_they_joined`, `…turn_pinned_before…` |
| `GET /api/rooms/{roomId}/threads` | filtered (titles) | `GuestRoomReadTests.a_guest_sees_earlier_chats_listed_under_a_fixed_title` |
| `GET /api/threads/{threadId}/files`, `GET /api/threads/{threadId}/artifacts/{id}` | filtered | `FileLeakTests.a_guest_never_sees_a_file_shared_by_a_turn_pinned_before_they_joined` |
| `GET /api/threads/{threadId}/approvals` | filtered (existing rule: the card's audience and `BuiltWithGuest`) | `TurnAudienceTests.someone_who_joins_mid_turn_is_not_spoken_to_by_it`, `ApprovalTests.a_card_made_with_a_guest_present_is_one_the_guest_may_see` |
| `GET /api/threads/{threadId}/turns/running` | filtered | `RunningTurnsTests.a_guest_who_came_back_during_a_turn_is_not_shown_it_running` |
| `GET /api/threads/{threadId}/skill-changes` | skills by their guest mark | a notice names a skill and what changed; the skill keeps its guest mark (spec §3.6, `SkillReach.cs:118`); see risk 2 |
| `GET /api/rooms/{roomId}/notices` | filtered | `GuestRoomReadTests.a_guest_sees_only_room_notices_from_after_they_joined` |
| `GET /api/threads/{threadId}/download`, `GET /api/rooms/{roomId}/download` | filtered (files, folder names); lists by their guest mark | `DownloadTests.a_guests_download_holds_no_file_from_a_turn_pinned_before_they_joined`, `…names_earlier_chats_by_the_fixed_title` |
| `GET /api/threads/{threadId}/loss`, `GET /api/rooms/{roomId}/loss` | holds no room history | counts of chats and of files the viewer may see (files through `ChatArtifactStore`, Task 4) |
| `GET /api/threads/{threadId}/checkpoints` | holds no room history | guests see no checkpoint; `GuestRoomReadTests.a_guest_lists_no_checkpoint` |
| `GET /api/skills/{skillId}` (its cited line) | filtered | `SkillLeakTests.a_skill_page_does_not_quote_a_message_from_before_the_guest_joined` |
| `GET /api/agents/{agentId}/skills`, `…/skills/changes`, `/api/skills/unread`, `/api/skills/{skillId}/versions/{number}` | skills by their guest mark | an agent-reach skill is an agent's record; a room-reach skill saved while one guest listened is readable by a later guest (`WrittenWithoutGuest` is one flag): risk 2, follow-up card 2 |
| `GET /api/rooms`, `/api/people`, `/api/me`, `/api/agents` | holds no room history | room and org facts, no words |
| `GET /api/me/standing-approvals` | holds no room history | a guest holds no stored yes (spec §3.6) |
| `GET /api/jobs` and every jobs route | holds no room history | refused to guests (`Web/Jobs/JobGate.cs:23`) |
| every other `POST`, `PUT` and `DELETE` row | holds no room history, or as named | each answers an id, a status or a problem; any row found to answer history is classified **filtered** in the PR |
| `HubTurnNotifier.MessagePosted` | filtered | `GuestMessageTests.a_guest_never_reads_a_reply_from_a_turn_pinned_before_they_joined` |
| `HubTurnNotifier.TurnPart` | filtered | `FileLeakTests.a_guest_never_sees_a_file_shared_by_a_turn_pinned_before_they_joined` |
| `TurnStarted`, `Delta`, `StepRetrying`, `ToolStarted`, `ToolFinished`, `TurnCompleted`, `TurnFailed` | filtered (the turn's audience) | `TurnAudienceTests.a_guest_who_leaves_and_comes_back_during_a_turn_is_not_spoken_to_again` |
| `ApprovalRequested`, `ApprovalResolved` | filtered (existing rule) | `TurnAudienceTests.someone_who_joins_mid_turn_is_not_spoken_to_by_it` |
| `ListeningChanged`, `CheckpointsChanged`, `HubRoomNotifier.Send`, `StandingApprovalTakenBack` | holds no room history | ids, agent names and expiry times; the last goes to one person about their own rule |
| the prompt | filtered | `GuestMessageTests.a_turn_heard_by_a_guest_is_given_nothing_from_before_they_joined` |

  The exact list is whatever `Audiences` and the two notifiers hold when this task's branch is cut (web search's two admin routes are `AdminPolicy` and
  out of scope); a row above that no longer exists is dropped, and any new one is classified in the PR for review.

- [ ] **Step 1: Write the test.** It must pass on `origin/dev` after Tasks 1 to 6. Check it is not vacuous by adding a fake row.
- [ ] **Step 2: Run** `*GuestRead*`, then the full Web suite → PASS.
- [ ] **Step 3: Mutation proofs:** add a `Member` row of any verb to `Audiences` without classifying it → red; add a public method to `HubTurnNotifier`
  without classifying it → red; rename one named test → red; name a Core test → red; leave a stale row → red; empty the table → the vacuity check red.
- [ ] **Step 4: Commit** `test(guests): every read a guest can make is named, with the test that keeps it to their join time`

**Shapes:** none (reflection over the compiled assemblies and the pinned route table, as `EndpointAuthorizationTests` reads routes).

**Delete:** nothing.

---

## Copy (every new sentence a person, or the agent, reads)

| Where | Text |
|---|---|
| Chat list and download folder, a chat that started before the guest joined (to that guest only) | Earlier conversation |
| Top of such a chat | Earlier messages in this room aren't shown to guests. |
| People dialog, after "Removing someone takes away their access to this room's history right away.", when the change adds a guest | Guests see only what's said after they're added. The agent can't use earlier history while a guest is in the room. |
| The prompt's tail, when a guest of the room is in the audience (fixed, server-held, spec §2.4) | A guest is in this conversation, so nothing said in this room before they joined is available here. If asked about it, say that it isn't available while a guest is present. |
| Admin Rooms page | The "Guests and earlier files" card and its sentence are removed. Nothing replaces them. |

## Tests to run

- Per task: the classes named in its Steps 2 and 4, then the **full Web suite** before every commit. The web app (`pnpm test && pnpm typecheck`) for
  Tasks 4 and 6.
- Always through `remote-test.sh` on APPSVR2, in the foreground. One run at a time per worktree; check with `ps` before starting.
- Codegen (`codegen write`, then `codegen test`) on a scratch copy after Tasks 2 to 5, both exit 0.
- A reviewer re-runs every mutation of Tasks 2, 3 and 4 on the reviewer's own copy (T3), and samples the others.

## Decided in this plan (default; the owner can override)

1. **A guest's audience follows their join time** (Task 2): a guest who joined after a turn's message was posted, or came back since, is not spoken to
   by that turn. Without it, a turn whose message is before the join could be heard by the guest and answer it in a reply the guest reads. Members are
   unchanged.
2. **A turn's work needs the guest in its audience and in the room since before it started.** The second half is what "rejoining resets the join time"
   means for a reply, a file or a summary: what was written while the guest was away is not shown on return.
3. **Chat titles are a person's words**, so a chat from before the join is listed to the guest as "Earlier conversation". It stays listed so the guest
   can take part from now on.
4. **Room notices follow join time** like messages. They name people and acts in the room, which is room history.
5. **The join time lives in the org snapshot**, which every read already builds from the rooms; no extra query, no new document.
6. **A turn's witness is read from its `TurnRecord`**, not stamped onto each message. No new stored field on messages or files; a record with no turn
   record, audience or start reads as unknown, and no guest reads it.
7. **One event field, `ThreadCompacted.HistoryFromJoin`.** A summary is used only for the kind of audience it was built from: one built while a guest
   listened only for audiences with a guest, one built among members only for audiences without one. A summary built with a guest before this slice is
   never used for a guest again.
8. **No data upgrade.** The live install's one shared room has a join time for both its people, and the product is unreleased, so no install has a guest
   without one. The fail-closed default stays in the rule (a guest with no join time reads nothing earlier and is in no turn's audience), and such a
   guest's own message still starts its turn (Task 2).
9. **A guest's private room has no join rule.** It is theirs alone; its history is theirs.
10. **`artifact_read` is not changed.** A kept result's id is `{turnId:N}:{callId}` (`Tools/ToolRun.cs:22`) and reaches the model only inside a step
    result in its prompt. While a guest listens, the prompt holds no step from before the join (Task 3), so no earlier id is in front of the model, and a
    guest has no way to learn one. Narrowing the store to "this turn's results" would break a later turn's follow-up read of a result made while the
    guest listened, for no path a guest can reach. Follow-up card 5 keeps a by-time line as an option.
11. **The agent is told, in one fixed tail line, that a guest is listening** (spec §2.4: the server's wording, handed to the agent), so it says plainly
    that earlier history isn't available rather than guessing. It ships with the narrowing (Task 3), never before it.
12. **Lists, workspaces and room-reach skills keep their one guest mark.** One changed by any turn without a guest is hidden from every guest, as today.
    See risk 2.
13. **Roles.** A member made a guest keeps their join time, which is when they joined as a member, so they see what they already saw. A guest made a
    member reads all history (`GuestJoins` holds guests only): members see history. No route changes an org role today; a later one must not reset join
    times.
14. **Cards keep today's rule.** `CanSeeCard` already requires the card's audience and `BuiltWithGuest` (`Core/Rooms/ApprovalAuthority.cs:23-33`), and by
    Task 2 a guest who joined late is never in a new card's audience. A card lives at most a day; a guest who left and came back after a card was made is
    the one case not narrowed further.
15. **The people dialog tells members** what a guest will see and that the agent can't use earlier history while a guest is in the room, when a guest is
    added.

**Owner decisions this plan applies:** spec §8 decision 3 (join time only, no switch), decision 11 (the earlier-files setting is removed), the rule by
kind of §3.6, "a missing join time means nothing earlier" (§3.6, §4.3), and "rejoining resets the join time" (§3.6).

## Questions for the owner

None open.

## Legacy data

- **Replies of turns with no stored audience** (started before audiences were pinned) or no `TurnRecord` become unreadable to every guest, including a
  guest who was present at the time. This fails closed.
- **Replies written before this slice with a guest in the audience** were built from full history and stay readable to that guest. That guest could read
  the full history then, so it is not a new exposure; a guest who joins after this slice reads none of them (they are before the join).
- **Summaries written before this slice** have `HistoryFromJoin: false`. Those built among members stay usable for members; those built with a guest hold
  full history, so they are used for members only and never again for a guest.

## Risks

1. **The agent forgets while a guest listens** (spec §7 risk 5, accepted). Members may be surprised that the agent cannot use what was said an hour ago
   once a guest is added. The tail line keeps the agent honest about it, and the people dialog says so when a guest is added; the answer is to add the
   person as a member.
2. **The store marks are one flag, not one per guest.** A list, a workspace or a **room-reach skill** written while one guest was listening is readable
   by a second guest who joined later (on the skills routes, in a download, or through the agent), and it may hold what was said between the two joins.
   The spec keeps today's marks for stores and skills (§3.6); the exposure is bounded to what the first guest could already read. Follow-up card 2 folds
   the marks into the turn rule.
3. **Replies now depend on `TurnRecord` staying.** If turn records are ever pruned (the event-retention backlog), guests lose the replies of those turns.
   This fails closed. Event retention must keep a turn's audience and start, or stamp them onto what it keeps (follow-up card 3).
4. **Read cost.** A guest's read of a long room is one extra `LoadManyAsync` per page, and the SQL narrows by join time, so a long earlier history is
   skipped in one query (Task 3 pins it). A member's read is unchanged. A members' turn after a guest left may fall back to an older summary, or none,
   and compact once more.
5. **Numbers move with other plans.** The route count moves with web search Task 2 and slice 1 Task 7, the admin answer count with slice 1 Task 8; the
   later merge restates them.

## What was not verified

No code was built or run for this plan. Not verified: that Marten's serializer drops `GuestsSeeEarlierFiles` from an old org row without error (Task 4
tests it first); that `DateTimeOffset.MaxValue` is never sent to Postgres (Task 3 short-circuits before the query; its test counts the queries); that
`HoldCall` can hold a turn across `SetRoomPeopleAsync` in the order the tests need (the same pattern is used by `TurnAudienceTests` and slice 1 Task 5's
`HubTests`); that `SetContextWindowAsync(1_000)` forces a compaction while a guest listens in the order `members_keep_the_earlier_history…` needs. The web
client was read where a guest's chat is drawn (`Conversation.vue`, `RoomPeopleDialog.vue`, `chat/types.ts`, `chat/api.ts`, `chat/store.ts`'s `openThread`)
and where the admin setting lives (`RoomsAdminPage.vue`, `admin/api.ts`, `query/keys.ts`); a grep found no other consumer of the removed setting. The web
search overlaps were read from its plan on `origin/dev`; the slice 2 overlap is taken from the coordinator's summary of its plan.

## Deliberately not built

- A switch, per room or per org, for guests to see earlier history (decision 3; spec §6 deleted the room-owner switch).
- Folding the five guest flags into one (spec §5 "Not scheduled").
- Stamping a turn's audience onto each message or file (Decided 6).
- A data upgrade for guests without a join time (Decided 8).
- A guest empty state of its own: the top-of-chat line and the dialog sentences carry it.
- A second check on steps, on skill notices, on cards, or on `artifact_read` (Decided 10, 14; Task 3).
- A way for a guest to ask a member to share an earlier message. A member can repeat it; that is a person's act, not the system's.
- Search and notifications: neither exists. A future one reads through `IConversationReader` or a store that calls `GuestHistory`, and Task 7's guard
  fails until it is classified.

## Follow-up cards

1. **Members are told while a guest narrows the agent's history.** A muted line in a shared room's chat while a guest is in it, beyond the people dialog.
2. **Store marks by turn, not by flag.** Lists, workspaces and room-reach skills record the turns that changed them (or the latest guest join among their
   writers) so a later guest is held back as for files. Needs a stored-shape change; its own small design.
3. **Event retention keeps what the guest rule reads**: a turn's audience and start time (risk 3). A line in the retention design.
4. **A role-change route, if one is ever added**, keeps join times and is covered by Task 7's guard (Decided 13).
5. **`artifact_read` by time**, as defence in depth: `artifact.CreatedAt >= GuestHistory.LatestSince(...)` (the store already takes `IOrgSnapshotSource`),
   if a path that puts an earlier id in front of the model ever appears.
6. **Spec amendments**, to be made with Task 1's PR: §3.6 gains the audience rule (Decided 1), the "in the room since before the turn started" half of the
   turn rule (Decided 2), chat titles and room notices in the by-time row (Decided 3, 4), the summary rule (Decided 7) and the tail line (Decided 11);
   §4.1 row 1 says the read checks live in `GuestHistory`.

## What is deleted

- `Organization.GuestsSeeEarlierFiles`, `OrgSnapshot.GuestsSeeEarlierFiles`, `RoomSettings`, `AdminRoomSettings.cs`, `PutRoomSettings.cs`, two routes, the
  admin card, its query, its key, its API functions, its sentence, two FileLeakTests rows, `SetGuestsSeeEarlierFilesAsync` and `AdminRoomSettingsTests.cs`
  (Task 4).
- `TurnContextBuilder.Pins`, replaced by `Speaks` (Task 5); the reader's own guest test (Task 3).
- Not added: a stored field on messages or files; an index; a new document; a data upgrade; a second copy of the rule in any route; a separate check on
  steps, skill notices, cards or `artifact_read`; a trigger load outside `Build`.

## Order, dependencies and models

| # | Group | Task | Model | Depends on | Shares files with |
|---|---|---|---|---|---|
| 1 | A | The rule and the join times | Sonnet | — | 4 (`OrgSnapshot.cs`, `MartenOrgSnapshotSource.cs`) |
| 2 | A | The audience follows join time | Opus (T3 review) | 1 | 5 (`TurnContextBuilder.cs`) |
| 3 | A | Messages and summaries through the reader; the hub push; the tail line | Opus (T3 review) | 1, 2 | 4 (`HubTurnNotifier.cs`); web search Task 4 (`DecideNextHandler.cs`); slice 2 (`TurnStepEvents.cs`, text only) |
| 4 | B | Files by the rule; the setting goes | Sonnet (T3 review) | 3 | 1, 3; web search Task 2 and slice 1 Tasks 7, 8 (route tables, `admin/api.ts`, `keys.ts`) |
| 5 | B | Titles and notices by join time; running list and end notice by witness | Sonnet | 3 | 2 (`TurnContextBuilder.cs`) |
| 6 | B | What the app says | Pi | 5 | none |
| 7 | B | The guard | Sonnet | 4, 5, 6 | none |

## What changed in revision 2

- **Owner-side data check:** the live install has one shared room and a join time for both its people. The startup upgrade task is deleted; the
  fail-closed default stays (Decided 8).
- **Cut into two merge groups.** Group A (Tasks 1 to 3) closes the leak of message text; Group B (Tasks 4 to 7) follows. Tasks renumbered.
- **Must-fix 1, summaries:** a `HistoryFromJoin` summary is used only for an audience with a guest; an audience without one skips it and falls back to an
  older summary. New test `members_keep_the_earlier_history_after_a_summary_made_while_a_guest_listened`.
- **Must-fix 2, `artifact_read`:** the rule is deleted, with the reason (Decided 10); a by-time line is follow-up card 5.
- **Must-fix 3, order and a missing join time:** Task 1 lands before Task 2; a guest with no join time is in no audience, and their own message's turn
  still runs (Task 2's speaker rule and its test row).
- **Must-fix 4, the tail line** moved to Task 3, with its two `PromptBuilderTests` rows; Task 2's "leaves and comes back" test probes the hub sends alone.
- **Must-fix 5, tests:** `no_setting_brings_back_an_earlier_file` deleted; the pre-change summary's seeded `At` is after the join; the "came back" summary is
  seeded with both flags true; the guard classifies the notifiers' methods by reflection, looks up Web tests only, and covers every `Member` and
  `InlineGate` row of any verb.
- **Smaller:** a person not in the org counts as a guest (a test row); `Earliest` renamed `LatestSince`; the reader loads the thread by id for its room before
  the first query; the shared-files list names the web search plan and slice 2, with the route count's three moves; legacy consequences stated; risk 2
  names room-reach skills and the guard's skills rows are corrected; Decided 13 covers a guest made a member; the people dialog tells members what the agent
  can use.
- **Deleted:** the witness load in `TurnPart` (it uses `ctx.Audience`, Task 4); the trigger loads in the running list and the end notice (the witness rule,
  Task 5); the skill-notice witness and the skill-change half of the hub part; the card line (Decided 14); the guest empty state.
