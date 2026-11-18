# Authority and Audience, Slice 2, Two Approval Gaps in Shared Rooms: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer brief and Block 2 into every review prompt.

Revision 2, on `origin/dev` **74af7f2**. It applies the Fable review of revision 1 (verdict: sound with changes) and the owner's ruling
that the store mark is built in this slice (spec §3.4). See "What changed in revision 2" at the end. Docs only: no code was built or run
for it.

**Goal:** Close the two approval gaps of spec §1.3 F3 and F4.

- **2a, room-store writes ask.** A turn that read something narrower than its room (`ReadPrivate`) and then writes to a list or a
  workspace that more people can read asks first, on a card that shows exactly what will be written. "Allow for this reply" is offered,
  keyed by that one store. Nothing stored answers it: no standing rule (an existing "always allow changes to this list" included),
  and, when yolo is built, no yolo.
- **2b, the send floor moves into the one decision.** In a shared room, once a chat has read outside content, a stored yes ("always
  allow this site", and later yolo) no longer covers an address the agent wrote itself. "Allow for this reply" still does, for one site
  at a time. Private chats stay on the owner's dial.
- **Every source of the mark that exists today is built.** A result of a tool that declares outside content, a job's output post, and
  (Task 1b) a list or workspace written by a marked chat: the store keeps the mark, and a chat that reads it is marked. A command
  that made at least one allowed connection uses the same seam when egress ships (the E1 plan's rule; a refused connection is not
  outside content). **Superseded for milestone 1 by the one-workspace plan, Cut 4 (coordinator ruling 2026-11-18): a command does not set `FromOutside` for the connections it made in milestone 1; the store mark (Task 1b) still applies to commands.**
- **The job rule (owner's, separate and small).** A job's turn never waits on a card. When it would ask, the call is refused at once,
  the model is told, and the owner gets a notice in Briefs & alerts. It lives in the same one decision.

The decisions are made in **one pure function, `StoredYes.DecideAsync`**, which replaces the `cover` expression of
`ToolApprovalNeededHandler` (`Agent/Turns/ApprovalHandlers.cs:395-443`). A tool says what it needs and what kind of need it is; only
`StoredYes` decides what an earlier yes covers, and an architecture test keeps it that way.

**Threat model (owner).** The admin role and the other members of a room, in the web app, and the hostile page the agent reads (the
agent is the party that reads outside content: spec §2.4). Not an operator with host or database access. The send floor removes the
unattended exit of the lethal trifecta in shared rooms (spec §3.4); the wider-write card keeps a later member from reading as a list
item what a reply hid from them (F3).

**Evidence:**
- **Sources.** `docs/superpowers/specs/2026-11-18-authority-and-audience-design.md`: §0 invariants 4, 5 and 6 and the floors line,
  §1.3 F3, F4, F5 and F6, §3.1 invariants 3 to 6, §3.3 (the wider-write row and "The wider-write card, exactly"), §3.4 (both layers,
  "What marks a chat", private chats), §3.10 example 5, §4.1 rows 2 and 3, §4.2 (a flag on a chat and on a room store), §5 rows 2a and
  2b, §5.1 (`ReadOutside` per reply is kept), §5.2 (approval modes, dev workspaces), §7 items 4 and 8, §8 decisions 4 and 9, defaults 3
  and 4. Also `2026-11-16-approval-modes-design.md` §1 ("Where yolo sits"), §2, §3 floor 2; `2026-11-16-scheduling-design.md` §7 (C)
  (`OnCard`), which the owner's job rule replaces; `docs/superpowers/plans/2026-11-16-approval-clarity.md` (the turn-key rule: "for this
  reply" only where a card can come back within one reply).
- **Read on `origin/dev`.** Revision 1 read every path on 24c3b75. Between it and 74af7f2 no file under `src/` that this plan names
  changed (`git diff --stat 24c3b75 origin/dev`: only `Core/Orgs/Organization.cs` under `src/`). Every citation added in revision 2 was
  read on 74af7f2.
- **Found while planning** (not in the spec):
  - **The per-site key already exists.** The composed-address need's standing key is per site (`composed-urls:host:<host>`,
    `WebFetchTool.cs:204`) and its standing label names the site (`:205`); its turn key covers every site (`ComposedTurnKey`, `:130`).
    The floor reuses the standing key as the per-site turn key. **And the redirect guard already keys off it:** a call granted under a
    key that starts `composed-urls:host:` follows no redirect off that host (`WebFetchTool.cs:243-245`, `:316`), so a per-site allowance
    inherits the guard with no code (Task 2 pins it).
  - **`ToolCallCompleted` carries no tool name** (`Core/Rooms/TurnStepEvents.cs:52-63`), so the thread's projection cannot tell a
    page's result from any other. The mark needs one field on the event; chats from before it read as marked (fail closed).
  - **A claimed call's redelivery is answered from its stored run** (`Tools/ExecuteToolHandler.cs:113`, `:379-386`), stored by
    `FinishAsync` (`:153`, `:388-405`) from what `InvokeAsync` returned. So the per-result flag must be stamped inside `InvokeAsync`,
    or a redelivered answer loses it (Task 1).
  - **`ToolSends.ReadOutside` counts by tool name, this reply only** (`ToolSends.cs:54-61`; F5). It stays for the skill and job gates
    (spec §5.1) and gains the per-result flag of Task 1. It cannot carry the chat's mark to a tool: a private chat's old outside read
    would then refuse every `job_manage` create there (`JobManageTool.cs:188`). So Task 1b adds a separate field.
  - **Exactly two places send a call to a tool,** both with the thread in hand: the step (`DecideNextHandler.cs:591-594`) and a grant
    (`ApprovalHandlers.cs:241-250`).
  - **Store content reaches a turn through five tools:** `list_read` (`ListTools.cs:215-248`), `read_file` (`FileTools.cs:125`),
    `list_files` (`:339`), `share_file` (`ShareFileTool.cs:120`), and `terminal`/`execute_code` through `CommandRun.RunAsync`
    (`CommandRun.cs:160-163`). Each reads its visibility from the store's record after the store call; the mark is read in the same read.
  - **A job's turn raises a card today and waits** in Briefs & alerts; the owner can answer it with "always allow"
    (`tests/Meshstead.Web.Tests/Authority/JobTurnCardTests.cs:34`). Task 4 changes that test. While a card waits, the job's run lease is
    renewed (`Agent/Jobs/ClaimJobHandler.cs:51`, `JobRuns.Renews`' `AwaitingApproval` arm, `JobRuns.cs:148-150`, and
    `MaxRunAge(approvalLifetime)`, `:54`); after Task 4 that has no new caller (follow-up 7).
  - **Five tools write room stores:** `list_add`, `list_done` (`Tools/Lists/ListTools.cs:255-349`), `terminal`
    (`Tools/Sandbox/TerminalTool.cs:26-31`), `execute_code` (`ExecuteCodeTool.cs:32-43`), `write_file` (`FileTools.cs:218-228`). Four
    other non-read tools write no room store: `list_clear` (deletes), `share_file` (its file takes the result's visibility, already
    narrowed by `TurnOutputs`), `job_manage` (private chat only), `skill_manage` (refuses a narrower read, `SkillStore.cs:826`).
  - **A turn heard by one person writes its own store.** `ListStore.HomeScope` and `Workspaces.For` give the speaker's own list and
    workspace when the audience is one person, even in a shared room (`ListStore.cs:38-39`, `Workspaces.cs:51-53`). So 2a asks there only
    for a write to an existing room list, and Task 1b must mark a person's own store too.
  - **An admin in a room may approve a room-target card once** (`Core/Rooms/ApprovalAuthority.cs:56-61`). The spec's wider-write row
    says only the person the turn acts for says yes (§3.3). Task 3 targets the wider-write need at that person, as `web_fetch` targets a
    composed address (`WebFetchTool.cs:200`), so `ApprovalAuthority` stays unchanged (spec §3.3) and an admin may only deny
    (`ApprovalAuthority.cs:51-54`).
  - **The grant re-check matches keys exactly** (`Tools/ExecuteToolHandler.cs:30-35`, `:131-136`). A per-site allowance must be
    accepted there, or every later call to the same site is refused as "no longer what was approved".
  - **`Approvals.SendGrantedAsync` is public and takes loose values** (`ApprovalHandlers.cs:221-223`): any code could send a call
    "granted" under `standing-rule`. Task 2 closes that.
  - **Yolo is not built** (no `Yolo` symbol under `src/` or `web/src`). The function of Task 2 is the place it will be added (approval
    modes §1), and the needs of this slice are marked so that it cannot cover them.

**Architecture:**
- **The mark (Task 1).** One stored fact on the chat: `ConversationThread.ReadOutsideAt`, set by the thread's own projection the first
  time a result from outside or a job's non-trigger post is recorded in it, and never cleared. A result is from outside when its tool
  declares `BringsOutsideContent` or the result itself says so (`ToolResult.FromOutside`, new). That per-result flag is the seam every
  later source uses. **This is the one definition:** a chat is marked when its stored mark is set; nothing else reads as a mark.
- **The store mark (Task 1b).** A call carries its chat's mark to the tool (`ExecuteTool.ChatReadOutside`, new; separate from the
  per-reply `ReadOutside`). A list or workspace that a marked chat writes keeps the mark (`SharedList.FromOutside`,
  `WorkspaceTaint.FromOutside`), on every store, a person's own included. A tool that returns store content sets `FromOutside` on its
  result when the store is marked, and Task 1's seam marks the reading chat. A store from before the field reads as marked.
- **The one decision (Task 2).** `StoredYes.DecideAsync` (new, pure, in `Core/Rooms`) is handed the need, the place (shared room or
  not, the chat's mark), the turn (named or listening, its allowances) and a lookup for the asker's standing rule. It answers what the
  card offers and the cover to try (an allowance or a rule). The send floor is one rule inside it. `ToolApprovalNeededHandler` keeps its
  refusals, its authority re-check and its writes, and loses the expression. A grant without a card can only be sent from a
  `StoredYes.Cover`.
- **Kinds of need.** `ApprovalNeed.Limit` (new enum: `None`, `Send`, `WiderWrite`) is the only thing a tool says about how a stored yes
  treats it. `web_fetch`'s composed address is a `Send`. Task 3's need is a `WiderWrite`. A future send tool declares `Send` and a
  per-recipient standing key, and gets the floor.
- **Wider writes (Task 3).** One helper, `WiderWrite.Need` (new, in `Tools`), called by the five writers: when the call's turn read
  something narrower (`ToolCallScope.ReadPrivate`) and the store is not the speaker's own, it returns a `WiderWrite` need for the asker,
  keyed by the store, with the exact call on the card.
- **The job rule (Task 4).** `StoredYes` answers "refuse instead of asking" for a job's turn. The handler declines the call with a fixed
  sentence and cascades `JobStepSkipped`, whose handler on the `jobs` queue posts the notice through `JobFailures.Post`.

**Tech Stack:** .NET 10, WolverineFx 6.64.0 (Wolverine.HTTP), Marten 9.59.0 (inline snapshot and multi-stream projections), xunit.v3 +
Shouldly + Alba on real Postgres; ArchUnitNET; Vue 3 + Vitest.

## Global Constraints

- **Branches.**
  - Each task gets a worktree from a freshly fetched `origin/dev`, created once its dependencies have merged. Branch
    `feat/authority-s2-<n>` (`-1`, `-1b`, `-2`, …); the PR goes to `dev`. Never stack branches, never push `dev`/`main`, never merge.
  - **Order:** **1 → (1b ∥ 2) → (3 ∥ 4) → 5.**
    - 1b and 2 both need Task 1's mark, and share `ToolMessages.cs`, `ExecuteToolHandler.cs` and `ApprovalHandlers.cs`
      (`SendGrantedAsync`): distinct hunks; whichever merges second rebases.
    - **3 starts after 1b and 2.** 1b and 3 both edit `ListTools.cs`, `CommandRun.cs` and `FileTools.cs`; 3 needs 2's `ApprovalLimit`.
    - **4 starts after 2 and after slice 1 Task 7 (`feat/authority-s1-7`) has merged:** both edit `Agent/Jobs/JobMessages.cs`, and Task 4
      mirrors S1-7's `JobPausedByAdminHandler` (same shape, retry and stored-notice check). 3 and 4 each add one rule to `StoredYes.cs`
      and `StoredYesTests.cs`; whichever merges second rebases.
    - 5 starts after 3 and 4 have merged.
  - Every task ships alone and leaves no approval wider than before it.
- **Tests first, with named mutation proofs.**
  - Watch each test fail for the stated reason before writing the code.
  - Break each guarded line. Its named test must go red while its control stays green. Restore the line, and list each break, its red
    test and its green control in the PR.
  - **A test that cannot fail on the bug it is named for is a finding, not a nit.** Rows that assert the mark assert it absent before
    the act and present after it, in the same test.
  - Every row in Tasks 1 to 4 guards authority or others' privacy (invariants 3, 4, 5, 6), so every row gets a full proof. Task 5's web
    check is sampled.
- **Pinned counts.** The slice adds no route: `NotBodyTests.EndpointCount` (52 on 74af7f2), `WireSurfaceTests.Routes` (85) and
  `EndpointAuthorizationTests.Audiences` stay as they are on the task's base. `MessageNameTests` gains one row (Task 4).
- **Commands** (foreground only; never start a second copy of a run that is still going; check `ps` first).
  `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh`.
  - Core, one class: `$R <wt> tests/Meshstead.Core.Tests --filter-class "*X*"`.
  - Web, one class: `$R <wt> tests/Meshstead.Web.Tests --filter-class "*X*"`. Then the full Web suite before every commit:
    `$R <wt> tests/Meshstead.Web.Tests`.
  - Web app: `cd <wt>/web && pnpm test && pnpm typecheck` (Tasks 2 and 5).
  - **Codegen,** after any task that adds or changes a handler or a message (Tasks 1 to 4), on a scratch copy so the worktree never holds
    generated code:
    `S=$(mktemp -d)/cg-<n>; rsync -a --delete --exclude bin --exclude obj --exclude node_modules --exclude .git <wt>/ $S/ && cd $S/src/Meshstead.Web && dotnet run -- codegen write && dotnet run -- codegen test`.
    Both must exit 0; paste both exit codes in the PR. (`describe-routing` cannot be used with a recurring schedule registered; Task 4
    checks routing on the live runtime.)
- **Wolverine idiom first.** Every shape names its skill and section. A departure carries `// Idiom deviation: <why>` at the code and in
  the report. No `IResult`. Side effects are returned (`OutgoingMessages`, `IMartenOp`), not published by hand. The new handler of Task 4
  is A-frame (Load, Validate, Handle).
- **Messages and stored shapes.** Every new field is optional. Three defaults are chosen to fail closed and say so in their docs:
  `ThreadStarted.OutsideTracked = false` (an older chat reads as marked), `ExecuteTool.ChatReadOutside = null` (an older call reads as
  sent from a marked chat), and the stores' `FromOutside` (null on an older list or workspace record reads as marked). Every other new
  field reads an older message or event as before. One new message, `[MessageIdentity("meshstead.job.step-skipped.v1")] JobStepSkipped`,
  an `IJobMessage` (audited as `job.id`, `Program.cs:320`; routed to `jobs`, `Program.cs:353`). Enum members are only ever appended. No
  new document type.
- **Product copy.** Neutral words (org, room, person, chat, owner, admin), never "household", no first person, plain sentences. Every
  new sentence is in "Copy" below; a task may not invent another without adding it there. Card text is the server's (the reason and the
  labels); `ApprovalCard.vue` does not change.
- **Names.** No personal names in new code, tests or comments. New tests use the existing fixtures (`FamilyAsync`, `SkillWorldAsync`,
  `CreateSharedRoomAsync`, `JobTestData`) and add no names.
- **Review.** Every task gets an Opus review with an **Idiom verdict** in the PR template. Tasks 1, 1b, 2, 3 and 4 also get a **T3 deep
  review by Claude** that re-runs every mutation (persistence in 1 and 1b; authority in 2, 3 and 4). Green CI is not review.
- **Who implements.** Opus for Tasks 1 to 4 (authority logic, and stored marks that a floor reads); Sonnet for Task 5. Pi is not used:
  every row needs full mutation proofs on APPSVR2.

**Shared files** (merge in task order):
- `src/Meshstead.Abstractions/Tools/ToolContracts.cs`: Task 1 adds `ToolResult.FromOutside`; Task 2 adds `ApprovalLimit`,
  `ApprovalNeed.Limit` and `ApprovalLimits`.
- `src/Meshstead.Messages/ToolMessages.cs`: Task 1 adds `ToolExecuted.Outside`; Task 1b adds `ExecuteTool.ChatReadOutside`; Task 2 adds
  `ToolApprovalNeeded.Limit`.
- `src/Meshstead.Tools/ExecuteToolHandler.cs`: Task 1 stamps `Outside`; Task 1b copies `ChatReadOutside` into the scope (`:94-95`); Task 2
  passes `Limit` (`:128-129`) and widens `KeyOf` (`:30-35`).
- `src/Meshstead.Agent/Turns/ApprovalHandlers.cs`: Task 1b sets `ChatReadOutside` in `SendGrantedAsync`; Task 2 replaces the cover
  expression and makes `SendGrantedAsync` private behind two entry points; Task 4 adds the "instead" arm.
- `src/Meshstead.Agent/Turns/DecideNextHandler.cs`: Task 1b (`:591-594`). Also edited by the web search plan (`:125`) and by the
  own-address fix (`fix/jobs-own-addresses` 5ba18ab, near `:200-202`): textual neighbours only.
- `src/Meshstead.Tools/Lists/ListTools.cs`, `src/Meshstead.Tools/Sandbox/CommandRun.cs`, `src/Meshstead.Tools/Sandbox/FileTools.cs`:
  Task 1b (the read side), then Task 3 (the needs). The workspace undo plan (M1) and the sandbox egress plan (E1) also touch
  `Workspaces.cs`, `CommandRun.cs` and `FileTools.cs`.
- `src/Meshstead.Tools/Lists/ListStore.cs`, `src/Meshstead.Tools/Lists/SharedList.cs`, `src/Meshstead.Tools/Sandbox/Workspaces.cs`,
  `src/Meshstead.Tools/Sandbox/WorkspaceTaint.cs`: Task 1b.
- `src/Meshstead.Core/Rooms/StoredYes.cs`, `tests/Meshstead.Core.Tests/StoredYesTests.cs`: Task 2 creates; Tasks 3 and 4 each add a rule.
- `tests/Meshstead.Web.Tests/TestTools.cs`: Task 1 adds `OutsideResultTool` and `OutsideWriteTool`.
- **Across slices:** `src/Meshstead.Agent/Jobs/JobMessages.cs`, `src/Meshstead.Core/Jobs/JobIds.cs`,
  `tests/Meshstead.Web.Tests/Api/MessageNameTests.cs` and `Api/JobRunTests.cs` (`the_job_messages_run_on_the_jobs_queue`, `:1265`) are
  also edited by slice 1 Task 7; Task 4 starts after it. The own-address fix adds `JobPost.Fetch` and `UrlProvenance.CheckAddresses`
  (`JobRuns.cs` near `:213`, beside Task 1's `ThreadStarted` at `:231`): no semantic conflict with this slice.

## Binding points (each binds every task it names)

- **Tasks 2, 3, 4: one place decides what an earlier yes covers.** A grant with no card is sent only through
  `Approvals.SendCoveredAsync(…, StoredYes.Cover cover, …)`; `StoredYes.Cover`'s constructor is `internal` to `Meshstead.Core` (no
  `InternalsVisibleTo` reaches `Meshstead.Agent`: `Meshstead.Core.csproj:13-14` names only the two test assemblies). The loose-value
  `SendGrantedAsync` becomes `private`; a person's grant reaches it through `DecideAsync` with an `ApprovalMode`. `StandingRules.FindAsync`
  and `TurnRecord.Allowances` are read only by the handler's call into `StoredYes` (and the record's own projection); an architecture test
  enforces it. No tool checks a standing rule, an allowance or a mode; a tool only states its need and its `Limit`.
- **Task 2: the floor is invariant 6 in shared rooms, a floor, not a dial.** In a room of kind `Shared` (spec §3.2: a room with one
  person in it is still a room), in a marked chat, a `Send` need is covered by no standing rule, the rule is not even looked up (its
  stream is not locked), and "for this reply" covers its one site. Nothing an admin or a person sets turns this off. A private room keeps
  today's behaviour exactly.
- **Task 2: an address a person typed, or one on a page the agent read, is not a composed address** and gets no card at all
  (`UrlProvenance.cs:34-55`, `WebFetchTool.cs:197`). The floor never touches it.
- **Tasks 1 and 1b: a mark only ever appears.** Nothing clears a chat's or a store's mark: not compaction, not undo or restore (which
  already leave the taint alone, `Workspaces.cs:22-23`, `WorkspaceTaint.cs:5`), not a later clean write. `list_clear` deletes a list and its mark with it.
- **Task 3: the wider-write card's yes is the asker's alone.** Its target is `Person(speaker)`; `ApprovalAuthority.For` then lets only
  the asker approve, and the asker or an admin who sees it deny. What the store write checks is unchanged: the list or workspace found at
  the check (`ListStore.CheckedTarget`, `Workspaces.For`).
- **Task 3: the card shows the exact call.** For a list, every item; for a command, the whole command; for code, its language and all
  of it; for a file, its path and all of its text. A write too long to show in full is refused, never shown cut (as
  `FileTools.cs:223-226` and `ExecuteCodeTool.cs:39-41` already refuse for a danger card).
- **Task 4: a job's turn is never parked on a card made after this ships.** A card already waiting when it ships is answered or expires
  as today (24 hours).
- **All tasks: the agent never answers a card.** Nothing in this slice lets tool output, chat text or the model set a key, a limit or a
  mark's absence.

---

### Task 1 [Opus]: The chat's mark: "has read outside content", stored on the chat

Why first: Tasks 1b and 2 read it. Shippable alone: it records a fact and decides nothing new.

**Files:**
- Modify: `src/Meshstead.Abstractions/Tools/ToolContracts.cs` (`ToolResult`, `:45-56`); `src/Meshstead.Messages/ToolMessages.cs`
  (`ToolExecuted`, `:68-70`); `src/Meshstead.Tools/ExecuteToolHandler.cs` (`Handle`, `:37-48`; `InvokeAsync`, `:220-299`);
  `src/Meshstead.Agent/Turns/ToolReplyHandlers.cs` (`:28-29`); `src/Meshstead.Core/Rooms/TurnStepEvents.cs` (`ToolCallCompleted`,
  `:52-63`); `src/Meshstead.Core/Rooms/TurnStepRecord.cs` (`StepCall`, `:12-40`; the `ToolCallCompleted` case, `:103-112`);
  `src/Meshstead.Agent/Turns/ToolSends.cs` (`ReadOutside`, `:54-61`); `src/Meshstead.Core/Rooms/ThreadEvents.cs` (`ThreadStarted`, `:6`);
  `src/Meshstead.Core/Rooms/ConversationThread.cs` (`Create`, `:56-64`; `Apply(MessagePosted)`, `:147`; a new `Apply(ToolCallCompleted)`);
  the three starts: `src/Meshstead.Web/Chat/StartThread.cs:49`, `src/Meshstead.Agent/Jobs/JobRuns.cs:231`,
  `src/Meshstead.Agent/Jobs/JobFailures.cs:364`.
- Test: Core `tests/Meshstead.Core.Tests/Rooms/OutsideMarkTests.cs` (new; the projection's `Apply` methods, as `SentAwayTests` tests
  `ConversationThread`); Web `tests/Meshstead.Web.Tests/Api/OutsideMarkTests.cs` (new); `tests/Meshstead.Web.Tests/TestTools.cs`
  (`OutsideResultTool`, Read; `OutsideWriteTool`, Write; both registered as the other test tools are).

**Interfaces:**
- **`ToolResult.FromOutside`** (`bool`, `init`, default false). Doc: "This result came from outside the org although the tool does not
  always bring outside content: a store a marked chat wrote, a command that made at least one allowed connection. A tool sets it; it never unsets what the
  definition says." No built-in tool sets it in this task (Task 1b does).
- **`ToolExecuted.Outside`** (`bool Outside = false`). The one definition, in one private helper of `ExecuteToolHandler`
  (`Stamped(ToolExecuted reply, ToolDefinition def, ToolResult? result)` → `reply with { Outside = reply.Outside || def.BringsOutsideContent
  || result?.FromOutside == true }`):
  - **every return of `InvokeAsync` goes through it**, the two with a result (`:293`, and the spill, `:296-298`, before `SpillAsync`
    makes its final copy) passing the result, the others (stopped, timed out, threw, no result, no visibility) passing none. So the reply
    `FinishAsync` stores (`:153`) already carries the flag, and a redelivery answered from `ToolRun.Reply` (`:113`, `:385`) keeps it.
  - `Handle` also stamps the definition's arm on any answer given before the tool ran (a refusal, a failed need, a late start), for a
    registered tool; an answer for an unknown tool is false. ORing is idempotent, so a reply stamped in `InvokeAsync` is unchanged.
  - The definition's arm counts every outcome, as `ToolSends.ReadOutside` counts a result of any outcome today.
- **`ToolCallCompleted.Outside`** (`bool Outside = false`), copied by `ToolExecutedHandler` from the message. A declined result
  (`Approvals.DeclinedResult`) never ran and is false.
- **`StepCall.Outside`** (`bool`), set by the step projection's `ToolCallCompleted` case.
- **`ToolSends.ReadOutside`** counts a done call when `c.Outside || outside.Contains(c.Tool)`: the seam reaches the skill and job gates
  of this reply too. The tool-name arm stays for steps stored before the field.
- **`ThreadStarted(…, Guid StartedBy, bool OutsideTracked = false)`.** The three starts pass `true`. Doc: "False only on a chat started
  before the mark was kept: such a chat reads as marked, because what it read then cannot be known from its events."
- **`ConversationThread`:**
  - `DateTimeOffset? ReadOutsideAt` (first time only, never cleared) and `bool OutsideTracked` (copied in `Create`).
  - `Apply(ToolCallCompleted e)`: `if (e.Outside) ReadOutsideAt ??= e.At;`.
  - `Apply(MessagePosted e)` gains, first: a job's message (`AuthorKind.Job`) whose part is not `JobPart.Trigger` (an output post, a
    notice, or a missing part: "when in doubt it is outside", `JobPost.cs:31-35`) sets `ReadOutsideAt ??= e.At`. A trigger does not: in
    a private room it is the owner's own confirmed instruction (`JobPosts.IsInstructionFor`). S3 revisits this for shared rooms.
  - `bool ReadOutside => ReadOutsideAt is not null || !OutsideTracked;` with the doc: "The chat has read outside content: a result from
    outside, or a job's post that is not a trigger, recorded in it; or it was started before this was kept. Never cleared; a new chat
    starts clean. The one definition of the chat's mark."
- Nothing else reads the mark in this task.

- [ ] **Step 1: Failing tests.**
  - Core `OutsideMarkTests` (pure, on `ConversationThread`):
    - `a_result_from_outside_marks_the_chat_once` (two `ToolCallCompleted { Outside: true }`: `ReadOutsideAt` is the first one's time).
    - `a_result_not_from_outside_leaves_the_chat_clean` (control).
    - `a_jobs_output_post_or_notice_marks_the_chat` (Theory: `Output`, `Notice`, a job message with no `JobPost`).
    - `a_jobs_trigger_leaves_the_chat_clean` (control).
    - `a_chat_whose_start_did_not_track_the_mark_reads_as_marked` and its control `a_chat_started_now_reads_clean` (the logic only; the
      stored shape is the Web row below).
  - Web `OutsideMarkTests` (fake model, stub web, as `JobTurnCardTests`). Every row reads the stored `ConversationThread` and asserts
    **`ReadOutsideAt` is null before the act and set after it**, never `ReadOutside` alone (a chat not started through the routes reads as
    marked by default, so `ReadOutside` would pass with the projection deleted):
    - `reading_a_web_page_marks_the_chat` (a `web_fetch` of a page a person named).
    - `a_job_check_result_marks_its_chat` (a gated job's run, as `JobCheckTests`; its addresses are the check's own, which the own-address
      fix lets through without a card).
    - `a_result_that_says_it_came_from_outside_marks_the_chat_whatever_its_tool_declares`: `OutsideResultTool` (declares nothing, returns
      `FromOutside = true`).
    - `the_same_tool_without_the_flag_leaves_the_chat_clean` (control: `OutsideResultTool` with its flag off; `ReadOutsideAt` still null).
    - `a_redelivered_call_answered_from_its_run_still_marks_the_chat`: `OutsideWriteTool` (Write, so claimed and stored) returns
      `FromOutside = true`; the first delivery's answer is not recorded by the agent (as
      `ExecuteToolTests.a_write_call_redelivered_after_its_start_time_gets_its_answer_again`, `:388`, sets it up); the second delivery is
      answered from `ToolRun.Reply`, carries `Outside`, and marks the chat.
    - `a_result_from_outside_counts_for_this_replys_skill_gate`: after `OutsideResultTool`, a skill save in the same reply asks on its card
      (as `SkillSaveCardTests` shows the card), so the seam reaches `ToolSends.ReadOutside`.
    - `the_mark_stays_for_later_replies_and_after_compaction`.
    - `another_chat_in_the_same_room_starts_clean` (`ReadOutsideAt` null and `OutsideTracked` true).
    - `every_way_a_chat_starts_keeps_the_mark` (Theory: a person's new chat through the start route, a job's first Briefs chat from
      `JobRuns.Start`, and the one from `JobFailures.Post`; each stored `ThreadStarted` has `OutsideTracked` true).
    - `an_older_chats_stored_shapes_read_as_marked`: through the store's own serializer
      (`IDocumentStore.Options.Serializer()`, as `WebFetchProvenanceTests.cs:499` uses it), a `ThreadStarted` JSON without
      `outsideTracked` reads `OutsideTracked` false, and a `ConversationThread` document JSON without `readOutsideAt` and
      `outsideTracked` reads both as absent and `ReadOutside` true.
- [ ] **Step 2: Run** `*OutsideMark*` (Core and Web) → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*ExecuteTool*`, `*SkillSaveCard*`, `*JobCheck*`, `*JobRun*`, `*Compaction*`, `*ToolTurn*`, `*Leak*`, then the
  full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:**
  - drop the `Apply(ToolCallCompleted)` mark → `reading_a_web_page_marks_the_chat` red;
  - drop `|| result?.FromOutside` → `…whatever_its_tool_declares` red, while `reading_a_web_page…` stays green;
  - set `Outside` true for every tool → `the_same_tool_without_the_flag…` red;
  - stamp the result's arm in `Handle` after `FinishAsync` instead of inside `InvokeAsync` → `a_redelivered_call_answered_from_its_run…` red;
  - mark on a trigger too → `a_jobs_trigger_leaves_the_chat_clean` red;
  - drop `!OutsideTracked` from `ReadOutside` → `a_chat_whose_start_did_not_track…` red and `an_older_chats_stored_shapes…` red;
  - default `OutsideTracked` to `true` on `ThreadStarted` → `an_older_chats_stored_shapes…` red;
  - pass `false` at `StartThread.cs:49` → `every_way_a_chat_starts…` red (the person's row) and `another_chat_in_the_same_room_starts_clean` red;
  - clear the mark on `ThreadCompacted` → `the_mark_stays…` red;
  - drop `c.Outside ||` in `ToolSends.ReadOutside` → `…skill_gate` red.
- [ ] **Step 5: Commit** `feat(chats): a chat keeps one mark once it has read outside content`. Deploy note: no new table; existing chats
  read as marked.

**Shapes:** marten-projections-single-stream (snapshot `Apply` conventions, inline lifecycle); marten-event-versioning-and-upcasting
(an optional field on an existing event, and why no upcaster: the default is the meaning wanted); marten-projections-multi-stream (the
step record's existing case, unchanged in shape).

**Delete:** nothing.

---

### Task 1b [Opus]: A store a marked chat wrote keeps the mark

Owner ruling: built in this slice (spec §3.4, "To add in slice 2"). Starts after Task 1 has merged; alongside Task 2. Task 3 starts after it.

**Files:**
- Modify: `src/Meshstead.Messages/ToolMessages.cs` (`ExecuteTool`, `:50-52`, and its doc); `src/Meshstead.Tools/ToolCallScope.cs`
  (beside `ReadOutside`, `:35-39`); `src/Meshstead.Tools/ExecuteToolHandler.cs` (`:94-95`); `src/Meshstead.Agent/Turns/DecideNextHandler.cs`
  (`:591-594`); `src/Meshstead.Agent/Turns/ApprovalHandlers.cs` (`SendGrantedAsync`'s send, `:241-250`);
  `src/Meshstead.Tools/Lists/SharedList.cs` (beside `Tags`); `src/Meshstead.Tools/Lists/ListStore.cs` (`Mark`,
  `:94-98`; the new list in `AddAsync`, `:126-133`); `src/Meshstead.Tools/Lists/ListTools.cs` (`ListReadTool.InvokeAsync`, `:215-248`);
  `src/Meshstead.Tools/Sandbox/WorkspaceTaint.cs`; `src/Meshstead.Tools/Sandbox/Workspaces.cs` (`AddTaintAsync`, `:117-150`, its early
  return `:130`; beside `VisibilityAsync`, `:223-228`); `src/Meshstead.Tools/Sandbox/CommandRun.cs` (`:160-163`);
  `src/Meshstead.Tools/Sandbox/FileTools.cs` (`read_file`, `:125`; `list_files`, `:339`); `src/Meshstead.Tools/Sandbox/ShareFileTool.cs`
  (`:120`).
- Test: Web `tests/Meshstead.Web.Tests/Leak/OutsideStoreTests.cs` (new).

**Interfaces:**
- **`ExecuteTool.ChatReadOutside`** (`bool? ChatReadOutside = null`). Doc: "Whether the call's chat was marked as having read outside
  content when it was sent (`ConversationThread.ReadOutside`). Not `ReadOutside`, which is this reply's own reading and stays per reply
  (spec §5.1): carrying the chat's mark there would refuse every job set-up in an older private chat (`JobManageTool.cs:188`). Null, on a
  message from before it existed, reads as marked."
- **`ToolCallScope.ChatReadOutside`** (`bool`) = `cmd.ChatReadOutside ?? true`, set beside `ReadOutside` at `ExecuteToolHandler.cs:95`.
- **The two sends** set it with the thread in hand: the step, `ChatReadOutside: w.Stream.Aggregate!.ReadOutside || readOutside`
  (`DecideNextHandler.cs:594`); the grant, `ChatReadOutside: w.Stream.Aggregate!.ReadOutside || (approval.ReadOutside ?? true)`
  (`ApprovalHandlers.cs:250`). Marking a store more than needed is safe; less is the hole.
- **Lists.** `SharedList.FromOutside` (`bool?`; doc: "a marked chat wrote to it; null, on a list from before it was kept, reads as
  marked"). A new list is made with `FromOutside = false` (`ListStore.cs:126-133`). `Mark` gains one line:
  `if (call.ChatReadOutside) list.FromOutside = true;`. `ListStore.IsMarked(SharedList l) => l.FromOutside != false`.
- **Workspaces.** `WorkspaceTaint.FromOutside` (`bool?`, same doc). In `AddTaintAsync`: `var marksOutside = call.ChatReadOutside &&
  taint?.FromOutside != true;` counts in the early return (`if (added.Count == 0 && !marksOutside) return;`); an insert
  sets `FromOutside = call.ChatReadOutside`; an update sets it true when `call.ChatReadOutside`. A new
  `Workspaces.ReadAsync(Workspace, IServiceProvider, CancellationToken) → (Visibility Visibility, bool FromOutside)` reads the record once
  (as `VisibilityAsync` does, which becomes `(await ReadAsync(…)).Visibility`): `FromOutside` is `taint is not null && taint.FromOutside
  != false`. A workspace nothing was written to has no record and is clean.
- **The read side.** A tool that returns store content sets `FromOutside` on its result when the store is marked; Task 1's seam does the
  rest:
  - `list_read`: a named list, `ListStore.IsMarked(list)`; the conversation's own lists, any shown list marked.
  - `read_file`, `list_files`, `share_file` (the file it shares is the store's content) and `CommandRun.RunAsync` (so `terminal` and
    `execute_code`): their success result, from the same `ReadAsync` read that gives its visibility, after the store call. Results that
    show no store content (a sandbox failure) are unchanged.
- **Read the mark after the write that sets it (found in Task 1's review).** `ToolReplies.CompleteAsync` decides the next move
  with `w.Stream.Aggregate` as it was loaded, before its own append (`ToolReplyHandlers.cs`, the `WriteAsync` body): a decision
  made inside that same write does not see a mark the completion just set. Read `ConversationThread.ReadOutside` in a later
  write (the next step's, a grant's, the card's handler), as these tasks do; never inside the completion's own write.
- **Every store,** a person's own included: a turn heard by one person in a shared room uses that person's own list and workspace
  (`ListStore.cs:38-39`), and outside content must not pass through it into the room's next chat.
- **Later source, same seam:** a command that made at least one allowed connection sets `FromOutside` on its result when egress ships
  (follow-up 2; E1 plan Task 7). **Superseded for milestone 1 by the one-workspace plan, Cut 4 (coordinator ruling 2026-11-18): a command does not set `FromOutside` for the connections it made in milestone 1; the store mark (Task 1b) still applies to commands.**

- [ ] **Step 1: Failing tests** in `OutsideStoreTests` (the family fixture's shared room; a chat marked by reading a page; a clean chat
  started after). Each asserts the reading chat's `ReadOutsideAt` null before the read and set (or still null) after it:
  - `a_list_written_by_a_marked_chat_marks_a_clean_chat_that_reads_it` and its control
    `a_list_written_by_a_clean_chat_leaves_its_reader_clean`.
  - `a_workspace_written_by_a_marked_chat_marks_a_clean_chat_that_reads_it` (Theory over the readers: `read_file`, `list_files`,
    `terminal`, `execute_code`, `share_file`) and its control Theory `a_workspace_written_by_a_clean_chat_leaves_its_reader_clean`.
  - `a_write_in_a_marked_chat_that_adds_no_tag_still_marks_the_workspace` (the taint already holds every tag the write carries).
  - `a_write_approved_on_a_card_carries_the_chat_mark` (a dangerous command in a marked chat, approved once) and its control
    `a_clean_chats_approved_write_stays_clean`.
  - `a_persons_own_list_and_workspace_keep_the_mark` (the turn heard by one person in the shared room; a later clean chat of theirs reads
    them).
  - `a_list_and_a_workspace_from_before_the_field_read_as_marked` (records stored without `fromOutside`, read through the store's
    serializer and then by `list_read` and `read_file` in a clean chat), with the control
    `a_workspace_never_written_reads_clean`.
  - **End to end, with Task 2:** `content_passed_through_a_room_list_still_limits_a_site_rule` (spec §7 item 8): a marked chat writes a
    room list; a clean chat reads it; the asker's site rule then does not cover an address the agent writes. Added by whichever of
    Tasks 1b and 2 merges second.
- [ ] **Step 2: Run** `*OutsideStore*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*OutsideMark*`, `*ListTaint*`, `*WorkspaceLeak*`, `*ListTool*`, `*Workspace*`, `*Terminal*`, `*Checkpoint*`,
  `*JobTool*`, `*Leak*`, the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:**
  - drop the line in `Mark` → `a_list_written_by_a_marked_chat…` red;
  - drop the flag in `list_read` → the same test red;
  - set `FromOutside` on every list write → `a_list_written_by_a_clean_chat…` red;
  - drop the mark in `AddTaintAsync` → every row of `a_workspace_written_by_a_marked_chat…` red;
  - drop the flag in one reader (each of the five, one at a time) → that reader's row red;
  - leave the early return as it is → `a_write_in_a_marked_chat_that_adds_no_tag…` red;
  - omit the field at `SendGrantedAsync` (null reads as marked) → `a_clean_chats_approved_write_stays_clean` red;
  - mark room stores only → `a_persons_own_list_and_workspace_keep_the_mark` red;
  - read a null `FromOutside` as clean → `…from_before_the_field_read_as_marked` red;
  - carry the chat's mark in `ReadOutside` instead of a new field → `JobToolTests`' job create in an older private chat red (name the row
    in the PR).
- [ ] **Step 5: Commit** `feat(stores): a list or workspace a marked chat wrote keeps the mark, and marks the chat that reads it`. Deploy
  note: no new table; every existing list and every workspace that was ever written reads as marked.

**Shapes:** a new nullable member on two documents, read by System.Text.Json's default for absent members (no upcaster: these are
documents, not events); marten-integration-testing (the serializer row). No Wolverine shape changes.

**Re-bound F1 here (what the turn has read).** Friction slice 1 cut the composed-address card in a person's private chat and their
own jobs (`WebFetchTool.IsOwnersOwnPlace`), relying on the key/secret refusals, the length cap and the guard only. A private chat
can read room-scoped content (`list_read` of a shared room's list holds other members' items). Once this task gives the turn a
"what it has read" fact, the private-chat cut must be re-bounded: the composed-address card comes back in a private chat once the
turn has read room-scoped content. Add the row to `ComposedAddressSpecs` (and `ComposedAddressPlaceTests`).

**Tripwire for Task 2.** `TurnAllowanceTests.allowed_for_the_turn_later_composed_addresses_run_without_a_card` grants "for this
reply" on one host and then runs composed calls on three hosts in the family room, which reads a page and so is marked. It is kept
on purpose: it goes red when Task 2 keys "for this reply" by site in a marked shared chat. Rewrite it then (same host, or the new
per-site expectation); the other standing-rule and turn-allowance tests were written (friction slice 1, T-1) to survive Task 2.

**Delete:** nothing.

---

### Task 2 [Opus]: The one decision, with the shared-room send floor (2b)

Starts after Task 1 has merged; alongside Task 1b.

**Files:**
- Create: `src/Meshstead.Core/Rooms/StoredYes.cs`.
- Modify: `src/Meshstead.Abstractions/Tools/ToolContracts.cs` (`ApprovalNeed`, `:81-113`); `src/Meshstead.Messages/ToolMessages.cs`
  (`ToolApprovalNeeded`, `:84-86`); `src/Meshstead.Tools/ExecuteToolHandler.cs` (`KeyOf`, `:30-35`; the need's message, `:128-129`);
  `src/Meshstead.Tools/BuiltIn/WebFetchTool.cs` (the composed need, `:200-206`); `src/Meshstead.Agent/Turns/ApprovalHandlers.cs`
  (`SendGrantedAsync`, `:221-252`; its caller in `DecideAsync`, `:185-191`; `ToolApprovalNeededHandler`, `:395-445`; its doc, `:318-329`;
  `Asked`, `:478-487`); `web/src/features/settings/pages/ApprovalsPage.vue` (`:39`).
- Test: Core `tests/Meshstead.Core.Tests/StoredYesTests.cs` (new); Web `tests/Meshstead.Web.Tests/Authority/SendFloorTests.cs` (new);
  `tests/Meshstead.Web.Tests/Architecture/StoredYesPathTests.cs` (new, with a violation fixture as `JobReadFixtures.cs` holds one for
  `ReadPathTests`); `Authority/StandingApprovalTests.cs`, `Authority/TurnAllowanceTests.cs`, `Api/WebFetchProvenanceTests.cs` (stay green;
  any row that ran in a shared room after a fetch is listed in the PR with why it changed); `web/tests/ApprovalsPage.spec.ts`.

**Interfaces:**
- **`enum ApprovalLimit { None, Send, WiderWrite }`** in `Meshstead.Tools`, beside `ApprovalNeed`. Doc: "How a stored yes treats a need.
  `Send`: the call sends to an address the agent wrote itself; its `StandingKey` names exactly one recipient (a site) and its
  `StandingLabel` names it in words. `WiderWrite`: the call writes what a turn read narrowly into a store more people read (Task 3).
  Only `StoredYes` acts on it." `ApprovalNeed.Limit { get; init; }` defaults to `None`.
- **`static class ApprovalLimits`** (same file), the one definition shared by both modules:
  - `SendTurnKey(ApprovalLimit limit, string? standingKey) → string?`: the standing key for a `Send`, else null.
  - `SendTurnLabel(string? standingLabel) → string?`: `"{standingLabel}, for the rest of this reply"`, or null.
- **`ToolApprovalNeeded(…, bool? ReadOutside = null, ApprovalLimit Limit = ApprovalLimit.None)`**, set from `need.Limit`.
- **`WebFetchTool`:** the composed need gains `Limit = ApprovalLimit.Send`. Nothing else in it changes; its redirect guard
  (`:243-245`) already holds a call granted under a `composed-urls:host:` key to that host.
- **`ExecuteToolHandler.KeyOf`:** for `Turn` and `TurnAllowance`, a granted key matches when it equals `need.TurnKey`, **or**
  `ApprovalLimits.SendTurnKey(need.Limit, need.StandingKey)`. Its doc says the second is narrower than the first (one site of all), so
  accepting it never widens a grant; which key a card offered is `StoredYes`'s decision.
- **`StoredYes`** (static, `Meshstead.Rooms`), with the class doc: "The one decision of whether a yes given earlier covers a call, and
  what its card offers when none does. Floors live here and nowhere else."
  - `sealed record Question(string Tool, string Target, string Reason, string? TurnKey, string? TurnLabel, string? StandingKey,
    string? StandingLabel, ApprovalLimit Limit, bool Unchecked, bool HasRoom, bool SharedRoom, bool ChatReadOutside, bool NamedTurn,
    Guid Asker, IReadOnlyList<TurnAllowance> Allowances)`.
  - `sealed record Card(string Reason, string? TurnKey, string? TurnLabel, string? StandingKey, string? StandingLabel)`: what the card
    offers.
  - `sealed class Cover` (`Guid By`, `string Mode`, `string Key`, `Guid? Rule`) with an **`internal`** constructor.
  - `sealed record Answer(Card Card, Cover? Cover)`.
  - **`static async ValueTask<Answer> DecideAsync(Question q, Func<string, ValueTask<Guid?>> activeRule)`**, in order:
    1. **The card.** Start from the need's own keys. **Send floor:** when `q.Limit == Send && q.SharedRoom && q.ChatReadOutside`, the
       card's `TurnKey` is `ApprovalLimits.SendTurnKey(Send, q.StandingKey)`, its `TurnLabel` is `SendTurnLabel(q.StandingLabel)`, its
       `StandingKey` and `StandingLabel` are null, and its `Reason` is the need's reason, a blank line, and `SendFloorLine` (Copy).
    2. **No cover at all** when `q.Unchecked` or `!q.HasRoom` (today's gate, `ApprovalHandlers.cs:398`).
    3. **An allowance** of this turn with this tool, target and the card's `TurnKey` (when it has one): `Cover(by: its giver,
       TurnAllowance, key, null)`.
    4. Else **a standing rule**, only when the card has a `StandingKey` and `q.NamedTurn`: `await activeRule(card.StandingKey)`; when it
       names one, `Cover(q.Asker, StandingRule, key, rule)`. Under the floor the card has no standing key, so `activeRule` is not called.
    5. Else no cover.
  - `public const string SendFloorLine` (Copy).
  - **The extension point for yolo**, in the class doc and nowhere in code yet: Y1 adds it as step 4b, a cover by mode, never for
    `Limit == WiderWrite`, and for `Limit == Send` only when the floor did not apply (approval modes §3 floor 2, as Task 5 revises it).
- **`ToolApprovalNeededHandler`:** after the refusals (`:375-393`, unchanged), it builds the `Question` from the message, the record
  (`Mode`, `Allowances`, `Speaker`), the room loaded under the lock (`room.Kind == RoomKind.Shared`) and **`thread.ReadOutside` alone**
  (the chat's stored mark: one definition; `msg.ReadOutside` is not read here). `activeRule` wraps `StandingRules.FindAsync`. With a
  cover it does what it does now (`:409-443`: context, `Asked`, the authority re-check, the grant, or "not covered after all"). `Asked`
  takes the `Card` for its reason and keys, so the card made and the card a cover is checked against are the same card. The private
  `Cover` record goes.
- **Sending a grant.** `SendGrantedAsync` (`:221-252`) becomes `private` and takes its mode as data it cannot be handed loosely:
  - `Approvals.SendCoveredAsync(TurnWrite w, …, StoredYes.Cover cover, DateTimeOffset now)`: the handler's only way to grant with no card
    (mode, key, rule and giver from the cover);
  - a person's grant stays inside `DecideAsync` (`:185-191`), passing its `ApprovalMode` (`Once`, `Turn`, `Always`).
- **Read the mark after the write that sets it (found in Task 1's review).** `ToolReplies.CompleteAsync` decides the next move
  with `w.Stream.Aggregate` as it was loaded, before its own append (`ToolReplyHandlers.cs`, the `WriteAsync` body): a decision
  made inside that same write does not see a mark the completion just set. Read `ConversationThread.ReadOutside` in a later
  write (the next step's, a grant's, the card's handler), as these tasks do; never inside the completion's own write.
- **Person's grant** is otherwise unchanged: it reads the card's stored keys, so "Always" on a floor card is `400` `CantWiden` and "for
  this reply" makes an allowance under the site key.
- **Settings:** the Approvals page's description gains the sentences in "Copy".

- [ ] **Step 1: Failing tests.**
  - Core `StoredYesTests` (pure; a fake `activeRule` that records the keys it was asked):
    - `a_send_in_a_marked_shared_chat_is_covered_by_no_rule_and_no_rule_is_looked_up`.
    - `a_send_in_a_marked_shared_chat_offers_this_reply_for_its_site_only` (the card's exact keys, label and reason).
    - `an_allowance_for_one_site_covers_that_site_and_not_another`.
    - `an_allowance_given_before_the_chat_was_marked_covers_no_send_after_it` (an allowance under `composed-urls`).
    - Controls: `a_send_in_a_private_chat_keeps_the_owners_dial` (rule covers; the card keeps `composed-urls` and its standing key);
      `a_send_in_an_unmarked_shared_chat_keeps_the_owners_dial`; `a_need_that_is_not_a_send_is_untouched_by_the_mark` (a danger card in a
      marked shared chat keeps its keys).
    - Today's behaviour, pinned: `an_allowance_is_tried_before_a_rule`; `a_listening_turn_is_covered_by_no_rule`;
      `a_call_stored_unchecked_is_covered_by_nothing`; `no_room_no_cover`.
  - Web `SendFloorTests` (a shared room of the family fixture; fake model; stub web):
    - `after_a_page_is_read_in_a_shared_room_always_allow_for_a_site_does_not_cover_an_address_the_agent_wrote` (spec example 5): the
      asker has a rule for the site; the agent reads a page, then composes an address on that site; a card is put with `canAlwaysAllow`
      false, `standingKey` null, `turnLabel` "Fetch addresses the agent writes itself on {site}, for the rest of this reply", and the
      reason ending with `SendFloorLine`; nothing is fetched until it is answered.
    - `a_shared_room_with_one_person_in_it_is_still_a_room`: the same in a shared room whose only member is the asker: the floor card.
    - `allow_for_this_reply_in_a_marked_shared_chat_covers_that_site_and_asks_for_another`: after the grant, a second address on the same
      site runs with no card (`turn-allowance`); one on a second site asks.
    - `a_per_site_allowance_does_not_follow_a_redirect_off_the_site`: under the allowance, a page on the site that redirects to another
      site answers `WebFetchTool.RedirectedOffHost` and fetches nothing there.
    - `always_on_a_floor_card_is_refused` (`mode=always` → 400 `CantWiden`; nothing is made).
    - `a_later_reply_in_the_marked_chat_is_still_limited` and `a_new_chat_in_the_same_room_uses_the_rule` (control).
    - `in_a_private_chat_the_rule_still_covers_after_a_page_was_read` (control).
    - `an_address_on_the_page_the_agent_read_is_not_asked_for` (control: a seen address, no card, no floor).
  - `StoredYesPathTests` (ArchUnitNET over the product assemblies, as `ReadPathTests`): `only_the_stored_yes_call_reads_standing_rules_and_allowances`:
    `StandingRules.FindAsync` is called only from `ToolApprovalNeededHandler`, and `TurnRecord.Allowances` is read only there and by
    `TurnRecord`'s own projection; and `the_rule_reports_a_second_reader` on a fixture type that calls both.
  - Web app: `ApprovalsPage.spec.ts`: `the_page_says_a_site_rule_stops_covering_in_a_shared_chat_that_read_outside_content`.
- [ ] **Step 2: Run** `*StoredYes*` (Core), `*SendFloor*`, `*StoredYesPath*`, `*StandingApproval*`, `*TurnAllowance*`; `pnpm test` → FAIL.
  **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*WebFetch*`, `*Approval*`, `*DangerousCommand*`, `*SendAway*`, `*JobTurnCard*`, `*Listening*`, `*ReadPath*`,
  `*Leak*`, the full Web suite, `pnpm test && pnpm typecheck` → PASS. Codegen → both exit 0. **Mutation proofs:**
  - drop `q.SharedRoom` from the floor → `in_a_private_chat_the_rule_still_covers…` red (Web) and `…private_chat_keeps_the_owners_dial` red (Core);
  - floor only when `room.Kind == Shared && room.People.Count > 1` → `a_shared_room_with_one_person_in_it_is_still_a_room` red;
  - drop `q.ChatReadOutside` → `a_new_chat_in_the_same_room_uses_the_rule` red;
  - decide from the reply's own reading (`msg.ReadOutside`) instead of the chat's mark → `a_later_reply_in_the_marked_chat_is_still_limited` red;
  - keep the standing key under the floor → `…always_allow_for_a_site_does_not_cover…` red and `always_on_a_floor_card_is_refused` red;
  - look the rule up before the floor (call `activeRule` with the need's key) → `…no_rule_is_looked_up` red;
  - keep `composed-urls` as the turn key under the floor → `…asks_for_another` red and `…does_not_follow_a_redirect…` red (no host lock);
  - drop the send arm of `KeyOf` → `…covers_that_site…` red (the second call is refused "no longer what was approved");
  - test `Limit == Send` by the key string instead, and give the danger need `Send` → `a_need_that_is_not_a_send_is_untouched…` red;
  - drop the floor line from the reason → the example-5 test red;
  - add a `StandingRules.FindAsync` call in a tool → `only_the_stored_yes_call_reads…` red;
  - web: drop the sentences → its spec row red.
- [ ] **Step 5: Commit** `feat(approvals): one decision for what an earlier yes covers; in a shared chat that read outside content, a site rule no longer covers an address the agent wrote`

**Shapes:** wolverine-handlers-pure-functions (`StoredYes` is a functional core called from the handler's shell); the handler keeps
its existing shape (an imperative writer under the thread lock, `TurnWriter`); no new Wolverine shape. `// Idiom deviation:` none
expected; if the handler's write is reshaped at all, that is a finding, not part of this task.

**Delete:** the `cover` expression (`ApprovalHandlers.cs:398-408`), the private `Cover` record (`:472`), and the public loose-value
`SendGrantedAsync` signature.

---

### Task 3 [Opus]: Room-store writes after a narrower read ask on a card (2a)

Starts after Tasks 1b and 2 have merged.

**Files:**
- Create: `src/Meshstead.Tools/WiderWrite.cs` (namespace `Meshstead.Tools`).
- Modify: `src/Meshstead.Tools/Lists/ListTools.cs` (`ListAddTool.ApprovalNeededAsync`, `:265-277`; `ListDoneTool.ApprovalNeededAsync`,
  `:319-329`); `src/Meshstead.Tools/Sandbox/TerminalTool.cs` (`:26-31`); `src/Meshstead.Tools/Sandbox/ExecuteCodeTool.cs` (`:32-43`);
  `src/Meshstead.Tools/Sandbox/FileTools.cs` (`WriteFileTool.ApprovalNeededAsync`, `:218-228`); `src/Meshstead.Core/Rooms/StoredYes.cs`.
- Test: Web `tests/Meshstead.Web.Tests/Leak/WiderWriteTests.cs` (new); `Api/ExecuteToolTests.cs` (the per-tool rows);
  `Api/ListToolTests.cs` (the registry row); Core `StoredYesTests.cs`. Expected to change, each listed in the PR with why:
  `Leak/ListTaintTests.cs`, `Leak/WorkspaceLeakTests.cs`, `Leak/TurnOutputLeakTests.cs` rows where a turn read a person-scoped result
  and then wrote a room list or the room's workspace.

**Interfaces:**
- **`WiderWrite`** (static):
  - `public const string KeyPrefix = "wider:"`.
  - `static ApprovalNeed? Need(ApprovalNeed? own, Scope store, string storeKey, string sentence, string shown, string turnLabel,
    TurnContext ctx, ToolCallScope call)`: `own` unchanged unless `call.ReadPrivate && store.Kind != ScopeKind.Person`. Then a need with:
    - `Target = Scope.Person(ctx.Speaker)` (binding point);
    - `Limit = ApprovalLimit.WiderWrite`;
    - `Reason` = the fixed line for the store (Copy: this room's, or a place elsewhere), a blank line, then `own.Reason` when there is an
      own need (a danger card already holds the whole call), else `sentence` and `shown`;
    - `TurnKey` = `KeyPrefix + storeKey`, followed by `":" + own.TurnKey` when the own need has one; **null** when there is an own need
      without a turn key (several dangers: once only, as today);
    - `TurnLabel` = `own?.TurnLabel ?? turnLabel` whenever there is a `TurnKey`;
    - `StandingKey` and `StandingLabel` null.
  - `public static readonly IReadOnlySet<string> Writers` = the five tool names; `public static readonly IReadOnlyDictionary<string,
    string> NotWriters` = `list_clear` "deletes; writes nothing", `share_file` "its file takes the reply's visibility (`TurnOutputs`)",
    `job_manage` "private chat only", `skill_manage` "refuses a narrower read". For the registry row.
- **Lists.** `list_add` and `list_done` call `WiderWrite.Need` with the list's scope (or the home scope for a new list),
  `storeKey = "list:" + scope + ":" + ListStore.KeyFor(name)` (stable before and after the list is made), the items as `shown`, one per
  line as `- item`. When it applies it **replaces** `SharedNeed` (it is about the same store and is stricter), so the "always allow
  changes to this list" rule (`list:<id>`) is never asked for on it.
- **Workspaces.** `terminal`, `execute_code` and `write_file` call it last, with `own` = their danger need (or null),
  `Workspaces.For(ctx)` as the store and its `Key` as `storeKey`. `shown`: the whole command; the language and the whole code; the path
  and the whole text. `execute_code` and `write_file` refuse with their existing "too long to be shown in full" sentences when the need
  is a `WiderWrite` and the text is over `SandboxLimits.MaxCommandBytes` (`terminal` already refuses a longer command outright).
- **`StoredYes`:** a `WiderWrite` need's card never keeps a standing key (dropped if a tool set one), and the rule lookup is never
  called for it. Only an allowance of this reply, same tool, same asker-target and same store key, covers it.
- **"For this reply", plainly:** later calls of the same tool to the same store in the same reply run without a card and are not shown
  first (spec §3.3). A different tool on the same store asks once more (Decided 10).
- **Known cost, stated in the PR:** after a narrower read, `write_file` of more than 32,000 bytes into the room's workspace is refused
  even with "for this reply" granted, because the tool fails before any allowance is tried (the card could not show it whole). In a dev
  room the way round is a new chat, or a file written from the person's own private chat.

- [ ] **Step 1: Failing tests.**
  - Web `WiderWriteTests` (the family fixture's shared room; a narrower read made with `file_tool {"private":true}`, as the leak tests do):
    - `after_a_narrower_read_adding_to_the_rooms_list_asks_and_writes_nothing_until_approved`: the card's target is the asker's, its
      reason is the fixed line then "Adding to “{name}”:" and every item; `turnKey` starts `wider:list:`; `standingKey` null,
      `canAlwaysAllow` false; the list is unchanged; "Approve once" writes it.
    - `allow_for_this_reply_covers_later_adds_to_that_list_and_not_another_list`.
    - `an_allowance_for_adding_does_not_cover_ticking_off` (the tool is part of the match; Decided 10).
    - `an_always_rule_for_a_list_does_not_answer_the_wider_write_card`: from a private chat, a rule `list:<id>` exists; after a narrower
      read, the write still asks, with the variant line.
    - `an_admin_in_the_room_may_deny_but_not_approve_a_wider_write`.
    - `after_a_narrower_read_a_command_in_the_rooms_workspace_is_shown_whole` (the reason holds the command byte for byte).
    - `a_dangerous_command_after_a_narrower_read_is_one_card_naming_both` (danger lines and the fixed line; key
      `wider:…:danger:<id>`; no standing key) and `several_dangers_after_a_narrower_read_are_approved_once_only`.
    - `a_file_too_long_to_show_is_refused_after_a_narrower_read`; `code_in_any_language_asks_after_a_narrower_read` (Theory: python,
      node, bash).
    - Controls: `without_a_narrower_read_the_rooms_list_is_written_as_today`; `after_a_narrower_read_ones_own_list_asks_nothing`
      (a private chat's own list); `a_command_in_ones_own_workspace_asks_nothing_after_a_narrower_read`.
  - `ExecuteToolTests`: `every_room_store_writer_asks_after_a_narrower_read`: a `cases` map from tool name to its call, sent as
    `ExecuteTool` with `ReadPrivate` true in a room of two, and **`cases.Keys` asserted equal to `WiderWrite.Writers`**, as
    `ListToolTests.cs:139-146` does for destructive tools, so a new writer with no case fails rather than being skipped. Each answers
    `ToolApprovalNeeded` with `Limit` `WiderWrite`, the asker's target and no standing key; with `ReadPrivate` false, each answers as today.
  - `ListToolTests`: `every_tool_that_writes_is_classified_for_wider_writes`: every registered built-in tool whose effect is not `Read`
    is in exactly one of `Writers` and `NotWriters`, and both sets name only registered tools (vacuity check; test tools skipped as
    `ListToolTests.cs:144-145` skips them).
  - Core `StoredYesTests`: `a_wider_write_is_never_covered_by_a_rule_even_if_one_matches` (a question with a standing key and a fake rule:
    no cover, the lookup never called, the card's standing key null); `a_wider_write_allowance_covers_its_store_only`.
- [ ] **Step 2: Run** `*WiderWrite*`, `*ExecuteTool*`, `*ListTool*`, `*StoredYes*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Leak*`, `*OutsideStore*`, `*Workspace*`, `*DangerousCommand*`, `*TurnAllowance*`, `*StandingApproval*`,
  `*Terminal*`, `*Checkpoint*`, the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:**
  - drop `call.ReadPrivate` → `without_a_narrower_read…` red;
  - drop `store.Kind != Person` → `…ones_own_list_asks_nothing` red;
  - target the store's scope instead of the asker → `an_admin_in_the_room_may_deny_but_not_approve…` red;
  - keep `SharedNeed`'s standing key → `an_always_rule_for_a_list_does_not_answer…` red;
  - key every store as `wider:` alone → `…not_another_list` red;
  - give a multi-danger card a turn key → `several_dangers…once_only` red;
  - show the command cut at 200 characters → `…shown_whole` red;
  - remove `execute_code` from `Writers` → `every_tool_that_writes_is_classified…` red;
  - stop `execute_code` calling `WiderWrite.Need` (still listed) → its row of `every_room_store_writer_asks…` red, and
    `code_in_any_language…` red;
  - in `StoredYes`, let a `WiderWrite` card keep a standing key → `a_wider_write_is_never_covered_by_a_rule…` red.
- [ ] **Step 5: Commit** `feat(approvals): after reading something narrower than the room, a write to a room's list or workspace asks first and shows what it writes`

**Shapes:** none new (tool code; `WiderWrite` is a pure helper). The registry rows read the registry as `ListToolTests.cs:143-146` does.

**Delete:** nothing. `SharedNeed` stays for writes from a turn that read nothing narrower.

---

### Task 4 [Opus]: A job's turn never waits on a card

The owner's separate rule, carried in this slice because it is decided in the same one function. Starts after Task 2 **and** slice 1
Task 7 have merged; alongside Task 3 (shared: `StoredYes.cs`, `StoredYesTests.cs`).

**Files:**
- Modify: `src/Meshstead.Core/Rooms/StoredYes.cs` (`Question.JobTurn`, `Answer.Instead`); `src/Meshstead.Agent/Turns/ApprovalHandlers.cs`
  (the handler's "ask" point, `:445-452`, and its class doc); `src/Meshstead.Agent/Jobs/JobMessages.cs`; `src/Meshstead.Core/Jobs/JobIds.cs`.
- Create: `src/Meshstead.Agent/Jobs/JobStepSkippedHandler.cs`, the same shape as slice 1 Task 7's `JobPausedByAdminHandler`.
- Test: Web `tests/Meshstead.Web.Tests/Authority/JobTurnCardTests.cs` (rewritten), `Api/JobRunTests.cs` (`:1265`),
  `Api/MessageNameTests.cs`; Core `StoredYesTests.cs`.

**Behaviour:**
- When `StoredYes` finds no cover for a job's turn, or the handler's authority re-check refuses the cover it found, the call is
  **declined at once**: no `ApprovalRequested`, no expiry, no park. The model is given `Approvals.JobCantWait`, the turn moves on
  (`ToolReplies.MoveOnAsync`), and its reply posts as any job's does.
- In the same write, `JobStepSkipped` is cascaded. Its handler posts **one notice per run and tool** in the owner's Briefs & alerts chat
  (a run has one turn, `JobRun.TurnId`, `Core/Jobs/Job.cs:27`, so the notice is keyed by turn and tool): the sentence in "Copy", with the
  job's name, the tool's name and, when the need has one, its standing label (fixed server words, such as "Fetch addresses the agent
  writes itself on {site}", so the owner can ask for the same kind of call in their own chat). Never the card's reason, which can hold a
  whole command or address.
- A standing rule of the owner's still covers a job's call, as today (`JobTurnCardTests.cs:34`), and is the way to let a job do a thing
  that asks: "always allow" it on a card in a chat with the agent.
- Unchanged: cards a job's turn raised before this ships (answered or expired as today); every refusal above the cover.
- **Test addresses:** the job's composed addresses in these tests must not be its check's own addresses, which the own-address fix lets
  through without a card (`UrlProvenance.CheckAddresses`); otherwise no card is ever asked and the rows pass vacuously.

**Interfaces:**
- `StoredYes.Question` gains `bool JobTurn` (first read here), built from `Initiators.ByJob(record.InitiatedBy)` (a malformed job
  initiator counts as a job). `Answer` gains `string? Instead` = `JobCantWait` when `q.JobTurn`, else null. The cover is still tried first.
- `Approvals.JobCantWait = "A scheduled job can't wait for an approval, so this was not run. Carry on without it and say in the reply what was skipped."`
- `JobIds.SkippedNoticeId(Guid turnId, string tool)` = `Derive($"job-skipped:{turnId:N}:{tool}")`.
- **`[MessageIdentity("meshstead.job.step-skipped.v1")] sealed record JobStepSkipped(Guid JobId, Guid TurnId, string Tool,
  string? Label, DateTimeOffset At) : IJobMessage`** (`Label` is the need's `StandingLabel`).
- **`JobStepSkippedHandler`** (A-frame, on the `jobs` queue by `Program.cs:353`), mirroring `JobPausedByAdminHandler`:
  - `Configure(HandlerChain)`: retry `ConcurrencyException` and `DocumentAlreadyExistsException` (and inner) three times, as
    `JobRunEndedHandler.Configure` (`:28-31`).
  - `LoadAsync` → `(Job?, MessageRecord?, JobScene?)`: the job by `JobStore.LoadAsync` (an id the system holds); the notice by its id;
    `JobScene.LoadAsync` only when it will go on (it locks the Briefs chat).
  - `Validate → HandlerContinuation`: go on only when the job exists and the notice is not stored (`JobFailures.Post` is not idempotent
    on an id: slice 1 plan, "Found while planning").
  - `Handle → (IEnumerable<IMartenOp>, OutgoingMessages)` = `JobFailures.Post(job, scene.Owner, scene.Agent, scene.Room, scene.Briefs,
    [(SkippedNoticeId(m.TurnId, m.Tool), text)], [], now)`. It never writes the job.
- The handler's "ask" point: `if (answer.Instead is { } instead)` → `Approvals.DeclinedResult(…, ToolOutcome.Denied, instead, now)`,
  append, `MoveOnAsync`, and `w.Outbox.PublishAsync(new JobStepSkipped(…))` (the job's id from `Initiators.JobOf`; a malformed initiator
  with no readable job id posts no notice, and the refusal still happens).

- [ ] **Step 1: Failing tests.**
  - Core `StoredYesTests`: `a_job_turn_is_refused_instead_of_asked`; `a_persons_turn_is_asked` (control);
    `a_job_turn_covered_by_a_rule_is_covered_not_refused`.
  - Web `JobTurnCardTests` (the existing test is replaced by these, same fixture):
    - `a_job_turn_that_would_ask_is_refused_at_once_and_its_owner_is_told`: no `ApprovalRequested`; the call's result is `Denied` with
      exactly `JobCantWait`; no `TurnParked`; nothing fetched; one `Notice` post in Briefs with exactly the Copy sentence, naming the
      site's label; the run ends `posted`.
    - `the_owners_rule_made_in_a_chat_covers_the_jobs_next_run`: the owner "always allows" the site on a card in their own chat; the next
      run's call runs under `standing-rule`, with no notice.
    - `a_job_turn_whose_rule_no_longer_may_be_used_is_refused_not_carded` (the owner's rule exists but the re-check fails, as
      `StandingApprovalTests.a_rule_does_not_outlive_its_owners_authority` sets it up).
    - `a_turn_with_a_malformed_job_initiator_is_refused_too`: a turn whose stored `InitiatedBy` holds a job initiator whose id is not a
      job's (written to the thread stream directly, as other tests write records they cannot make through a route): refused, no card, no
      notice.
    - `a_skipped_step_notice_handled_twice_is_posted_once`: the same `JobStepSkipped` invoked twice; **count `MessagePosted` events with
      the notice's id on the Briefs stream** (one), not message records (keyed by that id, one either way).
    - `two_skipped_calls_of_one_tool_in_a_run_post_one_notice` (and a second tool posts a second).
    - `the_notice_names_the_job_and_the_tool_and_nothing_of_the_call` (a marker in the composed address is not in the notice).
  - `the_job_messages_run_on_the_jobs_queue` gains a `JobStepSkipped` row; `MessageNameTests` gains its name.
- [ ] **Step 2: Run** `*StoredYes*`, `*JobTurnCard*`, `*JobRun*`, `*MessageName*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same, `*Job*`, `*Approval*`, `*StandingApproval*`, `*Leak*`, the full Web suite → PASS. Codegen → both exit 0.
  Routing checked on the live runtime (the queue test). **Mutation proofs:**
  - drop the job arm → `a_job_turn_that_would_ask_is_refused_at_once…` red;
  - refuse every turn → `a_persons_turn_is_asked` red;
  - refuse before the cover is tried → `the_owners_rule…covers_the_jobs_next_run` red;
  - fall back to a card when the re-check fails → `…no_longer_may_be_used_is_refused_not_carded` red;
  - build `JobTurn` from `JobOf(…) is not null` instead of `ByJob` → `a_turn_with_a_malformed_job_initiator_is_refused_too` red;
  - drop the stored-notice check → `…handled_twice…` red;
  - key the notice by call instead of by tool → `two_skipped_calls_of_one_tool…` red;
  - put the card's reason in the notice → `…nothing_of_the_call` red.
- [ ] **Step 5: Commit** `feat(jobs): a job's turn never waits on a card; what it skipped is noted in Briefs & alerts`

**Shapes:** wolverine-handlers-a-frame-architecture ("Compound handler with validation (message handler)", "Stopping processing with
HandlerContinuation"); wolverine-handlers-declarative-persistence ("Marten-specific: `IMartenOp`"; "Combining storage actions with other
return types"); wolverine-messaging-resiliency-policies (the retry); wolverine-messaging-message-routing (local queue by marker
interface). The cascade from the turn's write goes through the write's outbox, as every send from `TurnWriter` does.

**Delete:** nothing in code. Scheduling design §7 (C) `OnCard` (`wait` or `skip`) is replaced by this rule; Task 5 records it.

---

### Task 5 [Sonnet]: Specs say what shipped; the three cards, seen

Starts after Tasks 3 and 4 have merged. Docs and screenshots only.

**Files:**
- Modify: `docs/superpowers/specs/2026-11-18-authority-and-audience-design.md` (§3.4 "What marks a chat": the room-store row says
  **built** (Tasks 1b and 1), the command-with-network row names `ToolResult.FromOutside` as its seam; §4.1 row 3 names `StoredYes`;
  §4.2 already names the store flag, and gains its two field names; §5 rows 2a and 2b point at this plan; §5.2 yolo row: "Y1 adds yolo
  as a candidate inside `StoredYes`"); `docs/superpowers/specs/2026-11-16-approval-modes-design.md` (§1 "Where yolo sits" and §3 floor 2:
  the floor is built, keyed by `ApprovalLimit`, and reads the chat's mark, not "the audience is the holder alone"; §2 "Never covered"
  gains `WiderWrite`); `docs/superpowers/specs/2026-11-16-scheduling-design.md` (§7 (C): replaced by the owner's rule, with a pointer to
  Task 4).
- Screenshots, for the PR: with Playwright at 360 px and 1280 px, light and dark, the floor card of example 5, a wider-write list card,
  and a wider-write terminal card with a multi-line command. Each shows no horizontal scroll and the reason's lines kept
  (`ApprovalCard.vue` `whitespace-pre-wrap`, unchanged).

- [ ] **Step 1:** Edit the three specs. Each edit says what is built and cites the code, in the specs' own style.
- [ ] **Step 2:** Take the screenshots on a local run (the `run` skill). If any card needs a change to `ApprovalCard.vue`, stop and
  report: this task makes none.
- [ ] **Step 3: Commit** `docs: approval gaps closed; the specs say where the floor, the store mark and the job rule live`

**Shapes:** none. **Delete:** the two superseded paragraphs (approval modes §3 floor 2's audience test; scheduling §7 (C)).

---

## Copy (every new sentence a person or the model reads)

| Where | Text |
|---|---|
| Floor card, last paragraph of the reason (`StoredYes.SendFloorLine`) | This chat has read something from outside, such as a web page. In a shared room, an address the agent writes itself after that is asked for one site at a time, and can't be always allowed. |
| Floor card, "Allow for this reply" line (the standing label plus a suffix; the card adds ", without asking you again.") | Fetch addresses the agent writes itself on {site}, for the rest of this reply |
| Wider-write card, first paragraph, a store of this room (spec §3.3) | This reply used something not everyone in this room could see. What it writes here will be readable by the whole room. |
| Wider-write card, first paragraph, a list of another place | This reply used something not everyone who can see “{name}” could see. What it writes there will be readable by all of them. |
| `list_add` | Adding to “{name}”: then one line per item, `- {item}` |
| `list_done` | Ticking off on “{name}”: then one line per item |
| `terminal` | This command runs in this room's workspace: then a blank line and the whole command |
| `execute_code` | This {language} code runs in this room's workspace: then a blank line and the whole code |
| `write_file` | This writes {path} in this room's workspace: then a blank line and the whole text |
| "Allow for this reply" lines | Add to “{name}”, for the rest of this reply · Tick off items on “{name}”, for the rest of this reply · Run commands in this room's workspace, for the rest of this reply · Run code in this room's workspace, for the rest of this reply · Write files in this room's workspace, for the rest of this reply |
| Too long to show (existing sentences, reused) | This file needs approval and is too long to be shown in full: keep it under {n} bytes. · This code needs approval and is too long to be shown in full: keep it under {n} bytes. |
| The model, for a job's call that would ask (`Approvals.JobCantWait`) | A scheduled job can't wait for an approval, so this was not run. Carry on without it and say in the reply what was skipped. |
| Notice in Briefs & alerts, with a label | {name} skipped a step that needed an OK ({tool}: {label}), because a job doesn't wait for one. Steps that are always allowed run without asking. |
| Notice in Briefs & alerts, without a label | {name} skipped a step that needed an OK ({tool}), because a job doesn't wait for one. Steps that are always allowed run without asking. |
| Settings, Approvals page, added to the description | In a shared room, once a chat has read a web page or other outside content, these rules stop covering addresses the agent writes itself in that chat. It asks each time, one site at a time. |

## Tests to run

- Per task: the classes in its Steps 2 and 4, then the **full Web suite** before every commit; the web app for Tasks 2 and 5.
- Always through `remote-test.sh` on APPSVR2, in the foreground. One run at a time per worktree.
- Codegen (`codegen write`, then `codegen test`) on a scratch copy after Tasks 1 to 4, both exit 0.
- A reviewer re-runs every mutation of Tasks 1, 1b, 2, 3 and 4 on the reviewer's own copy (T3).

## Follow-up cards (not this slice)

1. **Artifacts as a marked store.** `artifact_read` reads an artifact by id across chats, and a spilled result (`ExecuteToolHandler.cs`
   `SpillAsync`) or a shared file carries no mark. The artifact should keep its call's `Outside` and `artifact_read` set `FromOutside`
   (top risk 1).
2. **Egress:** `terminal` and `execute_code` set `FromOutside` when the command made at least one allowed connection (E1 plan
   Task 7, `docs/superpowers/plans/2026-11-18-egress-e1.md`). A command whose connections were all refused does not; the
   network being on is not enough by itself. Settled in both plans. **Superseded for milestone 1 by the one-workspace plan, Cut 4 (coordinator ruling 2026-11-18): a command does not set `FromOutside` for the connections it made in milestone 1; the store mark (Task 1b) still applies to commands.**
3. **Y1 yolo** as a candidate inside `StoredYes`: never for `WiderWrite`, never for a `Send` under the floor. Tests
   `yolo_never_covers_a_wider_write` and `yolo_asks_for_a_composed_address_in_a_marked_shared_chat` replace approval modes'
   `yolo_asks_for_a_composed_address_in_a_shared_room`.
4. **Slice 4's reclassify card** joins the never-stored needs (a fourth `ApprovalLimit` value, or no keys at all).
5. **S3:** whether a room job's trigger marks a shared chat for the other members (Task 1 marks on non-trigger posts only).
6. **A per-store "for this reply" across tools,** if two cards per reply prove too many in dev rooms (Decided 10).
7. **Due 24 hours after Task 4 deploys:** the job lease's renewal while a card waits has no caller left once every card raised before
   Task 4 has expired (`ApprovalLifetime`). Check, then delete `ClaimJobHandler.cs:51`'s renewal, the `AwaitingApproval` arm of
   `JobRuns.Renews` (`JobRuns.cs:148-150`) and the approval term of `JobRuns.MaxRunAge` (`:54`).
8. **A cross-room list write without a narrower read stays the owner's dial (accepted gap).** A turn in room A that read only room A's
   content may write room B's list under the asker's "always allow changes to this list" rule (`SharedNeed`, `ListTools.cs:44-48`):
   what it writes was readable by room A, which may differ from room B. Not invariant 3's case (nothing narrower than the turn's room was
   read), and the rule is the asker's own yes; revisit if a rule should be per source room.
9. **Plugin and MCP write tools** must declare their store (and call `WiderWrite.Need`) or ask by default; Task 3's registry rows cover
   built-in tools only.
10. **Skills as a carrier of outside content (found in Task 1's review).** In a marked chat, a later reply that read nothing from
    outside itself can save what the chat read earlier with `skill_manage` without the per-reply gate (`ReadOutside` is per reply,
    spec §5.1), and a clean chat then reads that skill. Spec §3.4's list of what marks a chat does not include skills: decide whether
    a skill written by a marked chat keeps the mark, as a list or a workspace does (Task 1b).

## What can we delete?

- The `cover` expression, the handler's private `Cover` record and the public loose-value `SendGrantedAsync` (Task 2).
- Approval modes §3 floor 2's audience test, and scheduling §7 (C)'s `OnCard` with its two values, before either was built (Task 5).
- After follow-up 7: the lease renewal while a job's card waits.
- Not added: a new document, a migration of standing rules or stores, a per-chat setting, a second key scheme for sites, a change to
  `ApprovalAuthority`, a change to the web card component, a stored "allow for this reply", an end-of-run notice.

## Decided in this plan (default; the owner can override)

1. **The mark is a stored fact on the chat** (`ConversationThread.ReadOutsideAt`), projected from the events that bring outside content
   in. Not derived from the turn's steps: compaction and the one-reply memory of F5 would lose it, and the spec says it stays.
2. **One definition.** A result is from outside when its tool declares it or the result says so; a job's message other than a trigger
   is outside. The chat is marked when its stored mark is set: the decision reads nothing else (the per-reply `ReadOutside` keeps its
   own jobs, the skill and job gates).
3. **Chats from before Task 1 read as marked.** Their events cannot say what they read; failing open would leave the floor off in every
   existing shared chat. Cost: in those chats a site rule never covers an address the agent writes; a new chat starts clean.
4. **The store mark is built (Task 1b), on every store, a person's own included; stores from before the field read as marked.** Cost:
   every existing list and every workspace ever written marks, for good, any chat that reads it; that matters only in shared rooms, where
   it is the floor's purpose. (Failing open would let outside content through a store into a clean chat, spec §7 item 8.)
5. **The chat's mark reaches a tool in its own field** (`ExecuteTool.ChatReadOutside`), not in `ReadOutside`, which stays per reply.
6. **The per-site key is the send need's own standing key,** and the per-site label is its standing label plus ", for the rest of this
   reply". A send need without a standing key is approved once under the floor. The redirect guard follows from the key.
7. **Existing standing rules are narrowed at decision time,** not migrated. They stay listed, and still work in private chats and in
   shared chats that read nothing from outside. The Settings page says so.
8. **A shared room is a room of kind `Shared`,** whoever is in it now (spec §3.2).
9. **The wider-write need targets the asker,** so only they say yes and an admin may only deny. `ApprovalAuthority` is unchanged.
10. **"For this reply" on a wider write covers the same tool on the same store,** because the allowance match keeps tool, target and key
    (`ApprovalHandlers.cs:400`). Dropping the tool for one kind of key would be a special case in the one decision.
11. **A danger and a wider write are one card,** keyed by both; several dangers stay once only.
12. **`list_clear` asks as today:** a deletion writes nothing wider.
13. **The job rule is in this slice** (Task 4), as the "instead" arm of the same function. The note is one Briefs notice per run and
    tool, through `JobFailures.Post`, naming the job, the tool and the need's fixed label.
14. **`share_file` also carries a marked workspace's mark,** beside the four readers: the file it shares is the store's content.
15. **Card words are the server's.** The web card component does not change.

**Owner decisions this plan applies:** spec §8 decisions 4 (two layers; private chats on the owner's dial) and 9 (the room-store card,
keyed per store); defaults 3 (one site in a marked chat) and 4 (a room list or file written by a marked chat keeps the mark: built,
by the owner's ruling); the model may propose but never perform declassification (nothing here lets the model or tool output widen,
untag, set a key or clear a mark); the threat model; a job's turn never waits on a card.

## Questions for the owner

None open. Decided 3 and 4 (older chats and stores read as marked) and Decided 10 (per tool and store) are the choices most likely to
draw an override.

## Risks, and what was not verified

**Top risks.**
1. **Artifacts are not a marked store.** `artifact_read` reads by id across chats. A spilled `web_fetch` result, or a shared file, read
   in another chat by an id a person pasted there, does not mark that chat, so outside content can still reach a clean chat that way.
   Follow-up 1.
2. **The floor's input is stamped in one place.** If a later answer path in `ExecuteToolHandler` returns a result without going through
   `Stamped`, or a store reader skips `ReadAsync`, the floor silently stays off for that chat. Task 1's and 1b's mutation rows and the two
   test tools pin the paths that exist; a new path must use them.
3. **More cards in shared rooms, and marks that do not fade.** Every room-store write after a narrower read asks; every composed address
   after outside content asks; every existing list and written workspace counts as outside content. A new chat is the way out of a
   marked chat, but not out of a marked store (spec §7 item 4).

**Not verified** (no code was built or run for this plan):
- How Marten's serializer reads an older `ThreadStarted`, `ConversationThread`, `SharedList` or `WorkspaceTaint` without the new
  members. The defaults are chosen so either System.Text.Json reading gives the fail-closed value; the serializer rows of Tasks 1 and 1b
  pin it.
- That the three `new ThreadStarted(` sites found by grep are every start in `src/`; test helpers that append their own make chats that
  read as marked, which may change a few existing tests' cards.
- That a `ToolApprovalNeeded` in flight across the deploy (no `Limit`) only loses the floor for that one call (it reads `None`).
- That `JobFailures.Post` posts cleanly while the job's own turn may still hold the Briefs chat (the retry mirrors `JobRunEndedHandler`
  and slice 1 Task 7's handler, which was not read: it is not on `origin/dev` yet).
- That ArchUnitNET reports a property getter's callers as `ReadPathTests` reports method calls (Task 2's architecture row).
- Which existing Web tests ran a composed address in a shared room after a fetch, or a room write after a person-scoped read, or read a
  list or workspace from before the field; each task lists those that changed.
- The web client was read only for `ApprovalCard.vue` and `ApprovalsPage.vue`.
- Hindsight was not searched before naming the tests: its tools were not available in the session that wrote this plan.

## What changed in revision 2

- **The store mark is built** (owner ruling): new Task 1b; Goal, Architecture, Order (1 → (1b ∥ 2) → (3 ∥ 4) → 5), shared files,
  Decided 4 and 5, top risk 1 (now artifacts), follow-ups and "Questions" rewritten; Task 5's spec edit says built.
- **Task 1:** `Outside` is stamped inside `InvokeAsync` on every return, so a redelivery answered from its run keeps it; a Write-effect
  test tool and its row. Mark rows assert `ReadOutsideAt` absent before and set after. A serializer row reads old stored shapes.
- **Task 2:** the decision reads the chat's stored mark only (the reply's `ReadOutside` arm is gone). `Question.JobTurn` moves to Task 4.
  The one-person room row and a redirect row are Web rows. `SendGrantedAsync` becomes private behind `SendCoveredAsync(StoredYes.Cover)`
  and the person's grant; an architecture row pins who reads standing rules and allowances. New Settings sentences.
- **Task 3:** the per-tool row has a `cases` map checked against `Writers`; the `execute_code` mutations are split; the 32,000-byte cost
  is stated.
- **Task 4:** starts after slice 1 Task 7 and mirrors its handler; the malformed-initiator row is a Web row; the twice-handled row
  counts events; one notice per run and tool, naming the need's label; test addresses avoid the check's own.
- **Pinned counts** stated; cross-slice shared files named (S1-7, the own-address fix, the web search plan, M1 and E1).
- **Follow-ups:** artifacts; a dated card for the lease renewal; the cross-room list write as an accepted gap; plugin and MCP writers.
