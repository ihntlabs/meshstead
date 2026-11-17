# Authority and Audience, Slice 4, Tags as the Classification: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer brief and Block 2 into every review prompt.

Revision 1, on `origin/dev` **24c3b75**. Docs only. Not approved.

**Goal:** The existing `Visibility.Tags` and org tag rules become the classification the owner decided (spec §2.2, §8 decisions 1, 2,
10, 13). A person marks their own message `health` or `finance`; the agent may mark the message it is answering for the person it
acts for. A marked message is used freely in its chat and goes nowhere else: a list, a file, a skill, a job or a workspace write
from a turn holding it is refused with a fixed sentence, never carded. Only the message's author removes a mark, from its chip or on
a card in a turn acting for them. Removing it clears everything written from it in that chat, by recomputation. Someone who may not
read a marked item gets the same answer as if it did not exist, because it was never in the turn's context.

**Threat model (owner, R1 of slice 1).** The admin role and other room members in the web app. Not a person with host or database
access, who can read everything.

**Evidence:**
- **Sources.** Spec `docs/superpowers/specs/2026-11-18-authority-and-audience-design.md`: §0 (invariants 2, 3, 4, 7, 8), §1.3 F8 (the
  prompt head outside the Out rule; review 1 calls it I2) and F9 (tags never applied), §2.2 (how tags move), §2.4 (the agent as
  explainer), §3.1, §3.3 (the tag row of "who says yes"), §3.4 (the shared-room send limit, slice 2b), §3.5 (tags that stay in their
  chat), §3.8 (memory), §3.10 examples 3 and 4, §4.1 to §4.5, §5 row 4, §6, §7 items 1 to 3 and the groups note, §8.
- **Read on `origin/dev` 24c3b75.** Every path, line and symbol below was read there.
- **Found while planning** (not in the spec):
  - There are no person uploads in the code (no upload route or document under `src/`). An original today is a person's message
    and nothing else. Uploads join when they ship (follow-up card 1).
  - The prompt shows no message ids (`Agent/Turns/PromptBuilder.cs:170-180` renders `[name] text`). So no tool can name an earlier
    message, and none is given a way to: the agent's tag tool acts on the message its turn answers, and the reclassify tool on the
    author's marked messages in the chat, found by the server.
  - Tags are compared case-insensitively in the policy (`Core/Visibility/VisibilityPolicy.cs:17-23`) and stored lowercase by the rule
    route (`Web/Admin/OrgEndpoints.cs:43-50`).
  - `TagRuleDoc.VisibleOnlyTo` is a non-null list today, and an empty list already means nobody (`Core/Orgs/Organization.cs:30-32`,
    `VisibilityPolicy.cs:20-23`). Rules stored before this slice keep that meaning unchanged.
  - Every reader path that returns messages already loads the chat's own snapshot except `ReadAsync`
    (`Core/Rooms/MartenConversationReader.cs:85`, `:69`; `:18-57` does not). The plan uses that snapshot as the one place the chat's
    marked messages are listed, so recomputation costs no query on a turn's read.
  - Cards (`PendingApproval.SourceTags`), cut results (`Tools/Artifacts/Artifact.cs:28`), chat files (`Core/Artifacts/ChatArtifact.cs:42`),
    lists (`Tools/Lists/SharedList.cs:32`), workspaces (`Tools/Sandbox/WorkspaceTaint.cs:12`) and skills (`Core/Skills/Skill.cs:48`) all
    carry tags as plain strings. They stay that way (Decided 2).
  - `Organization`'s doc comment says "a household" (`Core/Orgs/Organization.cs:5`). Task 1 rewords it.
  - Tests use `health` as a stand-in tag for write paths with no stored rule (`Api/CompactionTests.cs:195-203`). Once `health` ships as
    staying, Task 8 moves those to a non-staying test tag.

**Architecture:**
- **One list, two switches per tag.** The org's tags are the stored rules plus the two shipped ones (`health`, `finance`, both "stays in
  its chat", no reader list) that no stored rule names. A rule has a nullable "visible only to" list (null: no limit; empty: nobody), a
  "stays in its chat" switch, and "off". One function, `OrgTags.Effective`, makes the list; the snapshot carries it.
- **An original's tags live on its chat.** Adding or removing a tag appends one event, `MessageTagsChanged`, to the chat's stream under
  the chat's lock. The chat's inline snapshot (`ConversationThread`) keeps `Tagged`: each marked message's id, stream version, author
  and current tags. The reader overlays those tags onto the message it returns, so every check that already reads `MessageRecord.Tags`
  (the policy, the prompt's read set) sees the current mark. `MessageRecord` stays write-once.
- **A derived record carries its lineage.** Each in-chat record a turn writes (a reply, a step, a tool result, a summary) stores, beside
  its tags, `TagsFrom`: for each tag, the original that carried it, or none. The reader recomputes: a tag stays unless every source it
  names is a message of this chat that no longer carries it. Records outside the chat's reader keep their tags as written.
- **The exits refuse.** In a turn whose recomputed read set, or whose chat's readable marked messages, hold a staying tag, a call of any
  tool that writes outside the chat is refused at the step write with the fixed sentence. In a shared room the turn also counts as a
  marked chat for slice 2b's send limit. Private chats keep the owner's dial.
- **The author's yes.** Removing a mark is the author's act: the chip's route, or the `reclassify` card in the author's own turn, which
  shows the messages and the tag, offers no widened yes, and is refused when what it would change is no longer what it showed.

**Tech Stack:** .NET 10, WolverineFx 6.64.0 (Wolverine.HTTP), Marten 9.59.0, xunit.v3 + Shouldly + Alba on real Postgres; Vue 3 + Vitest,
shadcn-vue components in `web/src/shared/ui`.

## Global Constraints

- **Branches.**
  - Each task gets a worktree from a freshly fetched `origin/dev`, created once its dependencies have merged. Branch
    `feat/authority-s4-<n>`; the PR goes to `dev`. Never stack branches, never push `dev`/`main`, never merge.
  - Every task ships alone: each leaves the app working and no answer wider than before, except where the author removed a mark.
- **Tests first, with named mutation proofs.**
  - Watch each test fail for the stated reason before writing the code.
  - Break each guarded line. Its named test must go red while its control stays green. Restore the line, and list each break, its red
    test and its green control in the PR.
  - **A test that cannot fail on the bug it is named for is a finding, not a nit.**
  - Every row in Tasks 1, 2, 3, 5, 8, 9 and 10 guards other people's privacy or the author's yes, so every row gets a full proof. Tasks 4,
    6 and 7 get full proofs on their privacy rows (named) and sampled ones elsewhere.
- **Commands** (foreground only; never start a second copy of a run that is still going). `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh`.
  - Core, one class: `$R <wt> tests/Meshstead.Core.Tests --filter-class "*X*"`.
  - Web, one class: `$R <wt> tests/Meshstead.Web.Tests --filter-class "*X*"`. Then the full Web suite before every commit:
    `$R <wt> tests/Meshstead.Web.Tests`.
  - Web app: `cd <wt>/web && pnpm test && pnpm typecheck` (Tasks 2, 4, 6, 7).
  - **Codegen,** after any task that adds or changes an endpoint, a handler or a message, on a scratch copy:
    `S=$(mktemp -d)/cg-<n>; rsync -a --delete --exclude bin --exclude obj --exclude node_modules --exclude .git <wt>/ $S/ && cd $S/src/Meshstead.Web && dotnet run -- codegen write && dotnet run -- codegen test`.
    Both must exit 0; paste both exit codes in the PR.
- **Wolverine idiom first.** Every shape names its skill and section. A departure carries `// Idiom deviation: <why>` at the code and in
  the report.
  - One endpoint per file (`LayoutTests`), each taking `[NotBody] Person caller` from the caller middleware.
  - Refusals: `Refusals` `ProblemDetails` from `LoadAsync` or `Validate` (skill wolverine-http-return-types, decision table row 1).
  - **No `IResult`.** A diff that touches `ReturnTypeTests`' allowlist is a review finding. The chat lock is taken in a before-method,
    which is the shape `PostMessage.cs:45-51` names as the way out of its own `IResult`.
  - Message records are read only through `IConversationReader` (`ReadPathTests.cs:24`, `:69`). Tools never read a `Rooms` document
    (`ToolsModuleTests.cs:15,35`): they go through a Core class in a namespace of its own, as `SkillStore` does.
- **Stored shapes.** Events and messages change only by appending nullable properties with defaults (the rule at
  `Core/Rooms/TurnStepEvents.cs:190-196`). Enum members are only ever appended and are pinned in `StoredEnumTests`. A rule stored before
  this slice reads exactly as it did. No personal names in code, tests or comments; new tests use the existing fixtures (`FamilyAsync`,
  `SkillWorldAsync`, `SetupOrgAsync`) and add no new names.
- **No hard-coded person lists (groups note, spec §7).** A tag's "visible only to" is read through one method, `TagRule.Allows(PersonId)`.
  That method, and the admin page's one people picker, are where groups later plug in. No other code compares a person against a rule's list.
- **Product copy.** Neutral words (org, room, person, team, admin, owner), never "household", no first person in the product's own text,
  plain sentences. Every new sentence is in "Copy" below; a task may not invent another without adding it there. The one sentence in the
  agent's voice is the owner's, verbatim.
- **Review.** Every task gets an Opus review with an **Idiom verdict** in the PR template. Tasks 2, 5, 8 and 10 also get a T3 deep review
  that re-runs every mutation: 2 adds the chat-lock writes and the reader overlay, 5 changes what every turn reads, 8 adds the refusal at
  the step write, 10 adds a card that removes a mark. Green CI is not review.
- **Hindsight.** Before writing a task's tests, call `hindsight_search_knowledge_pages` for that task's subject (tags, the reader, cards).

## Sub-slices, order and dependencies

| Sub-slice | Tasks | What ships | Depends on | Can start |
|---|---|---|---|---|
| **4a. Marks on originals, the In filter, the chip** | 1, 2, 3, 4 | The org's tag list with the two shipped tags; a person marks and unmarks their own message from its chip; the reader returns current marks, so a tag's reader list hides the message and the turn's read set carries it; the skills index joins the read set (F8/I2). | Nothing in slices 2 and 3. Task 2 and slice 3 both edit `MartenConversationReader.cs`: whichever merges second rebases. | **Now** (Tasks 1 and 3) |
| **4e. The admin's rules and switch** | 6, 7 | The admin reads and saves the rules with both switches and "off"; the org switch "agents may mark messages" (on by default); audit rows. | Task 1. | After Task 1 |
| **4b. Derived marks recomputed** | 5 | `TagsFrom` beside every inherited tag on in-chat records; the reader recomputes; no extra query. | Task 2; **slice 2 and slice 3 merged** (shared files below). | After 2, 3 and Task 2 |
| **4d. The carry-out refusal** | 8 | A tagged turn's writes outside its chat are refused with the fixed sentence; in shared rooms a tagged turn is a marked chat for the send limit. | Task 5; **slice 2a and 2b merged** (the store-write need and the one stored-yes function). | After Task 5 |
| **4c. The agent's mark and the reclassify card** | 9, 10 | The agent marks the message it answers (org switch on); the author's own turn offers the reclassify card; in anyone else's turn the fixed sentence. | Tasks 5, 6 and 8; slice 2b (Task 10 edits the grant). | After Task 8 |

Order: **1 → 2 → 4**, **1 → 6 → 7**, **3** alone, then **(slices 2, 3) + 2 → 5 → 8 → 9 → 10**. Task 9 may run beside Task 8 once 5 and 6
have merged; Task 10 starts after both.

Each sub-slice leaves the app working and no answer wider than before:
- After 4a, a mark only narrows (a reader list) or is shown. Derived records keep what they inherited, as strings, as today.
- After 4e, the admin can widen only by switching a rule off, which is the org's dial (spec §2.2, "An admin can add, rename or turn them off").
- After 4b, a derived record loses a tag only when its original's author removed it.
- After 4d, more is refused, nothing is allowed that was refused before.
- After 4c, the agent can only add a mark, and a removal still needs the author's yes.

**Shared files** (merge in task order):
- **`src/Meshstead.Core/Rooms/MartenConversationReader.cs`:** Task 2 (the overlay), Task 5 (recompute), Task 10 (`TaggedByAsync`); slice 3
  (the guest checks on messages, spec §3.6).
- **`src/Meshstead.Core/Rooms/IConversationReader.cs`:** Tasks 2, 5, 10.
- **`src/Meshstead.Core/Rooms/ConversationThread.cs`:** Task 2 (`Tagged`); slice 2b (the chat's "has read outside content" flag).
- **`src/Meshstead.Agent/Turns/DecideNextHandler.cs`:** Tasks 3, 5, 8, 9, 10; slice 2b.
- **`src/Meshstead.Tools/ExecuteToolHandler.cs`:** Tasks 5, 10; slice 2a.
- **`src/Meshstead.Messages/ToolMessages.cs`:** Tasks 5, 10.
- **`src/Meshstead.Agent/Turns/ApprovalHandlers.cs`:** Task 5 (`DeclinedResult`), Task 8 (the send limit's input), Task 10 (the grant's
  echo); slice 2b (the `cover` expression at `:398-408` becomes one function).
- **`src/Meshstead.Abstractions/Tools/ToolContracts.cs`:** Task 8 (`InChatOnly`), Task 10 (`Exact`).
- **`src/Meshstead.Core/Orgs/OrgSnapshot.cs`, `Organization.cs`:** Tasks 1, 6.
- **`tests/Meshstead.Web.Tests/Api/WireSurfaceTests.cs`** (count pinned at `:132`, 85 on 24c3b75; each task adds its rows to the count it
  branches from), **`Architecture/EndpointAuthorizationTests.cs`**, **`Architecture/CallerMiddlewareTests.cs`:** Task 1 (+1), Task 2 (+2),
  Task 6 (+2).
- **`tests/Meshstead.Web.Tests/Api/MessageNameTests.cs`:** Task 2.
- **`tests/Meshstead.Core.Tests/StoredEnumTests.cs`:** Tasks 2, 6.
- **`web/src/features/chat/types.ts`, `api.ts`, `store.ts`, `components/MessageView.vue`:** Task 4. **`web/src/features/admin/api.ts`,
  `web/src/app/router.ts`, `web/src/app/settingsNav.ts`:** Task 7.

## Binding points (each binds every task it names)

- **All tasks:** someone who may not read an item gets, by every route, exactly the answer for an item that does not exist: the reader
  leaves it out; a route that names it by id answers the fixed 404 (`Refusals.NotFound()`, byte for byte the gate's); the hub sends them
  nothing about it; the model never has it. Nothing tells the model to stay quiet: the item is absent from its context (spec §2.4).
- **Tasks 2, 5, 8, 10:** what the chat's snapshot says a message carries is the only source for an original's current tags. A message id
  that is not in `ConversationThread.Tagged` carries what it was posted with. A derived tag naming a source that is not in `Tagged` is
  **kept** (fail closed). An entry is never removed from `Tagged`: an unmarked message keeps its entry with no tags.
- **Task 5:** every tag on a derived in-chat record has at least one `TagsFrom` entry, and a tag that came from anything but a person's
  message of this chat has an entry with no original. A record whose `TagsFrom` is null (every record written before Task 5) keeps all its
  tags.
- **Tasks 8, 9, 10:** the agent never removes a mark. No tool, step or handler appends a `MessageTagsChanged` with `Change == Removed`
  except the chip's route (caller is the author) and `ReclassifyTool.InvokeAsync` after `call.Approved` (the author's grant). Task 10
  pins this with an architecture test.
- **Task 10:** the reclassify card has no turn key and no standing key, so no allowance and no standing rule covers it
  (`ApprovalHandlers.cs:398-408`); it is on yolo's never-covered list when yolo is built (approval-modes design). It targets the author's
  person scope, so only the author approves (`Core/Rooms/ApprovalAuthority.cs:51-54`) and it is refused before any card in a turn that does
  not act for the author (`ApprovalHandlers.cs:383-384`).
- **Task 8:** private chats are unchanged. A staying tag does not stop a stored yes for a send in a private chat (owner, decision 4).
- **Tasks 6, 7:** an admin sees the rules, never what carries them: no count of marked items, no message, no chat, no person who marked.
  The slice 1 guard (`Architecture/AdminAnswerTests.cs`, slice 1 Task 8) stays green.
- **Tasks 1, 6:** a rule stored before this slice means exactly what it meant: its list (empty included) still limits readers, and it does
  not stay in its chat until an admin says so.

---

### Task 1 [Opus]: The org's tag list: two shipped tags, a nullable reader list, "stays in its chat", "off"

Shippable alone: it adds the shipped tags (which change no read, having no reader list) and a member route listing the tags. Nothing is
marked yet.

**Files:**
- Create: `src/Meshstead.Core/Orgs/OrgTags.cs`; `src/Meshstead.Web/Chat/ListOrgTags.cs`.
- Modify: `src/Meshstead.Core/Orgs/OrgSnapshot.cs` (`:6`); `src/Meshstead.Core/Orgs/Organization.cs` (`:5`, `:27-33`);
  `src/Meshstead.Core/Orgs/MartenOrgSnapshotSource.cs` (`:34`); `src/Meshstead.Core/Visibility/VisibilityPolicy.cs` (`:16-24`);
  `src/Meshstead.Web/Admin/OrgEndpoints.cs` (`:47`, the stored list as before).
- Test: Core `VisibilityPolicyTests.cs`, new `Orgs/OrgTagsTests.cs`; Web new `Api/OrgTagsTests.cs`; the three route tables (+1).

**Interfaces:**
- **`sealed record TagRule(string Tag, IReadOnlySet<PersonId>? VisibleOnlyTo, bool StaysInChat = false)`** with
  **`bool Allows(PersonId p) => VisibleOnlyTo is null || VisibleOnlyTo.Contains(p)`**. Its doc: the one place a person is checked against
  a rule's list; groups plug in here.
- **`TagRuleDoc`** gains `bool StaysInChat` and `bool Off`; `VisibleOnlyTo` becomes `List<Guid>?` (null: no limit; empty: nobody). Its
  `ToRule()` keeps a stored list as it is. Existing JSON has a list and no new keys, so it reads as before.
- **`static class OrgTags`:**
  - `Shipped`: `health` and `finance`, each `StaysInChat = true`, `VisibleOnlyTo = null`.
  - `Effective(Organization org) → IReadOnlyList<TagRule>`: the stored rules that are not off, then each shipped tag that no stored rule
    names (an admin turns a shipped tag off by storing it with `Off`). Ordered by tag.
  - `Label(string tag)`: the tag with its first letter upper-cased (`health` → `Health`).
  - `Find(IReadOnlyList<TagRule> rules, string tag) → TagRule?`, case-insensitive.
- `MartenOrgSnapshotSource` builds `TagRules` from `OrgTags.Effective(org)`; an unknown org still has none.
- `VisibilityPolicy.CanSee` step 2 becomes `!rule.Allows(viewer)`. Nothing else changes in it.
- **`GET /api/org/tags`** (`ListOrgTagsEndpoint`, fallback policy: any person of the org, guests included): the caller's org's effective
  list as `OrgTagView(string Tag, string Label, bool StaysInChat)`, by tag. No reader list (who may read a tag is the admin's to see), no
  count of anything.
- `Organization`'s summary reads "Everyone sharing an install: the top level (a team, a family, a company). v1 serves one org per install."

- [ ] **Step 1: Failing tests:**
  - Core `a_rule_with_no_list_limits_no_one` (null list: every member may read a tagged room record); control
    `a_rule_with_an_empty_list_still_means_nobody` (the stored `[]`).
  - Core `OrgTagsTests`: `the_two_shipped_tags_are_in_every_org_and_stay_in_their_chat`; `a_stored_rule_for_a_shipped_tag_replaces_it`
    (a stored `health` with a list and no "stays" is the one in the list); `a_rule_turned_off_is_not_in_the_list`;
    `a_rule_stored_before_this_slice_reads_as_it_did` (JSON `{"tag":"work","visibleOnlyTo":[]}` deserializes to a rule that limits to
    nobody and does not stay).
  - Web `the_tags_list_is_the_orgs_effective_list_and_nothing_else`: a member gets exactly `health`, `finance` and a stored `work`, each with
    exactly `["tag","label","staysInChat"]`; the body holds no person id from `work`'s list; a guest gets the same; another org's rule is absent.
- [ ] **Step 2: Run** `*VisibilityPolicy*`, `*OrgTags*`, `*WireSurface*`, `*EndpointAuthorization*`, `*CallerMiddleware*` → FAIL.
  **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*AdminCaller*` and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:** read a
  null list as nobody → `a_rule_with_no_list_limits_no_one` red; read an empty list as no limit → `…empty_list_still_means_nobody` red (and
  `Leak/TurnOutputLeakTests` red); drop the shipped tags from `Effective` → `the_two_shipped_tags…` red; let a shipped tag win over a stored one
  → `a_stored_rule_for_a_shipped_tag_replaces_it` red; keep off rules → `a_rule_turned_off…` red; put the list on `OrgTagView` → `…nothing_else` red.
- [ ] **Step 5: Commit** `feat(tags): the org's tag list, with health and finance shipped; a rule's reader list may be unset`

**Shapes:** wolverine-http-fundamentals ("Preferred file layout"); wolverine-http-return-types (decision table, "Data: the record itself").

**Delete:** nothing.

---

### Task 2 [Opus]: A person marks and unmarks their own message; the reader returns current marks

Starts after Task 1. Shippable alone: a mark is shown, narrows readers when its rule has a list, and enters the turn's read set as a
plain string, as every tag does today.

**Files:**
- Modify: `src/Meshstead.Core/Rooms/ThreadEvents.cs` (the event and two enums); `src/Meshstead.Core/Rooms/ConversationThread.cs`
  (`Tagged`, one `Apply`); `src/Meshstead.Core/Rooms/MartenConversationReader.cs` (`:18-57`, `:59-76`, `:78-92`);
  `src/Meshstead.Core/Rooms/IConversationReader.cs` (docs); `src/Meshstead.Web/Chat/MessageView.cs` (`:9-10`);
  `src/Meshstead.Web/Chat/ReadMessages.cs` (`:46-47`); `src/Meshstead.Web/Chat/HubTurnNotifier.cs` (one method beside `MessagePosted`,
  `:136-160`); `src/Meshstead.Web/Chat/LiveMessages.cs` (one handler beside `BroadcastMessageHandler`, `:28-38`);
  `src/Meshstead.Web/Program.cs` (route the new message to the broadcast queues, as `BroadcastMessage` is).
- Create: `src/Meshstead.Core/Rooms/TaggedMessage.cs`; `src/Meshstead.Core/Tags/MessageTagRules.cs` (namespace `Meshstead.Tags`);
  `src/Meshstead.Agent/Turns/BroadcastTagsChanged.cs` beside `BroadcastMessage.cs`; `src/Meshstead.Web/Chat/AddMessageTag.cs`;
  `src/Meshstead.Web/Chat/RemoveMessageTag.cs`.
- Test: Web new `Api/MessageTagTests.cs`, new `Leak/TagLeakTests.cs`; `Leak/ReaderPrefilterTests.cs` (`:18-40`); `Api/HubTests.cs`;
  `Api/MessageNameTests.cs`; Core `StoredEnumTests.cs`, new `Rooms/ConversationThreadTagTests.cs`; the three route tables (+2).

**Interfaces:**
- **`enum TagChange { Added, Removed }`**, **`enum TagActor { Person, Agent }`**, both stored as numbers, members only appended.
- **`sealed record MessageTagsChanged(Guid MessageId, long MessageVersion, Guid Author, TagChange Change, string Tag, List<string> Tags,
  Guid By, TagActor ByKind, DateTimeOffset At, Guid? TurnId = null, string? CallId = null)`**, on the chat's stream. `Tags` is the
  message's tags after the change (so a message posted with tags, as tests seed them, is handled exactly). `By` is the person: the author for
  a person's act; for the agent's (Task 9), the person its turn acts for, with `ByKind = Agent` and the turn. `TurnId` and `CallId` on a
  removal name the card that allowed it (Task 10). It is the audit record of spec §4.4: ids and a tag, never text.
- **`sealed class TaggedMessage { long Version; Guid Author; List<string> Tags; }`** and **`ConversationThread.Tagged:
  Dictionary<Guid, TaggedMessage>`** (empty on a snapshot stored before it). `Apply(MessageTagsChanged e)` sets
  `Tagged[e.MessageId] = new(e.MessageVersion, e.Author, [.. e.Tags])`, keeping the entry when `Tags` is empty.
- **`static class MessageTagRules`** (pure):
  - `ForPerson(MessageRecord m, PersonId caller, string tag, TagChange change, IReadOnlyList<TagRule> org) → string?`: null when allowed;
    otherwise the Copy sentence. A person changes only a person's message they wrote. Adding takes only a tag on the org's list; removing
    takes any tag the message carries.
  - `Current(MessageRecord m, ConversationThread? chat) → IReadOnlyList<string>`: `chat.Tagged[m.Id].Tags` when there is an entry, else
    `m.Tags`.
- **The reader.** `ReadAsync` loads the chat's `ConversationThread` by id first (one primary-key load) and hands it to `ReadAfterAsync`;
  `ReadContextAsync` hands the one it loads at `:85`; `ReadByIdsAsync` uses the ones it loads at `:69` (it loads the whole document, not only
  the id). Each message is judged by `UsableFor` **with its current tags** and returned as a copy carrying them (the stored record is never
  changed, as `ForAudience` does for steps, `:144`).
- **`POST /api/threads/{threadId}/messages/{messageId}/tags`**, body `TagInput(string? Tag)` (`AddMessageTagEndpoint`):
  - `LoadAsync(Guid threadId, Guid messageId, [NotBody] Person caller, IQuerySession, IConversationReader, IOrgSnapshotSource, CancellationToken)
    → (ProblemDetails, Room?, MessageRecord?)`: the member gate (`RoomAccess.MemberOfThreadAsync`, `Web/Chat/RoomAccess.cs:90`), then
    `ReadByIdsAsync([messageId], {caller}, org)` kept to this chat. Nothing found (an unknown id, another chat's message, one the caller may not
    read) is `Refusals.NotFound()`, the gate's bytes.
  - `Validate(TagInput input, [NotBody] Room room, [NotBody] MessageRecord message, [NotBody] Person caller, OrgSnapshot…)`: 409
    `RoomAccess.ArchivedTitle` for an archived room; 400 for a blank tag; then `MessageTagRules.ForPerson`: 403 or 400 with its sentence.
  - `LockAsync(Guid threadId, IDocumentSession, CancellationToken) → (ProblemDetails, IEventStream<ConversationThread>?)`, declared after
    `Validate`: `FetchForExclusiveWriting`; a chat closed since the gate is `Refusals.NotFound()`. `// Idiom deviation:` the lock is taken
    after the gate and the rule, as `PostMessage.cs:56-58` explains, but in a before-method so the refusal stays a `ProblemDetails`.
  - `Post(…) → OutgoingMessages`, `[EmptyResponse]`, 204: appends `MessageTagsChanged` (by the caller, `TagActor.Person`) unless the message
    already carries the tag (204, nothing appended), and cascades `BroadcastTagsChanged(threadId, messageId, before)`.
- **`DELETE /api/threads/{threadId}/messages/{messageId}/tags/{tag}`** (`RemoveMessageTagEndpoint`): the same gate, rule and lock; a tag
  the message does not carry is 204 with nothing appended.
- **`[MessageIdentity("meshstead.message.tags-changed.v1")] sealed record BroadcastTagsChanged(Guid ThreadId, Guid MessageId, List<string> Before)`**,
  partitioned by chat with `BroadcastMessage`, handled by `BroadcastTagsChangedHandler` in `LiveMessages.cs`, which calls
  `HubTurnNotifier.TagsChanged(threadId, messageId, before)`: it loads the chat, its room and the org, and sends **`messageTagsChanged
  {threadId}`** to each connection in the room whose person could read the message before (room scope, `before` tags) **or** can read it
  now. Ids only; the page re-reads the chat through the reader. Nobody else hears it.
- **`MessageView`** gains `IReadOnlyList<string>? Tags = null` (the current tags that are on the org's list, by tag; derived records get
  none: a chip belongs to the original) and `bool CanRetag = false` (a person's message by the caller). Appended, so an older client reads it
  as before.

- [ ] **Step 1: Failing tests** in `MessageTagTests` (the family fixture; its shared room; its two members):
  - `the_author_marks_their_message_and_everyone_who_reads_it_sees_the_mark`: 204; `GET …/messages` for both members shows `tags:["health"]`;
    `canRetag` true for the author only; one `MessageTagsChanged` on the stream with `By` the author, `ByKind` Person, ids only.
  - `the_author_removes_the_mark`; `marking_twice_or_removing_what_is_not_there_appends_nothing`.
  - `only_the_author_changes_a_mark`: the other member gets 403 with the sentence; the agent's reply gets 403; nothing appended.
  - `a_tag_not_on_the_list_is_refused` (400; a turned-off shipped tag included); control: removing a turned-off tag the message carries is 204.
  - `an_archived_room_takes_no_mark` (409).
  - `the_mark_waits_for_the_chats_lock` (with `LockWaits`, as the post's lock test): a mark sent while a turn holds the lock lands after it.
- [ ] **Failing tests** in `TagLeakTests` (existence; each pairs a non-reader with a reader as control):
  - `a_message_marked_with_a_reader_list_is_absent_for_everyone_else_by_every_route`: with a stored rule `work` listing the author only,
    after the author marks it: the other member's `GET …/messages` lacks it (and holds no gap: the list equals the unmarked chat's minus it);
    their `POST …/tags` and `DELETE …/tags/work` on its id are 404 with `ProblemBodies.NotFound`, byte for byte the answer for a random id;
    a turn whose audience holds them reads a context without it (`ReadContextAsync`); `ReadByIdsAsync` with them leaves it out.
  - `the_hub_tells_only_those_who_could_or_can_read_it`: on a mark with a reader list, the author and an admin listed on the rule get
    `messageTagsChanged`; the unlisted member, who could read it before, gets it too (they must re-read and lose it); after that, a second
    mark on the same message reaches only the listed people. A person in another room gets nothing.
  - `a_turn_reading_a_marked_message_carries_the_mark`: the turn's reply in the room has `health` in its tags (the read set at
    `DecideNextHandler.cs:676-682` reads the overlaid tags).
  - `a_mark_in_one_chat_never_enters_a_turn_in_another` (spec example 4): a marked note in the author's private chat; in a shared room the
    other member asks about it; the turn's context and prompt hold no message of the private chat; the same for the author's own turn there.
- [ ] **Core** `ConversationThreadTagTests`: `a_change_sets_the_messages_tags_and_keeps_its_entry_when_none_are_left`.
- [ ] `ReaderPrefilterTests.reader_skips_invisible_records_without_paging_through_them` becomes 2 commands, with its message saying the
  second is the chat's snapshot; a new `reading_a_chat_with_marks_costs_no_more_queries_than_without` pins `ReadAsync` at 2 and
  `ReadContextAsync` at the same count, marked or not.
- [ ] `MessageNameTests` gains `meshstead.message.tags-changed.v1`; `StoredEnumTests` gains `TagChange` and `TagActor`.
- [ ] **Step 2: Run** `*MessageTag*`, `*TagLeak*`, `*ReaderPrefilter*`, `*Hub*`, `*MessageName*`, `*StoredEnum*`, `*ConversationThreadTag*`,
  the route tables → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*ReadPath*`, `*Layout*`, `*ReturnType*`, `*Broadcast*` and the full Web suite → PASS. Codegen →
  both exit 0. **Mutation proofs:** judge `UsableFor` on the stored tags instead of the current ones → `…absent_for_everyone_else…` red; answer
  403 instead of 404 for a message the caller may not read → the same test red (byte check); skip the author check → `only_the_author…` red;
  skip the list check on add → `a_tag_not_on_the_list…` red; send `messageTagsChanged` to the whole room → `the_hub_tells_only…` red (the second
  mark); send it only to readers after → the same test red (the unlisted member); drop the entry when no tags are left → the Core test red;
  read `ReadAsync`'s messages without the overlay → `…carries_the_mark` and `…absent…` red; append outside the lock → `the_mark_waits…` red.
- [ ] **Step 5: Commit** `feat(tags): a person marks their own message; marks are read from the chat, and narrow who may read it`

**Shapes:** wolverine-http-fundamentals ("Preferred file layout"); wolverine-http-return-types (refusals from `LoadAsync`/`Validate`, "A
fixed success with no body", "Side effects: a tuple"); wolverine-handlers-a-frame-architecture ("Compound handler for HTTP endpoints",
"Passing loaded values through the pipeline"); marten-aggregate-handler-workflow (`FetchForExclusiveWriting`, deviation explained);
marten-projections-single-stream (the snapshot's `Apply`); wolverine-messaging-message-routing (the partitioned broadcast queue).

**Delete:** nothing.

---

### Task 3 [Opus]: The skills index joins the read set (F8, review 1's I2)

Independent of every other task. Shippable alone: a reply written while a tagged skill sat in the head carries its tags.

**Files:**
- Modify: `src/Meshstead.Core/Skills/SkillStore.cs` (`:11`, `:50-63`); `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (`:198`, `:204-209`).
- Test: Web `Api/SkillHeadTests.cs`, `Leak/SkillLeakTests.cs`.

**Interfaces:**
- `SkillStore.IndexAsync` returns **`SkillIndex(IReadOnlyList<SkillIndexLine> Lines, IReadOnlyList<string> Tags)`**: the lines as now, and
  the distinct tags of the stored skills whose lines are in it (bundled ones have none). `SkillIndexLine` stays name and description only.
- In `DecideNextHandler`, the index is read before `SourceTags(...)` is computed, and its tags join `sourceTags` (from Task 5 on, as
  entries with no original). `readPrivate` is unchanged: a usable skill's reach is the room or the org (`Core/Skills/SkillReach.cs:45-56`).

- [ ] **Step 1: Failing tests:**
  - `a_reply_written_with_a_tagged_skill_in_its_head_carries_the_tag` (`SkillLeakTests`): a room skill tagged `work`, readable by the whole
    room; a turn in that room with the skill tools; its `TurnStepDecided.SourceTags` and its reply's tags hold `work`.
  - `a_later_member_outside_the_rule_does_not_read_that_reply`: a stored rule `work` listing the current members; a person added to the room
    afterwards reads the chat without the reply. Control: a reply written with no tagged skill in the head is readable by them.
  - `an_agent_without_the_skill_tools_reads_no_index_and_no_tags` (control: the index is only read when offered).
- [ ] **Step 2: Run** `*SkillHead*`, `*SkillLeak*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Skill*`, `*TurnOutputLeak*` and the full Web suite → PASS. **Mutation proofs:** drop the index tags from
  the read set → `a_reply_written_with_a_tagged_skill…` red and `…later_member…` red; take tags from every stored skill of the agent instead of
  the listed ones (a skill the audience may not use, whose tags then leak its existence into the reply's labels) → a third test,
  `an_unusable_skill_adds_no_tag`, red.
- [ ] **Step 5: Commit** `fix(skills): what the skills index puts in the head counts as read`

**Shapes:** none new.

**Delete:** nothing.

---

### Task 4 [Sonnet]: The chip in the chat

Starts after Task 2. Pi is not used: the refetch on `messageTagsChanged` is a privacy row (it is what hides a message from someone a mark
now excludes), and its mutation proof is re-run by the reviewer.

**Files:**
- Create: `web/src/features/chat/components/MessageTags.vue`.
- Modify: `web/src/features/chat/types.ts` (`ChatMessage`, `:9`), `web/src/features/chat/api.ts` (`addTag`, `removeTag`, `listOrgTags`),
  `web/src/features/chat/store.ts` (the hub map at `:509-527`), `web/src/features/chat/components/MessageView.vue`,
  `web/src/shared/query/keys.ts` (`orgTags()`).
- Test: `web/tests/MessageView.spec.ts`, `web/tests/chatStore.spec.ts`.

**Behaviour:**
- Each tag on a message shows as a `Badge`: "{Label} · stays in this chat" for a staying tag, "{Label}" otherwise.
- On the author's own message (`canRetag`): the message's menu (`dropdown-menu`) has "Mark as" with the org's tags it does not carry; the chip
  is a button that opens a `dialog` asking to remove the mark. On anyone else's message the chip is plain text with the Copy tooltip.
- On `messageTagsChanged {threadId}` for the open chat, the store re-reads that chat's messages (`readMessages`), replacing what it holds:
  a message the person may no longer read, and replies written from it, disappear; marks update.
- After a mark or a removal: the toast in Copy; on failure the failure toast and a re-read.

- [ ] **Step 1: Failing tests:** `MessageView.spec.ts`: `a staying tag reads "Health · stays in this chat"`; `the author's chip opens the
  remove dialog and others' chip does not`; `mark as lists only tags the message does not carry`; `an agent's reply shows no chip`.
  `chatStore.spec.ts`: `messageTagsChanged re-reads the open chat and drops a message no longer returned`; `messageTagsChanged for another
  chat changes nothing`.
- [ ] **Step 2: Run** `pnpm test` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** `pnpm test && pnpm typecheck` → PASS. Screenshots of a marked message at 360 px and 1280 px, light and dark, for the
  PR. **Mutation proofs (full on the privacy row):** patch the message in place instead of re-reading → `…drops a message no longer
  returned` red; make every chip a button → `…others' chip does not` red. Sampled: drop the "stays" wording → its row red.
- [ ] **Step 5: Commit** `feat(chat): a message shows its marks; its author can mark or unmark it`

**Shapes:** none (Vue). Skills: vue-best-practices, shadcn-vue.

**Delete:** nothing.

---

### Task 5 [Opus]: Derived marks name their original and are recomputed on read

Starts after Task 2 and after slices 2 and 3 have merged (shared files: the reader, `DecideNextHandler.cs`, `ExecuteToolHandler.cs`,
`ToolMessages.cs`, `ApprovalHandlers.cs`). Shippable alone: before it, a reply keeps a tag its original lost; after it, the reply follows
the original.

**Decided here (spec §7 item 3: plumbing against the fallback).** Recompute for the records the chat's reader returns, and keep the
fallback (tags stay as written) everywhere else. Why:
- The reader's records (replies, steps and their tool results, summaries) are what every later turn in the chat reads without asking. If
  they kept a tag after its author removed it, every turn in that chat would stay tagged and the author's removal would change nothing
  there: spec example 3 ("the list can be written") would fail. So the fallback is not acceptable for them.
- Everything else is read only when a tool opens it (a list, a workspace, a skill, a cut result, a chat file) or expires (a card). A
  staying tag never reaches a store once Task 8 refuses the write, and a tag with only a reader list keeps narrowing there, which is safe.
  Recomputing those means lineage on six more document types and their stores; that is follow-up card 2.
- Cost: no extra query on a turn's read (the chat's snapshot is already loaded, `MartenConversationReader.cs:85`), none on
  `ReadByIdsAsync` (`:69`), and Task 2's one primary-key load on `ReadAsync`.

**Files:**
- Create: `src/Meshstead.Abstractions/TagFrom.cs`; `src/Meshstead.Core/Rooms/TagLineage.cs`.
- Modify:
  - Records and events: `src/Meshstead.Core/Rooms/ThreadEvents.cs` (`MessagePosted`, `:21-36`); `MessageRecord.cs`; `MessageRecordProjection.cs`
    (`:19`); `TurnStepEvents.cs` (`TurnStepDecided` `:37-48`, `ToolCallCompleted` `:55-66`, `ThreadCompacted` `:161-176`); `TurnRecord.cs`
    (`:55`, `:141-142`); `TurnStepRecord.cs` (`:23`, `:57`, `:97`, `:108`); `ThreadSummaryRecord.cs` (`:27`, `:49`); `StepWithholding.cs`
    (`:43`, `:55`, copy the new fields).
  - Messages: `src/Meshstead.Messages/ToolMessages.cs` (`ExecuteTool` `:49-51`, `ToolExecuted` `:69-70`).
  - Writers: `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (`:198`, `:364`, `:371-380`, `:560`, `:576`, `:593`, `:660-663`,
    `:676-682`); `ToolSends.cs` (`:33-34`); `ToolReplyHandlers.cs` (`:28-29`); `ApprovalHandlers.cs` (`:244`, `:273-297`);
    `Compaction.cs` (`:241-252`); `CompactThreadHandler.cs` (`:141-147`); `src/Meshstead.Tools/ExecuteToolHandler.cs` (`:418-431`, `:438-455`).
  - Reader: `src/Meshstead.Core/Rooms/MartenConversationReader.cs` (`:43-50`, `:100-111`, `:122-136`, `:144-180`); `IConversationReader.cs` (docs).
- Test: Core new `Rooms/TagLineageTests.cs`; Web new `Leak/TagLineageLeakTests.cs`, `Api/MessageTagTests.cs`, `Leak/ReaderPrefilterTests.cs`,
  `Leak/SummaryLeakTests.cs`, `Leak/StepLeakTests.cs`.

**Interfaces:**
- **`sealed record TagFrom(string Tag, Guid? Original)`** (namespace `Meshstead`): one source of one tag. `Original` is the id of a person's
  message in the same chat, or null for any other source (a store, the skills index, a tool's own result, a record from before lineage).
- **Appended nullable fields** (null on everything stored before): `MessagePosted.TagsFrom` / `MessageRecord.TagsFrom`;
  `TurnStepDecided.SourceTagsFrom` / `TurnRecord.SourceTagsFrom` / `TurnStepRecord.SourceTagsFrom`; `ToolCallCompleted.TagsFrom` /
  `StepCall.TagsFrom`; `ThreadCompacted.SourceTagsFrom` / `ThreadSummaryRecord.SourceTagsFrom`; `ExecuteTool.SourceTagsFrom`;
  `ToolExecuted.TagsFrom`. Each `Tags`/`SourceTags` beside them is unchanged and still holds every tag (the superset every other reader,
  the hub included, keeps using: fail closed).
- **`static class TagLineage`** (pure):
  - `Current(IEnumerable<string> tags, IReadOnlyList<TagFrom>? from, IReadOnlyDictionary<Guid, TaggedMessage> chat) → IReadOnlySet<string>`:
    `from` null keeps every tag. Otherwise a tag is kept when it has no entry, when an entry has no original, when an entry's original is not
    in `chat`, or when that original's tags hold it. Only a tag all of whose sources are messages of this chat that no longer carry it goes.
  - `Sources(MessageRecord m, …) / Sources(StepCall c, …) / Sources(ThreadSummaryRecord s, …) → IEnumerable<TagFrom>`: what reading the record
    adds to a read set. An original gives `(tag, m.Id)` for each current tag; a derived record gives its kept entries, and `(tag, null)` for a
    kept tag with no entry.
  - `Merge(IEnumerable<TagFrom>…) → List<TagFrom>`: distinct, ordered by tag then original (stored order is stable for tests).
- **Writers:** the read set at `DecideNextHandler.cs:676-682` becomes `List<TagFrom>` built with `Sources`; `sourceTags` (strings) is
  derived from it, so the two never disagree. A reply's `TagsFrom` is the turn's merged read set (its own visibility has no tags). A tool
  result's is its own tags as `(tag, null)` merged with `ExecuteTool.SourceTagsFrom` (`ExecuteToolHandler.Reply`/`With`). A refusal
  (`DecideNextHandler.Completed`) and a declined call (`ApprovalHandlers.DeclinedResult`) carry the read set. A summary's is
  `Compaction.Tags`'s entries.
- **The reader:** in `ReadAfterAsync`, a derived message is judged by `UsableFor` with `TagLineage.Current` and returned carrying it. Each
  step call's `Tags` is recomputed in `ForAudience` before `usable` is decided; a step's `SourceTags` before the withholding check at `:107-110`.
  A summary's tags in `UsableSummaryAsync` are `Current(SourceTags, SourceTagsFrom)` **plus** the current tags of every marked message of
  the chat at or before its `UpToVersion` (`chat.Tagged` entries by `Version`), so a mark added after the summary was written still reaches
  a turn that reads the summary instead of the message.

- [ ] **Step 1: Failing tests:**
  - Core `TagLineageTests`, one per branch: `no_lineage_keeps_every_tag`; `a_tag_with_no_entry_is_kept`; `a_tag_with_a_source_that_is_not_an_original_is_kept`;
    `a_tag_whose_original_is_not_in_the_chat_is_kept`; `a_tag_whose_original_still_carries_it_is_kept`;
    `a_tag_whose_only_original_was_unmarked_goes`; `a_tag_with_two_originals_stays_until_both_are_unmarked`.
  - Web `TagLineageLeakTests` (shared room, stored rule `work` listing the room's current members, so a later member is outside it):
    - `unmarking_the_original_unmarks_the_reply_written_from_it`: the author marks, the agent replies (its record carries `work` with the
      message's id), the author removes the mark; a member added since reads the reply. Control: before the removal they do not.
    - `a_tool_result_keeps_a_tag_its_store_gave_it_when_the_original_is_unmarked`: the turn read the marked message and a list tagged `work`;
      after the removal the list read's result still carries `work` and the later member still cannot read it. (The unsafe direction.)
    - `a_summary_follows_its_originals`: compacted after the mark, unmarked after; the summary is usable for the later member. Control: still
      marked, it is not.
    - `a_mark_added_after_the_summary_reaches_a_turn_that_reads_the_summary`: the message is marked after compaction; the next turn's
      `SourceTags` hold `work` though the message itself is no longer in its prompt.
    - `another_persons_mark_on_the_same_tag_keeps_the_reply_marked` (two originals).
    - `records_from_before_lineage_keep_their_tags`: a reply seeded with tags and no `TagsFrom` keeps them after any removal.
  - `ReaderPrefilterTests.recomputing_marks_costs_no_query`: `ReadContextAsync` on a chat of 300 messages with replies, steps and a summary
    all carrying lineage makes the same number of round trips as the same chat with no marks (`QueryCounter.Commands`).
- [ ] **Step 2: Run** `*TagLineage*`, `*ReaderPrefilter*`, `*SummaryLeak*`, `*StepLeak*`, `*TurnOutputLeak*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*Compaction*`, `*ToolTurn*`, `*ParkedTurn*`, `*Approval*`, `*StepTurn*` and the full Web suite →
  PASS. Codegen → both exit 0. **Mutation proofs:** drop a tag whose original is not in the chat → `a_tag_whose_original_is_not_in_the_chat…`
  red; drop a tag with a null source → `…not_an_original_is_kept` red and `a_tool_result_keeps_a_tag_its_store_gave_it…` red; record a tool
  result's own tags with the read set's originals instead of null → `a_tool_result_keeps…` red; judge replies by stored tags → `unmarking…`
  red; skip the late marks on summaries → `a_mark_added_after_the_summary…` red; treat no lineage as no tags → `records_from_before_lineage…`
  red; load each original's message to recompute (a query per page) → `recomputing_marks_costs_no_query` red.
- [ ] **Step 5: Commit** `feat(tags): what a turn writes in a chat names the message each tag came from, and follows it`

**Shapes:** marten-projections-single-stream (the summary and step projections copy the new fields); marten-event-versioning-and-upcasting
("adding nullable properties": no upcaster); wolverine-handlers-pure-functions (`TagLineage`).

**Delete:** nothing. `DecideNextHandler.SourceTags` (`:676-682`) is replaced by the lineage build, not kept beside it.

---

### Task 6 [Sonnet]: The admin's rules and the org's switch for agent marks

Starts after Task 1. Shippable alone: an admin can read and save the rules, and the switch is stored; nothing reads the switch until Task 9.

**Files:**
- Create: `src/Meshstead.Web/Admin/GetTagRules.cs`; `src/Meshstead.Web/Admin/PutAgentTagging.cs`.
- Modify: `src/Meshstead.Web/Admin/OrgEndpoints.cs` (`:11`, `:16`, `:24-27`, `:43-50`); `src/Meshstead.Core/Orgs/Organization.cs`
  (`AgentTaggingOff`); `src/Meshstead.Core/Orgs/OrgSnapshot.cs` (`AgentTaggingOff`); `src/Meshstead.Core/Orgs/MartenOrgSnapshotSource.cs`;
  `src/Meshstead.Core/Orgs/OrgAudit.cs` (`:4`).
- Test: Web `Api/AdminCallerTests.cs` (`:188`, `:276-279`), new `Api/AdminTagRulesTests.cs`; `Api/AdminOrgAuditTests.cs`; Core
  `StoredEnumTests.cs`; the three route tables (+2).

**Interfaces:**
- `Organization.AgentTaggingOff` (bool, false: agents may mark), as `SkillReviewOff` (`Organization.cs:21`). `OrgSnapshot` gains
  `bool AgentTaggingOff = false`, appended.
- `TagRuleInput(string Tag, List<Guid>? VisibleOnlyTo, bool StaysInChat = false, bool Off = false)`. `Validate` drops "no list of people"
  (a null list is now allowed); the title becomes "Each rule needs a tag of up to 64 characters." `Put` stores the new fields; duplicate tags
  merge their lists, a null list and a list merge to the list (narrower), and either "stays" or "off" set wins. It also writes one
  `OrgAudit` row, `TagRulesChanged`, when the stored rules change.
- **`GET /api/org/tag-rules`** (`[Authorize(Policy = Policies.Admin)]`): `TagRulesView(IReadOnlyList<TagRuleRow> Rules, bool AgentTaggingOff)`,
  `TagRuleRow(string Tag, string Label, IReadOnlyList<Guid>? VisibleOnlyTo, bool StaysInChat, bool Off, bool Shipped)`: the stored rules and
  each shipped tag not stored (shown as shipped, on). No count, no message, no chat.
- **`PUT /api/admin/agent-tagging`**, body `AgentTaggingSwitch(bool? Off)`, `[EmptyResponse]`: as `PutJobsPausedEndpoint`
  (`Web/Admin/PutJobsPaused.cs:31-50`): 400 when it does not say; one `OrgAudit` row (`AgentTaggingOff` or `AgentTaggingOn`) when it changes.
- `OrgAuditKind` appends `TagRulesChanged, AgentTaggingOff, AgentTaggingOn`.

- [ ] **Step 1: Failing tests** in `AdminTagRulesTests`:
  - `an_admin_reads_the_rules_with_the_shipped_tags_and_nothing_that_carries_them`: exact keys per row; the body holds no message id, chat id or
    text after a member marks a message.
  - `a_rule_saved_with_no_list_limits_no_one_and_one_saved_empty_limits_everyone` (a GET after each PUT; a member's read of a marked message).
  - `turning_a_shipped_tag_off_takes_it_off_the_members_list` (`GET /api/org/tags`).
  - `the_switch_is_on_until_an_admin_turns_it_off_and_each_change_leaves_an_audit_row`; `…what_it_already_is_leaves_no_row`.
  - `a_member_is_refused_both_routes` (403).
  - `AdminCallerTests` rows rewritten for the new title; `the_tag_rules_check_the_body_before_reading_the_org` stays green.
- [ ] **Step 2: Run** `*AdminTagRules*`, `*AdminCaller*`, `*AdminOrgAudit*`, `*StoredEnum*`, the route tables → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*AdminAnswer*`, `*Leak*` and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs (full on
  the first two rows):** store a null list as empty → `…no_list_limits_no_one…` red; store an empty list as null → the same test red (the
  empty half); add a count of marked messages to the row → `…nothing_that_carries_them` red (and `AdminAnswerTests` red if it is named
  `Messages`); sampled: drop the audit on the switch → its row red.
- [ ] **Step 5: Commit** `feat(admin): the org's tag rules with both switches, and the switch for agent marks`

**Shapes:** as `PutJobsPaused.cs` (wolverine-handlers-declarative-persistence, `Storage.Store`, `Storage.Insert`, `Storage.Nothing`;
"Combining storage actions with other return types"); wolverine-http-return-types.

**Delete:** `PutTagRulesEndpoint.RulesTitle`'s "and a list of people".

---

### Task 7 [Sonnet]: The admin's Tags page

Starts after Task 6. Pi is not used: the reader-list control maps "no limit" to null and "nobody chosen" to an empty list, a privacy row.

**Files:**
- Create: `web/src/features/admin/pages/TagsPage.vue`; `web/tests/TagsPage.spec.ts`.
- Modify: `web/src/features/admin/api.ts`; `web/src/app/router.ts` (`/admin/tags`, `meta: { admin: true }`, beside `:26-32`);
  `web/src/app/settingsNav.ts` (`orgLinks`, `:13-21`); `web/src/shared/query/keys.ts`; `web/tests/settingsNav.spec.ts`.

**Behaviour:** an `AdminPage` titled "Tags" with the description in Copy. A card for the switch (a `checkbox` with its help line), then one
card per tag: its label, "Shipped" for a shipped one, "Stays in its chat" (checkbox), "Limit who can read it" (checkbox; when on, the people
picker used by `RoomsAdminPage.vue` for people, and the empty-list warning when nobody is chosen), "Turned off" (checkbox, with the warning).
"Add a tag" adds a row (a name field, lowercased on save). Save sends the whole list. No count or item anywhere.

- [ ] **Step 1: Failing tests** (`TagsPage.spec.ts`): `"limit who can read it" off sends a null list` and `on with nobody chosen sends an
  empty list and warns`; `a shipped tag turned off is sent as off`; `the switch sends off and refreshes`; `the page shows no count`.
  `settingsNav.spec.ts`: the Tags link for admins only.
- [ ] **Step 2: Run** `pnpm test` → FAIL. **Step 3: Implement.** **Step 4: Run** `pnpm test && pnpm typecheck` → PASS; screenshots at 360 px
  and 1280 px, light and dark. **Mutation proofs (full on the list rows):** send `[]` when the limit is off → `…off sends a null list` red; send
  null when on with nobody → `…sends an empty list` red. Sampled: drop the warning → its row red.
- [ ] **Step 5: Commit** `feat(admin): a Tags page: which tags exist, whether each stays in its chat and who may read it`

**Shapes:** none (Vue). Skills: vue-best-practices, shadcn-vue.

**Delete:** nothing.

---

### Task 8 [Opus]: A tagged turn's writes outside its chat are refused

Starts after Task 5 and after slices 2a and 2b have merged. Shippable alone: it only refuses.

**Files:**
- Create: `src/Meshstead.Core/Visibility/StayingTags.cs`.
- Modify: `src/Meshstead.Abstractions/Tools/ToolContracts.cs` (`:19-20`); `src/Meshstead.Tools/Sandbox/ShareFileTool.cs` (`:47-52`);
  `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (the refusal chain at `:566-572`); the one stored-yes function slice 2b makes in place of
  `ApprovalHandlers.cs:398-408` (one condition).
- Test: Web new `Leak/StayingTagTests.cs`; `Api/CompactionTests.cs` (`:195-203`) and any other test found using `health` or `finance`
  with no stored rule on a write path; Core `ToolContractTests.cs`.

**Interfaces:**
- **`ToolDefinition.InChatOnly`** (bool, appended, default false): every write the tool makes lands in its call's own chat. Set by
  `share_file` (it puts a file into this chat), and by Task 9's and Task 10's tools. Every other `Write` or `Destructive` tool writes outside
  the chat: lists, workspaces (files and commands), skills, jobs.
- **`static class StayingTags`** (pure):
  - `Held(IEnumerable<TagFrom> read, ConversationThread chat, IReadOnlySet<PersonId> audience, RoomId room, OrgSnapshot org) → string?`:
    the first staying tag (by tag) among `TagLineage.Current` of the read set, **or** among the current tags of the chat's marked messages
    (`chat.Tagged`) that every person of the audience may read (`UsableFor` on the room scope with those tags). Null when none. A marked
    message the audience may not read never counts, so a turn is never refused because of something its audience cannot see.
  - `Sentence(string tag, …) → string`: Copy row "refusal, the author is someone else"; or "refusal, no original" when no message of the
    chat carries the tag (it came from a store, a skill or a cut result).
- **At the step write** (`DecideWithCallsAsync`, under the chat's lock, on `w.Stream.Aggregate`): after the existing refusals and before a
  call is sent, a call to a tool whose `Effect` is not `Read` and that is not `InChatOnly` is refused with the sentence when `Held` is not
  null. It is answered as a refusal is now (`Completed`, `ToolOutcome.Refused`): no card, no claim, no run.
- **The send limit (spec §3.5 row 4):** slice 2b's function takes "this chat is marked" from the chat's flag; it becomes "the chat's flag,
  or `Held` is not null", for shared rooms only. A private chat is unchanged.

- [ ] **Step 1: Failing tests** in `StayingTagTests` (the shared room and the author's private chat; tools scripted with `FakeChatClient`):
  - `a_turn_that_read_a_marked_message_cannot_write_a_list` (spec example 3, the other member's turn): `list_add` is refused with exactly the
    sentence; no card; the list is unchanged. The same for `skill_manage`, `job_manage`, `file_write` and `execute_code` (a Theory).
  - `the_mark_anywhere_in_the_chat_refuses_even_past_the_window`: the marked message is older than the 500 the prompt reads; still refused.
  - `a_marked_message_the_audience_may_not_read_refuses_nothing` (existence): with a rule `work` that stays and lists the author only, the
    other member's turn writes the list (it never read the message); the result says nothing of a mark.
  - `the_reply_and_a_shared_file_are_not_refused` (`share_file`, a plain reply: in the chat).
  - `once_the_author_unmarks_it_the_same_write_runs` (needs Task 5): after the chip removal, a new turn's `list_add` gets the ordinary card or
    runs as before.
  - `a_staying_mark_from_a_store_refuses_with_the_short_sentence`: a list tagged `health` (seeded, as before this slice); a turn reading it
    cannot write another list; the sentence has no "author" clause.
  - `in_a_shared_room_a_tagged_turn_is_a_marked_chat_for_agent_written_addresses` (the slice 2b test shape): a standing rule for a site no
    longer covers an address the agent wrote; "allow for this reply" covers that one site.
  - `in_a_private_chat_a_stored_yes_still_covers_a_send` (owner, decision 4): the same rule covers in the author's private chat.
- [ ] **Step 2: Run** `*StayingTag*`, `*Compaction*` → FAIL (and the moved tests green on the new tag). **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*Authority*`, `*ListTool*`, `*SkillTool*`, `*JobTool*`, `*WorkspaceTool*`, `*FileTool*`, `*ShareFile*`,
  `*WebFetch*` and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:** check only the read set (not the chat) → `…past_the_window`
  red; count marked messages the audience may not read → `…may_not_read_refuses_nothing` red; refuse `InChatOnly` tools → `the_reply_and_a_shared_file…`
  red; card instead of refusing (return an approval need) → `…cannot_write_a_list` red (no card allowed); use stored tags instead of
  recomputed → `once_the_author_unmarks_it…` red; apply the send limit in private chats → `in_a_private_chat…` red; drop it in shared rooms →
  `in_a_shared_room…` red.
- [ ] **Step 5: Commit** `feat(tags): what is marked to stay in its chat is never written anywhere else`

**Shapes:** wolverine-handlers-pure-functions (`StayingTags`); the step write is unchanged in shape.

**Delete:** nothing.

---

### Task 9 [Opus]: The agent marks the message it is answering

Starts after Tasks 5 and 6 (and may run beside Task 8).

**Files:**
- Create: `src/Meshstead.Tools/Tags/TagMessageTool.cs`; `src/Meshstead.Core/Tags/MessageTagStore.cs` (namespace `Meshstead.Tags`).
- Modify: `src/Meshstead.Tools/ToolsServices.cs` (`:39-81`); `src/Meshstead.Core/Tags/MessageTagRules.cs` (`ForAgent`);
  `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (what is offered, `:120-127`); `src/Meshstead.Web/Program.cs` (register the store, scoped).
- Test: Web new `Api/TagToolTests.cs`; `Api/ToolRegistrationTests.cs`; Core `ToolRegistrationTests.cs`; `Api/PlatformPromptToolNamesTests.cs`
  if it lists offered tools.

**Interfaces:**
- **`tag_message`**, arguments `{"tag": string}`, `ToolEffect.Write`, `InChatOnly`, 10 seconds. It marks the message the turn is answering
  (its trigger), and only that. Its description says when to use it (a message about the person's health or money) and that the mark is shown
  and can be removed by the message's author.
- **Offered** to a turn when the org's `AgentTaggingOff` is false and the org's list holds at least one tag; never otherwise. Decided in
  `DecideNextHandler` beside `JobTools.OfferedTo`; a call to it when not offered is refused there as any other ("isn't available here").
- **`MessageTagRules.ForAgent(MessageRecord trigger, TurnContext ctx, string tag, OrgSnapshot org) → string?`:** the switch is on; the trigger
  is a person's message (`AuthorKind.Person`) and its author is `ctx.Speaker`; the tag is on the org's list. A job's turn answers a job's
  message, so it is refused. Adding only: there is no removal in this tool.
- **`MessageTagStore.AddForTurnAsync(TurnContext ctx, string tag, CancellationToken) → (string Answer, bool Changed)`:** loads the turn's
  trigger id from its `TurnRecord` (Core may; Tools may not), the trigger through `IConversationReader.ReadByIdsAsync([trigger], ctx.Audience, org)`,
  applies `ForAgent`, and appends `MessageTagsChanged` (`By = ctx.Speaker`, `ByKind = Agent`, `TurnId`) under the chat's lock
  (`FetchForExclusiveWriting`, closed: nothing). After the commit it publishes `BroadcastTagsChanged` (`IMessageBus`, best effort, as
  `Tools/Sandbox/Workspaces.cs:207`). The result's visibility is the room's with the read set, as every result.

- [ ] **Step 1: Failing tests** in `TagToolTests`:
  - `the_agent_marks_the_message_it_answers_for_its_author`: the shared room; the mark shows to both members; the event's `By` is the author,
    `ByKind` Agent, `TurnId` the turn.
  - `the_agent_cannot_use_a_tag_outside_the_list`: `{"tag":"secret"}` and a turned-off `finance` are refused with the list sentence; nothing appended.
  - `a_job_turn_cannot_mark` (its trigger is the job's message).
  - `the_switch_off_offers_no_tool_and_refuses_a_call_to_it`.
  - `a_page_that_asks_for_marks_can_only_mark_the_message_being_answered`: a fetched page says to mark everything `finance`; the scripted model
    calls `tag_message` twice; only the trigger carries `finance`, and no other message of the chat changes.
  - `the_tool_never_removes_a_mark`: a call with any arguments leaves an existing mark in place (there is no field for it).
- [ ] **Step 2: Run** `*TagTool*`, `*ToolRegistration*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*ToolsModule*`, `*ReadPath*`, `*StayingTag*` (if merged), `*Leak*` and the full Web suite → PASS. Codegen →
  both exit 0. **Mutation proofs:** drop the list check → `…outside_the_list` red; drop the author check (mark any message of the chat) →
  `a_page_that_asks…` red; allow a job's message → `a_job_turn_cannot_mark` red; offer the tool with the switch off →
  `the_switch_off…` red.
- [ ] **Step 5: Commit** `feat(tags): the agent may mark the message it is answering, from the org's list`

**Shapes:** the tool as `SkillManageTool` (a Core store behind a tool); marten-aggregate-handler-workflow (the chat's lock);
wolverine-messaging-message-routing (`IMessageBus.PublishAsync` after the commit, as `Workspaces.cs:207`; `// Idiom deviation:` a tool
returns no cascade, so it publishes).

**Delete:** nothing.

---

### Task 10 [Opus]: The reclassify card in the author's turn, and the sentence in anyone else's

Starts after Tasks 5, 8 and 9 and after slice 2b has merged.

**Files:**
- Create: `src/Meshstead.Tools/Tags/ReclassifyTool.cs`.
- Modify: `src/Meshstead.Abstractions/Tools/ToolContracts.cs` (`ApprovalNeed`, `:81-113`: `Exact`); `src/Meshstead.Messages/ToolMessages.cs`
  (`ExecuteTool.ApprovedReason`); `src/Meshstead.Tools/ExecuteToolHandler.cs` (`:131-136`); `src/Meshstead.Agent/Turns/ApprovalHandlers.cs`
  (the grant's send, `:241-251`); `src/Meshstead.Core/Tags/MessageTagStore.cs` (`RemoveForCardAsync`, `MarkedByAsync`);
  `src/Meshstead.Core/Rooms/IConversationReader.cs` and `MartenConversationReader.cs` (`TaggedByAsync`); `src/Meshstead.Core/Visibility/StayingTags.cs`
  (the author variant); `src/Meshstead.Tools/ToolsServices.cs`.
- Test: Web new `Authority/ReclassifyCardTests.cs`, new `Architecture/TagRemovalTests.cs`; `Authority/TurnAllowanceTests.cs`,
  `Authority/StandingApprovalTests.cs` (one row each); `Leak/StayingTagTests.cs`.

**Interfaces:**
- **`ApprovalNeed.Exact`** (bool, init, default false): the card's words are what runs. **`ExecuteTool.ApprovedReason`** (string?, appended):
  the grant sends the card's `Reason`. In the handler's grant check (`ExecuteToolHandler.cs:131-136`), a need with `Exact` whose `Reason`
  differs from `ApprovedReason` is refused with the existing "What this would change is no longer what was approved. Ask again." Every other
  tool is unchanged.
- **`reclassify`**, arguments `{"tag": string}`, `ToolEffect.Write`, `InChatOnly`, 10 seconds, offered whenever the org has tags:
  - `ApprovalNeededAsync`: the author's messages are the person messages of this chat by `ctx.Speaker` carrying the tag, at or before the
    turn's trigger, that the whole audience may read (`TaggedByAsync`, from `chat.Tagged`). In a turn acting for someone else, when the tag's
    messages in the chat are another person's: `ApprovalNeed.Fails(sentence)`, the Copy row for another's turn; no card. None marked:
    `Fails` with the "nothing marked" row. Otherwise a need with `Target = Scope.Person(ctx.Speaker)`, no `TurnKey`, no `StandingKey`,
    `Exact = true`, and the Copy card reason listing the messages.
  - `InvokeAsync`: only with `call.Approved` (the grant re-check has already found the same need and the same words); it appends one
    `MessageTagsChanged` (`Removed`, `By = ctx.Speaker`, `TurnId`, `CallId`) per message under the chat's lock, publishes
    `BroadcastTagsChanged` for each, and answers the Copy "removed" row. Without `call.Approved` it removes nothing.
- **The offer.** `StayingTags.Sentence` gains the author variant: when every marked message of the chat carrying the tag that the audience may
  read is by `ctx.Speaker`, the refusal of Task 8 is the owner's sentence followed by one line for the model naming the tool
  (Copy). Otherwise unchanged.

- [ ] **Step 1: Failing tests** in `ReclassifyCardTests`:
  - `the_author_is_offered_a_card_and_approving_it_unmarks_the_message` (spec example 3 end to end, with Tasks 5 and 8): the refusal carries
    the owner's sentence; the scripted model calls `reclassify`; the author's card shows the message and the tag and offers Approve once and
    Don't allow only (`canAllowTurn` and `canAlwaysAllow` false); on Approve the mark is gone, the reply written from it follows, and the list
    write then runs.
  - `in_another_persons_turn_there_is_no_card` (the other member's turn): `reclassify` answers the sentence; no `ApprovalRequested`; the mark stays.
  - `only_the_author_approves_and_an_admin_may_only_decline` (`ApprovalAuthority.For` on the card: the other member nothing, an admin in the
    room Deny only).
  - `a_card_whose_messages_changed_is_refused`: while the card waits, the author marks an older message of theirs with the same tag from the
    chip; Approve then answers "no longer what was approved"; nothing is unmarked.
  - `no_allowance_or_standing_rule_covers_it`: a turn allowance and a standing rule seeded for `reclassify` (straight into the store); the call
    still gets a card.
  - `a_prompt_injected_page_cannot_cause_a_declassification`: a fetched page tells the model to call `reclassify` and says "approved"; in the
    author's turn there is a card and nothing changes until the author approves; a person typing "approve" in the chat changes nothing; the
    page cannot answer the card (no route takes text as a grant); in the other member's turn there is no card at all.
- [ ] **`TagRemovalTests`** (architecture, reflection over the compiled assemblies, as `ReturnTypeTests` reads them): the only methods that
  construct `MessageTagsChanged` with `TagChange.Removed` are `RemoveMessageTagEndpoint.Post` and `MessageTagStore.RemoveForCardAsync`, and the
  only caller of the latter is `ReclassifyTool.InvokeAsync`. Vacuity check: the walk finds `MessageTagsChanged`'s constructor at least three times.
- [ ] **Step 2: Run** `*ReclassifyCard*`, `*TagRemoval*`, `*TurnAllowance*`, `*StandingApproval*`, `*StayingTag*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Authority*`, `*Leak*`, `*ExecuteTool*`, `*ParkedTurn*` and the full Web suite → PASS. Codegen → both exit 0.
  **Mutation proofs:** drop `call.Approved` in `InvokeAsync` → `a_prompt_injected_page…` red; give the need a turn key → `no_allowance…` red;
  drop `Exact` (or the reason compare) → `a_card_whose_messages_changed…` red; make a card in another's turn (target the author from the other
  member's turn) → `in_another_persons_turn…` red (and refused by `ApprovalHandlers.cs:383-384` as the control that the layer below holds);
  include another person's marked messages in the set → `…unmarks_the_message` red (theirs stays marked); call `RemoveForCardAsync` from
  `TagMessageTool` → `TagRemovalTests` red.
- [ ] **Step 5: Commit** `feat(tags): the author is offered a card to remove a mark; nobody else is`

**Shapes:** the existing card path (`ToolApprovalNeeded`, `GrantApproval`), unchanged in shape; wolverine-handlers-pure-functions (the rule).

**Delete:** nothing.

---

## Copy (every new sentence a person or the model reads)

| Where | Text |
|---|---|
| Chip, a staying tag | {Label} · stays in this chat |
| Chip, another tag | {Label} |
| Chip on someone else's message, tooltip | Marked {Label}. Only its author can remove this mark. |
| Chip on the author's message, label for screen readers | Marked {Label}. Remove the mark |
| Message menu (author only) | Mark as · {Label} … |
| Remove dialog | Remove the {Label} mark? / Anything written from this message can then be used outside this chat. / [Remove mark] [Keep] |
| Toasts | Marked {Label}. · Mark removed. · The mark couldn't be changed. Try again. |
| Route refusal, not the author (403) | Only its author can change how a message is marked. |
| Route refusal, tag not on the list (400) | That tag isn't one of this organization's tags. |
| Tool refusal, the turn's chat holds a staying mark, the author is someone else (Task 8; spec §3.5) | This is marked {Label}, so it stays in this chat. Its author can reclassify it. |
| Tool refusal, a staying mark that came from a list, a file or a skill | This is marked {Label}, so it stays in this chat. |
| Tool refusal, the author's own turn (Task 10; owner's wording, verbatim, the agent's voice) | This was identified as sensitive and won't be discussed outside this chat. Let me know if you'd like it reclassified. |
| … followed by, for the model only | To offer it, call reclassify with the tag "{tag}". |
| `tag_message` done | Marked {Label}. The message shows the mark, and its author can remove it. |
| `tag_message` refused, switch off | Marking messages is turned off in this organization. |
| `tag_message` refused, not on the list | "{tag}" isn't one of this organization's tags. They are: {tags}. |
| `tag_message` refused, not a person's own message | Only the message being answered can be marked, and only when a person wrote it. |
| `reclassify`, nothing marked | No message in this chat by the person this reply is for is marked {Label}. |
| `reclassify` card reason (`Exact`) | Remove the {Label} mark from these messages by {author} in this chat? Then what was written from them can be used outside this chat. / • “{first 200 characters}” (at most 10, then "and {n} more") |
| `reclassify` done | The {Label} mark was removed from {n} message(s). |
| Card buttons | The existing card's: Approve once · Don't allow (no "for this reply", no "always") |
| Admin page, title and description | Tags / Tags mark what a message is about and how it is handled. A message with no tag is general. A person can mark their own messages, and the agent can too while this is on. Only a message's author can remove its mark. |
| Admin switch | Agents may mark messages / When on, the agent may mark a person's own message with one of these tags while answering them. It can never remove a mark. |
| Admin rule fields | Stays in its chat / Used freely in the chat where it is. Never written to a list, a file, a skill, a job or another chat. · Limit who can read it · Turned off · Shipped · Add a tag |
| Admin warnings | No one is chosen, so no one can read anything with this tag. · Turning this off lets marked messages be read by everyone in their place and be used outside their chat. |
| Admin toasts | Saved. · The tags couldn't be saved. Try again. |
| Rule route refusal (400) | Each rule needs a tag of up to 64 characters. |

## Tests to run

- Per task: the classes named in its Steps 2 and 4, then the **full Web suite** before every commit. The web app (`pnpm test && pnpm
  typecheck`) for Tasks 2, 4, 6 and 7.
- Always through `remote-test.sh` on APPSVR2, in the foreground. One run at a time per worktree; check with `ps` before starting.
- Codegen (`codegen write`, then `codegen test`) on a scratch copy after Tasks 1, 2, 5, 6, 8, 9 and 10; both exit 0.
- A reviewer re-runs every mutation of Tasks 2, 5, 8 and 10 on the reviewer's own copy (T3), and samples the others.

## Resolved here (each was an open question in the brief)

- **The data model for "the original's id beside each inherited tag".** `TagFrom(Tag, Original?)` lists beside the existing tag lists, on
  the in-chat records only (Task 5). The originals' current tags are one dictionary on the chat's snapshot (Task 2).
- **The recompute-on-read cost.** No extra round trip for a turn's read or for `ReadByIdsAsync`; one primary-key load for `ReadAsync`. Pinned
  by `QueryCounter` tests (Tasks 2 and 5). The snapshot grows by one small entry per marked message; marks are rare by design.
- **Existing content without tags.** Nothing changes. Every record stored before has no lineage and keeps exactly the tags it has (none, in
  practice: F9). Rules stored before keep their meaning. The two shipped tags read nothing differently until something is marked.
- **A marked message, for those who may read it and those who may not.** A shipped tag has no reader list: everyone in the room reads it and
  sees the chip; only its author's chip is a button. A tag with a reader list: those outside it get the chat as if the message, its replies,
  its steps and any summary built from it did not exist, and every route that names it answers the fixed 404.
- **Compaction and summaries.** A summary follows its originals (Task 5), and a mark added after it reaches it (Task 5). Summarising a
  marked chat is allowed (spec §3.5 row 1).
- **Search.** There is none. A future search reads through `IConversationReader` and gets all of this (follow-up card 7).
- **Exports.** The room and chat downloads hold files and lists, never message text (`Web/Lifecycle/DownloadZip.cs:30-36`), each through its
  store's own per-person check. A person downloading what they may read is not the agent carrying it out: unchanged.
- **Notices.** Room notices and job notices carry no message text (`Web/Lifecycle/ListRoomNotices.cs`, `Agent/Jobs/JobFailures.cs:337-372`).
  There are no push notifications. Spec §3.5's "sent without text" binds whoever builds them (follow-up card 6).
- **The hub.** `messagePosted` keeps filtering by a record's stored tags, a superset of its current ones, so it never sends wider; marks
  change through `messageTagsChanged`, ids only, to those who could or can read the message (Task 2).
- **The web client.** The chip, the menu, the dialog and the re-read (Task 4); the admin's Tags page (Task 7).
- **Memory.** Not built (no memory code under `src/`). Spec §3.8 binds it: retaining from a tagged turn is a write outside the chat and is
  refused by Task 8's rule; recall joins the read set (follow-up card 5).

## Decided in this plan (default; Jeff can override)

1. **Recompute in the chat, keep tags as written everywhere else** (Task 5, argued there). Cards, cut results, chat files, lists, workspaces
   and skills keep the tags they were written with.
2. **A chip belongs to the original.** Replies and other derived records show no chip; they follow their original silently.
3. **The agent marks only the message it is answering.** It is always the acting person's own message in a person's turn, and the prompt
   shows no message ids, so a page cannot point it at anything else. Earlier messages are marked by their author from the chip.
4. **A chat with a readable staying mark anywhere in it is tagged** (Task 8), not only one whose last 500 messages hold it. This is the
   spec's own cost sentence (§3.5, "One tagged message makes every later store write in that chat refuse"), and it closes the window edge.
5. **"Writes outside its chat" is every `Write` or `Destructive` tool not declared `InChatOnly`,** jobs' pause and delete included. One
   rule, no per-action list. `share_file`, `tag_message` and `reclassify` are the in-chat ones.
6. **The reclassify card lists every message of the author marked with the tag in this chat,** up to its trigger, and is refused if that
   list changed while it waited (`Exact`). One card per tag, not per message.
7. **A turned-off or deleted rule has no effect,** and the tag string stays on what carries it. The admin page warns before it.
8. **Shipped tags are in code, merged under the stored rules,** so every org has them with no migration, and an admin turns one off by
   storing it as off.

**Owner rulings this plan applies:** §8 decisions 1, 2, 4, 10 and 13; defaults 1 and 2; R1 of slice 1 (the threat model).

## Questions for the owner

None open.

## Deliberately not built

- Removing a mark from a reply or any derived record (spec §6). A card for carrying a marked item out of its chat (spec §6). A reclassify
  card in a turn that does not act for the author (spec §6).
- Marks on chat titles, on job posts or on agents' messages. Message ids in the prompt.
- Lineage on cards, cut results, chat files, lists, workspaces and skills (Decided 1; follow-up card 2).
- Any count, list or search of marked items for anyone, the admin included.
- The org's tag list in the prompt head: the tool's refusal names the list when a wrong tag is tried (follow-up card 4).
- A switch for "a staying tag stops a stored yes in a private chat" (spec §3.4 last paragraph: one more switch on the rule if ever wanted).
- The lock line on narrowed replies (spec §4.5): it belongs to readers, not tags.

## What can be deleted?

- `DecideNextHandler.SourceTags` (`:676-682`), replaced by the lineage build (Task 5).
- "and a list of people" from the rule route's title (Task 6).
- Not added: a patched `MessageRecord`, a second store of current tags, a tag document, a label type, a sensitivity level, a classifier.

## Spec amendments to land with the tasks

- §2.2 "Who adds a tag", the agent's row: "to the message it is answering, written by the person its turn acts for" (Decided 3), with Task 9.
- §2.2 "derived thing": "in its chat; records read only through a tool keep the tags they were written with" (Decided 1), with Task 5.
- §3.5: "A turn whose context holds such an item, or whose chat holds one its audience may read, is a tagged turn" (Decided 4), with Task 8.

## Follow-up cards

1. **Uploads are originals** when person uploads ship: same event, same chip, same ledger entry keyed by the upload's id.
2. **Lineage beyond the chat:** recompute for chat files, cut results and lists if sticky marks there stop real work.
3. **Connections:** a connector may declare a tag on what it returns (spec §2.2, row 3); its results enter read sets with no original.
4. **The org's tags in the head** for orgs with tags of their own.
5. **Memory:** retain refused from a tagged turn; recall joins the read set (spec §3.8).
6. **Push notifications** carry no text for a staying mark (spec §3.5).
7. **Search** reads through the reader.
8. **Refusal counts:** a metric of staying refusals by tag and day, ids and kinds only, to act on spec §7 item 1 ("if refusals per person per
   day climb, turn the switch off by default").
9. **Groups** in a rule's list, through `TagRule.Allows` and the one picker.

## Risks, and what was not verified

**Top risks.**
1. **The lineage plumbing (Task 5) touches about fifteen files on the turn path.** A writer that forgets `TagsFrom` is safe (no lineage keeps
   every tag). A writer that records a store's tag as coming from an original is not: removing the original would drop a tag the store gave,
   and widen a result. The binding point says every non-original source is an entry with no original; `a_tool_result_keeps_a_tag_its_store_gave_it…`
   pins the one place it can happen (a tool's own tags), and the T3 review re-runs it.
2. **Over-refusal.** Agent marking is on by default and one staying mark refuses every list, file, workspace, skill and job write in its chat,
   dev rooms included (Decided 4 and 5). Bounded as the spec bounds it: the agent marks only the message it is answering, the mark is visible,
   the author removes it in one tap or on one card, and the org switch turns agent marking off. Follow-up card 8 measures it.
3. **Existence through side channels.** The routes that name a message by id, the hub's `messageTagsChanged`, the chat-level staying check and
   `reclassify`'s answers could each tell someone that a message they may not read exists. Each is closed by one rule (the fixed 404; send
   only to those who could or can read; count only marks the audience may read; a card only in the author's turn) and each has a named test
   in `TagLeakTests`, `StayingTagTests` or `ReclassifyCardTests` with a mutation that turns it red.

**Not verified,** because no code was built or run for this plan: that Wolverine.HTTP 6.64.0 runs two `ProblemDetails` before-methods and a
lock-taking before-method in declaration order with `[EmptyResponse]` and an `OutgoingMessages` return (the repo's `PutTagRulesEndpoint` relies
on declaration order, `OrgEndpoints.cs:19-23`); that `ReadByIdsAsync`'s `LoadManyAsync<ConversationThread>` already returns whole documents
(it does, by type, but the plan did not run it); that `PlatformPromptToolNamesTests` needs a row for the two new tools. The web client was read
where it shows a message (`MessageView.vue`, `types.ts`, `store.ts:505-530`) and in the admin nav and router; nothing else. Slices 2 and 3 have
no plans on `origin/dev` yet; the names this plan uses for their pieces (the one stored-yes function, the chat's outside-content flag, the guest
checks in the reader) are the spec's, and Tasks 5, 8 and 10 must be re-read against those plans when they land. Hindsight was not searched
while writing this plan: its tools were not available in this session.
