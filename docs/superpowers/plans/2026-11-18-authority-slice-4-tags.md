# Authority and Audience, Slice 4, Tags as the Classification: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer brief and Block 2 into every review prompt.

Revision 2, on `origin/dev` **98ed278**. It applies the Fable review of revision 1 (verdict: sound with changes) and the coordinator's
decisions on it (see "What changed in revision 2" at the end). It is read against the slice 2 plan (revision 2) and the slice 3 plan
(revision 2), both on `origin/dev`. Docs only. Not approved.

**Goal:** The existing `Visibility.Tags` and org tag rules become the classification the owner decided (spec §2.2, §8 decisions 1, 2,
10, 13). A person marks their own message `health` or `finance`; the agent may mark the message it is answering for the person it
acts for. A marked message is used freely in its chat and goes nowhere else: a list, a file, a skill, a job or a workspace write
from a turn in that chat is refused with a fixed sentence, never carded. Only the message's author removes a mark, from its chip or on
a card in a turn acting for them. Removing it clears everything written from it in that chat, by recomputation. Someone who may not
read a marked item gets the same answer as if it did not exist, because it was never in the turn's context or on their screen.

**Threat model (owner, R1 of slice 1).** The admin role and other room members in the web app, and the hostile page the agent reads. Not
a person with host or database access, who can read everything.

**Evidence:**
- **Sources.** Spec `docs/superpowers/specs/2026-11-18-authority-and-audience-design.md`: §0 (invariants 2, 3, 4, 6, 7, 8), §1.3 F8 (the
  prompt head outside the Out rule; review 1 calls it I2) and F9 (tags never applied), §2.2 (how tags move), §2.4 (the agent as
  explainer), §3.1, §3.3 (the tag row of "who says yes"), §3.4 (the shared-room send limit), §3.5 (tags that stay in their chat), §3.6
  (guests), §3.8 (memory), §3.10 examples 3 and 4, §4.1 to §4.5, §5 row 4, §6, §7 items 1 to 3 and the groups note, §8. The slice 2 plan
  (`StoredYes`, `ApprovalLimit`, the chat's `ReadOutsideAt`, the store mark of its Task 1b) and the slice 3 plan (`GuestHistory`,
  `TurnWitnesses`, `ThreadTitles`, the guest-read guard of its Task 7).
- **Read on `origin/dev` 98ed278.** Every path, line and symbol below was read there. Since 24c3b75 only `ApprovalHandlers.cs` (the resume
  notice, `:534-536`), `RunTurnHandler.cs`, `TurnLoader.cs`, `ITurnNotifier.cs`, `CheckTurnHandler.cs` and `Organization.cs:5` changed in
  `src/`; no line cited here moved.
- **Found while planning** (not in the spec):
  - **There are no person uploads** (no upload route or document under `src/`). An original today is a person's message and nothing else.
  - **The prompt shows no message ids** (`Agent/Turns/PromptBuilder.cs:170-180` renders `[name] text`). No tool is given a way to name an
    earlier message: the agent's tag tool acts on the message its turn answers, and the reclassify tool on the author's marked messages in
    the chat, which the server finds.
  - **The speaker is the trigger's author** in a person's turn (`Agent/Turns/TurnContextBuilder.cs:40-41`), and a job's turn answers a job's
    message (`:43-50`). So "the message it answers" is always the acting person's own message, or none.
  - **The client titles a new chat from its first message** (`web/src/features/chat/store.ts:671-675`, `titleFrom` at `:758`). The title
    reaches every member through the chat list and a download's folder names (slice 3 plan, "Found while planning").
  - **The trigger is loaded straight from the store** (`RunTurnHandler.cs:36`, `TurnLoader.cs:55`), so its `Tags` are what it was posted with.
  - **Tags are compared case-insensitively** in the policy (`Core/Visibility/VisibilityPolicy.cs:17-23`) and stored lowercase by the rule
    route (`Web/Admin/OrgEndpoints.cs:43-50`).
  - **`TagRuleDoc.VisibleOnlyTo` is a non-null list today, and an empty list means nobody** (`Core/Orgs/Organization.cs:30-32`,
    `VisibilityPolicy.cs:20-23`). Rules stored before keep that meaning.
  - **Every reader path except `ReadAsync` already loads the chat's snapshot** (`Core/Rooms/MartenConversationReader.cs:85`, `:69`); slice 3
    Task 3 makes `ReadAsync` load it when a guest is in the audience. The plan uses that snapshot as the one list of the chat's marked messages.
  - **Cards, cut results, chat files, lists, workspaces and skills carry tags as plain strings** (`PendingApproval.SourceTags`,
    `Tools/Artifacts/Artifact.cs:28`, `Core/Artifacts/ChatArtifact.cs:42`, `Tools/Lists/SharedList.cs:32`, `Tools/Sandbox/WorkspaceTaint.cs:12`,
    `Core/Skills/Skill.cs:48`). They stay that way (Decided 1).
  - **The outside-content gate** for writes the agent makes on its own initiative is `ToolCallScope.ReadOutside`
    (`Tools/Jobs/JobManageTool.cs:188`, `Tools/Skills/SkillManageTool.cs:30`), and slice 2 Task 1b adds `ToolCallScope.ChatReadOutside`.
  - **Tests use `health` as a stand-in tag on write paths with no stored rule** (`Api/CompactionTests.cs:195-203`). Once `health` ships
    as staying, Task 4 moves those to a non-staying test tag.
  - **Pinned counts:** `WireSurfaceTests.cs:132` (85 on 98ed278) and `NotBodyTests.EndpointCount` (`Architecture/NotBodyTests.cs:109`, 52 on
    98ed278; slice 1 Task 7 and the web search plan move both). Every task states its change **relative to the count on the base it branches
    from**, never as an absolute.

**Architecture:**
- **One list, two switches per tag.** The org's tags are the stored rules plus the two shipped ones (`health`, `finance`, both "stays in its
  chat", no reader list) that no stored rule names. A rule has a nullable "visible only to" list (null: no limit; empty: nobody), a "stays
  in its chat" switch, and "off". One function, `OrgTags.Effective`, makes the list; the snapshot carries it.
- **A person uses only tags that let them read what they mark.** A tag is offered and accepted only when its rule allows the person (for
  the agent: every person the turn speaks to). A tag that is not allowed is answered exactly as one that does not exist.
- **An original's tags live on its chat.** Adding a tag appends `MessageTagAdded`, removing one appends `MessageTagRemoved`, each to the
  chat's stream under the chat's lock. The chat's inline snapshot (`ConversationThread.Tagged`) keeps each marked message's id, stream
  version, author, current tags and the stream version each tag was added at. `MessageRecord` stays write-once.
- **One rule decides who may read a message:** `MessageAccess.MayRead`, the visibility policy on the message's current tags (and, once slice
  3 lands, its `GuestHistory` rule). The reader, the hub, the chat-level refusal, the turn's audience and the chat titles all call it.
- **A derived record carries its lineage.** Each in-chat record a turn writes (a reply, a step, a tool result, a summary) stores beside its
  tags `TagsFrom`: for each tag, the original that carried it, or none. The reader recomputes: a tag stays unless every source it names is a
  message of this chat that no longer carries it. One more rule adds: a record written after a message and before that message was marked
  takes the mark. Records outside the chat's reader keep their tags as written.
- **The exits refuse.** In a chat whose readable marked messages hold a staying tag, or in a turn whose recomputed read set holds one, a
  call of a tool that writes outside the chat is refused at the step write, at a person's grant and before a stored yes covers it, with the
  fixed sentence. In a shared room such a turn also counts as a marked chat for slice 2's send floor. Private chats keep the owner's dial.
- **The author's yes.** Removing a mark is the author's act: the chip's route, or the `reclassify` card in the author's own turn, which shows
  exactly the messages it changes, offers no widened yes, cannot be covered by anything stored (`ApprovalLimit.Reclassify`), and is refused
  when what it would change is no longer what it showed.

**Tech Stack:** .NET 10, WolverineFx 6.64.0 (Wolverine.HTTP), Marten 9.59.0, xunit.v3 + Shouldly + Alba on real Postgres; Vue 3 + Vitest,
shadcn-vue components in `web/src/shared/ui`.

## Global Constraints

- **Branches.**
  - Each task gets a worktree from a freshly fetched `origin/dev`, created once its dependencies have merged. Branch
    `feat/authority-s4-<n>`; the PR goes to `dev`. Never stack branches, never push `dev`/`main`, never merge.
  - Every task ships alone: each leaves the app working and no answer wider than before, except where an author removed a mark.
- **Tests first, with named mutation proofs.**
  - Watch each test fail for the stated reason before writing the code.
  - Break each guarded line. Its named test must go red while its control stays green. Restore the line, and list each break, its red
    test and its green control in the PR.
  - **A test that cannot fail on the bug it is named for is a finding, not a nit.** No test is named for a check that the code's
    structure already makes impossible to break; such a check is kept as defence in depth and says so in a comment, with no test claimed.
  - Every row of Tasks 1, 3, 4, 8 to 11, 13, 14 and 15 guards other people's privacy or the author's yes: full proofs. Tasks 2, 5, 6, 7 and
    12 get full proofs on their named privacy rows and sampled ones elsewhere.
- **Commands** (foreground only; never start a second copy of a run that is still going; check `ps` first).
  `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh`.
  - Core, one class: `$R <wt> tests/Meshstead.Core.Tests --filter-class "*X*"`.
  - Web, one class: `$R <wt> tests/Meshstead.Web.Tests --filter-class "*X*"`. Then the full Web suite before every commit:
    `$R <wt> tests/Meshstead.Web.Tests`.
  - Web app: `cd <wt>/web && pnpm test && pnpm typecheck` (Tasks 3, 5, 6, 7, 11).
  - **Codegen,** after any task that adds or changes an endpoint, a handler or a message, on a scratch copy:
    `S=$(mktemp -d)/cg-<n>; rsync -a --delete --exclude bin --exclude obj --exclude node_modules --exclude .git <wt>/ $S/ && cd $S/src/Meshstead.Web && dotnet run -- codegen write && dotnet run -- codegen test`.
    Both must exit 0; paste both exit codes in the PR.
- **Wolverine idiom first.** Every shape names its skill and section. A departure carries `// Idiom deviation: <why>` at the code and in
  the report.
  - One endpoint per file (`LayoutTests`), each taking `[NotBody] Person caller` from the caller middleware.
  - Refusals: `Refusals` `ProblemDetails` from `LoadAsync` or `Validate` (skill wolverine-http-return-types, decision table row 1).
  - **No `IResult`.** A diff that touches `ReturnTypeTests`' allowlist is a review finding. The chat lock is taken in a before-method, the
    shape `PostMessage.cs:45-51` names as the way out of its own `IResult`.
  - Message records are read only through `IConversationReader` (`ReadPathTests.cs:24`, `:69`). Tools never read a `Rooms` document
    (`ToolsModuleTests.cs:15,35`): they go through a Core class in a namespace of its own (`Meshstead.Tags`), as `SkillStore` does.
- **Stored shapes.** Events and messages change only by appending nullable properties with defaults (`Core/Rooms/TurnStepEvents.cs:193-196`).
  Enum members are only ever appended and pinned in `StoredEnumTests`. A rule stored before this slice reads exactly as it did. No personal
  names in code, tests or comments; new tests use the existing fixtures (`FamilyAsync`, `SkillWorldAsync`, `SetupOrgAsync`) and add no names.
- **No hard-coded person lists (groups note, spec §7).** A tag's "visible only to" is read through one method, `TagRule.Allows(PersonId)`.
  That method and the admin page's one people picker are where groups later plug in.
- **Product copy.** Neutral words (org, room, person, team, admin, owner), never "household", no first person in the product's own text,
  plain sentences. Every new sentence is in "Copy"; a task may not invent another without adding it there. The one sentence in the
  agent's voice is the owner's, verbatim.
- **Review.** Every task gets an Opus review with an **Idiom verdict** in the PR template. Tasks 1, 3, 4, 9, 10, 11, 13 and 15 also get a
  T3 deep review that re-runs every mutation (privacy, the chat lock, what every turn reads, the refusal, the card). Green CI is not review.
- **Hindsight.** Before writing a task's tests, call `hindsight_search_knowledge_pages` for that task's subject (tags, the reader, cards).

## Sub-slices, order and dependencies

| Sub-slice | Tasks (model) | What ships | Depends on |
|---|---|---|---|
| **4a. Marks on originals, held in their chat** | 1 (Opus), 2 (Sonnet), 3 (Opus), 4 (Opus), 5 (Sonnet) | The skills index joins the read set (F8/I2); the org's tag list; a person marks and unmarks their own message; the reader returns current marks; the chat-level refusal at every exit; the chip. Tags with a reader list are **not offered or accepted** until 4f. | Nothing in slices 2 and 3. Tasks 3 and 4 share files with them (named below): whichever lands second rebases. |
| **4e. The admin's rules and switch** | 6 (Sonnet), 7 (Pi) | The admin reads and saves the rules; the "agents may mark messages" switch (on by default); audit rows. | Task 2; slice 1 Task 8 for Task 6 (its `AdminAnswerTests`). |
| **4b. Derived marks follow their original** | 8 (Opus), 9 (Opus) | `TagsFrom` beside every inherited tag on in-chat records (8: fields and writers, no behaviour change); the reader recomputes (9). | Task 3; **slices 2 and 3 merged**. |
| **4f. Tags with a reader list become usable** | 10 (Opus), 11 (Opus), 12 (Sonnet) | A late mark reaches what was written before it, and a mark that lands mid-turn reaches what the turn writes (10); a turn's audience, chat titles and the offered list follow who may read the message (11); a guard naming every read for marks (12). Then a person may use a tag whose rule allows them. | Task 9; slice 3 (for `GuestHistory` inside `MessageAccess`, and its Task 7 table shape). |
| **4d. The carry-out refusal, read set** | 13 (Opus) | A turn whose recomputed read set holds a staying tag is refused the same exits; in shared rooms a tagged turn is a marked chat for slice 2's send floor. | Tasks 9 and 10; **slice 2 merged** (`StoredYes`). |
| **4c. The agent's mark and the reclassify card** | 14 (Opus), 15 (Opus) | The agent marks the message it answers, never after outside content; the author's own turn offers the reclassify card; in anyone else's turn the fixed sentence. | Tasks 6 and 13; slice 2 (`ApprovalLimit`). |

**Merge order:** **1** first and alone (it closes F8). Then **2**, then **3**, then **4**, then **5**. Tasks 3 and 4 merge back to back and
before 5: until 5, nothing outside the API can mark, and nothing is ever marked without the chat-level refusal in place for a staying tag.
**6 → 7** may follow 2 at any time (6 also after slice 1 Task 8). After slices 2 and 3: **8 → 9 → 10 → 11 → 12**, then **13** (after 10:
both edit `DecideNextHandler.cs`), then **14** (after 6 and 13), then **15**.

Each sub-slice leaves the app working and no answer wider than before:
- After 4a, a mark is shown and refuses; a staying tag has no reader list, so no read changes. Derived records keep what they inherited, as
  strings, so a chat's refusal lasts until its marks are removed (the refusal reads the chat's current marks, not the derived records).
- After 4e, an admin can widen only by turning a rule off, which is the org's dial and is audited.
- After 4b, a derived record loses a tag only when its original's author removed it.
- After 4f, a reader list can be used; every route that could tell an unlisted person a message exists is filtered first.
- After 4d, more is refused; nothing is allowed that was refused before.
- After 4c, the agent can only add a mark, and a removal still needs the author's yes on a card nothing stored can answer.

**Shared files** (merge in task order):
- **`src/Meshstead.Core/Rooms/MartenConversationReader.cs`, `IConversationReader.cs`:** Tasks 3, 9, 10, 15; slice 3 Task 3.
- **`src/Meshstead.Core/Rooms/ConversationThread.cs`:** Task 3 (`Tagged`, two `Apply`), Task 11 (`FirstMessage`); slice 2 Task 1
  (`ReadOutsideAt`, its own `Apply(MessagePosted)`).
- **`src/Meshstead.Agent/Turns/DecideNextHandler.cs`:** Tasks 1, 4, 8, 10, 13, 14; slices 2 and 3.
- **`src/Meshstead.Agent/Turns/ApprovalHandlers.cs`:** Task 4 (the refusal chain `:375-384`, the grant `:144-151`), Task 8 (`DeclinedResult`),
  Task 13, Task 15; slice 2 Tasks 1b, 2 and 4.
- **`src/Meshstead.Agent/Turns/TurnContextBuilder.cs`:** Task 11; slice 3 Tasks 2 and 5.
- **`src/Meshstead.Tools/ExecuteToolHandler.cs`, `src/Meshstead.Messages/ToolMessages.cs`:** Tasks 8, 15; slice 2 Tasks 1, 1b, 2.
- **`src/Meshstead.Abstractions/Tools/ToolContracts.cs`:** Task 4 (`InChatOnly`), Task 15 (`Exact`; the `ApprovalLimit.Reclassify` member);
  slice 2 Tasks 1 and 2.
- **`src/Meshstead.Core/Rooms/StoredYes.cs`, `tests/Meshstead.Core.Tests/StoredYesTests.cs`** (slice 2's): Tasks 13 and 15.
- **`src/Meshstead.Core/Orgs/OrgSnapshot.cs`, `Organization.cs`:** Tasks 2, 6.
- **`src/Meshstead.Web/Chat/ListThreads.cs`, `src/Meshstead.Web/Lifecycle/DownloadZip.cs`, `src/Meshstead.Core/Rooms/ThreadTitles.cs`:**
  Task 11; slice 3 Task 5.
- **`tests/Meshstead.Web.Tests/Api/WireSurfaceTests.cs`, `Architecture/EndpointAuthorizationTests.cs`, `Architecture/CallerMiddlewareTests.cs`,
  `Architecture/NotBodyTests.cs`:** Task 2 (+1 route), Task 3 (+2 routes, +2 `LoadAsync`), Task 6 (+2 routes, +1 `LoadAsync`).
- **`tests/Meshstead.Web.Tests/Api/MessageNameTests.cs`:** Task 3. **`tests/Meshstead.Core.Tests/StoredEnumTests.cs`:** Tasks 6, 15.
- **`web/src/features/chat/types.ts`, `api.ts`, `store.ts`, `components/MessageView.vue`:** Task 5. **`web/src/features/admin/api.ts`,
  `web/src/app/router.ts`, `web/src/app/settingsNav.ts`:** Task 7.

## Binding points (each binds every task it names)

- **All tasks:** someone who may not read an item gets, by every route, exactly the answer for an item that does not exist: the reader
  leaves it out; a route that names it by id answers the fixed 404 (`Refusals.NotFound()`, the gate's bytes); the hub sends them nothing
  caused by it; the model never has it; a refusal never counts it. Nothing tells the model to stay quiet.
- **All tasks: one rule for "may read this message".** `MessageAccess.MayRead(PersonId viewer, MessageRecord m, IReadOnlyList<string> tags,
  OrgSnapshot org, TurnWitness? writtenBy = null)` and `MayAllRead(audience, …)`: `VisibilityPolicy.CanSee` on the message's scope, shares
  and **current** tags, and, from slice 3 on, `GuestHistory.MayRead` on its room, time and witness. Whichever of Task 3 and slice 3 Task 3
  lands second puts `GuestHistory` inside it. No other code combines the two.
- **Tasks 3, 9, 10, 11, 13, 15:** the chat's snapshot is the only source for an original's current tags. A message with no entry in
  `ConversationThread.Tagged` carries what it was posted with. An entry is never removed: an unmarked message keeps its entry with no tags.
  A derived tag naming a source that is not in `Tagged` is **kept** (fail closed).
- **Tasks 8, 9:** every tag on a derived in-chat record has at least one `TagsFrom` entry, and a tag that came from anything but a person's
  message of this chat has an entry with no original. A record whose `TagsFrom` is null (every record written before Task 8) keeps all its tags.
- **Tasks 2, 3, 11, 14:** a tag is offered and accepted only when its rule `Allows` the person marking (the agent: every person in the
  turn's audience). Until Task 11, a tag whose rule has any reader list is not offered or accepted at all. A disallowed tag is answered
  word for word as an unknown one, and no list shown to anyone names it.
- **Tasks 4, 13:** every exit is checked under the chat's lock against the chat as it is then: the step write, a person's grant
  (`Approvals.DecideAsync`) and the card-or-cover decision (`ToolApprovalNeededHandler`, before `StoredYes`). A mark that lands after a
  card was made refuses its grant.
- **Tasks 14, 15:** the agent never removes a mark. Only `RemoveMessageTagEndpoint` (the author's chip) and `CardReclassification` (after
  the author's grant) construct `MessageTagRemoved`; Task 15 pins this as a type dependency.
- **Task 15:** the reclassify need has `Limit = ApprovalLimit.Reclassify`, no turn key and no standing key; `StoredYes` covers it with
  nothing, now or when yolo is built. It targets the author's person scope (`Core/Rooms/ApprovalAuthority.cs:51-54`), and a card targeting
  someone other than the turn's speaker is refused before it is made (`ApprovalHandlers.cs:383-384`).
- **Task 13:** private chats are unchanged. A staying tag does not stop a stored yes for a send in a private chat (owner, decision 4).
- **Tasks 6, 7:** an admin sees the rules, never what carries them: no count of marked items, no message, no chat, no person who marked.
- **Tasks 2, 6:** a rule stored before this slice means exactly what it meant: its list (empty included) still limits readers, and it does
  not stay in its chat until an admin says so.

---

### Task 1 [Opus]: The skills index joins the read set (F8, review 1's I2)

**Merges first, alone.** Shippable alone: a reply written while a tagged skill sat in the head carries its tags.

**Files:**
- Modify: `src/Meshstead.Core/Skills/SkillStore.cs` (`:11`, `:50-63`); `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (`:198`, `:204-209`).
- Test: Web `Api/SkillHeadTests.cs`, `Leak/SkillLeakTests.cs`.

**Interfaces:**
- `SkillStore.IndexAsync` returns **`SkillIndex(IReadOnlyList<SkillIndexLine> Lines, IReadOnlyList<string> Tags)`**: the lines as now and the
  distinct tags of the stored skills whose lines are in it (bundled ones have none). `SkillIndexLine` stays name and description only.
- In `DecideNextHandler`, the index is read before `SourceTags(...)` and its tags join `sourceTags` (from Task 8 on, as entries with no
  original). `readPrivate` is unchanged: a usable skill's reach is the room or the org (`Core/Skills/SkillReach.cs:45-56`).

- [ ] **Step 1: Failing tests:**
  - `a_reply_written_with_a_tagged_skill_in_its_head_carries_the_tag` (`SkillLeakTests`): a room skill tagged `work`, readable by the whole
    room; its `TurnStepDecided.SourceTags` and the reply's tags hold `work`.
  - `a_later_member_outside_the_rule_does_not_read_that_reply`: a stored rule `work` listing the current members; a person added later reads
    the chat without the reply. Control: a reply written with no tagged skill in the head is readable by them.
  - `an_unusable_skill_adds_no_tag`: a skill of the same agent the audience may not use adds nothing.
- [ ] **Step 2: Run** `*SkillHead*`, `*SkillLeak*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Skill*`, `*TurnOutputLeak*` and the full Web suite → PASS. **Mutation proofs:** drop the index tags from the
  read set → the first two red; take tags from every stored skill of the agent → `an_unusable_skill_adds_no_tag` red.
- [ ] **Step 5: Commit** `fix(skills): what the skills index puts in the head counts as read`

**Shapes:** none new. **Delete:** nothing.

---

### Task 2 [Sonnet]: The org's tag list: two shipped tags, a nullable reader list, "stays in its chat", "off"

After Task 1. Shippable alone: it adds the shipped tags (which change no read, having no reader list) and a member route listing the tags a
person may use. Nothing is marked yet.

**Files:**
- Create: `src/Meshstead.Core/Orgs/OrgTags.cs`; `src/Meshstead.Web/Chat/ListOrgTags.cs`.
- Modify: `src/Meshstead.Core/Orgs/OrgSnapshot.cs` (`:6`); `src/Meshstead.Core/Orgs/Organization.cs` (`:27-33`);
  `src/Meshstead.Core/Orgs/MartenOrgSnapshotSource.cs` (`:34`); `src/Meshstead.Core/Visibility/VisibilityPolicy.cs` (`:16-24`).
- Test: Core `VisibilityPolicyTests.cs`, new `Orgs/OrgTagsTests.cs`; Web new `Api/OrgTagsTests.cs`; the four pinned tables (+1 route).

**Interfaces:**
- **`sealed record TagRule(string Tag, IReadOnlySet<PersonId>? VisibleOnlyTo, bool StaysInChat = false)`** with
  **`bool Allows(PersonId p) => VisibleOnlyTo is null || VisibleOnlyTo.Contains(p)`**. Its doc: the one place a person is checked against
  a rule's list; groups plug in here.
- **`TagRuleDoc`** gains `bool StaysInChat` and `bool Off`; `VisibleOnlyTo` becomes `List<Guid>?` (null: no limit; empty: nobody).
  `ToRule()` keeps a stored list as it is. Existing JSON has a list and no new keys, so it reads as before.
- **`static class OrgTags`:**
  - `Shipped`: `health` and `finance`, each `StaysInChat = true`, `VisibleOnlyTo = null`.
  - `Effective(Organization org) → IReadOnlyList<TagRule>`: the stored rules that are not off, then each shipped tag no stored rule names
    (an admin turns a shipped tag off by storing it with `Off`). Ordered by tag.
  - `Label(string tag)`: the tag with its first letter upper-cased (`health` → `Health`).
  - `Usable(IReadOnlyList<TagRule> rules, IEnumerable<PersonId> people) → IReadOnlyList<TagRule>`: the rules every one of `people` is
    allowed by. **Until Task 11 it also leaves out every rule with a reader list** (one condition, named in its doc as Task 11's to remove).
  - `Find(IReadOnlyList<TagRule> rules, string tag) → TagRule?`, case-insensitive.
- `MartenOrgSnapshotSource` builds `TagRules` from `OrgTags.Effective(org)`; an unknown org still has none.
- `VisibilityPolicy.CanSee` step 2 becomes `!rule.Allows(viewer)`. Nothing else changes in it.
- **`GET /api/org/tags`** (`ListOrgTagsEndpoint`, fallback policy: any person of the org, guests included): `OrgTags.Usable(rules, [caller])`
  as `OrgTagView(string Tag, string Label, bool StaysInChat)`, by tag. No reader list, no count of anything.

- [ ] **Step 1: Failing tests:**
  - Core `a_rule_with_no_list_limits_no_one`; control `a_rule_with_an_empty_list_still_means_nobody` (the stored `[]`).
  - Core `OrgTagsTests`: `the_two_shipped_tags_are_in_every_org_and_stay_in_their_chat`; `a_stored_rule_for_a_shipped_tag_replaces_it`;
    `a_rule_turned_off_is_not_in_the_list`; `a_rule_stored_before_this_slice_reads_as_it_did` (JSON `{"tag":"work","visibleOnlyTo":[]}` limits
    to nobody and does not stay); `a_rule_with_a_reader_list_is_not_usable_yet` (even for a person on its list).
  - Web `the_tags_list_is_what_the_caller_may_use_and_nothing_else`: a member gets exactly `health`, `finance` and a stored listless `oneoff`,
    each with exactly `["tag","label","staysInChat"]`; a stored `work` with a list is absent, and the body holds neither its name nor any id of
    its list (a privacy row); a guest gets the same.
- [ ] **Step 2: Run** `*VisibilityPolicy*`, `*OrgTags*`, `*WireSurface*`, `*EndpointAuthorization*`, `*CallerMiddleware*`, `*NotBody*` → FAIL.
  **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*AdminCaller*` and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:** read a
  null list as nobody → `a_rule_with_no_list…` red; read an empty list as no limit → `…empty_list_still_means_nobody` red (and
  `Leak/TurnOutputLeakTests` red); drop the reader-list condition from `Usable` → `…not_usable_yet` red and `…what_the_caller_may_use…` red
  (full proof); drop the shipped tags → `the_two_shipped_tags…` red; let a shipped tag win over a stored one → `…replaces_it` red.
- [ ] **Step 5: Commit** `feat(tags): the org's tag list, with health and finance shipped; a rule's reader list may be unset`

**Shapes:** wolverine-http-fundamentals ("Preferred file layout"); wolverine-http-return-types ("Data: the record itself").

**Delete:** nothing. (`Organization.cs:5` already reads "a circle, a team" on 98ed278: no rewording.)

---

### Task 3 [Opus]: A person marks and unmarks their own message; the reader returns current marks

After Task 2. Merges immediately before Task 4, and both before Task 5. Until Task 5 nothing outside the API marks.

**Files:**
- Modify: `src/Meshstead.Core/Rooms/ThreadEvents.cs` (two events); `src/Meshstead.Core/Rooms/ConversationThread.cs` (`Tagged`, two `Apply`);
  `src/Meshstead.Core/Rooms/MartenConversationReader.cs` (`:18-57`, `:59-76`, `:78-92`); `src/Meshstead.Core/Rooms/IConversationReader.cs`
  (docs); `src/Meshstead.Web/Chat/MessageView.cs` (`:9-10`); `src/Meshstead.Web/Chat/ReadMessages.cs` (`:46-47`);
  `src/Meshstead.Web/Chat/HubTurnNotifier.cs` (one method beside `MessagePosted`, `:136-160`); `src/Meshstead.Web/Chat/LiveMessages.cs` (one
  handler beside `BroadcastMessageHandler`, `:28-38`); `src/Meshstead.Web/Program.cs` (the new message on the broadcast queues).
- Create: `src/Meshstead.Core/Rooms/TaggedMessage.cs`; `src/Meshstead.Core/Visibility/MessageAccess.cs`; `src/Meshstead.Core/Tags/MessageTagRules.cs`
  (namespace `Meshstead.Tags`); `src/Meshstead.Agent/Turns/BroadcastTagsChanged.cs` beside `BroadcastMessage.cs`;
  `src/Meshstead.Web/Chat/AddMessageTag.cs`; `src/Meshstead.Web/Chat/RemoveMessageTag.cs`.
- Test: Web new `Api/MessageTagTests.cs`, new `Leak/TagLeakTests.cs`; `Leak/ReaderPrefilterTests.cs` (`:18-40`); `Api/HubTests.cs`;
  `Api/MessageNameTests.cs`; Core new `Rooms/ConversationThreadTagTests.cs`; the four pinned tables (+2 routes, +2 `LoadAsync`).

**Interfaces:**
- **`sealed record MessageTagAdded(Guid MessageId, long MessageVersion, Guid Author, string Tag, Guid By, DateTimeOffset At, Guid? TurnId = null)`**
  and **`sealed record MessageTagRemoved(Guid MessageId, string Tag, Guid By, DateTimeOffset At, Guid? TurnId = null, string? CallId = null)`**,
  on the chat's stream. `By` is a person: the author, or, for the agent's mark (Task 14), the person its turn acts for, with `TurnId` set
  (the turn id says the agent did it). A removal's `TurnId` and `CallId` name the card that allowed it (Task 15). They are the audit record
  of spec §4.4: ids and a tag, never text. Two types, so a guard can name who may construct a removal (Task 15).
- **`sealed class TaggedMessage { long Version; Guid Author; List<string> Tags; Dictionary<string, long> AddedAt; }`** and
  **`ConversationThread.Tagged: Dictionary<Guid, TaggedMessage>`** (empty on a snapshot stored before it).
  `Apply(IEvent<MessageTagAdded> e)` creates or updates the entry (seeding `Tags` from nothing: a message posted with tags, as tests seed
  them, keeps them through `MessageTagRules.Current`) and sets `AddedAt[tag] = e.Version`; `Apply(MessageTagRemoved e)` removes the tag and
  its `AddedAt`, keeping the entry.
- **`MessageAccess.MayRead` / `MayAllRead`** (binding point): `VisibilityPolicy` on the message's current tags. Slice 3 adds its rule inside.
- **`static class MessageTagRules`** (pure):
  - `Current(MessageRecord m, ConversationThread? chat) → IReadOnlyList<string>`: the entry's tags when there is one, else `m.Tags` (when an
    entry exists it started from them).
  - `ForPerson(MessageRecord m, PersonId caller, string tag, bool adding, OrgSnapshot org) → string?`: null when allowed, else the Copy
    sentence. A person changes only a person's message they wrote. Adding takes only a tag in `OrgTags.Usable(org.TagRules, [caller])`; a
    tag outside it gets the "not one of this organization's tags" sentence, whether it exists or not. Removing takes any tag the message carries.
- **The reader.** `ReadAsync` loads the chat's `ConversationThread` by id once (slice 3 Task 3 does the same for a guest; whichever lands
  second makes it one load) and hands it to `ReadAfterAsync`; `ReadContextAsync` hands the one at `:85`; `ReadByIdsAsync` uses those at `:69`.
  Each message is kept by `MessageAccess.MayAllRead` with its current tags and returned as a copy carrying them (the stored record is never
  changed, as `ForAudience` copies steps, `:144`).
- **`POST /api/threads/{threadId}/messages/{messageId}/tags`**, body `TagInput(string? Tag)` (`AddMessageTagEndpoint`):
  - `LoadAsync(Guid threadId, Guid messageId, [NotBody] Person caller, IQuerySession, IConversationReader, IOrgSnapshotSource, CancellationToken)
    → (ProblemDetails, Room?, MessageRecord?, OrgSnapshot?)`: the member gate (`RoomAccess.MemberOfThreadAsync`, `Web/Chat/RoomAccess.cs:90`),
    then `ReadByIdsAsync([messageId], {caller}, org)` kept to `m.ThreadId == threadId`. Nothing found (an unknown id, another chat's message,
    one the caller may not read) is `Refusals.NotFound()`.
  - `Validate(...)`: 409 `RoomAccess.ArchivedTitle` for an archived room; 400 for a blank tag; then `ForPerson`: 403 or 400 with its sentence.
  - `LockAsync(Guid threadId, IDocumentSession, CancellationToken) → (ProblemDetails, IEventStream<ConversationThread>?)`, declared after
    `Validate`: `FetchForExclusiveWriting`; a chat closed since the gate is `Refusals.NotFound()`. `// Idiom deviation:` the lock is taken after
    the gate and the rule, as `PostMessage.cs:56-58` explains, in a before-method so the refusal stays a `ProblemDetails`.
  - `Post(…) → OutgoingMessages`, `[EmptyResponse]`, 204: appends `MessageTagAdded` unless the message already carries the tag (204, nothing
    appended), and cascades `BroadcastTagsChanged(threadId, messageId, before)`.
- **`DELETE /api/threads/{threadId}/messages/{messageId}/tags/{tag}`** (`RemoveMessageTagEndpoint`): the same gate, rule and lock; appends
  `MessageTagRemoved`; a tag the message does not carry is 204 with nothing appended.
- **`[MessageIdentity("meshstead.message.tags-changed.v1")] sealed record BroadcastTagsChanged(Guid ThreadId, Guid MessageId, List<string> Before)`**,
  partitioned by chat with `BroadcastMessage`, handled by `BroadcastTagsChangedHandler` in `LiveMessages.cs`, which calls
  `HubTurnNotifier.TagsChanged(threadId, messageId, before)`: it loads the chat, the message (through the reader's by-id read, as an
  unrestricted audience is not allowed: it reads with each candidate's own audience of one), the room and the org, and sends
  **`messageTagsChanged {threadId}`** to each connection in the room whose person could read the message before (`MessageAccess` with
  `before`) **or** can read it now. Ids only; the page re-reads the chat. Nobody else hears it.
- **`MessageView`** gains `IReadOnlyList<string>? Tags = null` (the current tags that are in the org's list, by tag; derived records get none:
  a chip belongs to the original) and `bool CanRetag = false` (a person's message by the caller). Appended.

- [ ] **Step 1: Failing tests** in `MessageTagTests` (the family fixture; its shared room; its two members):
  - `the_author_marks_their_message_and_everyone_who_reads_it_sees_the_mark`: 204; both members' `GET …/messages` show `tags:["health"]`;
    `canRetag` true for the author only; one `MessageTagAdded`, ids only.
  - `the_author_removes_the_mark`; `marking_twice_or_removing_what_is_not_there_appends_nothing`.
  - `only_the_author_changes_a_mark`: the other member gets 403 with the sentence; an agent's reply gets 403; nothing appended.
  - `a_tag_not_offered_is_answered_as_an_unknown_one`: an unknown tag, a turned-off shipped tag and a stored `work` with a reader list (on
    which the author is listed) each get 400 with the same body, byte for byte. Control: removing a turned-off tag the message carries is 204.
  - `an_archived_room_takes_no_mark` (409).
  - `the_mark_waits_for_the_chats_lock` (with `LockWaits`, as the post's lock test).
- [ ] **Failing tests** in `TagLeakTests` (seeded rule with a reader list, written straight to the store, as tests seed rules today; each pairs a
  non-reader with a reader as control):
  - `a_message_marked_with_a_reader_list_is_absent_for_everyone_else_by_every_route` (the mark seeded as a `MessageTagAdded`): the other
    member's `GET …/messages` lacks it and equals the unmarked chat's list minus it; their `POST …/tags` and `DELETE …/tags/work` on its id are
    404 with `ProblemBodies.NotFound`, byte for byte the answer for a random id; a turn whose audience holds them reads a context without it;
    `ReadByIdsAsync` with them leaves it out.
  - `the_tag_routes_answer_404_for_a_message_of_another_chat` (the caller is in both chats; the id is real).
  - `the_hub_tells_only_those_who_could_or_can_read_it`: on a mark with a reader list, the listed people get `messageTagsChanged`; the
    unlisted member, who could read it before, gets it too (they re-read and lose it); a second mark on the same message reaches only the
    listed people; a person in another room gets nothing.
  - `a_turn_reading_a_marked_message_carries_the_mark`: the reply has `health` in its tags (the read set at `DecideNextHandler.cs:676-682`).
- [ ] **Core** `ConversationThreadTagTests`: `a_mark_records_when_it_was_added_and_a_removal_keeps_the_entry`.
- [ ] `ReaderPrefilterTests.reader_skips_invisible_records_without_paging_through_them` gains exactly the one snapshot load **relative to its
  count on the base** (its message says so); a new `reading_a_chat_with_marks_costs_no_more_queries_than_without` pins `ReadAsync` and
  `ReadContextAsync` at the base count plus that load, marked or not.
- [ ] `MessageNameTests` gains `meshstead.message.tags-changed.v1`.
- [ ] **Step 2: Run** `*MessageTag*`, `*TagLeak*`, `*ReaderPrefilter*`, `*Hub*`, `*MessageName*`, `*ConversationThreadTag*`, the pinned tables →
  FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*ReadPath*`, `*Layout*`, `*ReturnType*`, `*Broadcast*` and the full Web suite → PASS. Codegen → both
  exit 0. **Mutation proofs:** judge on the stored tags → `…absent_for_everyone_else…` red; answer 403 for a message the caller may not read →
  the same test red; drop the thread check on the by-id read → `…another_chat` red; skip the author check → `only_the_author…` red; accept a
  listed tag → `a_tag_not_offered…` red; send to the whole room → `the_hub_tells_only…` red (second mark); send only to readers after → the same
  test red (the unlisted member); drop the entry on the last removal → the Core test red; read `ReadAsync` without the overlay →
  `…carries_the_mark` and `…absent…` red; append outside the lock → `the_mark_waits…` red.
- [ ] **Step 5: Commit** `feat(tags): a person marks their own message; marks are read from the chat`

**Shapes:** wolverine-http-fundamentals; wolverine-http-return-types (refusals from `LoadAsync`/`Validate`, "A fixed success with no body",
"Side effects: a tuple"); wolverine-handlers-a-frame-architecture ("Compound handler for HTTP endpoints", "Passing loaded values through the
pipeline"); marten-aggregate-handler-workflow (`FetchForExclusiveWriting`, deviation explained); marten-projections-single-stream (the
snapshot's `Apply`, including `IEvent<T>` for the version); wolverine-messaging-message-routing (the partitioned broadcast queue).

**Delete:** nothing.

---

### Task 4 [Opus]: A chat with a staying mark writes nothing outside itself (the chat-level refusal)

After Task 3, merged straight after it and before Task 5. Moved here from 4d (Fable review, must-fix 2): without it, a turn in a marked
chat would write `health` as a plain string into lists, workspaces and skills, each of which would later refuse every turn that reads it.

**Files:**
- Create: `src/Meshstead.Core/Visibility/StayingTags.cs`.
- Modify: `src/Meshstead.Abstractions/Tools/ToolContracts.cs` (`ToolDefinition`, `:19-20`); `src/Meshstead.Tools/Sandbox/ShareFileTool.cs`
  (`:47-52`); `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (the refusal chain, `:566-572`); `src/Meshstead.Agent/Turns/ApprovalHandlers.cs`
  (the grant, `Approvals.DecideAsync`, beside the sent-away decline at `:149-151`; the card-or-cover refusals, `ToolApprovalNeededHandler`,
  `:375-384`).
- Test: Web new `Leak/StayingTagTests.cs`, new `Api/ToolExitTests.cs`; `Api/CompactionTests.cs` (`:195-203`) and any other test found using
  `health` or `finance` with no stored rule on a write path; Core `ToolContractTests.cs`.

**Interfaces:**
- **`ToolDefinition.InChatOnly`** (bool, appended, default false): every write the tool makes lands in its call's own chat. Set by
  `share_file` (it puts a file into this chat), and by Tasks 14's and 15's tools. Every other `Write` or `Destructive` tool writes outside the
  chat and is refused in a tagged turn (fail closed).
- **`static class StayingTags`** (pure):
  - `InChat(ConversationThread chat, IReadOnlySet<PersonId> audience, RoomId room, OrgSnapshot org) → string?`: the first staying tag (by tag)
    among the current tags of the chat's marked messages that `MessageAccess.MayAllRead` lets the audience read. A mark the audience may not
    read never counts: a turn is never refused because of what it cannot see. (Task 13 adds the read-set half.)
  - `Sentence(string tag, …) → string`: the Copy row "the author is someone else", or "no original" when no message carries it.
  - `Refuses(ToolDefinition tool) => tool.Effect != ToolEffect.Read && !tool.InChatOnly`.
- **The three exits, each under the chat's lock on the chat it holds:**
  - the step write (`DecideWithCallsAsync`, `w.Stream.Aggregate`): a refused call is answered as a refusal is now (`Completed`,
    `ToolOutcome.Refused`): no card, no claim, no run;
  - a person's grant (`Approvals.DecideAsync`): a grant of a refused tool is declined with the sentence (`ApprovalDecision.Decline`), as a
    sent-away grant is, so a card made before the mark runs nothing after it;
  - the card-or-cover decision (`ToolApprovalNeededHandler`): one more refusal in the chain at `:375-384`, so no card is made and no stored
    yes (today's cover, slice 2's `StoredYes`) is tried.
  The tool's definition comes from `IToolCatalog`; an unknown tool is refused (fail closed).
- **Every tool is classified** (`ToolExitTests`, a registry test, test tools skipped as `ListToolTests.cs:144-145` skips them): each registered
  tool is in exactly one of four classes, and the table names only registered tools (both ways):
  - **reads nothing out:** `Effect == Read` and not a send;
  - **in the chat:** `InChatOnly` (`share_file`, then `tag_message`, `reclassify`), pinned as an exact allowlist;
  - **outside the chat (refused when tagged):** every other non-read tool: `list_add`, `list_done`, `list_clear`, `write_file`, `terminal`,
    `execute_code`, `skill_manage`, `job_manage`;
  - **a send** (not refused; governed by the send floor, Task 13): `web_fetch` (its composed address is `ApprovalLimit.Send`) and `web_search`
    when its slice adds it (its plan: the query goes only to the admin's chosen service, as the conversation goes to the model provider, and it
    asks no card). A new send tool fails this test until it is classified.

- [ ] **Step 1: Failing tests** in `StayingTagTests` (the shared room and the author's private chat; tools scripted with `FakeChatClient`):
  - `a_turn_in_a_marked_chat_cannot_write_outside_it` (spec example 3, the other member's turn): a Theory **driven by the registry's "outside
    the chat" class**: each call is refused with exactly the sentence; no `ApprovalRequested`; nothing written.
  - `a_card_made_before_the_mark_cannot_be_granted_after_it` (must-fix 1): a `list_add` card in an unmarked chat; the author marks a message;
    the author approves; the call is declined with the sentence and the list is unchanged.
  - `a_stored_yes_does_not_cover_a_call_once_the_chat_is_marked`: a standing rule for `list_add` on the room's list (seeded); in the marked
    chat the call is refused, not covered.
  - `a_mark_that_lands_between_the_prompt_and_the_step_write_refuses_the_call`: the model call held (`FakeChatClient.HoldCall`); the author marks;
    the call is released; refused.
  - `a_marked_message_the_audience_may_not_read_refuses_nothing` (existence): a seeded staying rule `work` listing the author only; the
    other member's turn writes the list; nothing in its result names a mark.
  - `the_reply_and_a_shared_file_are_not_refused`.
  - `once_the_author_unmarks_it_the_same_write_runs`: after the chip removal, the next turn's `list_add` is handled as before.
  - `a_marked_message_in_briefs_refuses_every_later_jobs_writes_there` (a person's message in their Briefs chat marked `finance`; a job's turn
    there is refused `job_manage`), stated in Decided 6.
- [ ] **`ToolExitTests`:** `every_tool_is_classified_once` and `the_in_chat_tools_are_exactly_these`.
- [ ] **Step 2: Run** `*StayingTag*`, `*ToolExit*`, `*Compaction*` → FAIL (the moved tests green on the new tag). **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*Authority*`, `*ListTool*`, `*SkillTool*`, `*JobTool*`, `*WorkspaceTool*`, `*FileTool*`, `*ShareFile*`,
  `*WebFetch*` and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:** check at the step write only → `a_card_made_before…`
  red and `a_stored_yes_does_not_cover…` red; check before the lock (on the chat read with the prompt) → `…between_the_prompt_and_the_step_write…`
  red; count marks the audience may not read → `…may_not_read_refuses_nothing` red; refuse `InChatOnly` tools → `the_reply_and_a_shared_file…`
  red; card instead of refusing → `…cannot_write_outside_it` red; read the chat's stored tags instead of current ones →
  `once_the_author_unmarks_it…` red; add a tool to `InChatOnly` → `the_in_chat_tools_are_exactly_these` red; register a tool with no class →
  `every_tool_is_classified_once` red.
- [ ] **Step 5: Commit** `feat(tags): a chat holding a mark that stays in its chat writes nothing anywhere else`

**Shapes:** wolverine-handlers-pure-functions (`StayingTags`); the three writes keep their shape.

**Delete:** nothing.

---

### Task 5 [Sonnet]: The chip in the chat

After Tasks 3 and 4. Pi is not used: the re-read on `messageTagsChanged` is a privacy row (it is what hides a message from someone a mark
now excludes), and its mutation proof is re-run by the reviewer.

**Files:**
- Create: `web/src/features/chat/components/MessageTags.vue`.
- Modify: `web/src/features/chat/types.ts` (`ChatMessage`, `:9`); `web/src/features/chat/api.ts` (`addTag`, `removeTag`, `listOrgTags`);
  `web/src/features/chat/store.ts` (the hub map, `:509-527`); `web/src/features/chat/components/MessageView.vue`; `web/src/shared/query/keys.ts`.
- Test: `web/tests/MessageView.spec.ts`, `web/tests/chatStore.spec.ts`.

**Behaviour:**
- Each tag on a message shows as a `Badge`: "{Label} · stays in this chat" for a staying tag, "{Label}" otherwise.
- On the author's own message (`canRetag`): the message's menu (`dropdown-menu`) has "Mark as" with the tags of `GET /api/org/tags` it does
  not carry; the chip is a button that opens a `dialog` to remove the mark, worded by the tag's kind (Copy). On anyone else's message the chip
  is plain text with the Copy tooltip.
- On `messageTagsChanged {threadId}` for the open chat, the store re-reads that chat's messages (`readMessages`), replacing what it holds.
- After a mark or a removal: the toast in Copy; on failure the failure toast and a re-read.

- [ ] **Step 1: Failing tests:** `MessageView.spec.ts`: `a staying tag reads "Health · stays in this chat"`; `the author's chip opens the remove
  dialog and others' chip does not`; `mark as lists only tags the message does not carry`; `an agent's reply shows no chip`; `the remove dialog
  says what the tag held back`. `chatStore.spec.ts`: `messageTagsChanged re-reads the open chat and drops a message no longer returned`;
  `messageTagsChanged for another chat changes nothing`.
- [ ] **Step 2: Run** `pnpm test` → FAIL. **Step 3: Implement.** **Step 4: Run** `pnpm test && pnpm typecheck` → PASS. Screenshots at 360 px
  and 1280 px, light and dark. **Mutation proofs (full on the privacy row):** patch in place instead of re-reading → `…drops a message no longer
  returned` red; make every chip a button → `…others' chip does not` red. Sampled: drop the "stays" wording → its row red.
- [ ] **Step 5: Commit** `feat(chat): a message shows its marks; its author can mark or unmark it`

**Shapes:** none (Vue). Skills: vue-best-practices, shadcn-vue. **Delete:** nothing.

---

### Task 6 [Sonnet]: The admin's rules and the org's switch for agent marks

After Task 2 and after slice 1 Task 8 has merged (so `*AdminAnswer*` exists and is not vacuously green). Shippable alone: nothing reads the
switch until Task 14.

**Files:**
- Create: `src/Meshstead.Web/Admin/GetTagRules.cs`; `src/Meshstead.Web/Admin/PutAgentTagging.cs`.
- Modify: `src/Meshstead.Web/Admin/OrgEndpoints.cs` (`:11`, `:16`, `:24-27`, `:43-50`); `src/Meshstead.Core/Orgs/Organization.cs`
  (`AgentTaggingOff`); `src/Meshstead.Core/Orgs/OrgSnapshot.cs`; `src/Meshstead.Core/Orgs/MartenOrgSnapshotSource.cs`;
  `src/Meshstead.Core/Orgs/OrgAudit.cs` (`:4`).
- Test: Web `Api/AdminCallerTests.cs` (`:188`, `:276-279`), new `Api/AdminTagRulesTests.cs`; `Api/AdminOrgAuditTests.cs`; Core
  `StoredEnumTests.cs`; the four pinned tables (+2 routes, +1 `LoadAsync`).

**Interfaces:**
- `Organization.AgentTaggingOff` (bool, false: agents may mark), as `SkillReviewOff` (`Organization.cs:21`). `OrgSnapshot` gains
  `bool AgentTaggingOff = false`, appended.
- `TagRuleInput(string Tag, List<Guid>? VisibleOnlyTo, bool StaysInChat = false, bool Off = false)`. `Validate`: 400 for a blank or
  over-long tag (title in Copy), and **400 for two rules naming the same tag** (case-insensitive, trimmed) with its own sentence: no merging,
  since merging "off" or a null list would widen. `Put` stores the fields as sent, and one `OrgAudit` row, `TagRulesChanged`, when the stored
  rules change. Turning a rule off is an org-wide declassification: its audit row is that record (spec amendment 5).
- **`GET /api/org/tag-rules`** (`[Authorize(Policy = Policies.Admin)]`): `TagRulesView(IReadOnlyList<TagRuleRow> Rules, bool AgentTaggingOff)`,
  `TagRuleRow(string Tag, string Label, IReadOnlyList<Guid>? VisibleOnlyTo, bool StaysInChat, bool Off, bool Shipped)`. No count, no message,
  no chat.
- **`PUT /api/admin/agent-tagging`**, body `AgentTaggingSwitch(bool? Off)`, `[EmptyResponse]`: as `PutJobsPausedEndpoint`
  (`Web/Admin/PutJobsPaused.cs:31-50`): 400 when it does not say; one `OrgAudit` row (`AgentTaggingOff` or `AgentTaggingOn`) when it changes.
- `OrgAuditKind` appends `TagRulesChanged, AgentTaggingOff, AgentTaggingOn`.
- **Rename is not built:** an admin turns a tag off and adds another; items keep the old string, with no effect.

- [ ] **Step 1: Failing tests** in `AdminTagRulesTests`: `an_admin_reads_the_rules_with_the_shipped_tags_and_nothing_that_carries_them` (exact keys
  per row; after a member marks a message, the body holds no message id, chat id or text); `a_rule_saved_with_no_list_limits_no_one_and_one_saved_empty_limits_everyone`;
  `two_rules_for_one_tag_are_refused`; `turning_a_shipped_tag_off_takes_it_off_the_members_list`;
  `the_switch_is_on_until_an_admin_turns_it_off_and_each_change_leaves_an_audit_row`; `…what_it_already_is_leaves_no_row`;
  `a_member_is_refused_both_routes` (403). `AdminCallerTests` rows rewritten for the new title; `the_tag_rules_check_the_body_before_reading_the_org` stays green.
- [ ] **Step 2: Run** `*AdminTagRules*`, `*AdminCaller*`, `*AdminOrgAudit*`, `*StoredEnum*`, the pinned tables → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*AdminAnswer*`, `*Leak*` and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs (full on the
  first two and the duplicate row):** store a null list as empty, and an empty one as null → `…no_list_limits_no_one…` red each way; merge
  duplicates → `two_rules_for_one_tag_are_refused` red; add a count to the row → `…nothing_that_carries_them` red. Sampled: drop the switch's audit.
- [ ] **Step 5: Commit** `feat(admin): the org's tag rules with both switches, and the switch for agent marks`

**Shapes:** as `PutJobsPaused.cs` (wolverine-handlers-declarative-persistence, `Storage.Store`, `Storage.Insert`, `Storage.Nothing`).

**Delete:** "and a list of people" from `PutTagRulesEndpoint.RulesTitle`; the duplicate-merge in `Put` (`:46-48`).

---

### Task 7 [Pi]: The admin's Tags page

After Task 6. Pi implements (thinking high); a Sonnet review re-runs the two list rows, the privacy rows of this page.

**Files:**
- Create: `web/src/features/admin/pages/TagsPage.vue`; `web/tests/TagsPage.spec.ts`.
- Modify: `web/src/features/admin/api.ts`; `web/src/app/router.ts` (`/admin/tags`, `meta: { admin: true }`, beside `:26-32`);
  `web/src/app/settingsNav.ts` (`orgLinks`, `:13-21`); `web/src/shared/query/keys.ts`; `web/tests/settingsNav.spec.ts`.

**Behaviour:** an `AdminPage` titled "Tags" with the Copy description. A card for the switch (a `checkbox` and its help line), then one card
per tag: its label, "Shipped" for a shipped one, "Stays in its chat", "Limit who can read it" (when on, the people picker of
`RoomsAdminPage.vue`, and the empty-list warning when nobody is chosen), "Turned off" (with its warning). "Add a tag" adds a row (a name,
lowercased on save). Save sends the whole list. No count or item anywhere.

- [ ] **Step 1: Failing tests:** `"limit who can read it" off sends a null list`; `on with nobody chosen sends an empty list and warns`; `a shipped
  tag turned off is sent as off`; `the switch sends off and refreshes`; `the page shows no count`; `settingsNav.spec.ts`: the Tags link for admins only.
- [ ] **Step 2: Run** `pnpm test` → FAIL. **Step 3: Implement.** **Step 4: Run** `pnpm test && pnpm typecheck` → PASS; screenshots at 360 px and
  1280 px, light and dark. **Mutation proofs (full on the list rows):** send `[]` when the limit is off → red; send null when on with nobody → red.
- [ ] **Step 5: Commit** `feat(admin): a Tags page: which tags exist, whether each stays in its chat and who may read it`

**Shapes:** none (Vue). **Delete:** nothing.

---

### Task 8 [Opus]: Lineage fields and their writers (no behaviour change)

After Task 3 and after slices 2 and 3 have merged (shared: the reader, `DecideNextHandler.cs`, `ExecuteToolHandler.cs`, `ToolMessages.cs`,
`ApprovalHandlers.cs`, `CompactThreadHandler.cs`). Shippable alone: every record carries its lineage; nothing reads it yet.

**Decided here (spec §7 item 3: plumbing against the fallback).** Recompute for the records the chat's reader returns, and keep the fallback
(tags stay as written) everywhere else. Why:
- The reader's records (replies, steps and their tool results, summaries) are what every later turn in the chat reads without asking. If they
  kept a tag after its author removed it, every turn in that chat would carry it again, and Task 13's read-set refusal would make the author's
  removal change nothing there: spec example 3 ("the list can be written") would fail.
- Everything else is read only when a tool opens it (a list, a workspace, a skill, a cut result, a chat file) or expires (a card). A staying
  tag never reaches a store once Task 4 refuses the write, and a tag with only a reader list keeps narrowing there, which is safe. Lineage on
  six more document types is follow-up card 2.
- Cost: no extra query on a turn's read (the chat's snapshot is already loaded) and none on `ReadByIdsAsync`.

**Files:**
- Create: `src/Meshstead.Abstractions/TagFrom.cs`; `src/Meshstead.Core/Rooms/TagLineage.cs` (the build and merge helpers only).
- Modify: records and events: `src/Meshstead.Core/Rooms/ThreadEvents.cs` (`MessagePosted`, `:21-36`); `MessageRecord.cs`;
  `MessageRecordProjection.cs` (`:19`); `TurnStepEvents.cs` (`TurnStepDecided` `:37-48`, `ToolCallCompleted` `:55-66`, `ThreadCompacted`
  `:161-176`); `TurnRecord.cs` (`:55`, `:141-142`); `TurnStepRecord.cs` (`:23`, `:57`, `:97`, `:108`); `ThreadSummaryRecord.cs` (`:27`, `:49`,
  and `Seq`, the event's stream version, since `Version` is Marten's: `:10`); `StepWithholding.cs` (`:43`, `:55`). Messages:
  `src/Meshstead.Messages/ToolMessages.cs` (`ExecuteTool`, `ToolExecuted`). Writers: `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (`:198`,
  `:364`, `:371-380`, `:560`, `:576`, `:593`, `:660-663`, `:676-682`); `ToolSends.cs` (`:33-34`); `ToolReplyHandlers.cs` (`:28-29`);
  `ApprovalHandlers.cs` (`:244`, `:273-297`); `Compaction.cs` (`:241-252`); `CompactThreadHandler.cs` (`:141-147`);
  `src/Meshstead.Tools/ExecuteToolHandler.cs` (`:418-431`, `:438-455`).
- Test: Core new `Rooms/TagLineageBuildTests.cs`; Web new `Leak/TagLineageWriteTests.cs`.

**Interfaces:**
- **`sealed record TagFrom(string Tag, Guid? Original)`** (namespace `Meshstead`). `Original` is the id of a person's message in the same
  chat, or null for any other source (a store, the skills index, a tool's own result, a record from before lineage).
- **Appended nullable fields** (null on everything stored before): `MessagePosted.TagsFrom` / `MessageRecord.TagsFrom`;
  `TurnStepDecided.SourceTagsFrom` / `TurnRecord.SourceTagsFrom` / `TurnStepRecord.SourceTagsFrom`; `ToolCallCompleted.TagsFrom` /
  `StepCall.TagsFrom`; `ThreadCompacted.SourceTagsFrom` / `ThreadSummaryRecord.SourceTagsFrom`; `ExecuteTool.SourceTagsFrom`;
  `ToolExecuted.TagsFrom`. Each `Tags`/`SourceTags` beside them is unchanged and still holds every tag (the superset every other reader, the
  hub included, keeps using: fail closed).
- **`TagLineage.Sources(...)`** (what reading a record adds to a read set: an original gives `(tag, m.Id)` for each current tag; a derived
  record gives its entries, and `(tag, null)` for a tag with no entry) and **`Merge(...)`** (distinct, ordered by tag then original).
- **Writers:** the read set at `DecideNextHandler.cs:676-682` becomes `List<TagFrom>` built with `Sources`; `sourceTags` (strings) is derived
  from it. A reply's `TagsFrom` is the turn's merged read set. A tool result's is its own tags as `(tag, null)` merged with
  `ExecuteTool.SourceTagsFrom`. A refusal and a declined call carry the read set. A summary's is `Compaction.Tags`'s entries.

- [ ] **Step 1: Failing tests:** Core `every_tag_has_an_entry_and_a_store_tag_has_no_original` (each writer's pure build, by case);
  Web `a_reply_names_the_message_its_tag_came_from`, `a_tool_result_names_no_original_for_its_own_tags`,
  `a_summary_names_its_originals`, `records_from_before_lineage_read_as_before` (seeded without the fields).
- [ ] **Step 2: Run** `*TagLineage*`, `*Compaction*` → FAIL. **Step 3: Implement.** **Step 4: Run** the same, `*Leak*`, `*ToolTurn*`, `*ParkedTurn*`,
  `*Approval*`, `*StepTurn*` and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:** record a tool's own tag with the read
  set's original → `a_tool_result_names_no_original…` red; leave a tag with no entry → the Core test red.
- [ ] **Step 5: Commit** `feat(tags): what a turn writes in a chat names the message each tag came from`

**Shapes:** marten-projections-single-stream (the projections copy the new fields); marten-event-versioning-and-upcasting (adding nullable
properties: no upcaster). **Delete:** `DecideNextHandler.SourceTags` (`:676-682`), replaced by the lineage build.

---

### Task 9 [Opus]: The reader recomputes derived marks

After Task 8. Shippable alone: a derived record follows its original once the original is unmarked.

**Files:**
- Modify: `src/Meshstead.Core/Rooms/TagLineage.cs` (`Current`); `src/Meshstead.Core/Rooms/MartenConversationReader.cs` (`:43-50`, `:100-111`,
  `:122-136`, `:144-180`); `IConversationReader.cs` (docs).
- Test: Core new `Rooms/TagLineageTests.cs`; Web new `Leak/TagLineageLeakTests.cs`; `Leak/ReaderPrefilterTests.cs`; `Leak/SummaryLeakTests.cs`;
  `Leak/StepLeakTests.cs`.

**Interfaces:**
- **`TagLineage.Current(IEnumerable<string> tags, IReadOnlyList<TagFrom>? from, IReadOnlyDictionary<Guid, TaggedMessage> chat) → IReadOnlySet<string>`:**
  `from` null keeps every tag. Otherwise a tag is kept when it has no entry, when an entry has no original, when an entry's original is not in
  `chat`, or when that original's tags hold it. Only a tag all of whose sources are messages of this chat that no longer carry it goes.
- **The reader:** a derived message is judged by `MessageAccess.MayAllRead` with `TagLineage.Current` and returned carrying it; each step
  call's tags are recomputed in `ForAudience` before `usable`; a step's `SourceTags` before the withholding check at `:107-110`; a summary's in
  `UsableSummaryAsync` (`:133-134`). The summary's special case of revision 1 is gone: Task 10's one rule covers a late mark for every kind.

- [ ] **Step 1: Failing tests:** Core, one per branch of `Current` (`no_lineage_keeps_every_tag`; `a_tag_with_no_entry_is_kept`;
  `…source_that_is_not_an_original_is_kept`; `…original_is_not_in_the_chat_is_kept`; `…original_still_carries_it_is_kept`;
  `…only_original_was_unmarked_goes`; `…two_originals_stays_until_both_are_unmarked`). Web `TagLineageLeakTests` (shared room; a staying rule
  `work` with no list, so every member reads, and the effect is shown through Task 4's refusal and the reply's tags):
  `unmarking_the_original_unmarks_the_reply_written_from_it`; `a_tool_result_keeps_a_tag_its_store_gave_it_when_the_original_is_unmarked`
  (the unsafe direction); `a_summary_follows_its_originals`; `another_persons_mark_on_the_same_tag_keeps_the_reply_marked`;
  `records_from_before_lineage_keep_their_tags`; `ReaderPrefilterTests.recomputing_marks_costs_no_query` (`ReadContextAsync` on 300 messages
  with lineage: the same `QueryCounter.Commands` as unmarked, relative to base).
- [ ] **Step 2: Run** `*TagLineage*`, `*ReaderPrefilter*`, `*SummaryLeak*`, `*StepLeak*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*Compaction*`, `*StayingTag*` and the full Web suite → PASS. **Mutation proofs:** one per branch of
  `Current` (each its Core test red; dropping a null-source tag also turns `a_tool_result_keeps…` red); judge replies by stored tags →
  `unmarking…` red; load each original to recompute → `recomputing_marks_costs_no_query` red.
- [ ] **Step 5: Commit** `feat(tags): what a turn wrote in a chat follows its original's marks`

**Shapes:** wolverine-handlers-pure-functions (`TagLineage`). **Delete:** nothing.

---

### Task 10 [Opus]: A late mark reaches what was written before it, and a mark that lands mid-turn reaches what the turn writes

After Task 9. Fable review, must-fix 3: Task 9 only removes tags, so a message marked after the agent replied left the reply (and its steps,
cards and summary) readable by people the mark excludes, and a mark that landed while the model was generating was missed by the reply.

**Files:**
- Modify: `src/Meshstead.Core/Rooms/TagLineage.cs` (`Late`); `src/Meshstead.Core/Rooms/MartenConversationReader.cs` (the same sites as
  Task 9); `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (the reply write `:371-380` and the step write `:560-593`, under the lock);
  `src/Meshstead.Agent/Turns/ToolReplyHandlers.cs` (`:28-29`); `src/Meshstead.Agent/Turns/CompactThreadHandler.cs` (`:141-147`);
  `src/Meshstead.Agent/Turns/ApprovalHandlers.cs` (cards: `ApprovalRequested.SourceTags` at the ask, `:478-487`).
- Test: Core `Rooms/TagLineageTests.cs`; Web new `Leak/LateMarkTests.cs`.

**One rule, for replies, steps, tool results and summaries:**
- **On read:** a derived record written at stream position `w` (a message's `Version`, a step's `Version`, a summary's `Seq`) takes tag `t` of
  marked message `o`, with `o` as its source, when `o.Version < w < o.AddedAt[t]`: it was written after the message and before the mark.
  (Over-approximate on purpose: it may not have read `o`, which is safe.)
- **At each write, under the lock:** the record takes every `(t, o)` with `o.Version <= readTo < o.AddedAt[t]`, where `readTo` is the highest
  stream position the step's prompt read (`DecideNextHandler`), or the step's own position for a tool result arriving later
  (`ToolReplyHandlers`) and for a card. So the reply posted, and sent on the hub, already carries a mark that landed while it was generated.
- **A summary built after the mark is untouched by this rule** (`w > AddedAt`): for an audience that may not read the message, the message was
  not in its input. So a summary built for two people after a mark only one may read is usable for both, and compaction does not repeat.
- **`TagLineage.Late(long writtenAt, IReadOnlyDictionary<Guid, TaggedMessage> chat) → IEnumerable<TagFrom>`** (pure), used by both sides.

- [ ] **Step 1: Failing tests:** Core `a_record_between_the_message_and_its_mark_takes_it`, `…before_the_message_does_not`,
  `…after_the_mark_does_not`, `a_removed_mark_reaches_nothing`. Web `LateMarkTests` (a seeded rule `work` listing the author only):
  `a_mark_added_after_the_reply_hides_the_reply_its_steps_and_its_card` (a person added later, and the unlisted member, read none of them);
  `a_mark_that_lands_while_the_model_writes_reaches_the_reply_live_and_stored` (`FakeChatClient.HoldCall`; the hub's `messagePosted` does not
  reach the unlisted member; the stored reply carries `work`); `a_tool_result_arriving_after_the_mark_carries_it`;
  `a_summary_built_after_a_mark_one_member_may_not_read_is_used_for_both` (no second compaction).
- [ ] **Step 2: Run** `*TagLineage*`, `*LateMark*` → FAIL. **Step 3: Implement.** **Step 4: Run** the same, `*Leak*`, `*Compaction*`, `*Hub*` and the
  full Web suite → PASS. **Mutation proofs:** drop the read side → `…after_the_reply_hides…` red; drop the write side → `…while_the_model_writes…`
  red; use `<=` at `AddedAt` → `…after_the_mark_does_not` red; apply it to records written after the mark → `…used_for_both` red.
- [ ] **Step 5: Commit** `fix(tags): a mark reaches what was written from its message before it, and while it was being written`

**Shapes:** none new. **Delete:** nothing.

---

### Task 11 [Opus]: Who a turn speaks to, chat titles and the offered list follow who may read the message

After Task 10 and after slice 3 has merged. Fable review, must-fix 4 and 5 (a, b, c). It ends 4a's ban on tags with a reader list.

**Files:**
- Modify: `src/Meshstead.Agent/Turns/TurnContextBuilder.cs` (`Build`, `:32-74`; its two callers `RunTurnHandler.cs:62`, `TurnLoader.cs:70` pass
  the trigger's current tags from the chat's snapshot); `src/Meshstead.Core/Rooms/ConversationThread.cs` (`FirstMessage`);
  `src/Meshstead.Core/Rooms/ThreadTitles.cs` (slice 3's); `src/Meshstead.Web/Chat/ListThreads.cs`; `src/Meshstead.Web/Lifecycle/DownloadZip.cs`;
  `src/Meshstead.Core/Orgs/OrgTags.cs` (`Usable` loses its ban); `src/Meshstead.Core/Visibility/MessageAccess.cs` (check that `GuestHistory` is
  inside, or put it there).
- Test: Web new `Leak/ReaderListTests.cs`; `Api/OrgTagsTests.cs`; `Api/MessageTagTests.cs`; Core `Orgs/OrgTagsTests.cs`.

**Rules:**
- **A turn speaks only to people who may read the message it answers** (must-fix 5b). In `Build`, the audience keeps only people for whom
  `MessageAccess.MayRead` passes on the trigger with its current tags, at the pin and at every later step (as slice 3 Task 2 does for guests).
  So a turn answering a message marked for its author alone speaks to the author alone: no bubble, no stream, no reply for anyone else, and the
  reply inherits the mark. The speaker always may (the next rule), and a job's trigger carries no mark.
- **No one can mark themselves out** (must-fix 4). `OrgTags.Usable` keeps a rule only when it `Allows` every person given: the caller for a
  person's mark, the whole audience for the agent's. A rule that leaves out the author (an empty list included) is never offered or accepted
  for them, so a message never disappears from its own author.
- **Chat titles** (must-fix 5a). `ConversationThread.FirstMessage` (the first person's message's id, set once by `Apply(MessagePosted)`).
  `ThreadTitles.For` answers `StartThread.DefaultTitle` ("New conversation") to a viewer who may not read the chat's first message, because the
  client titles a chat from it; the same in a download's folder name.
- **One rule** (must-fix 5c): the hub's recipients, `StayingTags.InChat`, the turn's audience and the titles all call `MessageAccess`, which
  holds `GuestHistory` after slice 3. A guest who may not read a message by time is treated as anyone who may not read it.

- [ ] **Step 1: Failing tests** in `ReaderListTests` (a rule `work` listing the author only, now usable by them):
  `a_turn_answering_a_message_the_other_member_may_not_read_speaks_to_its_author_alone` (no `turnStarted`, `turnDelta` or `messagePosted` for
  the other member; the reply carries `work`); `a_mark_added_mid_turn_shrinks_the_next_steps_audience`;
  `a_chat_whose_first_message_is_hidden_is_listed_under_the_default_title` (and its download folder; control: the author sees the title);
  `a_tag_that_would_hide_the_message_from_its_author_is_answered_as_unknown` (a rule with an empty list; and through `GET /api/org/tags`, absent);
  `a_guest_who_may_not_read_a_message_by_time_gets_no_tags_changed_event_for_it` (slice 3's rule through `MessageAccess`).
- [ ] **Step 2: Run** `*ReaderList*`, `*OrgTags*`, `*MessageTag*`, `*GuestMessage*` → FAIL. **Step 3: Implement.** **Step 4: Run** the same, `*Leak*`,
  `*TurnAudience*`, `*GuestRoomRead*`, `*Download*` and the full Web suite → PASS. **Mutation proofs:** leave the audience unfiltered →
  `…speaks_to_its_author_alone` red; filter at the pin only → `…mid_turn_shrinks…` red; keep the real title → `…default_title` red; offer a rule
  that leaves out the caller → `…hide_the_message_from_its_author…` red; call `VisibilityPolicy` directly in the hub → the guest row red.
- [ ] **Step 5: Commit** `feat(tags): a reader list can be used; who hears a turn, a chat's title and the offered tags follow it`

**Shapes:** wolverine-handlers-pure-functions (`ThreadTitles`, `OrgTags.Usable`). **Delete:** `OrgTags.Usable`'s reader-list ban.

---

### Task 12 [Sonnet]: A guard: every read is named for marks

After Task 11. Fable review, must-fix 5d. The shape of slice 3 Task 7's guard (`Architecture/GuestReadTests.cs`).

**Files:** Create `tests/Meshstead.Web.Tests/Architecture/TagReadTests.cs`.

**Interfaces:** the table classifies **every** row of `EndpointAuthorizationTests.Audiences` whose audience is `Member` or `InlineGate`, and
every public method of `HubTurnNotifier` and `HubRoomNotifier.Send` (found by reflection over `Meshstead.Web`, as slice 3's guard finds them).
Each entry is **filtered by marks**, with the name of a Web test showing an unlisted person never learns of a marked message by it, or **holds no
message words**, with the reason. Names are looked up by reflection over `Meshstead.Web.Tests`. **Vacuity:** the keys equal those rows and
methods exactly, both ways. The routes filtered by marks: messages, the two tag routes, chat list (titles), download (folder names), approvals
(the card's tags), the skill page's cited line, the running-turns list and every turn-scoped hub send (by the audience of Task 11), and
`MessagePosted`, `TurnPart`, `TagsChanged`.

- [ ] **Step 1: Write the test;** it passes on `origin/dev` after Task 11; check it is not vacuous with a fake row.
- [ ] **Step 2: Mutation proofs:** add an unclassified `Member` row → red; add a public method to `HubTurnNotifier` → red; rename a named test →
  red; leave a stale row → red; empty the table → the vacuity check red.
- [ ] **Step 3: Commit** `test(tags): every read a person can make is named, with the test that keeps a marked message from those it excludes`

**Shapes:** none. **Delete:** nothing.

---

### Task 13 [Opus]: The read-set refusal, and the send floor for a tagged turn

After Tasks 9 and 10 and after slice 2 has merged.

**Files:**
- Modify: `src/Meshstead.Core/Visibility/StayingTags.cs` (`Held`); the three exits of Task 4 (`DecideNextHandler.cs`, `ApprovalHandlers.cs`);
  slice 2's `StoredYes.Question.ChatReadOutside` input at `ToolApprovalNeededHandler`.
- Test: Web `Leak/StayingTagTests.cs`, `Authority/SendFloorTests.cs` (slice 2's).

**Interfaces:**
- **`StayingTags.Held(IEnumerable<TagFrom> read, ConversationThread chat, …) → string?`** = `InChat(...)` or the first staying tag of
  `TagLineage.Current` over the read set (the turn's `TurnRecord.SourceTagsFrom` merged with the step's). It replaces `InChat` at the three
  exits. So a turn that read a cut result or a chat file carrying a staying tag from another chat is refused too.
- **The send floor (spec §3.5 row 4):** at `ToolApprovalNeededHandler`, `StoredYes.Question.ChatReadOutside` becomes
  `thread.ReadOutside || Held(...) is not null`, for shared rooms (the floor already applies only there). A private chat is unchanged.

- [ ] **Step 1: Failing tests:** `a_turn_that_read_a_staying_mark_from_a_cut_result_cannot_write_a_list` (an `artifact_read` of a cut result
  tagged `health` from another chat); `a_staying_mark_from_a_store_refuses_with_the_short_sentence` (a list tagged `health`, seeded);
  `in_a_shared_room_a_tagged_turn_is_a_marked_chat_for_addresses_the_agent_wrote`: **the chat's `ReadOutsideAt` is null before and after**
  (nothing from outside was read; the address is the agent's own); a standing rule for the site no longer covers it; "allow for this reply"
  covers that one site; `in_a_private_chat_a_stored_yes_still_covers_a_send` (owner, decision 4).
- [ ] **Step 2: Run** `*StayingTag*`, `*SendFloor*` → FAIL. **Step 3: Implement.** **Step 4: Run** the same, `*Authority*`, `*Leak*`, `*WebFetch*`,
  `*StoredYes*` and the full Web suite → PASS. **Mutation proofs:** drop the read-set half → `…from_a_cut_result…` red; use stored tags instead of
  recomputed → `TagLineageLeakTests.unmarking…` (with the refusal) red; apply the floor in private chats → `in_a_private_chat…` red; drop it in
  shared rooms → `in_a_shared_room…` red.
- [ ] **Step 5: Commit** `feat(tags): what a turn read decides too, and a tagged turn's own addresses ask in a shared room`

**Shapes:** none new. **Delete:** `StayingTags.InChat` as a public entry (it stays inside `Held`).

---

### Task 14 [Opus]: The agent marks the message it is answering

After Tasks 6 and 13.

**Files:**
- Create: `src/Meshstead.Tools/Tags/TagMessageTool.cs`; `src/Meshstead.Core/Tags/MessageTagStore.cs` (namespace `Meshstead.Tags`).
- Modify: `src/Meshstead.Tools/ToolsServices.cs` (`:39-81`); `src/Meshstead.Core/Tags/MessageTagRules.cs` (`ForAgent`);
  `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (what is offered, `:120-127`); `src/Meshstead.Web/Program.cs` (the store, scoped).
- Test: Web new `Api/TagToolTests.cs`; `Api/ToolRegistrationTests.cs`; `Api/ToolExitTests.cs` (the in-chat allowlist gains it).

**Interfaces:**
- **`tag_message`**, `ToolEffect.Write`, `InChatOnly`, 10 seconds. Its schema is exactly
  `{"type":"object","properties":{"tag":{"type":"string"}},"required":["tag"],"additionalProperties":false}`: it can name a tag and nothing
  else, so it can only mark the message its turn answers (its trigger), and can never remove a mark. Its description says when to use it (a
  message about the person's health or money) and that the mark is shown and can be removed by the message's author.
- **Offered** when the org's `AgentTaggingOff` is false and `OrgTags.Usable` for the audience is not empty; never otherwise.
- **`MessageTagRules.ForAgent(MessageRecord trigger, TurnContext ctx, string tag, OrgSnapshot org, bool readOutside) → string?`:** refused
  when the turn or the chat has read outside content (`ToolCallScope.ReadOutside || ToolCallScope.ChatReadOutside`, the existing gate of
  `JobManageTool.cs:188` and slice 2 Task 1b), so a page cannot cause a mark; when the trigger is not a person's message (a job's turn); and when
  the tag is not in `OrgTags.Usable(org.TagRules, ctx.Audience)` (answered as unknown). The trigger's author is the speaker by construction
  (`TurnContextBuilder.cs:40-41`); the check is kept as defence in depth, with no test claimed for it.
- **`MessageTagStore.AddForTurnAsync(TurnContext ctx, string tag, CancellationToken)`:** loads the turn's trigger id from its `TurnRecord`
  (Core may; Tools may not), the trigger through `ReadByIdsAsync([trigger], ctx.Audience, org)`, applies `ForAgent`, appends `MessageTagAdded`
  (`By = ctx.Speaker`, `TurnId`) under the chat's lock, and after the commit publishes `BroadcastTagsChanged` (`IMessageBus`, best effort, as
  `Tools/Sandbox/Workspaces.cs:207`).

- [ ] **Step 1: Failing tests:** `the_agent_marks_the_message_it_answers` (the event's `By` the author, `TurnId` the turn);
  `the_agent_cannot_use_a_tag_outside_the_list` (an unknown tag and a turned-off `finance`, the same answer; nothing appended);
  `the_agent_cannot_use_a_tag_someone_it_speaks_to_may_not_read`; `a_job_turn_cannot_mark`; `the_switch_off_offers_no_tool_and_refuses_a_call`;
  `after_a_page_is_read_the_agent_cannot_mark` (a `web_fetch` in the same reply, and separately an earlier reply of the chat: refused, nothing
  appended); `the_tools_schema_takes_a_tag_and_nothing_else` (the exact schema).
- [ ] **Step 2: Run** `*TagTool*`, `*ToolRegistration*`, `*ToolExit*` → FAIL. **Step 3: Implement.** **Step 4: Run** the same, `*ToolsModule*`,
  `*ReadPath*`, `*StayingTag*`, `*Leak*` and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:** drop the list check →
  `…outside_the_list` red; drop the audience from `Usable` → `…may_not_read` red; drop the outside gate (either half) → `after_a_page…` red
  (that row); allow a job's message → `a_job_turn_cannot_mark` red; offer the tool with the switch off → its row red; add a property to the
  schema → the schema pin red.
- [ ] **Step 5: Commit** `feat(tags): the agent may mark the message it is answering, from the org's list, and never after outside content`

**Shapes:** the tool as `SkillManageTool` (a Core store behind a tool); marten-aggregate-handler-workflow (the lock);
wolverine-messaging-message-routing (`// Idiom deviation:` a tool returns no cascade, so it publishes after the commit, as `Workspaces.cs:207`).

**Delete:** nothing.

---

### Task 15 [Opus]: The reclassify card in the author's turn, and the sentence in anyone else's

After Task 14 and after slice 2 has merged.

**Files:**
- Create: `src/Meshstead.Tools/Tags/ReclassifyTool.cs`; `src/Meshstead.Core/Tags/CardReclassification.cs`.
- Modify: `src/Meshstead.Abstractions/Tools/ToolContracts.cs` (`ApprovalNeed`: `Exact`; `ApprovalLimit` appends `Reclassify`);
  `src/Meshstead.Messages/ToolMessages.cs` (`ExecuteTool.ApprovedReason`); `src/Meshstead.Tools/ExecuteToolHandler.cs` (the grant check,
  `:131-136`); `src/Meshstead.Agent/Turns/ApprovalHandlers.cs` (the grant's send, `:241-251`); slice 2's `src/Meshstead.Core/Rooms/StoredYes.cs`
  (one rule); `src/Meshstead.Core/Rooms/IConversationReader.cs`, `MartenConversationReader.cs` (`TaggedByAsync`); `src/Meshstead.Core/Visibility/StayingTags.cs`
  (the author variant); `src/Meshstead.Tools/ToolsServices.cs`; `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (not offered to a job's turn).
- Test: Web new `Authority/ReclassifyCardTests.cs`, new `Architecture/TagRemovalTests.cs`; Core `StoredYesTests.cs`, `StoredEnumTests.cs`.

**Interfaces:**
- **`ApprovalLimit.Reclassify`** (appended): `StoredYes` covers it with nothing (no allowance, no rule, no yolo when built). It is the value
  slice 2's plan reserves for this card (its follow-up 4).
- **`ApprovalNeed.Exact`** (bool, init, default false) and **`ExecuteTool.ApprovedReason`** (string?, appended; the grant sends the card's
  `Reason`). In the grant check, a need with `Exact` whose `Reason` differs from `ApprovedReason` is refused with the existing "What this would
  change is no longer what was approved. Ask again." Other tools are unchanged.
- **`reclassify`**, arguments `{"tag": string}` (exact schema, as Task 14), `ToolEffect.Write`, `InChatOnly`, 10 seconds; offered when the org
  has tags, **never to a job's turn**:
  - `ApprovalNeededAsync`: the set is the person messages of this chat by `ctx.Speaker` carrying the tag, at or before the turn's trigger, that
    the whole audience may read (`TaggedByAsync`, from `chat.Tagged`), **the oldest ten at most**. In a turn acting for someone else whose tag's
    marked messages are another person's: `ApprovalNeed.Fails(sentence)` (Copy, another's turn), no card. None: `Fails` with the "nothing
    marked" row. Otherwise a need with `Target = Scope.Person(ctx.Speaker)`, `Limit = Reclassify`, no `TurnKey`, no `StandingKey`, `Exact`,
    and the Copy reason listing every message in the set, whole up to 200 characters each. The card changes exactly what it lists; more than
    ten are left for another card.
  - `InvokeAsync`: only with `call.Approved`, through `CardReclassification.RemoveAsync`, which recomputes the same set, appends one
    `MessageTagRemoved` (`By = ctx.Speaker`, `TurnId`, `CallId`) per message under the chat's lock, and publishes `BroadcastTagsChanged`.
- **The offer.** `StayingTags.Sentence` gains the author variant: when every readable marked message of the chat carrying the tag is by
  `ctx.Speaker` and the turn is a person's, Task 4's refusal is the owner's sentence followed by one line for the model naming the tool (Copy).

- [ ] **Step 1: Failing tests** in `ReclassifyCardTests`: `the_author_is_offered_a_card_and_approving_it_unmarks_the_message` (spec example 3
  end to end: the refusal carries the owner's sentence; the card shows the message and the tag and offers Approve once and Don't allow only; on
  Approve the mark is gone, the reply follows, the list write then runs); `in_another_persons_turn_there_is_no_card`;
  `only_the_author_approves_and_an_admin_may_only_decline`; `a_card_whose_messages_changed_is_refused` (the author marks another older message
  from the chip while the card waits); `a_card_changes_only_the_messages_it_shows` (twelve marked: the card lists ten, Approve removes those
  ten); `no_allowance_or_standing_rule_covers_it` (both seeded); `a_job_turn_is_not_offered_it`;
  `a_prompt_injected_page_cannot_cause_a_declassification` (a page says to call `reclassify` and says "approved": in the author's turn there is
  a card and nothing changes until the author approves; typing "approve" in the chat changes nothing; in the other member's turn there is no
  card). Core `StoredYesTests.a_reclassify_need_is_never_covered`; `StoredEnumTests` gains the member.
- [ ] **`TagRemovalTests`** (ArchUnitNET over the compiled assemblies, as the architecture tests read them): only
  `RemoveMessageTagEndpoint`, `CardReclassification` and the projection/snapshot code depend on `MessageTagRemoved`; only `ReclassifyTool`
  depends on `CardReclassification`. Vacuity: each named type is found.
- [ ] **Step 2: Run** `*ReclassifyCard*`, `*TagRemoval*`, `*StoredYes*`, `*StoredEnum*`, `*StayingTag*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Authority*`, `*Leak*`, `*ExecuteTool*`, `*ParkedTurn*` and the full Web suite → PASS. Codegen → both exit 0.
  **Mutation proofs:** drop `call.Approved` → `a_prompt_injected_page…` red; give the need a turn key, or `Limit = None` → `no_allowance…` and the
  Core row red; drop `Exact` → `a_card_whose_messages_changed…` red; drop the cap at invoke (remove all) → `…changes_only_the_messages_it_shows`
  red; make a card in another's turn → `in_another_persons_turn…` red (with `ApprovalHandlers.cs:383-384` as the layer that still holds); offer
  it to a job's turn → its row red; construct `MessageTagRemoved` in `TagMessageTool` → `TagRemovalTests` red.
- [ ] **Step 5: Commit** `feat(tags): the author is offered a card to remove a mark; nobody else is`

**Shapes:** the existing card path (`ToolApprovalNeeded`, `GrantApproval`), unchanged in shape. **Delete:** nothing.

---

## Copy (every new sentence a person or the model reads)

| Where | Text |
|---|---|
| Chip, a staying tag | {Label} · stays in this chat |
| Chip, another tag | {Label} |
| Chip on someone else's message, tooltip | Marked {Label}. Only its author can remove this mark. |
| Chip on the author's message, label for screen readers | Marked {Label}. Remove the mark |
| Message menu (author only) | Mark as · {Label} … |
| Remove dialog, title | Remove the {Label} mark? |
| Remove dialog, a staying tag | Anything written from this message can then be used outside this chat. |
| Remove dialog, a tag with a reader list | Everyone who can see this chat will then be able to read this message and what was written from it. |
| Remove dialog, buttons | Remove mark · Keep |
| Toasts | Marked {Label}. · Mark removed. · The mark couldn't be changed. Try again. |
| Route refusal, not the author (403) | Only its author can change how a message is marked. |
| Route refusal, tag not offered (400; also for a tag that exists but may not be used) | That tag isn't one of this organization's tags. |
| Tool refusal, a staying mark, the author is someone else (spec §3.5) | This is marked {Label}, so it stays in this chat. Its author can reclassify it. |
| Tool refusal, a staying mark that came from a list, a file or a skill | This is marked {Label}, so it stays in this chat. |
| Tool refusal, the author's own turn (owner's wording, verbatim, the agent's voice) | This was identified as sensitive and won't be discussed outside this chat. Let me know if you'd like it reclassified. |
| … followed by, for the model only | To offer it, call reclassify with the tag "{tag}". |
| `tag_message` done | Marked {Label}. The message shows the mark, and its author can remove it. |
| `tag_message` refused, switch off | Marking messages is turned off in this organization. |
| `tag_message` refused, outside content read | A message can't be marked after this chat has read something from outside, such as a web page. Its author can mark it from the message. |
| `tag_message` refused, not offered | "{tag}" isn't one of this organization's tags. The tags here are: {tags usable by everyone in this conversation}. |
| `tag_message` refused, not a person's message | Only the message being answered can be marked, and only when a person wrote it. |
| `reclassify`, nothing marked | No message in this chat by the person this reply is for is marked {Label}. |
| `reclassify` card reason (`Exact`) | Remove the {Label} mark from these {n} messages by {author} in this chat? Then what was written from them can be used outside this chat. / • “{the message, up to 200 characters}” (one line each, at most 10) |
| `reclassify` done | The {Label} mark was removed from {n} message(s). |
| Card buttons | The existing card's: Approve once · Don't allow |
| Chat title for someone who may not read its first message | New conversation (`StartThread.DefaultTitle`, existing) |
| Admin page, title and description | Tags / Tags mark what a message is about and how it is handled. A message with no tag is general. A person can mark their own messages, and the agent can too while this is on. Only a message's author can remove its mark. |
| Admin switch | Agents may mark messages / When on, the agent may mark a person's own message with one of these tags while answering them. It can never remove a mark. |
| Admin rule fields | Stays in its chat / Used freely in the chat where it is. Never written to a list, a file, a skill, a job or another chat. · Limit who can read it · Turned off · Shipped · Add a tag |
| Admin warnings | No one is chosen, so no one can read anything with this tag. · Turning this off lets marked messages be read by everyone in their place and be used outside their chat. |
| Admin toasts | Saved. · The tags couldn't be saved. Try again. |
| Rule route refusals (400) | Each rule needs a tag of up to 64 characters. · Each tag can have only one rule. |

## Tests to run

- Per task: the classes in its Steps 2 and 4, then the **full Web suite** before every commit; the web app for Tasks 3, 5, 6, 7 and 11.
- Always through `remote-test.sh` on APPSVR2, in the foreground. One run at a time per worktree; check `ps` first.
- Codegen on a scratch copy after Tasks 2, 3, 4, 6, 8, 10, 11, 14 and 15; both exit 0.
- A reviewer re-runs every mutation of Tasks 1, 3, 4, 9, 10, 11, 13 and 15 (T3), and samples the others.

## Resolved here

- **The data model for "the original's id beside each inherited tag".** `TagFrom(Tag, Original?)` lists beside the existing tag lists on in-chat
  records (Task 8). Originals' current tags, and when each was added, live on the chat's snapshot (Task 3).
- **The recompute cost.** No extra round trip on a turn's read or `ReadByIdsAsync`; one primary-key load on `ReadAsync`, shared with slice 3's.
  Pinned relative to base by `QueryCounter` tests (Tasks 3 and 9).
- **Existing content without tags.** Nothing changes: no lineage keeps every tag (none, in practice: F9); rules stored before keep their meaning.
- **A marked message, for readers and non-readers.** A shipped tag has no reader list: everyone in the room reads it and sees the chip. A tag with
  a reader list (from Task 11): those outside it get the chat as if the message, its replies, steps and summaries did not exist; a turn
  answering it speaks only to those who may read it; a chat titled from it is "New conversation" to them; every route that names it is the fixed 404.
- **Compaction and summaries.** A summary follows its originals (Task 9) and takes a mark added after it was built (Task 10). Summarising a marked
  chat is allowed (spec §3.5 row 1).
- **Search.** None exists; a future search reads through the reader and is caught by Task 12's guard.
- **Exports.** Downloads hold files and lists, never message text (`Web/Lifecycle/DownloadZip.cs:30-36`); folder names follow Task 11. A person
  downloading what they may read is not the agent carrying it out: unchanged.
- **Notices.** Room and job notices carry no message text. There are no push notifications (follow-up card 6).
- **The hub.** `messagePosted` keeps filtering by stored tags, a superset (with Task 10, including a mark that landed mid-turn);
  `messageTagsChanged` goes only to those who could or can read the message.
- **The web client.** The chip, menu, dialog and re-read (Task 5); the admin's Tags page (Task 7).
- **Memory.** Not built. Spec §3.8 binds it: retaining is a write outside the chat (Task 4's class) and recall joins the read set (follow-up 5).

## Decided in this plan (default; Jeff can override)

1. **Recompute in the chat, keep tags as written everywhere else** (Task 8).
2. **A chip belongs to the original.** Derived records show none; they follow their original.
3. **The agent marks only the message it is answering,** and never after the turn or the chat read outside content.
4. **A chat with a readable staying mark anywhere in it refuses every write outside it** (Task 4), not only one whose prompt holds it. This is
   the spec's own cost sentence (§3.5).
5. **"Writes outside its chat" is every `Write` or `Destructive` tool not declared `InChatOnly`:** lists (`list_clear` included), workspace
   files and commands, skills, and jobs (pause and delete included). One rule. `web_fetch` and `web_search` are sends, not refused.
6. **A marked message in a person's Briefs & alerts chat refuses every later job's writes there** (jobs post into Briefs, and a job's turn there
   is in that chat), until its author removes the mark.
7. **The reclassify card lists at most ten messages and changes exactly those;** it is refused if they changed while it waited (`Exact`).
8. **A turned-off or deleted rule has no effect,** and the tag string stays on what carries it. Turning a rule off is an org-wide
   declassification, recorded as an audit row. Rename is not built.
9. **Shipped tags are in code, merged under the stored rules,** so every org has them with no migration.
10. **A turn speaks only to those who may read the message it answers** (Task 11): the smallest rule that keeps a hidden trigger from being
    answered to someone it is hidden from.
11. **Until Task 11, tags with a reader list are not usable for marks:** 4a ships the staying tags only.

**Owner rulings this plan applies:** §8 decisions 1, 2, 4, 10 and 13; defaults 1 and 2; R1 of slice 1. **Coordinator decisions** of the review
round: the design stays (marks are allowed in shared rooms; the reader-list leaks are fixed one by one); `web_search` is a send; `tag_message`
is refused after outside content; the merge order and models above.

## Questions for the owner

None open.

## Deliberately not built

- Removing a mark from a derived record; a card for carrying a marked item out of its chat; a reclassify card in another person's turn (spec §6).
- Marks on chat titles, job posts or agents' messages. Message ids in the prompt. Renaming a tag.
- Lineage on cards, cut results, chat files, lists, workspaces and skills (follow-up 2).
- Any count, list or search of marked items for anyone, the admin included.
- The org's tag list in the prompt head (follow-up 4).
- A switch for "a staying tag stops a stored yes in a private chat" (spec §3.4 last paragraph).
- The lock line on narrowed replies (spec §4.5): it belongs to readers, not tags.

## What can be deleted?

- `DecideNextHandler.SourceTags` (`:676-682`), replaced by the lineage build (Task 8).
- The duplicate-merge in `PutTagRulesEndpoint.Put` and "and a list of people" from its title (Task 6).
- `OrgTags.Usable`'s reader-list ban (Task 11).
- Not added: a patched `MessageRecord`, a second store of current tags, a tag document, a label type, a sensitivity level, a classifier, a
  `TagActor` enum (the turn id says who acted).

## Spec amendments to land with the tasks

1. §2.2 "Who adds a tag", the agent's row, and §8 default 1: "to the message it is answering, written by the person its turn acts for, from the
   tags every person it speaks to may read, and never after the turn or chat read outside content" (Task 14); §3.5 "The cost, stated" says the
   same of the agent.
2. §2.2 "A derived thing", §3.5 "nothing else needs undoing" and §7 item 3: derived records in the chat follow their original; records read
   only through a tool keep the tags they were written with (Task 8); a record written between a message and its mark takes the mark (Task 10).
3. §3.5's refusal row: lists (clearing included), workspace files and commands, skills and jobs (pause and delete included); the reply,
   cards and a file shared into the chat are not refused; a chat holding a readable staying mark anywhere is tagged (Task 4).
4. §3.5 and §3.4: `web_fetch` and `web_search` are sends; a tagged turn in a shared room is a marked chat for the send floor (Task 13).
5. §2.2: an admin turning a rule off is an org-wide declassification, with its audit row (Task 6).
6. §2.2: a tag is added only when its rule allows the person marking (for the agent, everyone it speaks to) (Task 11).
7. §2.2: uploads do not exist yet; an original is a person's message until they do.
8. §3.6 / §3.1: a turn speaks only to those who may read the message it answers (Task 11).

## Follow-up cards

1. **Uploads are originals** when person uploads ship: the same events, chip and snapshot entry.
2. **Lineage beyond the chat** for chat files, cut results and lists, if sticky marks there stop real work.
3. **Connections:** a connector may declare a tag on what it returns (spec §2.2, row 3).
4. **The org's tags in the head** for orgs with tags of their own.
5. **Memory:** retain refused from a tagged turn; recall joins the read set.
6. **Push notifications** carry no text for a staying mark.
7. **Search** reads through the reader.
8. **Refusal counts:** a metric of staying refusals by tag and day, ids and kinds only (spec §7 item 1).
9. **Groups** in a rule's list, through `TagRule.Allows` and the one picker.

## Risks, and what was not verified

**Top risks.**
1. **The lineage and late-mark plumbing (Tasks 8 to 10) touches about fifteen files on the turn path.** A writer that forgets lineage is safe; a
   writer that credits a store's tag to an original widens a result when the original is unmarked; a write that skips the late-mark rule under
   the lock misses a mark that landed mid-generation. Binding points, `a_tool_result_keeps…`, `…while_the_model_writes…` and the T3 review cover them.
2. **Over-refusal.** Agent marking is on by default, and one staying mark refuses every list, file, workspace, skill and job write in its chat,
   dev rooms and Briefs included (Decided 4 to 6). Bounded as the spec bounds it: the agent marks only the message it answers and never after
   outside content, the mark is visible, the author removes it in one tap or one card, and the org switch turns agent marking off.
3. **Existence through side channels** once reader lists are usable: the id routes, the hub, the chat-level refusal, titles, who hears a turn,
   the offered list and `reclassify`'s answers. Each goes through `MessageAccess`, has a named test with a mutation, and Task 12's guard makes a
   new route or hub send fail until it is classified.

**Not verified,** because no code was built or run for this plan: that Wolverine.HTTP 6.64.0 runs a lock-taking before-method after `Validate` in
declaration order with `[EmptyResponse]` and an `OutgoingMessages` return (`OrgEndpoints.cs:19-23` relies on declaration order); that a Marten
inline snapshot's `Apply(IEvent<T>)` gets the event's stream version as `e.Version` for an event appended in the same commit; that
`ReadByIdsAsync`'s thread load returns whole documents; that `TurnLoader`'s and `RunTurnHandler`'s callers of `Build` hold the chat's snapshot (if
not, Task 11 loads it once). The web client was read where it shows a message, titles a chat and wires the hub, and in the admin nav and router.
Slice 2 and slice 3 were read as plans; their code does not exist yet, so Tasks 8 to 15 must be re-read against what they ship. Hindsight was not
searched: its tools were not available in this session.

## What changed in revision 2

- **Order and models (coordinator):** the skills-index fix first and alone (Task 1); the org list (Task 2, Sonnet); marks (Task 3) and the
  chat-level refusal (Task 4, moved from 4d) back to back before the chip (Task 5); the admin page to Pi (Task 7); the rest after slices 2 and 3.
- **Must-fix 1:** the refusal is checked at the grant and before the card-or-cover decision, with a parked-card test and a mark-between-read-and-write test.
- **Must-fix 2:** the chat-level refusal ships in 4a.
- **Must-fix 3:** Task 10: one late-mark rule for replies, steps, tool results and summaries, on read and at each write under the lock; the
  summary special case is gone.
- **Must-fix 4:** only tags whose rule allows the person (the agent: everyone it speaks to) are offered or accepted, answered as unknown otherwise;
  reader-list tags are not usable until Task 11.
- **Must-fix 5:** Task 11 (titles, a hidden trigger's audience, `MessageAccess` with `GuestHistory`) and Task 12 (the every-route guard).
- **Must-fix 6:** separate removal event and a type-dependency guard; a schema pin in place of the by-construction tests; dropped the cross-chat
  and other-org rows; Task 6 waits for slice 1 Task 8; the exit Theory is driven by the registry with an exact in-chat allowlist; the send test
  asserts the chat read nothing from outside; a 404 test for another chat's message; route and `LoadAsync` counts relative to base.
- **Must-fix 7:** every tool is classified, `web_search` and `web_fetch` as sends.
- **Must-fix 8:** the card caps at ten and changes exactly what it shows; `ApprovalLimit.Reclassify` with a `StoredYesTests` row.
- **Optional:** lineage split into fields and writers (Task 8) then the reader (Task 9); duplicate tags refused; `reclassify` not offered to job
  turns; the remove dialog worded by tag kind; the Briefs consequence stated.
- **Removed:** the `Organization.cs:5` rewording (dev already reads "a circle, a team"); the `TagActor` enum; the duplicate-merge rules; admin rename.
