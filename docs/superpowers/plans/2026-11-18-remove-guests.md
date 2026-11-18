# Remove the Guest Role: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer brief and Block 2 into every review prompt.

Revision 2, on `origin/dev` **c37a419**. It applies the Fable plan review of revision 1 (verdict: sound with changes) and the coordinator's
decisions on it (owner-delegated); see "What changed in revision 2" at the end. Revision 1 was read on 4e56953; the six commits since are
web search only and move no guest code, route or count (they add three positional `new ExecuteTool(...)` calls Task 3 touches:
`WebSearchTests.cs:112,507`, `WebFetchProvenanceTests.cs:117`). Docs only: no code was built or run for it.

**Goal:** The org role `Guest` is removed, and with it every mechanism that exists only because a person could be in a room with fewer
rights than its members. After this plan an org has two roles, admin and member. Every member of a shared room reads the room, its
history included. Nothing else about who may read what changes: tags, reader lists, per-person scoping, private rooms and private
workspaces, the admin floors and the planned "stays in its chat" refusal all stay, and are named in "Privacy scoping that stays" below.

**Owner decisions this plan applies.**
- 2026-11-17: "My original direction here was 'Multi-user Hermes, but in .NET' - I don't need guests." Guests are removed. A finer
  per-member permission model may come later ("probably not even that"): it is not built or designed here.
- 2026-11-17 (clarification): "I'm not taking back the privacy scoping. Tag confidential, whatever. That will be needed for the memory
  provider if nothing else." So this plan deletes only what is guest machinery, and keeps every generic scoping mechanism.
- Standing principle (owner's): **a floor is justified when the harm lands on another person or on a secret; nothing gates what the owner
  can recover from.** Every "stays" verdict below names the person or secret it protects.

**Evidence (read on `origin/dev`):**
- **The live install has no guests** (coordinator's owner-side check: one shared room, two people). The product is unreleased, so no
  public install has ever had one.
- **Where a role is set.** Only at creation: `POST /api/people` (`Web/Admin/CreatePerson.cs:31-45`, role from the body) and setup
  (`Web/Setup/Setup.cs:46-51`, always `Admin`). **No route changes an org role** (lifecycle design §10.4; `src/` has no other writer of
  `Person.Role`). "Demotion to guest" exists only as a requirement in the lifecycle design (`:84`, `:248-249`), in `RoomOwnership.HandOn`'s
  doc (`Core/Rooms/RoomOwnership.cs:31`), and in tests that store the role directly.
- **The role is stored as a number.** `OrgRole { Admin, Member, Guest }` (`Core/Orgs/OrgSnapshot.cs:3`, no explicit numbers) on
  `Person.Role` (`Core/Orgs/Person.cs:9`), pinned 0, 1, 2 by `StoredEnumTests.org_role_numbers_never_change` (`:75-78`). Over HTTP it is a
  name (`JsonStringEnumConverter`, `Web/Program.cs:67`, integers allowed); `CreatePersonEndpoint.Validate` refuses a number that is not a
  member of the enum with 400 "Unknown role." (`CreatePerson.cs:21-22`). No serializer option is set on Marten or Wolverine: unknown JSON
  members are ignored on read, and an undefined enum number reads without error.
- **What an undefined role does today.** The fallback policy checks only that the `Person` exists (`Web/Auth/OrgAuthorization.cs:20-28`),
  the snapshot copies every person of the org (`MartenOrgSnapshotSource`), and every role check is "is an admin". So after the member is
  removed, a stored 2 would load as a full member: a widening onto other people's history. Task 4 closes that with two lines (Decided 3).
- **`GuestVisible` is never set true by a product path** (spec §1.3 F9). The one `true` in `src/` is the synthetic visibility in
  `Core/Skills/SkillReach.cs:114-115`, which exists to let a guest pass the org-scope check.
- **What is merged for guests:** slice 3 Task 1 (`GuestHistory`, `TurnWitnesses`, `OrgSnapshot.GuestJoins`; PR #91), plus the older
  flags (`GuestVisible`, `WrittenWithoutGuest`, `BuiltWithGuest`, `AudienceHasGuest`), the org setting `GuestsSeeEarlierFiles` with its two
  admin routes, and the role refusals. **Not merged:** slice 3 Task 2, one commit `2506d6a` on the local, never-pushed branch
  `feat/slice3-2`: a guest-only filter in `TurnContextBuilder.Build`.
- **Counts:** `git grep -l -i guest`: 62 files in `src/`, 66 in `tests/`, 10 in `web/src/` (plus 5 web spec files), 32 in `docs/` and
  `README.md`. Four more `src/` files change without the word: `PostMessage.cs`, `SkillResults.cs` (positional arguments), `CreatePerson.cs`,
  `Web/Auth/OrgAuthorization.cs` (the unknown-role line).

**Architecture:** Deletion, in three PRs that each leave `dev` green and deployable. PR 1 stops a guest from being made and shows none,
and amends the docs. PR 2 deletes the guest flags, the guest-history rule and the org setting, with tests proving stored data that still
carries the removed fields loads. PR 3 deletes the role checks and the enum member, reserves its number, and makes a role this build does
not know read as "not in the org". No new concept, document, hosted service, data upgrade or projection rebuild.

**Tech Stack:** .NET 10, WolverineFx 6.64.0 (Wolverine.HTTP), Marten 9.59.0 (System.Text.Json defaults), xunit.v3 + Shouldly + Alba on real
Postgres (Testcontainers); Vue 3 + Vitest.

## Global Constraints

- **Branches.** Each PR gets one worktree from a freshly fetched `origin/dev`, created once the PR before it has merged. Branches
  `feat/remove-guests-1`, `-2`, `-3`; PRs go to `dev`. Never stack branches, never push `dev`/`main`, never merge. Inside PR 1, Tasks 1, 2
  and 5 are separate commits by their own implementers, in that order, on the one branch. Merge order with other work: "Merge order" below.
- **Delete only guest machinery.** A line goes when its only purpose is a person with fewer rights than the room's members (a guest, or
  "someone the org does not know, read as a guest"). A line that also protects one member from another, a person from an admin, or a
  secret is simplified, never deleted: it keeps that protection, and its test stays (renamed when its name says "guest"). The section
  "Privacy scoping that stays" is binding: a diff that touches a mechanism listed there as **keep** is a review finding.
- **Nothing widens for a member, an admin or a person the org does not know.** Every deletion widens only for the `Guest` role. Where
  today's code reads "someone the org does not know" as a guest, the protection that remains is named (B3) and keeps a test.
- **Stored data.** Events are never rewritten; documents are not migrated or rebuilt. A removed property is simply not read: old payloads
  still carry it. Stored enum numbers never change: `OrgRole` keeps 0 and 1, and **2 is reserved for ever**.
- **The guest count, before PR 2 deploys.** After PR 1 is live (from then on no route can make a guest) and before deploying PR 2, one
  read-only count on the live database, `select count(*) from <schema>.mt_doc_person where (data->>'Role')::int not in (0, 1)`, recorded as 0
  in PR 2's description. The coordinator adds the same line to the deploy routine for PRs 2 and 3. PR 1 widens nothing; PRs 2 and 3 do, for
  a guest.
- **Tests first, with named mutation proofs.** Watch each new test fail for the stated reason first. Break each guarded line; its named
  test goes red while its control stays green; restore it; list each break, its red test and its green control in the PR. **A test that
  cannot fail on the bug it is named for is a finding, not a nit.** PRs 2 and 3 touch persistence and authorization: every server row gets
  a full proof. Web rows (Task 2) get sampled ones. If a control goes red under a mutation, report which and why, and keep the proof; do not
  bend the test to make the plan's sentence true.
- **Test style.** New HTTP and behaviour rows follow the test convention on `dev` when the task starts: Bobcat Given/When/Then specs where
  `docs/testing.md` (from `chore/bobcat-adoption`) has landed, xUnit otherwise. Old-shape rows stay plain xUnit: a typed given cannot express
  a field the type no longer has.
- **A guest test does not survive by accident.** Every test whose name, data or comment says guest is deleted or rewritten in the task that
  removes what it tests (the lists below). A test that used a fixture guest only as "someone not in the room" stays, with that person made a
  member in Task 4. The PR shows `git grep -n -i guest -- tests` and explains every remaining line.
- **Commands** (foreground only; one run per worktree; check `ps` first). `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh`.
  - Core, one class: `$R <wt> tests/Meshstead.Core.Tests --filter-class "*X*"`. Web, one class: `$R <wt> tests/Meshstead.Web.Tests --filter-class "*X*"`.
    Then the full Web and Core suites before every commit.
  - Web app (Task 2): `cd <wt>/web && pnpm test && pnpm typecheck`.
  - **Codegen** after Tasks 1, 3 and 4 (each changes an endpoint's chain), on a scratch copy so the worktree never holds generated code:
    `S=$(mktemp -d)/cg-<n>; rsync -a --delete --exclude bin --exclude obj --exclude node_modules --exclude .git <wt>/ $S/ && cd $S/src/Meshstead.Web && dotnet run -- codegen write && dotnet run -- codegen test`.
    Both exit 0; paste both exit codes in the PR.
- **Wolverine idiom first.** This plan adds no hosted service, endpoint or handler; it deletes two endpoints and narrows three loaders or
  validators. One endpoint per file (`LayoutTests`); no `IResult`; no `[Entity]` on a guarded document (`ReadPathTests`). Read
  `marten-event-versioning-and-upcasting` ("A removed property ... Harmless") before Task 3.
- **Product copy.** Neutral words (org, room, person, member, admin, owner, agent), never "household", no first person. Every changed
  sentence is in "Copy"; a task may not invent another.
- **Review.** Every task gets an Opus review with an **Idiom verdict**. Tasks 3 and 4 also get a T3 deep review that re-runs every mutation.
  Green CI is not review.
- **Hindsight** was not searched for this plan (its tools were not available to the planner). Each implementer calls
  `hindsight_search_knowledge_pages` for "guest", "stored enum" and "old payload" before writing a test, and says what it found.

## Decided in this plan (default; the owner can override)

1. **Three PRs** (above). Docs land in PR 1, because slice 4 Tasks 3, 11 and 12 are read by their implementers now and name guest machinery
   that will not exist. The two slice 2 edits that direct code (its `:329`, `:350`) land with Task 3 instead, because slice 2 Task 1b may be
   built on a `dev` that still has the guest mark.
2. **The enum slot is reserved by number, not by name.** `public enum OrgRole { Admin = 0, Member = 1 }`, with a doc line: "2 was a role
   that was removed; it is never reused. A new role takes 3 or more."
3. **No startup guard** (coordinator, owner-delegated; the reviewer agrees: nothing can produce a stored guest). **A role this build does
   not know counts as "not in the org"** (Task 4): `OrgPersonHandler` refuses a person whose role is not defined, and
   `MartenOrgSnapshotSource` leaves such a person out of `People`. Then `VisibilityPolicy.CanSee`'s first line hides everything from them,
   they are in no room's members in the snapshot, and no route or hub connection accepts them. Two lines, no copy. This also covers a
   rollback from a later build that adds a role. Not complete, and accepted: a job such a person owns still runs in their own private room,
   which harms no one else. (As built in PR 3: a turn's audience comes from the room's own list, not the snapshot, so a room that still
   lists such a person withholds from its turns what they cannot see; `RoomRules` keeps them from being put in a room, `IsOwnerGrade`
   from owning one, and `JobRuns.WhyPause` pauses their job. Building the audience from the snapshot's room members is a follow-up.)
4. **"Guest" sent to `POST /api/people` is an unknown role name**, answered like any other. In PR 1, while the enum still has the member,
   `Validate` refuses it with the same 400 "Unknown role." as an unknown number; from PR 3 on the name no longer parses and Wolverine answers
   its 400 problem for an unreadable body, as it does today for `"role":"Owner"`. The guard test pins what does not change: a 400 problem body
   and no person written.
5. **No data upgrade and no rewrite.** Old events keep the removed keys; old documents lose them the next time they are saved.
6. **Rollback is safe.** An older build reading new payloads takes the removed fields as their defaults (`false`), which only narrowed for a
   guest; nothing stored has role 2.
7. **`feat/slice3-2` is abandoned**, not rebased: its one commit is the guest audience filter. Its worktree and branch are removed after this
   plan is approved (the coordinator's act). The pinned-audience rule it builds on is already on `dev` and stays. Slice 4 Task 11 builds its
   own audience hook (see the slice 4 table).
8. **Fixture guests become members** (Task 4) rather than being renamed now: `Family.Gus` keeps its 84 uses as "a person of the org who is
   not in room G". The rename is a follow-up card.
9. **`NothingRunText` goes with the guest pre-check** (Task 3). It is reached only through `GuestBlockedBeforeChangeAsync`, which loads the
   workspace record only when a guest listens. A member's change is still refused before the sandbox runs when the record cannot be written
   (`TaintFailedText`, `Workspaces.cs:102-113`), and a read is still not shown when it cannot be read (`ReadFailedText`).

---

## Inventory of guest touchpoints

Verdicts: **Delete** (exists only for guests), **Simplify** (generic code with a guest branch: the branch goes, the rest stays),
**Stays** (generic; may only mention guests in a doc comment, which is reworded). File paths are under `src/` unless stated. The task that
does it is in brackets.

### Stored shapes: events, documents, durable messages (15 files; 17 fields on 15 types, plus 3 message fields)

| File | Field | Verdict |
|---|---|---|
| `Meshstead.Core/Rooms/ThreadEvents.cs` | `MessagePosted.GuestVisible` (positional, `:37`) | Delete [3] |
| `Meshstead.Core/Rooms/TurnStepEvents.cs` | `ToolCallCompleted.GuestVisible` (`:68`), `ApprovalRequested.BuiltWithGuest` (`:103`), `ThreadCompacted.BuiltWithGuest` (`:174`), `TurnPartAdded.GuestVisible` and `.WrittenWithoutGuest` (`:216-218`); docs `:77-78`, `:186-189`, and the versioning note `:198-200`, which gains "or by removing a property nothing reads" | Delete [3] |
| `Meshstead.Core/Rooms/MessageRecord.cs`, `MessageRecordProjection.cs` | `GuestVisible` (`:17`, `:28`; `:21`) | Delete [3] |
| `Meshstead.Core/Rooms/TurnStepRecord.cs` | `StepCall.GuestVisible` (`:25`, `:115`) | Delete [3] |
| `Meshstead.Core/Rooms/ConversationThread.cs` | `PendingApproval.BuiltWithGuest` (`:214-215`, `:248`) | Delete [3] |
| `Meshstead.Core/Rooms/ThreadSummaryRecord.cs` | `BuiltWithGuest` (`:9-10`, `:21-22`, `:46`) | Delete [3] |
| `Meshstead.Core/Artifacts/ChatArtifact.cs` | `GuestVisible`, `WrittenWithoutGuest` (`:44-46`, `:99-100`) | Delete [3] |
| `Meshstead.Tools/Artifacts/Artifact.cs` | `GuestVisible` (`:30`) | Delete [3] |
| `Meshstead.Tools/Lists/SharedList.cs` | `WrittenWithoutGuest` (`:34-35`) | Delete [3] |
| `Meshstead.Tools/Sandbox/WorkspaceTaint.cs` | `WrittenWithoutGuest` (`:13`) | Delete [3] |
| `Meshstead.Core/Skills/Skill.cs` | `WrittenWithoutGuest` (`:49-50`) | Delete [3] |
| `Meshstead.Core/Orgs/Organization.cs` | `GuestsSeeEarlierFiles` (`:13-18`) | Delete [3] |
| `Meshstead.Core/Orgs/OrgSnapshot.cs` | `OrgRole.Guest` (`:3`): slot 2 reserved [4]; `GuestsSeeEarlierFiles`, `GuestJoins` (`:23`, `:25`, docs `:10-16`) [3] | Delete |
| `Meshstead.Messages/ToolMessages.cs` | `ExecuteTool.AudienceHasGuest` (`:51`), `PartOutput.WrittenWithoutGuest` (`:61`), `ToolExecuted.GuestVisible` (`:74`); docs `:29-30`, `:58-59`, `:66` | Delete [3] |

### Authorization and roles (14 files, plus `CreatePerson.cs` and `OrgAuthorization.cs`)

| File | What | Verdict |
|---|---|---|
| `Meshstead.Web/Admin/CreatePerson.cs` (no guest word) | `Validate` refuses `Guest` [1]; the explicit line goes when the member goes and `!Enum.IsDefined` (`:21`) refuses 2 [4] | Simplify |
| `Meshstead.Web/Auth/OrgAuthorization.cs` (no guest word) | `OrgPersonHandler`: a person whose role is not defined is not in the org (`:24-26`) | One line added [4] |
| `Meshstead.Web/Admin/CreateSharedRoom.cs` | Guest 403 (`:28`, `:33`, `:44`); route row `POST /api/rooms` becomes `Member` | Delete [4] |
| `Meshstead.Web/Jobs/JobGate.cs` | `ForCaller` (`:22-27`), doc `:13` [4]; the doc at `:48` naming `PutRoomSettingsEndpoint` names `PutJobsPausedEndpoint` instead [3]. `OwnedAsync` keeps the owner gate | Simplify |
| `Meshstead.Web/Jobs/ListJobs.cs` | The guest refusal in `LoadAsync` (`:16-22`): it loads `(jobs, org)` only; route row `GET /api/jobs` becomes `Member` | Simplify [4] |
| `Meshstead.Web/Jobs/DeleteJob.cs`, `PauseJob.cs`, `ResumeJob.cs`, `RunJobNow.cs` | "403 for a guest" in docs | Stays (doc) [4] |
| `Meshstead.Agent/Jobs/JobRuns.cs`, `JobFailures.cs` | `OwnerIsGuest` (`:73`, `:275`; `:113`). `OwnerLeft` and the rest stay | Delete [4] |
| `Meshstead.Tools/Jobs/JobManageTool.cs` | `Guests` (`:32`) and its refusal (`:180-182`); `NotMember` (`:175`) stays | Delete [4] |
| `Meshstead.Web/Lifecycle/TransferRoom.cs` | `CannotOwnTitle` copy (`:25`), docs `:45`, `:52`; the check stays (`CanOwn`) | Simplify [4] |
| `Meshstead.Core/Rooms/RoomOwnership.cs` | `IsOwnerGrade` (`:63-64`) becomes "known to the org" (`roles.ContainsKey`); docs `:28-31`, `:59` | Simplify [4] |
| `Meshstead.Tools/Sandbox/CheckpointAuthority.cs` | `MayUseWorkspaces` (`:83-85`) becomes "in the org now"; doc `:15-16` | Simplify [4] |
| `Meshstead.Core/Rooms/ApprovalAuthority.cs` | `CanSeeCard`'s last line (`:32`) and doc `:19-21`; the room, audience and tag checks stay | Simplify [3] |

### Turn, audience and reader logic (16 files)

| File | What | Verdict |
|---|---|---|
| `Meshstead.Core/Visibility/GuestHistory.cs`, `Meshstead.Core/Rooms/TurnWitnesses.cs` | The whole rule and its witness loader (used by nothing else) | Delete [3] |
| `Meshstead.Core/Orgs/MartenOrgSnapshotSource.cs` | `GuestJoins` and `GuestsSeeEarlierFiles` (`:17`, `:31-35`, `:43-45`) [3]; a person whose role is not defined is left out of `People` [4] | Simplify |
| `Meshstead.Core/Visibility/VisibilityPolicy.cs` | Org case `role != Guest \|\| v.GuestVisible` (`:40-43`) becomes "the record's org is this org" | Simplify [3] |
| `Meshstead.Abstractions/Visibility.cs` | `GuestVisible` (`:8`) and docs `:3`, `:13`. Scope, tags and shares stay | Simplify [3] |
| `Meshstead.Core/Rooms/RecordVisibility.cs` | `From(..., guestVisible)` loses the parameter | Simplify [3] |
| `Meshstead.Core/Visibility/TurnOutputs.cs` | doc `:24`, the `false` argument (`:34`, `:38`) | Stays (mechanical) [3] |
| `Meshstead.Core/Rooms/MartenConversationReader.cs` | `guestPresent` (`:129`, `:135`) and doc `:116-121`; copies of `GuestVisible` (`:173`, `:185`); doc `:31`, `:190`. Audience-subset and tag checks on summaries stay | Simplify [3] |
| `Meshstead.Core/Rooms/IConversationReader.cs` | doc `:16` | Stays (doc) [3] |
| `Meshstead.Core/Rooms/StepWithholding.cs` | copy of `GuestVisible` (`:57`) | Delete [3] |
| `Meshstead.Agent/Turns/ToolSends.cs` | `AudienceHasGuest` (`:37-41`) | Delete [3] |
| `Meshstead.Agent/Turns/ApprovalHandlers.cs` | `AudienceHasGuest` send (`:244`), `builtWithGuest` (`:481-485`), `GuestVisible` arg (`:295`), doc `:216` | Delete [3] |
| `Meshstead.Agent/Turns/DecideNextHandler.cs` | `AudienceHasGuest` (`:140`, `:355`, `:525`, `:595`), `GuestVisible` (`:381`, `:665`) | Delete [3] |
| `Meshstead.Agent/Turns/ToolReplyHandlers.cs` | `GuestVisible`, `WrittenWithoutGuest` copies (`:29`, `:36`, `:52`) | Delete [3] |
| `Meshstead.Tools/ExecuteToolHandler.cs` | `AudienceHasGuest` copy (`:104-106`), `GuestVisible` copies (`:345`, `:448`, `:459`) | Delete [3] |
| `Meshstead.Tools/ToolCallScope.cs` | `AudienceHasGuest` (`:31-32`) | Delete [3] |
| `Meshstead.Agent/Turns/TurnContextBuilder.cs` (no guest word on `dev`) | The pinned audience: leavers drop, joiners are never added to a running turn | **Stays** |

### Files, lists, workspaces and skills (14 files)

| File | What | Verdict |
|---|---|---|
| `Meshstead.Abstractions/Tools/ToolContracts.cs` | `FileOutput.WrittenWithoutGuest` (`:71-75`) | Delete [3] |
| `Meshstead.Core/Artifacts/ChatArtifactStore.cs` | `CanSee`'s third parameter and the guest clause (`:72-82`); `VisibilityOf` (`:86`). If `CanSee` then only forwards to `VisibilityPolicy.CanSee`, it is deleted and its callers call the policy | Simplify [3] |
| `Meshstead.Tools/Artifacts/ArtifactStore.cs` | `GuestVisible` argument (`:40`) | Stays (mechanical) [3] |
| `Meshstead.Tools/Outputs/ToolOutputChecks.cs` | `file.WrittenWithoutGuest` (`:113`) | Delete [3] |
| `Meshstead.Tools/Lists/ListStore.cs` | `GuestBlocked` (`:90-91`), `ListChangeKind.GuestBlocked` (`:287-288`; in memory only, not in `StoredEnumTests`), the viewer filter's guest clause (`:80-82`), `Mark`'s guest line (`:97`), docs `:14-17`, `:72-73`. Tags in `Mark` stay | Simplify [3] |
| `Meshstead.Tools/Lists/ListTools.cs` | `GuestText`, `GuestRefusal`, the closed-lists count, the `GuestBlocked` cases (`:53-61`, `:193`, `:225`, `:234-242`, `:271`, `:324`, `:372`) | Delete [3] |
| `Meshstead.Tools/Sandbox/Workspaces.cs` | [3]: `GuestText` (`:46`), both `GuestBlockedAsync`, `GuestBlockedBeforeChangeAsync`, `WrittenWithoutGuestAsync` (`:258-284`), the taint's guest mark (`:100`, `:121-139`), doc `:29`; and, with the pre-check, **`NothingRunText` (`:41`), the `try/catch` in `GuardAsync` (`:83-90`) and its doc (`:74-77`)** (Decided 9). [4]: the speaker refusal (`:82`) and `ViewerMayReadAsync` (`:241`) keep "not in the org" and lose "or a guest"; `GuestRefusal` (`:35`) becomes the not-in-org sentence | Simplify |
| `Meshstead.Tools/Sandbox/CommandRun.cs`, `FileTools.cs`, `ShareFileTool.cs` | Every `GuestBlocked*` check before and after the sandbox call (`CommandRun.cs:128-162`; `FileTools.cs:84-86`, `:114-127`, `:200`, `:238-266`, `:328-341`; `ShareFileTool.cs:17-20`, `:71`, `:121-128`) | Delete [3] |
| `Meshstead.Core/Skills/SkillReach.cs` | The guest rule (`:113-118`), `IsGuest` (`:126-127`), docs `:41`, `:47`, `:78`, `:94`. Tags, org, agent and reach stay | Simplify [3] |
| `Meshstead.Core/Skills/SkillStore.cs` | `noGuest` (`:891-892`), `Stage`'s parameter and line (`:945-960`), docs `:220`, `:246`, `:384`, `:415` | Simplify [3] |
| `Meshstead.Core/Skills/SkillWrite.cs` | doc `:7` | Stays (doc) [3] |
| `Meshstead.Web/Chat/HubTurnNotifier.cs` | `TurnPart`'s file rule (`:67-81`) becomes `VisibilityPolicy.CanSee`; it still goes only to who may read the part | Simplify [3] |
| `Meshstead.Tools/Skills/SkillResults.cs` (no guest word) | the `false` argument of `new Visibility` (`:12`) | Mechanical [3] |

### Summaries (1 file; the summary record and reader are above)

| File | What | Verdict |
|---|---|---|
| `Meshstead.Agent/Turns/CompactThreadHandler.cs` | `BuiltWithGuest` (`:27`, `:143`) | Delete [3] |

### API and wire (2 files; route tables in Tests)

| File | What | Verdict |
|---|---|---|
| `Meshstead.Web/Admin/AdminRoomSettings.cs`, `PutRoomSettings.cs` | `GET` and `PUT /api/admin/room-settings` and `RoomSettings`: the setting's only routes | Delete [3] |
| `Meshstead.Web/Auth/MeResponse.cs`, `Admin/ListPeople.cs` | Role on the wire: `Admin` or `Member` from Task 4 on | Stays |

### Web client (10 files with the word, plus `shared/query/keys.ts` and 5 spec files) [Task 2]

| File | What | Verdict |
|---|---|---|
| `web/src/features/admin/pages/PeoplePage.vue` | The `Guest` option (`:85`) and its help line (`:45`) | Delete |
| `web/src/features/auth/api.ts`, `web/src/features/chat/types.ts` | `'Guest'` in `Role` (`:4`) and `PersonSummary.role` (`:36`) | Delete |
| `web/src/app/settingsNav.ts`, `web/src/app/SettingsNav.vue` | `notForGuests` and its filter (`settingsNav.ts:5`, `:10`; `SettingsNav.vue:13`) | Delete |
| `web/src/features/chat/components/RoomList.vue` | `canStartRoom` (`:25-26`): anyone signed in | Simplify |
| `web/src/features/chat/components/RoomMenu.vue`, `HandOnDialog.vue` | the guest filter on hand-on candidates (`RoomMenu.vue:37-38`), doc (`HandOnDialog.vue:8`) | Simplify |
| `web/src/features/admin/pages/RoomsAdminPage.vue`, `web/src/features/admin/api.ts`, `web/src/shared/query/keys.ts` | the "Guests and earlier files" card, its query and mutation (`RoomsAdminPage.vue:18`, `:28`, `:66-74`, `:124-138`), `RoomSettings`, `getRoomSettings`, `saveRoomSettings` (`api.ts:78-81`), `keys.rooms.settings` (`keys.ts:48-49`) | Delete |
| `web/tests/PeoplePage.spec.ts`, `RoomMenu.spec.ts`, `RoomsAdminPage.spec.ts`, `settingsNav.spec.ts`, `chatStore.spec.ts` | Guest types, rows and tests (`settingsNav.spec.ts:116`, `RoomMenu.spec.ts:736`, `RoomsAdminPage.spec.ts:169`); `chatStore.spec.ts:433` is an agent named "guest" in test data: renamed | Delete / rewrite |

### Tests (66 files)

Whole files deleted: Core `GuestHistoryTests.cs`; Web `Leak/GuestSnapshotTests.cs`, `GuestTestData.cs`, `Api/AdminRoomSettingsTests.cs` [3].

| Delete (the behaviour is gone) | Keep, rewritten (generic behaviour) |
|---|---|
| `ListTaintTests`: all six guest tests [3]; `WorkspaceLeakTests`: all five guest tests [3]; `FileLeakTests`: both [3]; `ShareFileTests`: all three [3]; `SkillWriteTests.the_guest_mark_comes_from_who_is_listening` [3]; `SkillReachTests.a_skill_written_without_a_guest_is_not_usable_while_a_guest_listens` [3]; `SummaryLeakTests.a_member_later_made_a_guest_does_not_get_the_members_summary` [3]; `SkillLeakTests.a_guest_listening_is_not_shown_a_skill_saved_without_one_in_the_head` [3]; `SkillPagesTests.a_guest_who_joined_later_is_not_shown_a_notice_of_a_skill_saved_without_one` [3]; `SkillActsTests.a_share_carries_no_mark_of_the_source_that_would_hide_it_from_a_guest` [3]; `ApprovalTests.a_card_made_with_a_guest_present_is_one_the_guest_may_see` [3]; the guest block of `ApprovalAuthorityTests` (`:145-151`) [3]; `VisibilityPolicyTests.org_scope_hides_from_guests_unless_marked` [3]; `TurnOutputsTests.an_org_output_that_is_not_guest_visible_is_not_shared_with_a_guest` [3]; `DownloadTests.WriteWithoutGuestAsync` and its rows [3]; `TurnPartTests:268` (`e.GuestVisible.ShouldBeFalse()`; the test and `turn_part_added_v1.json` stay, the JSON byte-identical) [3]; `ExecuteToolTests:833-848` (an old-shape row that strips `WrittenWithoutGuest` and expects `false`; replaced by Task 3's message rows) [3]; `FileToolTests`: both [4]; `WorkspaceToolTests.a_guest_cannot_run_a_command` [4]; `DangerousCommandApprovalTests.a_guest_is_refused_before_anyone_is_asked` [4]; `CheckpointAuthorityTests.a_guest_cannot_even_undo_their_own` [4]; `JobToolTests.a_guest_cannot_own_a_job` [4]; `JobEndpointTests.a_guest_cannot_list_or_touch_jobs` [4]; `JobRunTests:1008` (the `"guest"` row of the pause theory) [4]; `AuthCallerTests:36-38` (the guest row of `/api/me`) [4]; `RoomOwnershipTests.making_the_owner_a_guest_passes_ownership_on`, `a_guest_who_joined_earlier_is_passed_over_for_a_later_member` [4]; `RoomEndpointDecisionTests.a_guest_cannot_create_a_room` [4]; `WireSurfaceTests`: the `Caller.Guest` rows (`:195`, `:311-325`, `:386-390`) and `PutOwner`'s guest target (`:213`) [4] | `WorkspaceLeakTests.a_workspace_record_that_cant_be_used_is_reported_without_naming_it` (`:510-550`; the guest block `:533-537`) is **not** a guest test and stays: its first block (`TaintFailedText`, no run) and last block (`ReadFailedText`) are kept, its middle "with a guest listening" block (`NothingRunText`) is deleted [3]; `SkillWriteTests.a_skills_tags_only_grow_and_it_is_marked_when_written_without_a_guest` → `a_skills_tags_only_grow` [3]; `UndoTests:789-799` (undo keeps the taint) keeps it on `Tags` alone [3]; `ApprovalTests.a_card_made_with_someone_the_org_does_not_know_counts_them_as_a_guest` → `…_is_not_shown_to_them` (B3) [3]; `ToolContractTests.a_list_stored_before_list_taint_reads_as_untagged_and_written_with_a_guest` → `…reads_as_untagged` [3]; `SkillReachTests.a_note_keeps_the_same_tag_and_guest_rules_as_its_skill` → `…same_tag_rules…` [3]; `HubTests.a_guest_added_while_a_turn_runs_is_not_told_it_failed` → `someone_added_while_a_turn_runs_is_not_told_it_failed` [3]; `EngagedWorkTests` `Guard.GuestWorkspaceWrite` (`:232-273`), the only row proving the workspace speaker refusal holds for engaged work → `Guard.SpeakerNotInOrgWorkspaceWrite`, with a speaker the org does not know [4]; `SkillAuthorityTests` (`:14`, `:67`, `:83`, a guest as "an outsider") → a member outside the room [4]; `RoomOwnershipTests.a_guest_is_never_chosen` → `a_listed_person_the_org_does_not_know_is_never_chosen` [4]; `RoomEndpointDecisionTests.removing_the_owner_hands_on_to_the_longest_standing_member_who_is_not_a_guest` → `…longest_standing_member` [4]; `RoomManageTests.ownership_cannot_be_handed_to_a_guest_or_a_non_member` → `…to_a_non_member` [4]; `RoomTests.a_guest_cannot_create_a_room_and_a_member_cannot_change_one_they_do_not_own` → `a_member_cannot_change_a_room_they_do_not_own` [4]; `SkillSaveCardTests.a_guest_speaker_approves_their_own_card` → `a_speaker_approves_their_own_card` if no member test covers it, else deleted (the implementer says which) [4] |

Tests that use room-settings only as "another org setting" move to `PUT /api/org/tag-rules` (which also stores the `Organization`):
`AdminOrgAuditTests.an_org_setting_saved_from_an_older_read_cannot_undo_the_switch_behind_its_audit_row` (`:210`, `:220`) and
`AdminCallerTests` (`:83-85`) [3]. `FileFetchTestData.SetGuestsSeeEarlierFilesAsync` (`:96`) is deleted [3].

### Docs (32 files mention guests; 14 are amended, 18 are history and stay)

| Amend | What | Task |
|---|---|---|
| `docs/superpowers/specs/2026-11-18-authority-and-audience-design.md` | A revision-4 note at the top: the owner removed the guest role on 2026-11-17. §0 findings: the guest bullet goes. §1.1: rows 4 to 7 and 31 marked "removed (guest role)", the count restated (32 in code). §1.3 F2: "Withdrawn: the role was removed." §3.2 Guests row and §3.6: replaced by one paragraph, "There is no guest role. Every member of a room reads its history (§3.9)." §3.10 example 2 deleted. §4.1 row 1 and §4.3's guest bullet lose the guest text. §5 row 3, §5.1's two guest rows, §6's guest items, §7 risk 5: marked removed. §8 decisions 3 and 11: "Superseded 2026-11-17: no guest role." Everything about tags, readers, audience, acts-for, outside content, floors and memory is unchanged | 5 |
| `docs/superpowers/plans/2026-11-18-authority-slice-3-guest-history.md` | A banner under the title: "Superseded 2026-11-17: the guest role was removed (plan `2026-11-18-remove-guests.md`). Task 1 was merged and is deleted by that plan; Tasks 2 to 7 are not built." Nothing else is edited | 5 |
| `docs/superpowers/plans/2026-11-18-authority-slice-4-tags.md` | The edits in "The slice 4 plan stays in force" | 5 |
| `docs/superpowers/plans/2026-11-18-authority-slice-2-approval-gaps.md` | Prose, in Task 5: `:360` "(the guest sentence, a sandbox failure)" → "(a sandbox failure)"; `:818-819` the precedent sentence goes. **Code-directing, in Task 3 and only if slice 2 Task 1b has not merged by then:** `:329` "beside `WrittenWithoutGuest`" → "beside `Tags`"; `:350` the early return becomes `added.Count == 0 && !marksOutside`. Until remove-guests PR 2 merges, a Task 1b built on `dev` keeps `!marksNoGuest` in that early return (dropping it would skip the write that sets only the guest mark) | 5, 3 |
| `docs/superpowers/specs/2026-11-12-chat-and-room-lifecycle-design.md` | `:77` "any member, not a guest," → "any person of the org"; `:80-81` "Loses their place in the org" means removed from the org; the guest sentence goes; `:84` "(transfer, leave, removal, demotion)" → "(transfer, leave, removal)"; `:193` `making_the_owner_a_guest_passes_ownership_on` deleted; `:248-249` "and on demotion to guest" deleted | 5 |
| `docs/superpowers/specs/2026-11-12-shared-files-design.md` | `:72`, `:141`, `:209`, `:213`, `:239`, `:282`, `:289-290`: guest sentences deleted; `:282` "leaves the org or becomes a guest" → "leaves the org" | 5 |
| `docs/superpowers/specs/2026-11-09-porchlight-design.md` | `:88` "plus whatever guests it adds" deleted; `:109` roles are `admin` and `member`; `:162` the guest-visible sentence deleted | 5 |
| `docs/superpowers/specs/2026-11-15-member-grants-design.md` | `:118`, `:121-123`, `:169`: "non-guest" deleted; "a guest promoted to member" and its test row deleted; "No grant to a guest" deleted | 5 |
| `docs/superpowers/specs/2026-11-15-connections-and-secrets-design.md` | `:614` "non-guest member" → "member" | 5 |
| `docs/superpowers/specs/2026-11-15-agent-mailbox-design.md` | `:31` "no guest keepers" deleted; `:49` "never a guest" deleted | 5 |
| `docs/superpowers/specs/2026-11-16-scheduling-design.md` | `:47` "(a member or admin, never a guest)" → "(a person of the org)" | 5 |
| `docs/superpowers/specs/2026-11-16-approval-modes-design.md` | `:32` "and refuses a guest" deleted | 5 |
| `docs/superpowers/plans/2026-11-18-undo-m1.md` | `:887` "look again with the guest-history slice" deleted | 5 |
| `README.md` | `:337` "and especially a guest" deleted; the upgrade note (Copy) | 5 |

**Left as history (18):** executed plans (`2026-11-09-porchlight-m1a-foundation`, `2026-11-10-m1b-agent-loop`, `2026-11-11-m1c-1-sandbox-and-workspaces`,
`2026-11-12-skills`, `2026-11-12-rich-output-files`, `2026-11-12-chat-and-room-lifecycle`, `2026-11-13-wolverine-idiom-cleanup`,
`2026-11-14-engaged-agents-simplified`, `2026-11-14-engaged-agents-can-work`, `2026-11-17-scheduling-s1` and its review-1,
`2026-11-18-authority-slice-1-admin-views`); review records (`2026-11-16-scheduling-design-review-1`, `2026-11-16-approval-modes-design-review-1`);
`docs/research/2026-11-16-industry-agent-security-practices.md`; `2026-11-12-rich-agent-output-design.md` (a record shape as built then);
`2026-11-10-hermes-parity-roadmap-design.md` ("a child, a guest" is the guardian item, not the role); `2026-11-18-dev-workspaces-probe-results-h1-h3.md`
("guest" is the gVisor VM). **`2026-11-18-egress-e1.md` has no guest sentence** and needs no edit.

---

## Privacy scoping that stays (and why it is not guest machinery)

Every mechanism below protects one member from another, a person from an admin, or a secret. None is deleted. Some are generic but carry a
guest branch today; only the branch goes. Verdicts: **guest-only (delete)**, **generic (keep)**, **generic, guest-flavoured (simplify)**.

| Mechanism | Where | Protects | Verdict |
|---|---|---|---|
| **Tags and org tag rules**: `Visibility.Tags`, `TagRule`/`TagRuleDoc`, `VisibilityPolicy.CanSee` step 2; the categories (`health`, `finance`, employer and the like) | `Abstractions/Visibility.cs`, `Core/Orgs/Organization.cs:28-35`, `VisibilityPolicy.cs:16-25` | A person's sensitive things from people not on the tag's list | Generic (keep) |
| **Tags flow from what was read to what is written** (source tags; the skills index's tags in the read set, slice 4 Task 1, merged as `ed0cd51`) | `DecideNextHandler.cs`, `TurnOutputs.For`, `ExecuteToolHandler.cs` | Same, for anything derived | Generic (keep) |
| **"Stays in its chat"** (slice 4, planned: the carry-out refusal, the chip, the reclassify card) | slice 4 Tasks 2 to 15 | The author of a tagged item, against it being carried out of its chat | Generic (keep; slice 4 stays in force) |
| **Reader lists and shares** (`SharedWith`), **person scope** | `VisibilityPolicy.cs:27-32` | One member's things from another | Generic (keep) |
| **Room scope: members now** (`RoomMembers`); **leaving ends reading at once** | `VisibilityPolicy.cs:34-38`, `MartenOrgSnapshotSource` | A room's content from people outside it | Generic (keep) |
| **A viewer the org does not know sees nothing** | `VisibilityPolicy.cs:13-14` | Everyone, from a person removed or unknown | Generic (keep; it replaces "unknown counts as a guest", B3, and from Task 4 it also covers an unknown role) |
| **Org scope** | `VisibilityPolicy.cs:40-43` | Another org's records | Generic, guest-flavoured: the `role != Guest \|\| GuestVisible` half goes, the org match stays [3] |
| **The whole-audience In rule** (`UsableFor`), one reader per document, step withholding | `VisibilityPolicy.cs:53-55`, `MartenConversationReader`, `StepWithholding`, `ReadPathTests` | What one listener may not read, from a turn others hear | Generic (keep) |
| **The Out rule**: `ReadPrivate`, a reply narrowed to its readers | `TurnOutputs.cs:16-35` | A private read from being written to the room | Generic (keep) |
| **Private rooms and private workspaces** (`p-` and `r-` keys; a one-person audience's own workspace) | `Workspaces.cs:50-70`, `PrivateRoom.cs`, `TurnContextBuilder.cs` (a job's turn in its owner's private room) | A person's private chat and files from everyone else | Generic (keep) |
| **The pinned audience** (leavers drop; joiners are not added to a running turn) | `TurnContextBuilder.Build`, `TurnLoader.cs:70` | What was said to some, from someone who arrives mid-turn | Generic (keep) |
| **Summaries usable only by their audience and tags** | `MartenConversationReader.UsableSummaryAsync` | Same, for summaries | Generic, guest-flavoured: `guestPresent` goes; "everyone was in its audience" and the tag check stay [3] |
| **Cards visible only to their audience, room and tags** | `ApprovalAuthority.CanSeeCard` | What a card quotes | Generic, guest-flavoured: the last line goes [3] |
| **Skill reach**: room or agent, tags, org, a stranger uses nothing | `SkillReach.cs:45-127` | A room's or a person's skill from others | Generic, guest-flavoured: the guest rule and `GuestVisible: true` go [3] |
| **Files visible by their own readers** | `ChatArtifactStore.cs:61-86`, `HubTurnNotifier.cs:67-81` | A file shared with some, from the rest | Generic, guest-flavoured: `WrittenWithoutGuest` and the org setting go [3] |
| **Admins operate without reading** (floor 8; slice 1, merged) | `Web/Admin/*`, `AdminAnswerTests`, `RoomAccess.cs:31-59` | Members' content from an admin | Generic (keep) |
| **A stored yes is its owner's only** (invariant 5; `StoredYes`, slice 2 Task 2 in flight) | `ApprovalHandlers.cs:398-408` | One person's standing approval from being spent by another | Generic (keep) |
| **Outside content and the shared-room send floor** (chat mark, slice 2b; egress E1's shared-room floor) | `ConversationThread.ReadOutsideAt`, slice 2 Task 2, egress E1 Tasks 3, 13 | Other members' words, from a hostile page steering the agent | Generic (keep) |
| **Secrets**: never in a prompt, a log, a query or an address | `DecideNextHandler.cs` scrub, `WebFetchTool.cs` | Secrets | Generic (keep) |
| `GuestVisible`, `WrittenWithoutGuest`, `BuiltWithGuest`, `AudienceHasGuest`, `GuestHistory`, `GuestJoins`, `GuestsSeeEarlierFiles`, the guest role refusals | inventory above | A listener with fewer rights than the room's members | **Guest-only (delete)** |

**The memory provider's contract is untouched.** The memory adapter (owner's note: "the host enforces scope and privacy ... a private chat's
content stays out of other conversations") rests on the generic rows: retaining is a write that takes the turn's label (the Out rule and
tags), recalling is a read filtered by the whole audience (the In rule), forgetting is narrowing (spec §3.8). None of them reads a role.

**Slice 4's message rule, member-only.** Slice 4 defines `MessageAccess.MayRead(PersonId viewer, MessageRecord m, IReadOnlyList<string> tags,
OrgSnapshot org, TurnWitness? writtenBy = null)` as `VisibilityPolicy.CanSee` on the message's scope, shares and current tags, "and, from slice
3 on, `GuestHistory.MayRead`". Without guests it is **`MayRead(PersonId viewer, MessageRecord m, IReadOnlyList<string> tags, OrgSnapshot org)
=> VisibilityPolicy.CanSee(viewer, RecordVisibility.From(m.Scope, tags, m.SharedWith), org)`**, with `tags` the message's current tags from the
chat's snapshot (`ConversationThread.Tagged`), and `MayAllRead(audience, …) => audience.Count > 0 && audience.All(p => MayRead(p, …))`. No
time, no witness, no role. It is still the one rule the reader, the hub, the chat-level refusal, the turn's audience and the chat titles call.

## The slice 4 plan stays in force

Tags are the classification and slice 4 builds them. Its edits (Task 5; line numbers of the slice 4 plan on `origin/dev`):

| Where in slice 4 | Edit |
|---|---|
| `:6-7` | "It is read against the slice 2 plan (revision 2) and the slice 3 plan (revision 2)" → "It is read against the slice 2 plan (revision 2) and the remove-guests plan (no guest role)". |
| `:23-25` (sources) | Drop "the slice 3 plan (`GuestHistory`, `TurnWitnesses`, `ThreadTitles`, the guest-read guard of its Task 7)". |
| `:37` | The title finding is slice 4's own: "(slice 3 plan, \"Found while planning\")" → "(found while planning this slice; Task 11 owns it)". |
| `:44` | "slice 3 Task 3 makes `ReadAsync` load it when a guest is in the audience" → "`ReadAsync` does not load it today; Task 3 adds that load". |
| `:66` | Drop "(and, once slice 3 lands, its `GuestHistory` rule)". |
| `:131` (4f row) | Dependency "slice 3 (for `GuestHistory` inside `MessageAccess`, and its Task 7 table shape)" → "none beyond Task 9". |
| `:150` (shared files) | Drop "; slice 3 Task 3". |
| `:156` | Drop "; slice 3 Tasks 2 and 5". |
| `:162-163` | "Task 11; slice 3 Task 5." → "Task 11 (it creates `ThreadTitles.cs`)." |
| `:175-178` (binding point "one rule") | The member-only `MessageAccess` above: drop the `TurnWitness? writtenBy` parameter and the sentences about `GuestHistory` and slice 3 Task 3. |
| `:258`, `:268` (Task 2) | "any person of the org, guests included" → "any person of the org"; drop "a guest gets the same". |
| `:310` | Drop "Slice 3 adds its rule inside." |
| `:317` (Task 3) | "(slice 3 Task 3 does the same for a guest; whichever lands second makes it one load)" → deleted. |
| `:690-725` (Task 11) | "After Task 10 and after slice 3 has merged" → "After Task 10". **Its scope grows**, because slice 3 Tasks 2 and 5 will not exist: Task 11 **creates** `src/Meshstead.Core/Rooms/ThreadTitles.cs` (the title rule only), **wires** `Web/Chat/ListThreads.cs` and `Web/Lifecycle/DownloadZip.cs` to it, and **adds the audience hook** in `Agent/Turns/TurnContextBuilder.Build` (the audience keeps only people for whom `MessageAccess.MayRead` passes on the trigger, at the pin and at every later step) from nothing. Drop "(check that `GuestHistory` is inside, or put it there)" and "(as slice 3 Task 2 does for guests)"; the "One rule" bullet ends at "all call `MessageAccess`". Tests: delete `a_guest_who_may_not_read_a_message_by_time_gets_no_tags_changed_event_for_it`; filters drop `*GuestMessage*` and `*GuestRoomRead*`; the mutation "call `VisibilityPolicy` directly in the hub → the guest row red" becomes "→ `…speaks_to_its_author_alone` red". |
| `:734-745` (Task 12) | "The shape of slice 3 Task 7's guard (`Architecture/GuestReadTests.cs`)" → "Its shape is its own:", followed by the existing **Interfaces** paragraph, which states it in full; "as slice 3's guard finds them" deleted. |
| `:935` | "shared with slice 3's" deleted. |

**Unaffected:** Tasks 1 (merged), 4, 5, 6, 7, 8, 9, 10, 13, 14 and 15. The revision note at `:1055` is history and stays.

---

## Binding points

- **B1. All tasks: no member, admin or unknown person gains a read.** For every simplified mechanism, the PR states which branch went and
  shows the generic test that still guards the rest (the "Privacy scoping that stays" table names it).
- **B2. Task 3: old payloads load.** Every event, document (hand-kept and projected) and durable message that loses a field has a test that
  holds it **with** the field (set to `true`, the value that mattered) and reads it back through the normal path, asserting the stored JSON
  really holds the key. Projected documents are covered as stored, because the live install holds them and they are not rebuilt.
- **B3. Tasks 3, 4: a person the org does not know.** Today five places read such a person as a guest (`ToolSends.AudienceHasGuest`,
  `CompactThreadHandler.cs:143`, `MartenConversationReader.cs:129`, `GuestHistory.Since`, `Workspaces.cs:82`). After this plan the
  protection is the one generic rule: `VisibilityPolicy.CanSee` answers false for a viewer not in the org (`:13-14`), so `UsableFor` is false
  for any audience holding one, `CanSeeCard` refuses them (`ApprovalAuthority.cs:25`), a summary is unusable for them, and the workspace
  speaker refusal keeps "not in the org". Such a person cannot call a route or hold a hub connection: the fallback policy needs a `Person` in
  the org (`OrgAuthorization.cs:20-28`). From Task 4, a person whose stored role this build does not know is read the same way (Decided 3),
  with one difference: a turn's audience is the room's own list, so a room still listing such a person withholds what they cannot see.
- **B4. Task 4: the reserved number.** `OrgRole` has `Admin = 0` and `Member = 1`; 2 is never defined; a new role takes 3 or more.

---

## PR 1: no guest can be made; none is shown; the docs say so

### Task 1 [Opus]: A guest can no longer be added

**Files:**
- Modify: `src/Meshstead.Web/Admin/CreatePerson.cs` (`Validate`, `:17-24`).
- Modify: `tests/Meshstead.Web.Tests/TestData.cs` (`AddPersonAsync`, `:27`): a guest is now stored directly (test data only, until Task 4
  deletes the member). Doc: "A guest can no longer be added through the API (remove-guests Task 1); tests that still exercise guest rules
  store one directly until Task 4 removes them."
- Test: Web `Api/PeopleTests.cs`.

**Behaviour:** after the existing checks, `cmd.Role == OrgRole.Guest` returns the same problem as an unknown number: 400 "Unknown role."
(one `ProblemDetails`, as `:22`). Nothing else changes. Setup still makes an admin.

- [ ] **Step 1: Failing test.** `PeopleTests.a_guest_can_no_longer_be_added` (theory: `"Guest"`, `"guest"`, `2`): 400,
  `application/problem+json`, and the org's person count is unchanged. Control: `"Member"` → 201 (existing rows).
- [ ] **Step 2: Run** `*People*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*Authority*`, the full Web and Core suites → PASS. Codegen → both exit 0.
  **Mutation proof:** drop the `Guest` line → `…can_no_longer_be_added` red on `"Guest"` and `"guest"` (201).
- [ ] **Step 5: Commit** `feat(people): a guest can no longer be added`

**Shapes:** wolverine-handlers-railway-programming (`Validate` returns `ProblemDetails`). **Delete:** nothing yet.

### Task 2 [Pi]: The app shows no guest

**Files:** the web rows of the inventory, and their five spec files. Pi implements; Claude reviews the diff and re-runs `pnpm test && pnpm typecheck`.

**Behaviour:** `Role` and `PersonSummary.role` are `'Admin' | 'Member'`; the people page offers Member and Admin with today's two help
lines; the Jobs link has no role filter; "New shared room" shows for anyone signed in; hand-on candidates are the room's people other than
the caller and the owner; the admin Rooms page has no "Guests and earlier files" card and calls no room-settings route; `keys.rooms.settings`
is gone. The `RoomMenu.spec.ts` mock refusal (`:209`, `:220`) uses the new `CannotOwnTitle` sentence (Copy) while the server changes it only
in PR 3: harmless, the mock is the test's own. `typecheck` is the web guard: a comparison with `'Guest'` no longer compiles.

- [ ] **Step 1: Failing tests:** `PeoplePage.spec.ts` `the_role_choices_are_member_and_admin` (exactly two options); `RoomMenu.spec.ts`
  `anyone_signed_in_can_start_a_shared_room` (replaces `:736`); `RoomsAdminPage.spec.ts` `the_page_asks_for_no_room_settings` (no request to
  `/api/admin/room-settings`; replaces `:169`); delete `settingsNav.spec.ts:116`.
- [ ] **Steps 2-4:** FAIL, implement, PASS. **Sampled mutation:** put the `Guest` option back → `…member_and_admin` red.
- [ ] **Step 5: Commit** `feat(web): no guest role in the app`

### Task 5 [Sonnet]: The docs say there are no guests

**Files:** the Docs rows marked 5, and the slice 4 table above, exactly as written there. No other doc. The slice 2 `:329` and `:350` edits
are **not** made here (Task 3 makes them if still needed).
- [ ] Make the edits. `git grep -n -i guest -- docs README.md` afterwards lists only the 18 history files, the superseded slice 3 plan, this
  plan, the "removed (guest role)" markers in the authority design and the two slice 2 lines left for Task 3; paste it in the PR.
- [ ] **Commit** `docs: no guest role (authority design, slice 2, 3 and 4 plans, lifecycle and other specs, README)`

**PR 1 leaves `dev`:** the enum and all guest rules still in code, unreachable: no route or screen makes a guest.

---

## PR 2: the guest flags, the guest-history rule and the org setting go

### Task 3 [Opus]: Delete the guest flags and rules; old stored data still loads

Starts after PR 1 merges, at its place in "Merge order".

**Files:** every row marked [3] in the inventory (src and tests), plus `src/Meshstead.Web/Chat/PostMessage.cs` and
`src/Meshstead.Tools/Skills/SkillResults.cs` (positional arguments). The roughly 28 test files that construct `MessagePosted`,
`ToolCallCompleted`, `TurnPartAdded`, `ThreadCompacted`, `ToolExecuted`, `PartOutput`, `FileOutput`, `ExecuteTool` or `ApprovalRequested`
positionally lose the argument (mechanical; three of them came with web search). The slice 2 plan's `:329` and `:350`, if its Task 1b has not
merged. New tests: Web `Api/RemovedGuestFieldsTests.cs`; Core `ToolContractTests.cs` rows; fixtures under `tests/Meshstead.Web.Tests/TestData/`.

**Behaviour:** the inventory's [3] rows, exactly. In particular:
- `VisibilityPolicy` org case: `Guid.TryParse(v.Scope.Id, out var orgId) && new OrgId(orgId) == c.Id`; the first line keeps "a viewer not in
  the org sees nothing" (as `ContainsKey`).
- `Visibility(Scope, Tags, SharedWith)`; `Visibility.Of` keeps "no tags, no shares".
- `ApprovalAuthority.CanSeeCard`: the four checks above the last line stay; it returns true after them.
- `UsableSummaryAsync`: room, "everyone in the audience was in its audience", and `UsableFor` on its source tags stay.
- `SkillReach`'s use rule: the visibility is `Scope.Org(org.Id)` with the skill's tags; `GuestVisible: true` and the guest line go.
- `ListStore.Mark` records tags only; `ListChangeKind.GuestBlocked` goes (not stored).
- `Workspaces.AddTaintAsync` writes tags only (its early return is `added.Count == 0`, plus slice 2's outside mark if merged first).
  `GuardAsync` keeps only the speaker refusal; `NothingRunText` and its `try/catch` go (Decided 9).
- `OrgSnapshot` loses `GuestsSeeEarlierFiles` and `GuestJoins`; `MartenOrgSnapshotSource` builds neither.
- The two room-settings routes and `RoomSettings` are deleted; `JobGate.cs:48`'s doc names `PutJobsPausedEndpoint`.
- `TurnPartAdded`'s versioning note: "The envelope changes only by adding nullable properties with defaults, or by removing a property
  nothing reads (old payloads still carry it; the serializer ignores it)."

- [ ] **Step 0: Capture the fixtures before deleting anything.** On the branch's first commit, with the pre-deletion types, serialize one
  instance of each event and durable message below with the removed fields set to `true`, through the store's own serializer (events) and
  `new WolverineOptions().DefaultSerializer` (messages), and freeze them as JSON files under `TestData/`. No hand-typed JSON. The existing
  `turn_part_added_v1.json` stays byte-identical.
- [ ] **Step 1: Failing tests (B2).** `RemovedGuestFieldsTests`, each with a control holding no key:
  - **Events, as raw rows** (the recipe of `TurnPartTests.a_stored_turn_part_added_payload_from_0_2_still_reads`, `:223-275`: a raw insert into
    `mt_events` from the frozen file, then `ThreadEventsAsync`, then a projection rebuild where the projection is not inline):
    `a_message_posted_with_the_guest_flag_still_reads`; `a_tool_result_with_the_guest_flag_still_reads`;
    `an_approval_with_the_guest_mark_still_reads_and_is_seen_by_its_audience` (seen by a member of its audience, not by a member outside it);
    `a_summary_with_the_guest_mark_still_reads_and_is_used_by_its_audience` (used for its audience, not for a wider one);
    `a_file_part_with_the_guest_fields_still_reads` (`ChatArtifact` fetched by a member it is visible to, 404 to one it is not).
  - **Projected documents as the live install holds them**, one theory over the five tables (`mt_doc_messagerecord`.`GuestVisible`;
    `mt_doc_turnsteprecord`.`Calls[0].GuestVisible`; `mt_doc_conversationthread`.`Pending[0].BuiltWithGuest`;
    `mt_doc_threadsummaryrecord`.`BuiltWithGuest`; `mt_doc_chatartifact`.`GuestVisible` and `WrittenWithoutGuest`):
    `a_projected_document_stored_with_a_guest_key_still_reads`. A normal turn makes the row; `jsonb_set` adds the key with `true` to the stored
    row (the test asserts the JSON holds it); the row is read through its normal path (the reader for a member, the card list, the summary
    use, the file fetch) and answers exactly as the control row does. Table names are confirmed from the schema, not assumed.
  - **Hand-kept documents, the old shape by SQL** (the recipe of `ChatDeleteTests:727-751`): `an_org_stored_with_the_earlier_files_setting_still_loads_and_saves`
    (`Organization`; a later `PUT /api/org/tag-rules` succeeds); `a_list_stored_with_the_guest_mark_is_read_by_a_member` (`SharedList`,
    `list_read`); `a_workspace_record_with_the_guest_mark_is_read_by_a_member` (`WorkspaceTaint`, `read_file`);
    `a_skill_stored_with_the_guest_mark_is_in_the_rooms_index` (`Skill`); `a_kept_result_stored_with_the_guest_flag_loads` (`Tools/Artifact`,
    `artifact_read` for its readers).
  - **Durable messages** (Core `ToolContractTests`, from the frozen files, read through `new WolverineOptions().DefaultSerializer` as `:280-304`
    does): `an_execute_tool_queued_with_the_guest_field_still_reads`, `a_tool_executed_queued_with_the_guest_flags_still_reads` (with its
    `PartOutput`). The existing `an_execute_tool_written_before_source_tags_reads_as_none` loses its `AudienceHasGuest` lines and keeps the rest.
  - **Generic rows that stay (B1, B3):** `ApprovalTests.a_card_made_with_someone_the_org_does_not_know_is_not_shown_to_them`;
    `VisibilityPolicyTests.unknown_person_sees_nothing` (exists, unchanged); `VisibilityPolicyTests.an_org_record_is_seen_by_every_person_of_its_org_and_no_one_else`
    (new); `SummaryLeakTests.a_summary_is_not_used_for_an_audience_wider_than_its_own` (exists or added); the kept blocks of
    `WorkspaceLeakTests.a_workspace_record_that_cant_be_used_is_reported_without_naming_it`.
- [ ] **Step 2: Run** `*RemovedGuestFields*`, `*ToolContract*`, `*Approval*`, `*VisibilityPolicy*` → the new rows fail for the stated reason
  (a field still read, or the type still has it). **Step 3: Implement** (deletions first, then the simplifications).
- [ ] **Step 4: Run** the same, `*Leak*`, `*Authority*`, `*Skill*`, `*List*`, `*Workspace*`, `*File*`, `*Download*`, `*Hub*`, `*TurnPart*`,
  `*Undo*`, `*Compaction*`, `*WireSurface*`, `*EndpointAuthorization*`, `*CallerMiddleware*`, `*NotBody*`, `*AdminAnswer*`, `*ReadPath*`, the
  full Web and Core suites → PASS. Codegen → both exit 0.
  **Mutation proofs:** set Marten's serializer to `UnmappedMemberHandling.Disallow` (scratch edit) → every old-shape event and document row
  red (a control that also goes red is reported with the key that caused it); the same on the Wolverine serializer's options → the message rows
  red; drop `CanSeeCard`'s in-org line → `…does_not_know_is_not_shown_to_them` red; drop the org match in `VisibilityPolicy` →
  `an_org_record_is_seen…` red; drop the audience-subset check in `UsableSummaryAsync` → `…wider_than_its_own` red; make `ChatArtifactStore`
  show every file of the room → the file rows' "404 to a member it is not visible to" red; skip the taint write's failure → the kept
  `TaintFailedText` block red.
- [ ] **Step 5: Commit** `refactor(guests): the guest flags, the guest-history rule and the earlier-files setting are gone; old stored data still loads`

**Shapes:** marten-event-versioning-and-upcasting ("A removed property: old payloads carry a field nothing reads. Harmless"): no upcaster, no
`MapEventTypeWithSchemaVersion`, no rebuild.
**Delete:** every [3] Delete row; `GuestHistory.cs`, `TurnWitnesses.cs`, `AdminRoomSettings.cs`, `PutRoomSettings.cs`, `NothingRunText`,
`GuestHistoryTests.cs`, `GuestSnapshotTests.cs`, `GuestTestData.cs`, `AdminRoomSettingsTests.cs`, `FileFetchTestData.SetGuestsSeeEarlierFilesAsync`.

**Pinned counts (relative to the base this task branches from):** `WireSurfaceTests` `Routes.Length` **−2**; `EndpointAuthorizationTests.Audiences`
**−2 rows**; `CallerMiddlewareTests` list **−2** (its comment naming `PutRoomSettingsEndpoint` names `PutJobsPausedEndpoint`);
`NotBodyTests.EndpointCount` **−1** (`PutRoomSettingsEndpoint.LoadAsync`), its history sentence gaining "the room settings' save going makes one
fewer" with no absolute number in the prose. `AdminAnswerTests` has no count and no row for `RoomSettings`. (On c37a419: 88, 55.)

---

## PR 3: the role checks go, the number is reserved, an unknown role is not in the org

### Task 4 [Opus]: Delete the guest role and every check of it

Starts after PR 2 merges.

**Files:** every row marked [4] in the inventory; `src/Meshstead.Core/Orgs/OrgSnapshot.cs` (`OrgRole`); `src/Meshstead.Web/Auth/OrgAuthorization.cs`;
`src/Meshstead.Core/Orgs/MartenOrgSnapshotSource.cs`; `tests/Meshstead.Core.Tests/StoredEnumTests.cs`; `tests/Meshstead.Web.Tests/TestData.cs`
(the guest shim goes); `tests/Meshstead.Web.Tests/RoomTestData.cs` (`FamilyAsync`'s third person is a member, `:54`); the other fixture guests
(`WireSurfaceTests.OrgAsync`, `SkillWorld`/`SkillTestWorld`, `RoomArchiveTests.Org`) become members; `Architecture/EndpointAuthorizationTests.cs`;
new Web `Api/UnknownRoleTests.cs`.

**Behaviour:**
- `public enum OrgRole { Admin = 0, Member = 1 }` with the reserved-slot doc line (Decided 2). `CreatePersonEndpoint.Validate` loses the
  Task 1 line: `!Enum.IsDefined` refuses 2, and the name `"Guest"` no longer parses (Decided 4).
- **An unknown role is not in the org** (Decided 3): `OrgPersonHandler`: `if (person is null || !Enum.IsDefined(person.Role)) return;`.
  `MartenOrgSnapshotSource`: the org's people are kept only when `Enum.IsDefined(p.Role)`.
- `POST /api/rooms`: any person of the org (fallback policy); its row in `Audiences` becomes `Member` ("CreateSharedRoomEndpoint: any person
  of the org; the people and agents named must be the caller's org's"). `GET /api/jobs` becomes `Member` ("the caller's own jobs"). The four
  job routes by id stay `InlineGate` (the owner gate). The `Audience` docs (`:11`, `:31`, `:35`) drop "guests included" and "anyone but a guest".
- `JobRuns.WhyPause` loses its guest line; a stored job paused with the old guest sentence keeps that text (stored data, shown as is).
- `Workspaces`: a speaker not in the org is refused with the new Copy sentence; `ViewerMayReadAsync` keeps "not in the org: false".
- `CheckpointAuthority.MayUseWorkspaces`: in the org now.
- `RoomOwnership`: `IsOwnerGrade` is `roles.ContainsKey(new PersonId(person))`; `HandOn`'s doc drops "or with the person still listed when they
  became a guest". `TransferRoom.CannotOwnTitle`: the Copy sentence.

- [ ] **Step 1: Failing tests.**
  - `StoredEnumTests.org_role_numbers_never_change`: rows `Admin, 0` and `Member, 1`; new `org_role_2_is_never_reused`:
    `Enum.IsDefined(typeof(OrgRole), 2).ShouldBeFalse()` (nothing more: a new role may take 3 or more).
  - `UnknownRoleTests` (a person stored with role 2 by SQL into `mt_doc_person`, as `ChatDeleteTests:727-751` writes an old shape; one row
    each, control: the same person with role 1):
    `a_person_with_a_role_this_build_does_not_know_is_refused_by_every_route` (`GET /api/me` and `GET /api/rooms` → the fallback policy's
    refusal; the control gets 200); `a_person_with_a_role_this_build_does_not_know_is_not_in_the_org_snapshot` (absent from `People`, and
    `VisibilityPolicy.CanSee` on a room record of a room they are listed in is false; the control is present and true).
  - `PeopleTests.a_guest_can_no_longer_be_added` (from Task 1) stays as it is: the same three rows and asserts.
  - `CheckpointAuthorityTests.someone_not_in_the_org_cannot_undo` (new; control: the turn's asker in the org can).
  - The rewritten generic rows of the Tests inventory marked [4], among them `RoomOwnershipTests.a_listed_person_the_org_does_not_know_is_never_chosen`
    and `EngagedWorkTests` `Guard.SpeakerNotInOrgWorkspaceWrite`.
  - Controls for the two routes that become `Member`: `RoomEndpointDecisionTests.a_member_creates_a_shared_room_and_owns_it` (exists as the old
    control) and `JobEndpointTests.a_member_lists_their_own_jobs_and_no_one_elses` (exists or added).
- [ ] **Step 2: Run** `*StoredEnum*`, `*UnknownRole*`, `*People*`, `*Checkpoint*`, `*RoomOwnership*`, `*RoomEndpointDecision*`, `*JobEndpoint*`,
  `*EngagedWork*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*EndpointAuthorization*`, `*WireSurface*`, `*CallerMiddleware*`, `*NotBody*`, `*Job*`, `*Workspace*`, `*Undo*`,
  `*Room*`, `*Skill*`, `*AuthCaller*`, `*Leak*`, `*Authority*`, the full Web and Core suites → PASS. Codegen → both exit 0.
  **Mutation proofs:** add `Owner = 2` to `OrgRole` → `org_role_2_is_never_reused` red; drop the `Enum.IsDefined` check in `OrgPersonHandler` →
  `…refused_by_every_route` red; drop it in `MartenOrgSnapshotSource` → `…not_in_the_org_snapshot` red; drop `!Enum.IsDefined` in `Validate` →
  `…can_no_longer_be_added` red on the `2` row; let `MayUseWorkspaces` accept anyone → `someone_not_in_the_org_cannot_undo` red; let
  `IsOwnerGrade` accept anyone listed → `…does_not_know_is_never_chosen` red; let the workspace speaker refusal pass a person not in the org →
  `Guard.SpeakerNotInOrgWorkspaceWrite` red; let `JobStore.OwnedAsync` return another member's job → the existing 404 rows red.
- [ ] **Step 5: Commit** `refactor(roles): the guest role is gone; role 2 is reserved; a role this build does not know is not in the org`

**Shapes:** the gates stay where they are (A-frame `LoadAsync`/`Validate`, skill wolverine-handlers-a-frame-architecture); `ListJobs.LoadAsync`
returns `(IReadOnlyList<Job>, Organization)` without a `ProblemDetails`, so it stays a loader (`NotBodyTests` count unchanged).
**Delete:** every [4] Delete row; the test shim of Task 1; `Caller.Guest`.

**Pinned counts (relative to base):** `Audiences`: 0 rows added or removed, 2 rows move `InlineGate` → `Member`; `Routes.Length` and
`EndpointCount` unchanged; `StoredEnumTests`: the `Guest, 2` row replaced by `org_role_2_is_never_reused`.

**After PR 3:** `git grep -n -i guest -- src web/src` is empty; the PR pastes it. (No reflection guard: the word has a second, legitimate
meaning for the sandbox's gVisor VM, and the role invariant is pinned by `org_role_2_is_never_reused` and `UnknownRoleTests`.)

---

## Merge order (the merge is the owner's)

1. `fix/download-keeps-extension` (ready). Task 3 rebases onto it. It appends `FileExtension` after `WrittenWithoutGuest` in `FileOutput`, passes
   it positionally in `ShareFileTool`, and edits `ChatArtifact` and `FilePartData`: whoever rebases checks the argument order by eye.
2. **PR 1.** `feat/web-search-5` rebases if it lands after (`admin/api.ts`, `keys.ts`).
3. Slice 2 Task 1b and Task 2 (`slice2-2`, uncommitted; `ToolMessages`, `ApprovalHandlers`, `ExecuteToolHandler`, `ToolContracts`, `Workspaces`,
   `ListStore`): before PR 2 only if within a day of ready; otherwise after PR 2, rebased onto fewer lines. Never in parallel with PR 2 on those files.
4. `feat/reach-quick-wins` (`DecideNextHandler.cs`, `ArtifactTests.cs`, `EngagedWorkTests.cs`, `README.md`) and `feat/web-search-5`
   (`NotBodyTests` `EndpointCount` 55 → 56, `CallerMiddlewareTests`, `keys.ts`): before PR 2 or rebased after; the later one restates counts
   from `origin/dev`.
5. **PR 2**, then the guest count recorded (Global Constraints), then deploy.
6. `feat/undo-1` (`Workspaces`, `FileTools`, `CommandRun`, `StoredEnumTests`): either side of PR 2, not between PRs 2 and 3 (both edit
   `Workspaces.cs` twice).
7. **PR 3**, then deploy.

Each PR leaves `dev` green and deployable in this order: PR 1 leaves the rules in place and unreachable; PR 2 removes flags no member's read
depends on; PR 3 removes checks only a guest could fail.

**Branches to abandon:** `feat/slice3-2` (local, `2506d6a`, worktree `porchlight-wt/slice3-2`): abandon (Decided 7). The merged
`feat/slice3-1` and `docs/slice3-guest-history-plan` worktrees (`slice3-1`, `slice3-plan`) can be removed.

## Copy (every changed sentence)

| Where | Text |
|---|---|
| Workspace tools, a speaker not in the org (replaces "Guests can't use the workspace.") | Only people in this organization can use the workspace. |
| `PUT /api/rooms/{roomId}/owner`, refused (`TransferRoom.CannotOwnTitle`) | Only someone in the room can look after it. |
| People page, role help | The Guest line is removed. Admin and Member keep today's lines. |
| Admin Rooms page | The "Guests and earlier files" card and its sentence are removed. Nothing replaces them. |
| README, upgrade note | Guests are gone. An org has admins and members. No rebuild is needed. |
| Removed, nothing replaces them | The list and workspace "written when no guest was in the room" sentences; "N lists here can't be used while a guest is here."; "Guests can't set up, change or resume jobs."; the job pause sentence for an owner who became a guest and its problem line; `NothingRunText` ("The workspace's record couldn't be read, so nothing was run."). |

## Tests to run

- Per task: the classes in its Steps 2 and 4, then the full Web and Core suites before every commit; the web app for Task 2.
- Always through `remote-test.sh` on APPSVR2, in the foreground. One run at a time per worktree.
- Codegen on a scratch copy after Tasks 1, 3 and 4, both exit 0.
- A reviewer re-runs every mutation of Tasks 3 and 4 on the reviewer's own copy (T3), and samples Tasks 1 and 2.
- The guest count before PR 2 deploys (Global Constraints).

## What stays strict in shared rooms

With no guests, every member of a shared room reads it. A shared-room limit stands only if it guards one of two harms to another person:
(1) hostile content steering the agent while others' words are in the chat (the send floor of spec §3.4, egress E1's shared-room floor), and
(2) one person's stored yes spent by another (invariant 5). The In and Out rules apply everywhere and are not shared-room rules. The policy
for the web-access audit belongs in the authority design, not here.

## Where a per-member capability model would go (not built)

Route audiences are decided by the policies in `Web/Auth/OrgAuthorization.cs` and pinned in `EndpointAuthorizationTests.Audiences`; a
capability would be a policy there and an `Audience` kind in that table. Nothing is built, and this plan adds no role check.

## Risks

1. **A missed guest branch that also guarded members.** Mitigated by the "Privacy scoping that stays" table, B1, and the T3 review re-running
   every mutation. The reviewer reads each simplified function whole, not only the diff.
2. **An old payload that does not load** (a converter or a strict setting added later). B2's tests hold the real old shapes, projected
   documents included; their mutation is the strict setting itself.
3. **Merge churn with in-flight work.** Handled by the merge order; Task 3 is mostly deletions.
4. **Test coverage that leaned on the guest as "someone else".** Handled by the per-file lists and the guest grep in each PR.
5. **Pinned counts move with other plans.** Stated relative to the base each task branches from; the later merge restates them.

## Questions for the owner

None open. The stored-guest question was decided by the coordinator under the owner's delegation (Decided 3).

## What was not verified

No code was built or run. Not verified: the exact status and body Wolverine 6.64 gives `{"role":"Guest"}` once the member is gone (Task 4's
test pins only 400, the problem content type and that nothing was written); the projected documents' table names (Task 3 reads them from the
schema); that every positional construction in tests compiles after the argument goes (the compiler finds them); the web client beyond the 10
files that mention guests, `keys.ts` and the five spec files. The counts of uses (`Family.Gus` 84 uses in 24 files; 31 `OrgRole.Guest` in 23
test files) are from `git grep`.

## Deliberately not built

- A per-member capability model (owner: "probably not even that").
- A startup guard for a stored guest (Decided 3).
- A reflection guard on the word "guest" (it would forbid the sandbox's legitimate use of the word).
- A room-scoped invitation for a restricted visitor; if ever wanted, a room-level grant with its own design against the "stays" table.
- A data rewrite, an upcaster, a projection rebuild or a migration of old payloads.
- A replacement for `GuestVisible`: nothing sets it today.

## Follow-up cards (not this plan)

1. **`TransferTarget` and the `roles` parameters of `RoomOwnership.HandOn`/`CanOwn`**: after Task 4 only "is this person in the org" is asked;
   a set of ids replaces a dictionary and a record.
2. **The audience-subset checks on summaries (`ThreadSummaryRecord.Audience`) and cards (`PendingApproval.Audience`)**: study whether
   `ReadPrivate` and source tags already cover what they still protect; if so both checks go.
3. **The joiner half of the pinned audience**: re-read its guest-era tests and comments (`HubTests`, `InterruptedTurnNoticeTests:85`); a member
   who joins mid-turn reads the finished turn anyway.
4. **`Room.JoinedAt` precision**: read only to order hand-on candidates once `GuestJoins` goes; it need not be exact.
5. **The `InlineGate` split for the four job routes by id**: with `ForCaller` gone they are owner-scoped reads like other `Member` rows.
6. **The slice 3 plan file**: superseded by Task 5; a later docs pass can delete it.
7. **Rename fixture "guest" people** (`Family.Gus`, `SkillWorld.Guest`, `SkillTestWorld.Guest`, `RoomArchiveTests.Org.Guest`) to what they are
   now ("a member outside the room"): mechanical, for Pi.

## What is deleted

- **Concepts:** the guest role; "written without a guest", "built with a guest", "audience has a guest", "guest-visible"; guest history by join
  time; the org setting for earlier files. Five flags, one rule, one setting, one role.
- **Code:** 2 routes and their 2 endpoint files, `GuestHistory.cs`, `TurnWitnesses.cs`, 17 stored fields on 15 types and 3 durable-message
  fields, 7 product sentences, about 40 guest tests and 4 whole test files, the admin card and its client functions.
- **Rows in the authority design:** mechanisms 4 to 7 and 31 (37 in code becomes 32).
- **Added:** two `Enum.IsDefined` lines and their tests; old-shape tests. No new role check, document, hosted service, index, message type or
  concept.

## Order, dependencies and models

| # | PR | Task | Model | Depends on | Shares files with |
|---|---|---|---|---|---|
| 1 | 1 | A guest can no longer be added | Opus | none | `TestData.cs` (Task 4) |
| 2 | 1 | The app shows no guest | Pi (Claude reviews) | 1 | `admin/api.ts`, `keys.ts` (`feat/web-search-5`) |
| 5 | 1 | The docs say there are no guests | Sonnet | 1 | slice 4 plan (read by in-flight work); `README.md` (`feat/reach-quick-wins`) |
| 3 | 2 | The flags, guest history and the setting go; old data loads | Opus (T3 review) | PR 1 | slice 2 Tasks 1b and 2; `fix/download-keeps-extension`; `feat/reach-quick-wins`; `feat/web-search-5`; `feat/undo-1`; slice 4 reader tasks |
| 4 | 3 | The role and its checks go; slot 2 reserved; an unknown role is not in the org | Opus (T3 review) | PR 2 | `feat/undo-1` (`StoredEnumTests`, `Workspaces`) |

## What changed in revision 2

- **Must-fix 1:** `StoredRoleCheck` and every copy of it removed (Task 1 is one `Validate` line, the shim and one test); README note shortened.
- **Must-fix 2:** the guest count moved to after PR 1 is live and before PR 2 deploys, recorded in PR 2, and added to the deploy routine.
- **Must-fix 3:** the slice 2 `:329`/`:350` edits moved to Task 3 and made conditional on Task 1b not having merged.
- **Must-fix 4:** `NothingRunText`, `GuardAsync`'s `try/catch` and its doc are deleted with the guest pre-check (Decided 9); the generic
  `WorkspaceLeakTests` row stays with its two non-guest blocks.
- **Must-fix 5:** slice 4 amendments completed (`:6-7`, `:37`, `:150`, `:156`, `:162-163`, `:310`, `:935`), and Task 11's grown scope stated.
- **Must-fix 6:** one theory over the five projected document tables with `jsonb_set`.
- **Coordinator decisions:** no startup guard; two `Enum.IsDefined` lines (Task 4) with `UnknownRoleTests`; `NoGuestTests` deleted;
  `org_role_2_is_never_reused` asserts only that 2 is undefined; fixtures captured from the pre-deletion types (Step 0); "17 fields on 15 types";
  overlaps and merge order added; tests that change meaning named (`JobRunTests:1008`, `EngagedWorkTests` `Guard.GuestWorkspaceWrite`,
  `ExecuteToolTests:833-848`, `AuthCallerTests:36-38`, `ApprovalAuthorityTests:145-151`, `SkillAuthorityTests`, `UndoTests:789-799`,
  `TurnPartTests:268`, and a new not-in-org row for `CheckpointAuthority`); the `JobGate.cs:48` doc and lifecycle `:84` named; the capability
  sketch and the shared-room section cut to the minimum; the reviewer's deletion candidates are follow-up cards; Bobcat line added.
- **Should-fix 4:** a control that goes red under the strict-serializer mutation is reported, not hidden.
