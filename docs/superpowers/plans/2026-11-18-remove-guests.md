# Remove the Guest Role: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer brief and Block 2 into every review prompt.

Revision 1, on `origin/dev` **4e56953**. Docs only: no code was built or run for it. Every path, line and symbol below was read there.

**Goal:** The org role `Guest` is removed, and with it every mechanism that exists only because a person could be in a room with fewer
rights than its members. After this plan an org has two roles, admin and member. Every member of a shared room reads the room, its
history included. Nothing else about who may read what changes: tags, reader lists, per-person scoping, private rooms and private
workspaces, the admin floors and the planned "stays in its chat" refusal all stay, and are named in "Privacy scoping that stays" below.

**Owner decisions this plan applies.**
- 2026-11-17: "My original direction here was 'Multi-user Hermes, but in .NET' - I don't need guests." Guests are removed. A finer
  per-member permission model may come later ("probably not even that"): it is not built or designed here; this plan only says where it
  would go (section "Where a per-member capability model would go").
- 2026-11-17 (clarification): "I'm not taking back the privacy scoping. Tag confidential, whatever. That will be needed for the memory
  provider if nothing else." So this plan deletes only what is guest machinery, and keeps every generic scoping mechanism.
- Standing principle (owner's): **a floor is justified when the harm lands on another person or on a secret; nothing gates what the owner
  can recover from.** Every "stays" verdict below names the person or secret it protects.

**Evidence (read on `origin/dev` 4e56953):**
- **The live install has no guests** (coordinator's owner-side check: one shared room, two people). The product is unreleased, so no
  public install has ever had one.
- **Where a role is set.** Only at creation: `POST /api/people` (`Web/Admin/CreatePerson.cs:31-45`, role from the body) and setup
  (`Web/Setup/Setup.cs:46-51`, always `Admin`). **No route changes an org role** (lifecycle design §10.4; `src/` has no other writer of
  `Person.Role`). "Demotion to guest" exists only as a requirement in the lifecycle design, in `RoomOwnership.HandOn`'s doc
  (`Core/Rooms/RoomOwnership.cs:31`), and in tests that store the role directly.
- **The role is stored as a number.** `OrgRole { Admin, Member, Guest }` (`Core/Orgs/OrgSnapshot.cs:3`) on `Person.Role`
  (`Core/Orgs/Person.cs:9`), pinned 0, 1, 2 by `tests/Meshstead.Core.Tests/StoredEnumTests.cs` (`org_role_numbers_never_change`). Over
  HTTP it is a name (`JsonStringEnumConverter`, `Web/Program.cs:67`, integers allowed); `CreatePersonEndpoint.Validate` refuses a number
  that is not a member of the enum with 400 "Unknown role." (`CreatePerson.cs:21-22`).
- **`GuestVisible` is never set true by a product path** (spec §1.3 F9). The one `true` in `src/` is the synthetic visibility in
  `Core/Skills/SkillReach.cs:114-115`, which exists to let a guest pass the org-scope check.
- **What is merged for guests:** slice 3 Task 1 (`GuestHistory`, `TurnWitnesses`, `OrgSnapshot.GuestJoins`; PR #91), plus the older
  flags (`GuestVisible`, `WrittenWithoutGuest`, `BuiltWithGuest`, `AudienceHasGuest`), the org setting `GuestsSeeEarlierFiles` with its two
  admin routes, and the role refusals. **Not merged:** slice 3 Task 2, one commit `2506d6a` on the local, never-pushed branch
  `feat/slice3-2` (worktree `/home/jeff/source/porchlight-wt/slice3-2`): a guest-only filter in `TurnContextBuilder.Build`.
- **Counts:** `git grep -l -i guest` on base: 62 files in `src/`, 66 in `tests/`, 10 in `web/src/` (plus 5 web spec files), 32 in
  `docs/` and `README.md`. About 5 more `src/` files change without the word (positional record arguments, the new startup check).

**Architecture:** Deletion, in three PRs that each leave `dev` green and deployable. PR 1 stops a guest from being made and shows none,
and amends the docs. PR 2 deletes the guest flags, the guest-history rule and the org setting, with tests proving stored data that still
carries the removed fields loads. PR 3 deletes the role checks and the enum member, reserves its number, and adds the guard that no guest
identifier is left. No new concept, no new document, no data upgrade, no projection rebuild.

**Tech Stack:** .NET 10, WolverineFx 6.64.0 (Wolverine.HTTP), Marten 9.59.0 (System.Text.Json, the default: unknown JSON properties are
ignored on read), xunit.v3 + Shouldly + Alba on real Postgres (Testcontainers); Vue 3 + Vitest.

## Global Constraints

- **Branches.** Each PR gets one worktree from a freshly fetched `origin/dev`, created once the PR before it has merged. Branches
  `feat/remove-guests-1`, `-2`, `-3`; PRs go to `dev`. Never stack branches, never push `dev`/`main`, never merge. Inside PR 1, Tasks 1, 2
  and 5 are separate commits by their own implementers, in that order, on the one branch.
- **Delete only guest machinery.** A line goes when its only purpose is a person with fewer rights than the room's members (a guest, or
  "someone the org does not know, read as a guest"). A line that also protects one member from another, a person from an admin, or a
  secret is simplified, never deleted: it keeps that protection, and its test stays (renamed when its name says "guest"). The section
  "Privacy scoping that stays" is binding: a diff that touches a mechanism listed there as **keep** is a review finding.
- **Nothing widens for a member, an admin or a person the org does not know.** Every deletion widens only for the `Guest` role, which no
  install holds. Where today's code reads "someone the org does not know" as a guest, the protection that remains is named (Binding point
  B3) and keeps a test.
- **Stored data.** Events are never rewritten; documents are not migrated. A removed property is simply not read: old payloads still carry
  it. Stored enum numbers never change: `OrgRole` keeps 0 and 1, and **2 is reserved for ever** (no member, a test pins it).
- **Tests first, with named mutation proofs.** Watch each new test fail for the stated reason first. Break each guarded line; its named
  test goes red while its control stays green; restore it; list each break, its red test and its green control in the PR. **A test that
  cannot fail on the bug it is named for is a finding, not a nit.** PRs 2 and 3 touch persistence and authorization: every server row gets
  a full proof. Web rows (Task 2) get sampled ones.
- **A guest test does not survive by accident.** Every test whose name, data or comment says guest is deleted or rewritten in the task that
  removes what it tests (the per-file lists below). A test that used the fixture's guest only as "someone not in the room" stays, with that
  person made a member in Task 4 (`RoomTestData.FamilyAsync`'s third person, `WireSurfaceTests.OrgAsync`'s guest). The PR shows
  `git grep -n -i guest -- tests` and explains every remaining line (old-shape payloads and the removal guards only).
- **Commands** (foreground only; one run per worktree; check `ps` first). `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh`.
  - Core, one class: `$R <wt> tests/Meshstead.Core.Tests --filter-class "*X*"`. Web, one class: `$R <wt> tests/Meshstead.Web.Tests --filter-class "*X*"`.
    Then the full Web and Core suites before every commit.
  - Web app (Task 2): `cd <wt>/web && pnpm test && pnpm typecheck`.
  - **Codegen** after Tasks 1, 3 and 4 (each changes an endpoint's chain), on a scratch copy so the worktree never holds generated code:
    `S=$(mktemp -d)/cg-<n>; rsync -a --delete --exclude bin --exclude obj --exclude node_modules --exclude .git <wt>/ $S/ && cd $S/src/Meshstead.Web && dotnet run -- codegen write && dotnet run -- codegen test`.
    Both exit 0; paste both exit codes in the PR.
- **Wolverine idiom first.** This plan adds one hosted service and no endpoint or handler; it deletes two endpoints and narrows three
  loaders or validators. One endpoint per file (`LayoutTests`); no `IResult`; no `[Entity]` on a guarded document (`ReadPathTests`). Read
  `marten-event-versioning-and-upcasting` ("A removed property ... Harmless") before Task 3.
- **Product copy.** Neutral words (org, room, person, member, admin, owner, agent), never "household", no first person. Every changed
  sentence is in "Copy"; a task may not invent another.
- **Review.** Every task gets an Opus review with an **Idiom verdict**. Tasks 3 and 4 also get a T3 deep review that re-runs every mutation
  (3 removes stored fields and changes every read path's checks; 4 changes who may call routes and own rooms and jobs). Green CI is not
  review.
- **Hindsight** was not searched for this plan (its tools were not available to the planner). Each implementer calls
  `hindsight_search_knowledge_pages` for "guest", "stored enum" and "old payload" before writing a test, and says what it found.

## Decided in this plan (default; the owner can override)

1. **Three PRs** (above). Docs land in PR 1, because slice 2 Task 1b and slice 4 Tasks 3, 11 and 12 are read by their implementers now and
   name guest machinery that will not exist.
2. **The enum slot is reserved by number, not by name.** `public enum OrgRole { Admin = 0, Member = 1 }`, with a doc line: "2 was a role
   that was removed; it is never reused." No `Guest`-named member stays, so the guard's allowlist is empty.
3. **A stored person whose role is not admin or member stops the app from starting** (Task 1, flagged as Question 1). The log line says how
   many and their ids, never names, and points at the README's upgrade note. It is one check in one place; nothing in the app ever reads such
   a person as anything. Making them members would widen what they read; refusing sign-in alone would leave their jobs running and leave
   them, as an undefined role, member-like in every room's audience.
4. **"Guest" sent to `POST /api/people` is an unknown role name**, answered like any other unknown name. In PR 1, while the enum still has
   the member, `Validate` refuses it with the same 400 "Unknown role." as an unknown number; from PR 3 on, the name no longer parses and
   Wolverine answers its 400 problem for a body it cannot read, exactly as it does today for `"role":"Owner"`. The guard test pins what does
   not change between the two: a 400 problem body and no person written.
5. **No data upgrade and no rewrite.** Old events keep the removed keys; old documents lose them the next time they are saved. Nothing reads
   them.
6. **Rollback is safe.** An older build reading new payloads takes the removed fields as their defaults (`false`), which only ever narrowed
   for a guest; nothing stored has role 2.
7. **`feat/slice3-2` is abandoned**, not rebased: its one commit is the guest audience filter. Its worktree and local branch are removed
   after this plan is approved (the coordinator's act). Nothing in it is generic: the pinned-audience rule it builds on is already on `dev`
   (`TurnContextBuilder.Build`) and stays.
8. **The fixture's guest becomes a member** (Task 4) rather than being renamed: `Family.Gus` keeps its 84 uses as "a person of the org who is
   not in room G", which is all the remaining tests ask of it.

---

## Inventory of guest touchpoints

Verdicts: **Delete** (exists only for guests), **Simplify** (generic code with a guest branch: the branch goes, the rest stays),
**Stays** (generic; may only mention guests in a doc comment, which is reworded). File paths are under `src/` unless stated. The task that
does it is in brackets.

### Stored shapes: events, documents, durable messages (15 files)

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

### Authorization and roles (14 files, plus `CreatePerson.cs`, `Program.cs` and one new file)

| File | What | Verdict |
|---|---|---|
| `Meshstead.Web/Admin/CreatePerson.cs` (no guest word) | `Validate` refuses `Guest` [1]; the explicit line goes when the member goes and `!Enum.IsDefined` (`:21`) refuses 2 [4] | Simplify |
| `Meshstead.Web/StoredRoleCheck.cs` (new), `Program.cs` | Startup refusal of a stored role other than admin or member | New [1] |
| `Meshstead.Web/Admin/CreateSharedRoom.cs` | Guest 403 (`:28`, `:33`, `:44`); route row `POST /api/rooms` becomes `Member` | Delete [4] |
| `Meshstead.Web/Jobs/JobGate.cs` | `ForCaller` (`:22-27`), doc `:13` ; `OwnedAsync` keeps the owner gate | Simplify [4] |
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
| `Meshstead.Core/Orgs/MartenOrgSnapshotSource.cs` | `GuestJoins` and `GuestsSeeEarlierFiles` (`:17`, `:31-35`, `:43-45`) | Simplify [3] |
| `Meshstead.Core/Visibility/VisibilityPolicy.cs` | Org case `role != Guest || v.GuestVisible` (`:40-43`) becomes "the record's org is this org" | Simplify [3] |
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
| `Meshstead.Tools/Sandbox/Workspaces.cs` | `GuestText`, `GuestBlockedAsync` (both), `GuestBlockedBeforeChangeAsync`, `WrittenWithoutGuestAsync`, the taint's guest mark (`:29`, `:46`, `:75`, `:85`, `:100`, `:121-139`, `:258-284`) [3]. The speaker refusal (`:82`) and `ViewerMayReadAsync` (`:241`) keep "not in the org" and lose "or a guest"; `GuestRefusal` (`:35`) becomes the not-in-org sentence [4] | Simplify |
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

Whole files deleted: Core `GuestHistoryTests.cs`; Web `Leak/GuestSnapshotTests.cs`, `GuestTestData.cs` [3]; `Api/AdminRoomSettingsTests.cs` [3].
The guest-named tests, by verdict (every other mention is fixture data, handled by the "does not survive by accident" constraint):

| Delete (the behaviour is gone) | Keep, rewritten with a member or a person the org does not know (generic behaviour) |
|---|---|
| `ListTaintTests`: all six guest tests [3]; `WorkspaceLeakTests`: all five [3]; `FileLeakTests`: both [3]; `ShareFileTests`: all three [3]; `SkillWriteTests`: `the_guest_mark_comes_from_who_is_listening` [3] and the guest half of `a_skills_tags_only_grow_and_it_is_marked_when_written_without_a_guest` (renamed `a_skills_tags_only_grow`) [3]; `SkillReachTests.a_skill_written_without_a_guest_is_not_usable_while_a_guest_listens` [3]; `SummaryLeakTests.a_member_later_made_a_guest_does_not_get_the_members_summary` [3]; `SkillLeakTests.a_guest_listening_is_not_shown_a_skill_saved_without_one_in_the_head` [3]; `SkillPagesTests.a_guest_who_joined_later_is_not_shown_a_notice_of_a_skill_saved_without_one` [3]; `SkillActsTests.a_share_carries_no_mark_of_the_source_that_would_hide_it_from_a_guest` [3]; `ApprovalTests.a_card_made_with_a_guest_present_is_one_the_guest_may_see` [3]; `VisibilityPolicyTests.org_scope_hides_from_guests_unless_marked` [3]; `TurnOutputsTests.an_org_output_that_is_not_guest_visible_is_not_shared_with_a_guest` [3]; `DownloadTests.WriteWithoutGuestAsync` and its rows [3]; `FileToolTests`: both [4]; `WorkspaceToolTests.a_guest_cannot_run_a_command` [4]; `DangerousCommandApprovalTests.a_guest_is_refused_before_anyone_is_asked` [4]; `CheckpointAuthorityTests.a_guest_cannot_even_undo_their_own` [4]; `JobToolTests.a_guest_cannot_own_a_job` [4]; `JobEndpointTests.a_guest_cannot_list_or_touch_jobs` [4]; `RoomOwnershipTests.making_the_owner_a_guest_passes_ownership_on`, `a_guest_who_joined_earlier_is_passed_over_for_a_later_member` [4]; `RoomEndpointDecisionTests.a_guest_cannot_create_a_room` [4]; `WireSurfaceTests`: the `Caller.Guest` rows (`:195`, `:311-325`, `:386-390`) and `PutOwner`'s guest target (`:213`) [4] | `ApprovalTests.a_card_made_with_someone_the_org_does_not_know_counts_them_as_a_guest` → `…_is_not_shown_to_them` (B3) [3]; `ToolContractTests.a_list_stored_before_list_taint_reads_as_untagged_and_written_with_a_guest` → `…reads_as_untagged` (keeps the `Tags` half) [3]; `SkillReachTests.a_note_keeps_the_same_tag_and_guest_rules_as_its_skill` → `…same_tag_rules…` [3]; `HubTests.a_guest_added_while_a_turn_runs_is_not_told_it_failed` → `someone_added_while_a_turn_runs_is_not_told_it_failed` (the pinned audience, which stays) [3]; `RoomOwnershipTests.a_guest_is_never_chosen` → `a_listed_person_the_org_does_not_know_is_never_chosen` [4]; `RoomEndpointDecisionTests.removing_the_owner_hands_on_to_the_longest_standing_member_who_is_not_a_guest` → `…longest_standing_member` [4]; `RoomManageTests.ownership_cannot_be_handed_to_a_guest_or_a_non_member` → `…to_a_non_member` [4]; `RoomTests.a_guest_cannot_create_a_room_and_a_member_cannot_change_one_they_do_not_own` → `a_member_cannot_change_a_room_they_do_not_own` [4]; `SkillSaveCardTests.a_guest_speaker_approves_their_own_card` → `a_speaker_approves_their_own_card` if no member test covers it, else deleted (the implementer says which) [4] |

Tests that use room-settings only as "another org setting" move to `PUT /api/org/tag-rules` (which also stores the `Organization`):
`AdminOrgAuditTests.an_org_setting_saved_from_an_older_read_cannot_undo_the_switch_behind_its_audit_row` (`:210`, `:220`) and
`AdminCallerTests` (`:83-85`) [3]. `FileFetchTestData.SetGuestsSeeEarlierFilesAsync` (`:96`) is deleted [3].

### Docs (32 files mention guests; 14 are amended, 18 are history and stay) [Task 5]

| Amend | What |
|---|---|
| `docs/superpowers/specs/2026-11-18-authority-and-audience-design.md` | A revision-4 note at the top: the owner removed the guest role on 2026-11-17. §0 findings: the guest bullet goes. §1.1: rows 4 to 7 and 31 marked "removed (guest role)", the count restated (32 in code). §1.3 F2: "Withdrawn: the role was removed." §3.2 Guests row and §3.6: replaced by one paragraph, "There is no guest role. Every member of a room reads its history (§3.9)." §3.10 example 2 deleted. §4.1 row 1 and §4.3's guest bullet lose the guest text. §5 row 3, §5.1's two guest rows, §6's guest items, §7 risk 5: marked removed. §8 decisions 3 and 11: "Superseded 2026-11-17: no guest role." Everything about tags, readers, audience, acts-for, outside content, floors and memory is unchanged (see "Privacy scoping that stays") |
| `docs/superpowers/plans/2026-11-18-authority-slice-3-guest-history.md` | A banner under the title: "Superseded 2026-11-17: the guest role was removed (plan `2026-11-18-remove-guests.md`). Task 1 was merged and is deleted by that plan; Tasks 2 to 7 are not built." Nothing else is edited |
| `docs/superpowers/plans/2026-11-18-authority-slice-4-tags.md` | The concrete edits listed in "The slice 4 plan stays in force" |
| `docs/superpowers/plans/2026-11-18-authority-slice-2-approval-gaps.md` | `:329` "beside `WrittenWithoutGuest`" → "beside `Tags`"; `:350` the early return without `!marksNoGuest`; `:360` "(the guest sentence, a sandbox failure)" → "(a sandbox failure)"; `:818-819` the precedent sentence goes |
| `docs/superpowers/specs/2026-11-12-chat-and-room-lifecycle-design.md` | `:77` "any member, not a guest," → "any person of the org"; `:80-81` "Loses their place in the org" means removed from the org; the guest sentence goes; `:193` `making_the_owner_a_guest_passes_ownership_on` deleted; `:248-249` "and on demotion to guest" deleted |
| `docs/superpowers/specs/2026-11-12-shared-files-design.md` | `:72`, `:141`, `:209`, `:213`, `:239`, `:282`, `:289-290`: guest sentences deleted; `:282` "leaves the org or becomes a guest" → "leaves the org" |
| `docs/superpowers/specs/2026-11-09-porchlight-design.md` | `:88` "plus whatever guests it adds" deleted; `:109` roles are `admin` and `member`; `:162` the guest-visible sentence deleted |
| `docs/superpowers/specs/2026-11-15-member-grants-design.md` | `:118`, `:121-123`, `:169`: "non-guest" deleted; "a guest promoted to member" and its test row deleted; "No grant to a guest" deleted |
| `docs/superpowers/specs/2026-11-15-connections-and-secrets-design.md` | `:614` "non-guest member" → "member" |
| `docs/superpowers/specs/2026-11-15-agent-mailbox-design.md` | `:31` "no guest keepers" deleted; `:49` "never a guest" deleted |
| `docs/superpowers/specs/2026-11-16-scheduling-design.md` | `:47` "(a member or admin, never a guest)" → "(a person of the org)" |
| `docs/superpowers/specs/2026-11-16-approval-modes-design.md` | `:32` "and refuses a guest" deleted |
| `docs/superpowers/plans/2026-11-18-undo-m1.md` | `:887` "look again with the guest-history slice" deleted |
| `README.md` | `:337` "and especially a guest" deleted; an upgrade note for this version (see Copy) |

**Left as history (18):** executed plans (`2026-11-09-porchlight-m1a-foundation`, `2026-11-10-m1b-agent-loop`, `2026-11-11-m1c-1-sandbox-and-workspaces`,
`2026-11-12-skills`, `2026-11-12-rich-output-files`, `2026-11-12-chat-and-room-lifecycle`, `2026-11-13-wolverine-idiom-cleanup`,
`2026-11-14-engaged-agents-simplified`, `2026-11-14-engaged-agents-can-work`, `2026-11-17-scheduling-s1` and its review-1,
`2026-11-18-authority-slice-1-admin-views`); review records (`2026-11-16-scheduling-design-review-1`, `2026-11-16-approval-modes-design-review-1`);
`docs/research/2026-11-16-industry-agent-security-practices.md`; `2026-11-12-rich-agent-output-design.md` (a record shape as built then);
`2026-11-10-hermes-parity-roadmap-design.md` ("a child, a guest" is the guardian item, not the role); `2026-11-18-dev-workspaces-probe-results-h1-h3.md`
("guest" is the gVisor VM). **`2026-11-18-egress-e1.md` has no guest sentence** and needs no edit: its shared-room floor is keyed on the room's
kind and protects other members' words (section "What stays strict").

---

## Privacy scoping that stays (and why it is not guest machinery)

Every mechanism below protects one member from another, a person from an admin, or a secret. None is deleted. Three are generic but carry a
guest branch today; only the branch goes. Verdicts: **guest-only (delete)**, **generic (keep)**, **generic, guest-flavoured (simplify)**.

| Mechanism | Where | Protects | Verdict |
|---|---|---|---|
| **Tags and org tag rules**: `Visibility.Tags`, `TagRule`/`TagRuleDoc`, `VisibilityPolicy.CanSee` step 2; the categories (`health`, `finance`, employer and the like) | `Abstractions/Visibility.cs`, `Core/Orgs/Organization.cs:28-35`, `VisibilityPolicy.cs:16-25` | A person's sensitive things from people not on the tag's list | Generic (keep) |
| **Tags flow from what was read to what is written** (source tags; the skills index's tags in the read set, slice 4 Task 1, merged as `ed0cd51`) | `DecideNextHandler.cs`, `TurnOutputs.For`, `ExecuteToolHandler.cs` | Same, for anything derived | Generic (keep) |
| **"Stays in its chat"** (slice 4, planned: the carry-out refusal, the chip, the reclassify card) | slice 4 Tasks 2 to 15 | The author of a tagged item, against it being carried out of its chat | Generic (keep; slice 4 stays in force) |
| **Reader lists and shares** (`SharedWith`), **person scope** | `VisibilityPolicy.cs:27-32` | One member's things from another | Generic (keep) |
| **Room scope: members now** (`RoomMembers`) and **leaving ends reading at once** | `VisibilityPolicy.cs:34-38`, `MartenOrgSnapshotSource` | A room's content from people outside it | Generic (keep) |
| **A viewer the org does not know sees nothing** | `VisibilityPolicy.cs:13-14` | Everyone, from a person removed or unknown | Generic (keep; it is what replaces "unknown counts as a guest", B3) |
| **Org scope** | `VisibilityPolicy.cs:40-43` | Another org's records | Generic, guest-flavoured: the `role != Guest \|\| GuestVisible` half goes, the org match stays [3] |
| **The whole-audience In rule** (`UsableFor`), the reader's one path per document, step withholding | `VisibilityPolicy.cs:53-55`, `MartenConversationReader`, `StepWithholding`, `ReadPathTests` | What one listener may not read, from a turn others hear | Generic (keep) |
| **The Out rule**: `ReadPrivate`, a reply narrowed to its readers | `TurnOutputs.cs:16-35` | A private read from being written to the room | Generic (keep) |
| **Private rooms and private workspaces** (`p-` and `r-` keys; a one-person audience's own workspace) | `Workspaces.cs:50-70`, `PrivateRoom.cs`, `TurnContextBuilder.cs` (a job's turn in its owner's private room) | A person's private chat and files from everyone else | Generic (keep) |
| **The pinned audience** (leavers drop; joiners are not added to a running turn) | `TurnContextBuilder.Build`, `TurnLoader.cs:70` | What was said to some, from someone who arrives mid-turn | Generic (keep) |
| **Summaries usable only by their audience and tags** | `MartenConversationReader.UsableSummaryAsync` | Same, for summaries | Generic, guest-flavoured: `guestPresent` goes; "everyone was in its audience" and the tag check stay [3] |
| **Cards visible only to their audience, room and tags** | `ApprovalAuthority.CanSeeCard` | What a card quotes | Generic, guest-flavoured: the last line goes; the rest stays [3] |
| **Skill reach**: room or agent, tags, org, a stranger uses nothing | `SkillReach.cs:45-127` | A room's or a person's skill from others | Generic, guest-flavoured: the guest rule and `GuestVisible: true` go [3] |
| **Files: visible by their own readers** (`ChatArtifactStore`, the hub's part send) | `ChatArtifactStore.cs:61-86`, `HubTurnNotifier.cs:67-81` | A file shared with some, from the rest | Generic, guest-flavoured: `WrittenWithoutGuest` and the org setting go [3] |
| **Admins operate without reading** (floor 8; slice 1, merged) | `Web/Admin/*`, `AdminAnswerTests`, `RoomAccess.cs:31-59` | Members' content from an admin | Generic (keep) |
| **A stored yes is its owner's only** (invariant 5; `StoredYes`, slice 2 Task 2 in flight) | `ApprovalHandlers.cs:398-408` | One person's standing approval from being spent by another | Generic (keep) |
| **Outside content and the shared-room send floor** (chat mark, slice 2b; egress E1's shared-room floor) | `ConversationThread.ReadOutsideAt`, slice 2 Task 2, egress E1 Tasks 3, 13 | Other members' words, from a hostile page steering the agent | Generic (keep) |
| **Secrets**: never in a prompt, a log, a query or an address | `DecideNextHandler.cs` scrub, `WebFetchTool.cs` | Secrets | Generic (keep) |
| `GuestVisible`, `WrittenWithoutGuest`, `BuiltWithGuest`, `AudienceHasGuest`, `GuestHistory`, `GuestJoins`, `GuestsSeeEarlierFiles`, the guest role refusals | inventory above | A listener with fewer rights than the room's members | **Guest-only (delete)** |

**The memory provider's contract is untouched.** The memory adapter (owner's note: "the host enforces scope and privacy ... a private chat's
content stays out of other conversations") will rest on exactly the generic rows: retaining is a write that takes the turn's label (the Out
rule and tags), recalling is a read filtered by the whole audience (the In rule), forgetting is narrowing (spec §3.8). None of them reads a
role. This plan deletes nothing a memory read or write would call.

**Slice 4's message rule, member-only.** The slice 4 plan defines `MessageAccess.MayRead(PersonId viewer, MessageRecord m,
IReadOnlyList<string> tags, OrgSnapshot org, TurnWitness? writtenBy = null)` as `VisibilityPolicy.CanSee` on the message's scope, shares and
current tags, "and, from slice 3 on, `GuestHistory.MayRead`". Without guests it is: **`MayRead(PersonId viewer, MessageRecord m,
IReadOnlyList<string> tags, OrgSnapshot org) => VisibilityPolicy.CanSee(viewer, RecordVisibility.From(m.Scope, tags, m.SharedWith), org)`**,
with `tags` the message's current tags from the chat's snapshot (`ConversationThread.Tagged`), and `MayAllRead(audience, …) =>
audience.Count > 0 && audience.All(p => MayRead(p, …))`. No time, no witness, no role. It is still the one rule the reader, the hub, the
chat-level refusal, the turn's audience and the chat titles call.

## The slice 4 plan stays in force

Tags are the classification and slice 4 builds them. Its edits (Task 5 of this plan makes them; line numbers on base 4e56953):

| Where in slice 4 | Edit |
|---|---|
| `:23-25` (Evidence, sources) | Drop "the slice 3 plan (`GuestHistory`, `TurnWitnesses`, `ThreadTitles`, the guest-read guard of its Task 7)"; add "the remove-guests plan (no guest role)". |
| `:44` (Evidence) | "slice 3 Task 3 makes `ReadAsync` load it when a guest is in the audience" → "`ReadAsync` does not load it today; Task 3 adds that load". |
| `:66` (Architecture) | Drop "(and, once slice 3 lands, its `GuestHistory` rule)". |
| `:131` (sub-slice 4f row) | Dependency "slice 3 (for `GuestHistory` inside `MessageAccess`, and its Task 7 table shape)" → "none beyond Task 9". |
| `:175-178` (binding point "one rule") | The member-only `MessageAccess` above: drop the `TurnWitness? writtenBy` parameter and the two sentences about `GuestHistory` and slice 3 Task 3. |
| `:258`, `:268` (Task 2) | "any person of the org, guests included" → "any person of the org"; drop "a guest gets the same". |
| `:317` (Task 3, the reader) | "(slice 3 Task 3 does the same for a guest; whichever lands second makes it one load)" → deleted. |
| `:690-725` (Task 11) | "After Task 10 and after slice 3 has merged" → "After Task 10". Files: `ThreadTitles.cs` is **created** by Task 11 (was "slice 3's"), holding only the title rule of Task 11; drop "(check that `GuestHistory` is inside, or put it there)". Rules: "(as slice 3 Task 2 does for guests)" deleted; the "One rule" bullet ends at "all call `MessageAccess`". Tests: delete `a_guest_who_may_not_read_a_message_by_time_gets_no_tags_changed_event_for_it`; filters drop `*GuestMessage*`, `*GuestRoomRead*`; keep `*TurnAudience*` only if that class exists by then; the mutation "call `VisibilityPolicy` directly in the hub → the guest row red" is replaced by "→ `…speaks_to_its_author_alone` red" (the hub's `messagePosted` row). |
| `:734-745` (Task 12) | "The shape of slice 3 Task 7's guard (`Architecture/GuestReadTests.cs`)" → "Its shape is its own:" followed by the existing **Interfaces** paragraph, which already states it in full (the classified rows, the notifiers found by reflection, the names looked up in `Meshstead.Web.Tests`, vacuity both ways); "as slice 3's guard finds them" deleted. |

**Unaffected:** Tasks 1 (merged), 4, 5, 6, 7, 8, 9, 10, 13, 14 and 15. They name no guest machinery. The revision note at `:1055` is history
and stays.

---

## Binding points

- **B1. All tasks: no member, admin or unknown person gains a read.** For every simplified mechanism, the PR states which branch went and
  shows the generic test that still guards the rest (the "Privacy scoping that stays" table names it).
- **B2. Tasks 3, 4: old payloads load.** Every event, document and durable message that loses a field has a test that writes it **with**
  the field (set to `true`, the value that mattered) and reads it back, and the test asserts the stored JSON really holds the key.
- **B3. Tasks 3, 4: a person the org does not know.** Today five places read such a person as a guest (`ToolSends.AudienceHasGuest`,
  `CompactThreadHandler.cs:143`, `MartenConversationReader.cs:129`, `GuestHistory.Since`, `Workspaces.cs:82`). After this plan the
  protection is the one generic rule: `VisibilityPolicy.CanSee` answers false for a viewer not in the org (`:13-14`), so `UsableFor` is false
  for any audience holding one, `CanSeeCard` refuses them (`ApprovalAuthority.cs:25`), a summary is unusable for them, and the workspace
  speaker refusal keeps "not in the org". Such a person also cannot hold a hub connection or call a route: the fallback policy needs a
  `Person` in the org (`Web/Auth/OrgAuthorization.cs:20-28`). Each of these keeps or gains one test (Tasks 3 and 4 name them).
- **B4. Task 4: the reserved number.** `OrgRole` has exactly `Admin = 0` and `Member = 1`; 2 is never reused; a new role takes 3 or more.

---

## PR 1: no guest can be made; none is shown; the docs say so

### Task 1 [Opus]: A guest can no longer be added, and a stored one stops the start

**Files:**
- Modify: `src/Meshstead.Web/Admin/CreatePerson.cs` (`Validate`, `:17-24`).
- Create: `src/Meshstead.Web/StoredRoleCheck.cs` (beside `SandboxSettingsCheck.cs`): `public sealed class StoredRoleCheck(IDocumentStore store) : IHostedService`.
- Modify: `src/Meshstead.Web/Program.cs` (register it beside `RoomUpgradeStartup`, `:404-406`, after Marten's startup work).
- Modify: `tests/Meshstead.Web.Tests/TestData.cs` (`AddPersonAsync`, `:27`): a guest is now stored directly (test data only, until Task 4
  deletes the member). Doc: "A guest can no longer be added through the API (remove-guests Task 1); tests that still exercise guest rules
  store one directly until Task 4 removes them."
- Test: Web `Api/PeopleTests.cs`; new Web `Api/StoredRoleCheckTests.cs`; `README.md` upgrade note.

**Behaviour:**
- `Validate`: after the existing checks, `cmd.Role == OrgRole.Guest` returns the same problem as an unknown number: 400 "Unknown role."
  (one `ProblemDetails`, as `:22`). Nothing else changes. Setup still makes an admin.
- `StoredRoleCheck.StartAsync` runs one query, `Query<Person>().Where(p => p.Role != OrgRole.Admin && p.Role != OrgRole.Member)`, ids only.
  None: it returns. Any: it throws `InvalidOperationException` with the Copy sentence (count and ids, never a display name), which stops the
  host, as `SandboxSettingsCheck` does. Written as "not admin and not member" from the start, so Task 4 does not touch it. A static
  `FindAsync(IQuerySession, CancellationToken) → IReadOnlyList<Guid>` holds the query, for the test. Commands that build the host without
  starting it (codegen) are not blocked.

- [ ] **Step 1: Failing tests.**
  - `PeopleTests.a_guest_can_no_longer_be_added` (theory: `"Guest"`, `"guest"`, `2`): 400, `application/problem+json`, and the org's person
    count is unchanged. Control: `"Member"` → 201 (existing rows).
  - `StoredRoleCheckTests.a_stored_person_with_a_role_this_version_does_not_have_is_found` (theory: stored role 2, stored role 3; the role
    written by SQL into `mt_doc_person`'s JSON, as `ChatDeleteTests:727-751` writes an old shape): `FindAsync` returns that id;
    `StartAsync` throws; the message holds the count and the id and **not** the display name. Control: an org of an admin and a member →
    empty, and `StartAsync` returns.
- [ ] **Step 2: Run** `*People*`, `*StoredRoleCheck*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*Authority*`, the full Web and Core suites → PASS. Codegen → both exit 0.
  **Mutation proofs:** drop the `Guest` line in `Validate` → `…can_no_longer_be_added` red on `"Guest"` and `"guest"` (201); query
  `p.Role == OrgRole.Guest` instead of "not admin and not member" → the stored-3 row red; put the display name in the message → the privacy
  assert red; return instead of throw → the `StartAsync` assert red.
- [ ] **Step 5: Commit** `feat(people): a guest can no longer be added, and a stored role this version lacks stops the start`

**Shapes:** wolverine-handlers-railway-programming (`Validate` returns `ProblemDetails`); the hosted check follows `SandboxSettingsCheck`.
**Delete:** nothing yet.

### Task 2 [Pi]: The app shows no guest

**Files:** the web rows of the inventory, and their five spec files. Pi implements; Claude reviews the diff and re-runs `pnpm test && pnpm typecheck`.

**Behaviour:** `Role` and `PersonSummary.role` are `'Admin' | 'Member'`; the people page offers Member and Admin with today's two help
lines; the Jobs link has no role filter (`notForGuests` gone); "New shared room" shows for anyone signed in; hand-on candidates are the
room's people other than the caller and the owner; the admin Rooms page has no "Guests and earlier files" card and calls no room-settings
route; `keys.rooms.settings` is gone. The `RoomMenu.spec.ts` mock refusal (`:209`, `:220`) uses the new `CannotOwnTitle` sentence (Copy).
`typecheck` is the web guard: a comparison with `'Guest'` no longer compiles.

- [ ] **Step 1: Failing tests:** `PeoplePage.spec.ts` `the_role_choices_are_member_and_admin` (exactly two options); `RoomMenu.spec.ts`
  `anyone_signed_in_can_start_a_shared_room` (replaces `:736`); `RoomsAdminPage.spec.ts` `the_page_asks_for_no_room_settings` (no request to
  `/api/admin/room-settings`; replaces `:169`); delete `settingsNav.spec.ts:116`.
- [ ] **Step 2-4:** FAIL, implement, PASS. **Sampled mutation:** put the `Guest` option back → `…member_and_admin` red.
- [ ] **Step 5: Commit** `feat(web): no guest role in the app`

### Task 5 [Sonnet]: The docs say there are no guests

**Files:** the 14 "Amend" rows of the Docs inventory, and the slice 4 table above, exactly as written there. No other doc.
- [ ] Make the edits. `git grep -n -i guest -- docs README.md` afterwards lists only the 18 history files, the superseded slice 3 plan, this
  plan, and the "removed (guest role)" markers in the authority design; paste it in the PR.
- [ ] **Commit** `docs: no guest role (authority design, slice 2, 3 and 4 plans, lifecycle and other specs, README)`

**PR 1 leaves `dev`:** the enum and all guest rules still in code, unreachable: no route or screen makes a guest, and a stored one stops the start.

---

## PR 2: the guest flags, the guest-history rule and the org setting go

### Task 3 [Opus]: Delete the guest flags and rules; old stored data still loads

Starts after PR 1 merges. Also after **slice 2 Task 1b and Task 2** and **`fix/download-keeps-extension`** merge, if they are ready first:
they rewrite the same lines (`ExecuteTool`, `Workspaces.AddTaintAsync`'s early return, `ListStore.Mark`, `ApprovalHandlers`' approval send
and `builtWithGuest` line; `FileOutput`, `ChatArtifact`, `ShareFileTool`, `ToolOutputChecks`). Whichever lands second rebases (shared files).

**Files:** every row marked [3] in the inventory (src and tests), plus `src/Meshstead.Web/Chat/PostMessage.cs` and
`src/Meshstead.Tools/Skills/SkillResults.cs` (positional arguments). The roughly 25 test files that construct `MessagePosted`,
`ToolCallCompleted`, `TurnPartAdded`, `ThreadCompacted`, `ToolExecuted`, `PartOutput`, `FileOutput`, `ExecuteTool` or `ApprovalRequested`
positionally lose the argument (mechanical). New tests: Web `Api/RemovedGuestFieldsTests.cs`; Core `ToolContractTests.cs` rows;
`tests/Meshstead.Web.Tests/TestData/turn_part_added_with_guest_fields.json`.

**Behaviour:** the inventory's [3] rows, exactly. In particular:
- `VisibilityPolicy` org case: `Guid.TryParse(v.Scope.Id, out var orgId) && new OrgId(orgId) == c.Id`; the first line keeps
  `TryGetValue`-or-false (a viewer not in the org sees nothing) as `ContainsKey`.
- `Visibility(Scope, Tags, SharedWith)`; `Visibility.Of` keeps "no tags, no shares".
- `ApprovalAuthority.CanSeeCard`: the four checks above the last line stay; it returns true after them.
- `UsableSummaryAsync`: room, "everyone in the audience was in its audience", and `UsableFor` on its source tags stay.
- `SkillReach`'s use rule: the visibility is `Scope.Org(org.Id)` with the skill's tags; `GuestVisible: true` and the guest line go.
- `ListStore.Mark` records tags only; `ListChangeKind.GuestBlocked` goes (not stored).
- `Workspaces.AddTaintAsync` writes tags only (its early return is `added.Count == 0`, plus slice 2's outside mark if merged first).
- `OrgSnapshot` loses `GuestsSeeEarlierFiles` and `GuestJoins`; `MartenOrgSnapshotSource` builds neither.
- The two room-settings routes and `RoomSettings` are deleted.
- `TurnPartAdded`'s versioning note: "The envelope changes only by adding nullable properties with defaults, or by removing a property
  nothing reads (old payloads still carry it; the serializer ignores it)."

- [ ] **Step 1: Failing tests (old shapes, B2).** `RemovedGuestFieldsTests`, each with a control written without the key:
  - **Events, as raw rows** (the recipe of `TurnPartTests.a_stored_turn_part_added_payload_from_0_2_still_reads`, `:223-275`: a raw insert
    into `mt_events`, then `ThreadEventsAsync`, then a projection rebuild where the projection is not inline):
    `a_message_posted_with_the_guest_flag_still_reads_and_projects` (`"GuestVisible": true`; the `MessageRecord` a member reads equals the
    control's); `a_tool_result_with_the_guest_flag_still_reads_and_projects` (`ToolCallCompleted`, into `TurnStepRecord`);
    `an_approval_with_the_guest_mark_still_reads_and_is_seen_by_its_audience` (`ApprovalRequested` with `"BuiltWithGuest": true`; the card in
    `ConversationThread` is seen by a member of its audience and not by a member outside it);
    `a_summary_with_the_guest_mark_still_reads_and_is_used_by_its_audience` (`ThreadCompacted`, into `ThreadSummaryRecord`; used for its
    audience, not for a wider one); `a_file_part_with_the_guest_fields_still_reads_and_projects` (`TurnPartAdded` from the new JSON file with
    `"GuestVisible": true, "WrittenWithoutGuest": true`; `ChatArtifact` fetched by a member it is visible to, refused (404) to a member it is not).
  - **Documents, the old shape by SQL** (the recipe of `ChatDeleteTests:727-751`, asserting the stored JSON holds the key):
    `an_org_stored_with_the_earlier_files_setting_still_loads_and_saves` (`Organization`; a later `PUT /api/org/tag-rules` succeeds);
    `a_list_stored_with_the_guest_mark_is_read_by_a_member` (`SharedList`, `list_read`); `a_workspace_record_with_the_guest_mark_is_read_by_a_member`
    (`WorkspaceTaint`, `read_file`); `a_skill_stored_with_the_guest_mark_is_in_the_rooms_index` (`Skill`); `a_kept_result_stored_with_the_guest_flag_loads`
    (`Tools/Artifact`, `artifact_read` for its readers).
  - **Durable messages** (Core `ToolContractTests`, a `WrittenWith(json, (name, value))` helper beside `WrittenBefore`, `:116-139`, reading
    through `new WolverineOptions().DefaultSerializer` as `:280-304` does): `an_execute_tool_queued_with_the_guest_field_still_reads`,
    `a_tool_executed_queued_with_the_guest_flag_still_reads` (and its `PartOutput` with `WrittenWithoutGuest`). The existing
    `an_execute_tool_written_before_source_tags_reads_as_none` loses its `AudienceHasGuest` lines and keeps the rest.
  - **Generic rows that stay (B1, B3):** `ApprovalTests.a_card_made_with_someone_the_org_does_not_know_is_not_shown_to_them` (the stranger is in
    the card's audience; `CanSeeCard` is false for them, true for a member of it); `VisibilityPolicyTests.unknown_person_sees_nothing` (exists,
    unchanged); `VisibilityPolicyTests.an_org_record_is_seen_by_every_person_of_its_org_and_no_one_else` (new: a member and an admin true,
    another org's person false); `SummaryLeakTests` `a_summary_is_not_used_for_an_audience_wider_than_its_own` (exists or added: a member who
    joined after the summary does not get it).
- [ ] **Step 2: Run** `*RemovedGuestFields*`, `*ToolContract*`, `*Approval*`, `*VisibilityPolicy*` → the new rows FAIL to compile or fail
  for the stated reason (a field still read). **Step 3: Implement** (deletions first, then the simplifications).
- [ ] **Step 4: Run** the same, `*Leak*`, `*Authority*`, `*Skill*`, `*List*`, `*Workspace*`, `*File*`, `*Download*`, `*Hub*`, `*TurnPart*`,
  `*Compaction*`, `*WireSurface*`, `*EndpointAuthorization*`, `*CallerMiddleware*`, `*NotBody*`, `*AdminAnswer*`, `*ReadPath*`, the full Web
  and Core suites → PASS. Codegen → both exit 0.
  **Mutation proofs:** set Marten's serializer to `UnmappedMemberHandling.Disallow` (scratch edit in the store options) → every old-shape event
  and document row red, controls green; the same on the Wolverine serializer's options → the durable-message rows red; drop `CanSeeCard`'s
  in-org line → `…does_not_know_is_not_shown_to_them` red; drop the org match in `VisibilityPolicy` → `an_org_record_is_seen…` red (another
  org's person); drop the audience-subset check in `UsableSummaryAsync` → `…wider_than_its_own` red; in `RemovedGuestFieldsTests`' file row, make
  `ChatArtifactStore` show every file of the room → the "refused to a member it is not visible to" assert red.
- [ ] **Step 5: Commit** `refactor(guests): the guest flags, the guest-history rule and the earlier-files setting are gone; old stored data still loads`

**Shapes:** marten-event-versioning-and-upcasting ("A removed property: old payloads carry a field nothing reads. Harmless"): no upcaster, no
`MapEventTypeWithSchemaVersion`, no rebuild.
**Delete:** every [3] Delete row; `GuestHistory.cs`, `TurnWitnesses.cs`, `AdminRoomSettings.cs`, `PutRoomSettings.cs`, `GuestHistoryTests.cs`,
`GuestSnapshotTests.cs`, `GuestTestData.cs`, `AdminRoomSettingsTests.cs`, `FileFetchTestData.SetGuestsSeeEarlierFilesAsync`.

**Pinned counts (relative to the base this task branches from):** `WireSurfaceTests` `Routes.Length` (`:135`, 88 on 4e56953) **−2**;
`EndpointAuthorizationTests.Audiences` **−2 rows** (`:67`, `:78`); `CallerMiddlewareTests` list **−2** (`:284`, `:296`; the comment at `:302`
names `PutJobsPaused` instead); `NotBodyTests.EndpointCount` (`:109`, 55 on 4e56953) **−1** (`PutRoomSettingsEndpoint.LoadAsync`), and its
history sentence gains "the room settings' save going makes 54" with the number restated. `AdminAnswerTests` has no count (it reads the
audience table) and no row for `RoomSettings`.

---

## PR 3: the role checks go, the number is reserved, and a guard keeps it so

### Task 4 [Opus]: Delete the guest role and every check of it

Starts after PR 2 merges. `feat/undo-1` also edits `StoredEnumTests.cs`, `Workspaces.cs`, `FileTools.cs` and `CommandRun.cs`: whichever lands
second rebases.

**Files:** every row marked [4] in the inventory; `src/Meshstead.Core/Orgs/OrgSnapshot.cs` (`OrgRole`); `tests/Meshstead.Core.Tests/StoredEnumTests.cs`;
`tests/Meshstead.Web.Tests/TestData.cs` (the guest shim goes); `tests/Meshstead.Web.Tests/RoomTestData.cs` (`FamilyAsync`'s third person is a
member, `:54`); `tests/Meshstead.Web.Tests/Api/WireSurfaceTests.cs` (`OrgAsync`'s guest is a member, `Caller.Guest` and its rows go);
`tests/Meshstead.Web.Tests/Architecture/EndpointAuthorizationTests.cs`; new `tests/Meshstead.Web.Tests/Architecture/NoGuestTests.cs`.

**Behaviour:**
- `public enum OrgRole { Admin = 0, Member = 1 }` with the reserved-slot doc line (Decided 2). `CreatePersonEndpoint.Validate` loses the
  Task 1 line: `!Enum.IsDefined` refuses 2, and the name `"Guest"` no longer parses (Decided 4).
- `POST /api/rooms`: any person of the org (fallback policy); its row in `Audiences` becomes `Member` with the comment "CreateSharedRoomEndpoint:
  any person of the org; the people and agents named must be the caller's org's". `GET /api/jobs` becomes `Member` ("the caller's own jobs").
  The four job routes by id stay `InlineGate` (the owner gate). The `Audience` docs (`:11`, `:31`, `:35`) drop "guests included" and "anyone but
  a guest".
- `JobRuns.WhyPause` loses its guest line; a stored job paused with the old guest sentence keeps that text (it is stored data, shown as is).
- `Workspaces`: a speaker not in the org is refused with the new Copy sentence; `ViewerMayReadAsync` keeps "not in the org: false".
- `RoomOwnership`: `IsOwnerGrade` is `roles.ContainsKey(new PersonId(person))`; `HandOn`'s doc drops "or with the person still listed when
  they became a guest".
- `TransferRoom.CannotOwnTitle`: the Copy sentence.
- **`NoGuestTests`** (one rule, `ArchitectureModel.Assemblies`): no type, nested type, member (field, property, method, event, enum member),
  parameter, `const`/`static readonly string` value or attribute string argument in the production assemblies contains "guest", ignoring
  case. **Allowlist: empty** (Decided 2; old-shape compatibility needs no identifier). Vacuity: the same scanner, run on a fixture type in the
  test assembly (`NoGuestTests.Probe`, with a member `GuestProbe` and a const `"a guest"`), finds both; and it visits more than 1,000 members
  of the production assemblies.

- [ ] **Step 1: Failing tests.**
  - `StoredEnumTests.org_role_numbers_never_change`: rows `Admin, 0` and `Member, 1` only; new `org_role_2_is_never_reused`:
    `Enum.GetValues<OrgRole>()` as numbers is exactly `[0, 1]` today, and never contains 2.
  - `NoGuestTests.no_guest_is_named_in_the_product` (red until the last reference goes) and `the_scanner_finds_a_guest_where_there_is_one` (the probe).
  - `PeopleTests.a_guest_can_no_longer_be_added` (from Task 1) stays as it is: the same three rows, the same asserts.
  - Rewritten generic rows (the Tests inventory's right column marked [4]); `RoomOwnershipTests.a_listed_person_the_org_does_not_know_is_never_chosen`
    (only such a person and the leaving owner listed → the fallback admin).
  - `RoomEndpointDecisionTests.a_member_creates_a_shared_room_and_owns_it` (exists as the old control) and `JobEndpointTests` `a_member_lists_their_own_jobs_and_no_one_elses`
    (exists or added) are the controls for the two routes that become `Member`.
- [ ] **Step 2: Run** `*StoredEnum*`, `*NoGuest*`, `*People*`, `*RoomOwnership*`, `*RoomEndpointDecision*`, `*JobEndpoint*` → FAIL.
  **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*EndpointAuthorization*`, `*WireSurface*`, `*CallerMiddleware*`, `*NotBody*`, `*Job*`, `*Workspace*`,
  `*Checkpoint*`, `*Undo*`, `*Room*`, `*Leak*`, `*Authority*`, `*StoredRoleCheck*`, the full Web and Core suites → PASS. Codegen → both exit 0.
  **Mutation proofs:** add `Owner = 2` to `OrgRole` → `org_role_2_is_never_reused` red; add a property `GuestNote` anywhere in `src` →
  `no_guest_is_named_in_the_product` red, and the probe test stays green; drop `!Enum.IsDefined` in `Validate` → `…can_no_longer_be_added`
  red on the `2` row; let `IsOwnerGrade` accept anyone listed → `…does_not_know_is_never_chosen` red; let the workspace speaker refusal pass a
  person not in the org → the existing not-in-org row red (`WorkspaceToolTests`; added if missing); let `JobStore.OwnedAsync` return another
  member's job → the existing 404 rows red (the owner gate that stays).
- [ ] **Step 5: Commit** `refactor(roles): the guest role is gone; role 2 is reserved; nothing in the product names a guest`

**Shapes:** the gates stay where they are (A-frame `LoadAsync`/`Validate`, skill wolverine-handlers-a-frame-architecture); `ListJobs.LoadAsync`
returns `(IReadOnlyList<Job>, Organization)` without a `ProblemDetails`, so it stays a loader (`NotBodyTests` count unchanged).
**Delete:** every [4] Delete row; the test shim of Task 1; `Caller.Guest`.

**Pinned counts (relative to base):** `Audiences`: 0 rows added or removed, 2 rows move `InlineGate` → `Member`; `Routes.Length` and
`EndpointCount` unchanged; `StoredEnumTests`: the `Guest, 2` row replaced by `org_role_2_is_never_reused`.

**After PR 3:** `git grep -n -i guest -- src web/src` is empty; the PR pastes it.

---

## Shared files (merge in the order given)

- `src/Meshstead.Messages/ToolMessages.cs`, `src/Meshstead.Agent/Turns/ApprovalHandlers.cs`, `src/Meshstead.Tools/ExecuteToolHandler.cs`,
  `src/Meshstead.Abstractions/Tools/ToolContracts.cs`: Task 3; slice 2 Task 2 (in flight, uncommitted in worktree `slice2-2`) and Task 1b.
- `src/Meshstead.Tools/Sandbox/Workspaces.cs`, `Lists/ListStore.cs`, `Lists/SharedList.cs`, `Sandbox/WorkspaceTaint.cs`: Task 3 (and the speaker
  line, Task 4); slice 2 Task 1b; `feat/undo-1` (`Workspaces.cs`, `FileTools.cs`, `CommandRun.cs`).
- `src/Meshstead.Core/Artifacts/ChatArtifact.cs`, `Tools/Sandbox/ShareFileTool.cs`, `Tools/Outputs/ToolOutputChecks.cs`, `ToolContracts.cs`
  (`FileOutput`): Task 3; `fix/download-keeps-extension` (2 commits, ready).
- `src/Meshstead.Core/Rooms/TurnStepEvents.cs`, `ConversationThread.cs`: Task 3; slice 2 (appends fields to other records; text rebase only).
- `src/Meshstead.Core/Rooms/MartenConversationReader.cs`: Task 3; slice 4 Tasks 3, 9 (the reader). Slice 4 rebases onto the simpler reader.
- Route tables (`WireSurfaceTests`, `EndpointAuthorizationTests`, `CallerMiddlewareTests`, `NotBodyTests`): Tasks 3 and 4; any plan that adds a
  route. Counts are restated from `origin/dev` by whichever merges later.
- `web/src/features/admin/api.ts`: Task 2; `feat/web-search-5`.
- `tests/Meshstead.Core.Tests/StoredEnumTests.cs`: Task 4; `feat/undo-1`.

## Copy (every changed sentence)

| Where | Text |
|---|---|
| Workspace tools, a speaker not in the org (replaces "Guests can't use the workspace.") | Only people in this organization can use the workspace. |
| `PUT /api/rooms/{roomId}/owner`, refused (`TransferRoom.CannotOwnTitle`) | Only someone in the room can look after it. |
| People page, role help | The Guest line is removed. Admin and Member keep today's lines. |
| Admin Rooms page | The "Guests and earlier files" card and its sentence are removed. Nothing replaces them. |
| Startup log, a stored role this version lacks (operator) | {n} people have a role this version no longer has (stored as 2 or higher): {ids}. Make each a member or remove them from the database, then start again. See the upgrade notes in the README. |
| README, upgrade note | *Guests are gone.* An org has admins and members. If a person stored with the old guest role exists, the app does not start and its log says who (by id). Set each one's role to member (`Role` 1 in `mt_doc_person`), knowing they then read the history of every room they are in, or delete them; then start again. No rebuild is needed: older records keep fields nothing reads. |
| Removed, nothing replaces them | The list and workspace "written when no guest was in the room" sentences, "N lists here can't be used while a guest is here.", "Guests can't set up, change or resume jobs.", the job pause sentence for an owner who became a guest and its problem line. |

## Tests to run

- Per task: the classes in its Steps 2 and 4, then the full Web and Core suites before every commit; the web app for Task 2.
- Always through `remote-test.sh` on APPSVR2, in the foreground. One run at a time per worktree.
- Codegen (`codegen write`, then `codegen test`) on a scratch copy after Tasks 1, 3 and 4, both exit 0.
- A reviewer re-runs every mutation of Tasks 3 and 4 on the reviewer's own copy (T3), and samples Tasks 1 and 2.
- Before deploying PR 1: one read-only count on the live database, `select count(*) from <schema>.mt_doc_person where (data->>'Role')::int not in (0, 1)`, recorded as 0.

---

## What stays strict in shared rooms without guests

Without guests, every person in a shared room is a full reader of it, its history included. No listener has fewer rights than the room's
members, so a shared-room rule whose only purpose was to hold something back from such a listener has nothing left to protect. A shared
room stays stricter than a private chat for exactly two reasons, both because the harm lands on another person:

1. **Hostile content steering the agent while other people's words are in the conversation.** Once a shared-room chat has read outside
   content, no stored yes ("always allow", yolo) covers an address the agent wrote itself (spec §3.4 layer 2, slice 2 Task 2), and a shared
   room's workspace has no network unless that room's own switch is on (egress decision 2; egress E1 keys it on the room's kind). The person
   asking cannot waive the other members' words.
2. **One person's stored yes spent by another.** A standing rule, "allow for this reply" or yolo covers only turns that act for its owner
   (invariant 5, `StoredYes`); in a shared room another member's turn asks again, on a card.

Separately, and not a shared-room rule: **other people's private things never enter a turn someone else hears, and what a turn wrote from
them is no wider than their readers** (the In and Out rules, tags, the room-store card of slice 2a). These cost a room nothing: what they
filter was never the room's.

So the web-access audit may loosen any limit keyed only on "this is a shared room" that guards neither case 1 nor case 2 nor the In/Out rules:
each remaining shared-room limit must name which of the three it protects, or it goes. In a private chat the owner's own dial decides
(owner's principle: nothing gates what the owner can recover from).

## Where a per-member capability model would go (not built)

Who may call a route is decided in one place and pinned in one table: the policies in `Web/Auth/OrgAuthorization.cs:33-49` (the fallback
"any person of the org", and `Policies.Admin` as `OrgPersonRequirement(OrgRole.Admin)`), and every route's audience in
`EndpointAuthorizationTests.Audiences` (Anonymous, AdminPolicy, Member, InlineGate), which fails on any unclassified route. Inside endpoints
and tools a role is read from one source, `Person.Role` or the org snapshot's `People` map (`OrgSnapshot.People`), and after this plan every
comparison is "is an admin" (20 comparisons in 16 files today, for example `Web/Chat/RoomAccess.cs:57`, `Core/Skills/SkillAuthority.cs:25,39,52`,
`Tools/Sandbox/CheckpointAuthority.cs:46,71`); the routes they gate are the table's `InlineGate` rows. So the funnel is the table for routes,
and inline admin tests for the rest, each reachable from the table. A capability such as "may use tools" or "may change effort" would be a
set on `Person` carried in the snapshot beside the role; a route that needs one would take a policy with that capability and a new
`Audience` kind in the table; a tool-side one would be one filter where a turn's tools are offered (`Agent/Turns/DecideNextHandler.cs:124-126`,
`JobTools.OfferedTo`), keyed on the person the turn acts for. Admin stays a role. None of it is built, and this plan adds no role check.

## Branches: abandon or rebase

| Branch | State | Action |
|---|---|---|
| `feat/slice3-2` (local only, `2506d6a`, worktree `porchlight-wt/slice3-2`) | Slice 3 Task 2, unmerged, parked | **Abandon.** Remove the worktree and the branch after this plan is approved. |
| `feat/slice3-1`, `docs/slice3-guest-history-plan` (and their worktrees `slice3-1`, `slice3-plan`) | Merged | Remove the worktrees; nothing to do. |
| slice 2 Task 1b, Task 2 (`slice2-2` worktree, uncommitted) | In flight | Continue as planned, after Task 5's edits to the slice 2 plan; Task 3 rebases on them or they on it. |
| `fix/download-keeps-extension` | Ready for review | Land first; Task 3 rebases. |
| `feat/undo-1` | In flight | Either order with Tasks 3 and 4; the later one rebases. |
| `feat/web-search-5` | In flight | Either order with Task 2 (`admin/api.ts`). |

## Risks

1. **A missed guest branch that also guarded members.** Mitigated by the "Privacy scoping that stays" table, B1, and the T3 review re-running
   every mutation. The reviewer reads each simplified function whole, not only the diff.
2. **An old payload that does not load** (a converter or a strict setting added later). B2's tests write the real old shape for every type that
   loses a field; their mutation is the strict setting itself.
3. **Merge churn with in-flight work** (shared files above). Task 3 is mostly deletions; the later branch rebases.
4. **The startup refusal stops a pre-release install** that holds a guest. None does (the live count is checked before deploy); the log and the
   README say what to do. Question 1 offers the alternatives.
5. **Test coverage that leaned on the guest as "someone else".** Handled by the per-file lists and the guest grep in each PR; the fixture's
   third person becomes a member, which keeps "not in room G".
6. **Pinned counts move with other plans.** Stated relative to the base each task branches from; the later merge restates them.

## Questions for the owner

1. **A stored person with the removed role (none exist).** Recommended: the app refuses to start and names them by id (Decided 3). The
   alternatives: refuse only their sign-in (one line in `OrgPersonHandler`; the install keeps running, but their jobs still run and they count
   as a member-like listener in their rooms), or no code at all and only the pre-deploy count (the product is unreleased, so no public install
   can hold one). Making them members is not offered: it widens what they read.

## What was not verified

No code was built or run. Not verified: the exact status and body Wolverine 6.64 gives `{"role":"Guest"}` once the member is gone (the
troubleshooting skill lists 400 "Invalid JSON format" for a body STJ cannot read; Task 4's test pins only 400, the problem content type and
that nothing was written); that `Query<Person>().Where(p => p.Role != …)` translates for an enum stored as a number (Task 1's test proves it);
that every positional construction in tests compiles after the argument goes (the compiler finds them); the web client was read only in the
10 files that mention guests, `keys.ts` and the five spec files. The counts of uses (`Family.Gus` 84 uses in 24 files; 31 `OrgRole.Guest` in 23
test files; 20 admin comparisons in 16 `src/` files) are from `git grep` on 4e56953.

## Deliberately not built

- A per-member capability model (owner: "probably not even that"); only its place is noted.
- A room-scoped invitation for a restricted visitor. If one is ever wanted, it is a room-level grant, not an org role, and it would need its own
  design against the "stays" table.
- A data rewrite, an upcaster, a projection rebuild or a migration of old payloads.
- A replacement for `GuestVisible` ("org records visible to some roles"): nothing sets it today.

## What is deleted

- **Concepts:** the guest role; "written without a guest", "built with a guest", "audience has a guest", "guest-visible"; guest history by join
  time; the org setting for earlier files. Five flags, one rule, one setting, one role.
- **Code:** 2 routes, 2 endpoint files, `GuestHistory.cs`, `TurnWitnesses.cs`, 11 stored fields across 13 types, 3 durable-message fields, 6
  product sentences, about 35 guest tests and 4 whole test files, the admin card and its client functions.
- **Rows in the authority design:** mechanisms 4 to 7 and 31 (37 in code becomes 32).
- **Not added:** any new role check, document, index, message type or concept. One hosted check and three guard tests are added.

## Order, dependencies and models

| # | PR | Task | Model | Depends on | Shares files with |
|---|---|---|---|---|---|
| 1 | 1 | No guest can be added; a stored one stops the start | Opus | none | `TestData.cs` (Task 4) |
| 2 | 1 | The app shows no guest | Pi (Claude reviews) | 1 | `admin/api.ts` (`feat/web-search-5`) |
| 5 | 1 | The docs say there are no guests | Sonnet | 1 | slice 2 and 4 plans (read by in-flight work) |
| 3 | 2 | The flags, guest history and the setting go; old data loads | Opus (T3 review) | PR 1 | slice 2 Tasks 1b and 2; `fix/download-keeps-extension`; `feat/undo-1`; slice 4 reader tasks |
| 4 | 3 | The role and its checks go; slot 2 reserved; the guard | Opus (T3 review) | PR 2 | `feat/undo-1` (`StoredEnumTests`, `Workspaces`) |
