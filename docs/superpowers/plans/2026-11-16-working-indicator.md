# Working Indicator Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** while an agent's turn runs, everyone who may see it sees one calm line saying who is working, on what, which step and for
how long; the line survives a reload or a reconnect and goes when the turn ends however it ends. Agents are told to say what they are
about to do and to give a one-line update at each milestone, and in a shared room the prompt names every person and every agent.

**Architecture:** no new concept. The live bubble that exists today (`TypingBubble.vue`) becomes the status line: its "now" line
gets the step and the elapsed time. One read route rebuilds it from `TurnRecord` after a reload or reconnect. A listening turn's words
beside its tool calls go out through the existing audience-only `turnDelta`. Two sentences join the head's Tools block, and the tail's
"This turn" line gets an explicit roster.

**Tech:** .NET 10, Wolverine HTTP + Marten (`TurnRecord`, `ConversationThread`), SignalR (`HubTurnNotifier`), Vue 3 + Pinia
(`features/chat/store.ts`), vitest, xUnit + Alba.

Read against `origin/dev` 5bd33d4.

## What happens today (investigation)

**Live path.** A named turn's bubble is created by one hub event, `turnStarted`, sent once after the claim commits
(`RunTurnHandler.cs:96`), and again on a resume (`ApprovalHandlers.cs:547`). A listening (optional) turn sends none at its start and
gets its bubble only when a step sends a call (`RunTurnHandler.cs:94-96`, `DecideNextHandler.cs:591-592`). Then:
`turnDelta` streams a named turn's text, to the turn's audience only (`HubTurnNotifier.cs:36-46`, `DecideNextHandler.cs:221-227`);
`toolStarted`/`toolFinished` carry the tool's name and outcome, never its arguments, to every current room member
(`HubTurnNotifier.cs:53-58`, after the decision commits, `DecideNextHandler.cs:593-594`); `turnPart` sends files
(`HubTurnNotifier.cs:67-79`); `turnCompleted`/`turnFailed` end it (`:81-100`). Arguments reach only the people who may see an approval
card (`HubTurnNotifier.cs:156-191`, `ApprovalView.For`). Every send re-checks room membership (`HubTurnNotifier.cs:241-256`).

**What the person sees.** `TypingBubble.vue:61-67`: "{agent} is thinking" with dots, or "Using `tool`…" while a call runs; streamed
text replaces the line; text said beside a call becomes a narration line (`store.ts:193-207`), the last four shown (`TypingBubble.vue:17`).
No step and no elapsed time: a call running for nine minutes looks the same as one running for two seconds.

**Why the owner saw nothing (Scout, room "Bill/Scout").** The turn was a listening one (`.superpowers/research/room-awareness.md` §1:
mode Optional). Four code paths make a running turn invisible or indistinguishable from a stuck one:
1. **A listening turn's words beside its calls are never shown.** `AskOptionalAsync` is not streamed (`DecideNextHandler.cs:206`), and
   text or a `send_message` beside real calls is kept as `UnpostedText` and shown nowhere (`DecideNextHandler.cs:122`, `:703`; pinned
   by `EngagedWorkTests.send_message_beside_a_tool_call_runs_the_call`, G7). The agent said "On it", believed it had spoken, and ran
   its tools: that is "between its message and the results there was a stretch of tool calls with nothing visible".
2. **A bubble cannot be rebuilt.** `openThread` clears `typing` (`store.ts:517-518`) and reads messages, approvals and files, never the
   running turns; a page loaded mid-turn (reload, thread switch, a phone woken) has no bubble, and every later `turnDelta`,
   `toolStarted` and `turnFailed` for that turn is dropped because there is no bubble to attach to (`store.ts:172`, `:188`, `:199`).
   This is the engaged-agents plan's accepted residual ("the bubble ... for someone who loads the page later").
3. **Reconnect ghosts.** `afterReconnect` re-opens with `reload = true` (`store.ts:441-452`), which keeps `typing` (`:517`); a
   `turnCompleted` missed while the connection was down leaves the bubble up beside the reply until the person changes thread.
4. **No sign of life on a long call:** no elapsed time, no step (above).

**What the server already has.** `TurnRecord` (inline projection, indexed by `ThreadId`, `Program.cs:177`): `Status`, `StartedAt`,
`Agent`, `Mode`, `Step`, `OpenCalls` (tool names, `AwaitingApproval`), `CallIds`, `LastActivityAt`, `CallsEndBy`, `Audience`
(`TurnRecord.cs:19-60`). `ConversationThread.ActiveTurn` names the turn holding the thread (cleared when it parks,
`ConversationThread.cs:20`, `:99`); a parked turn is found through `PendingApprovals` (as `ListApprovals.cs:27` does).
**Stale turns:** the watchdog closes a `Started` turn whose lease ran out (`CheckTurnHandler.cs:53-67`;
`TurnLease.End` = the later of last activity + timeout + 60 s and `CallsEndBy`, `TurnLease.cs:16-22`) and announces `turnFailed
"interrupted"`. A parked turn ends through its card (expiry, decline, send-away). Timeout, error, send-away and restart all end in
`turnFailed`, `turnCompleted` or a posted reply (`DecideNextHandler.cs:389`, `:415-450`, `:584-589`).

**The memory note's endpoint** (`GET /api/threads/{id}/turns/running`) does not exist. It is still the right shape, built from what is
above with no new stored field.

## Rulings (Claude's call, for the owner to overrule)

- **R1 Who sees the line:** current room members, the rule `turnStarted`/`toolStarted` already follow. It shows the agent, the tool's
  catalog name, the step and the start time; never arguments, never a result. **Words** (streamed text, narration) stay audience-only,
  as `Delta` sends them today. So a person added mid-turn sees "Scout · Using terminal · step 3 · 4 min" and none of its words.
- **R2 Listening turns:** nothing shows while an engaged agent decides whether to speak (its first model call), as today: a line for
  every engaged agent on every message would be noise, and most of them pass. The line appears with its first tool call, and from then
  on its words beside calls show like a named turn's (fixes cause 1). A pass shows nothing, as today.
- **R3 Elapsed** counts from `TurnRecord.StartedAt`, sent on `turnStarted` and by the route; the browser subtracts from its own clock
  (clamped at zero). It reads "under a minute", then "4 min", "1 h 5 min", updated every 15 s, and is not announced to screen readers.
  **Step** shows from step 2 ("step 3"); `MaxSteps` is not shown.
- **R4 Calm:** narration folds to its latest line (was four); the rest sits behind the existing "+n earlier" toggle.
- **R5 The prompt rule goes in the head's Tools block** (tools offered = a job can be long). It changes the head once per agent at
  deploy (one cache miss); it is still byte-identical across rooms, speakers and steps (`PromptBuilderTests.cs:44`, `:709`).
- **R6 Two PRs:** Tasks 1 and 3 now, from `origin/dev`; Tasks 2 and 4 after the skills branch merges (see Conflicts).

## Global Constraints

- Test-first with a named mutation per guarded line (skills plan Global Constraints, first bullet): break the line, see the named test
  go red while its control stays green, restore, name the line in the report. **A test that cannot fail on its bug is a finding.**
- Tests in the foreground: `/home/jeff/source/porchlight/.superpowers/remote-test.sh <worktree> tests/Meshstead.Web.Tests --filter-class "*Name*"`;
  Core `dotnet test --project tests/Meshstead.Core.Tests`; web `cd web && pnpm test && pnpm typecheck`. Full Web suite before each commit.
  No `Task.Delay` waits; hub absences are proved with `HubClient.SentinelAsync`/`FenceAsync`.
- Branch `feat/working-indicator` from a freshly fetched `origin/dev`, worktree `/home/jeff/source/porchlight-wt/working-indicator-impl`.
  Never push, merge or deploy.
- The new route follows the idiom template: `LoadAsync` = `RoomAccess.MemberOfThreadAsync` (as `SendAway.cs:13-15`), no read before
  the gate, `[NotBody] Room`, one endpoint per file, a row in `Api/WireSurfaceTests`, `Architecture/EndpointAuthorizationTests`
  (`Audience.Member`) and `Api/GateLoaderTests`. After the signature lands: `codegen write` → exit 0.
- No new hub event, stored field, event type, setting, component or package. Hub payloads only gain trailing fields; old clients ignore them.
- No personal names in new code or tests except the fixture's existing `Family` records; the roster tests may name a person "Claude"
  and an agent "Bill" because that collision is the bug.

## Conflicts with skills Tasks 5–6 (`/home/jeff/source/porchlight-wt/skills`, at Task 4 today)

| File | Skills | This plan | |
|---|---|---|---|
| `HubTurnNotifier.cs` | T5: `TurnPart` gate (`:70`) | T2: `TurnStarted`, `ToolStarted` payloads | separate methods |
| `DecideNextHandler.cs` | T5: `ExecuteTool` site (`:550`), `readOutside`; T6: `IBundledSkills`, index | T2: `:591-594`, `AskOptionalAsync` doc | same method |
| `PromptBuilder.cs` | T6: `Build` trailing `skills`, head end | T4: `Tail`, `Build` tail lines | same method |
| `PlatformPrompt.cs`, `PlatformPromptTests.cs` | T6: core sentence, Skills block | T4: Tools block, `ToolsText` | same file |
| `AgentPlatformPrompt.cs` + test | T6: skills preview block | T4: tail example | same method |
| `store.ts`, `types.ts`, `api.ts` | T14, T17 (later) | T3 | rebase whichever lands second |

**Tasks 2 and 4 wait for the skills merge** (rebase on `origin/dev` after it). Tasks 1 and 3 touch none of skills Tasks 5–6's files.

## File Structure

```
src/Meshstead.Web/Chat/   ListRunningTurns.cs (new: endpoint + RunningTurnView)   HubTurnNotifier.cs (T2)
src/Meshstead.Agent/Turns/ ITurnNotifier.cs  RunTurnHandler.cs  DecideNextHandler.cs  ApprovalHandlers.cs (T2)
                           PlatformPrompt.cs  PromptBuilder.cs (T4)        src/Meshstead.Web/Admin/AgentPlatformPrompt.cs (T4)
web/src/features/chat/    store.ts  types.ts  api.ts  components/TypingBubble.vue  lib/elapsed.ts (new, one function)
tests/Meshstead.Web.Tests/Api/ RunningTurnsTests.cs (new)  HubTests.cs  EngagedWorkTests.cs  AgentPlatformPromptTests.cs  + route rows
tests/Meshstead.Core.Tests/    PromptBuilderTests.cs  PlatformPromptTests.cs
web/tests/                     chatStore.spec.ts  ChatReconnect.spec.ts  TypingBubble.spec.ts  elapsed.spec.ts (new)
docs/superpowers/specs/2026-11-12-platform-prompt-and-starter-souls-design.md  §4.2, §4.6 (T4)
```

---

### Task 1 [Sonnet]: The running turns of a chat, from the server

**Files:** Create `src/Meshstead.Web/Chat/ListRunningTurns.cs`. Test: `tests/Meshstead.Web.Tests/Api/RunningTurnsTests.cs`; rows in
`WireSurfaceTests`, `EndpointAuthorizationTests`, `GateLoaderTests`. **Pattern to copy:** `SendAway.cs` (gate), `ListApprovals.cs` (reads).

**Interfaces:**
- `GET /api/threads/{threadId}/turns/running` → `IReadOnlyList<RunningTurnView>`, oldest first; empty 404 unless the caller is in the room now.
- `sealed record RunningTurnView(Guid TurnId, string Agent, bool Listening, DateTimeOffset StartedAt, int Step, string? Tool)`.
  `Tool`: the latest open call not awaiting approval (by step, then position), else null. Nothing else: no arguments, no text, no audience.
- `static RunningTurnView? RunningTurnView.For(TurnRecord r, TurnSettings settings, DateTimeOffset now)`, pure: a view when
  `r.Status == AwaitingApproval`, or `r.Status == Started` and `TurnLease.End(r, settings) > now`; null when `r.StartedAt` is null, and
  null for `Mode == Optional` with `CallIds.Count == 0` (R2). Candidates: `thread.ActiveTurn` plus the turn ids in
  `thread.PendingApprovals`, loaded with one `LoadManyAsync<TurnRecord>`.

- [ ] **Step 1: Failing tests.** Pure (`RunningTurnView.For`): `a_turn_past_its_lease_is_not_running_even_before_the_watchdog_closes_it`
  (Started, `LastActivityAt` = now − (lease + 1 s); control: now − (lease − 1 s) is running); `a_long_call_inside_its_own_time_keeps_its_turn_running`
  (`CallsEndBy` later than the activity lease); `a_listening_turn_is_not_running_before_its_first_call` (Optional, no call ids; control:
  one call id); `a_finished_turn_is_not_running` (theory over Completed, Failed, Passed, Skipped, Queued).
  Host: `a_turn_held_at_a_tool_shows_its_agent_tool_step_and_start` (`held_tool`, `f.Tools.Held`; a member reads one entry, tool
  `held_tool`, step 1, `StartedAt` equal to the record's; after release and `turnCompleted` the list is empty);
  `a_parked_turn_is_listed` (`danger_tool` card, `Tool` null); `the_line_carries_no_arguments_and_outsiders_get_404` (a call whose
  arguments hold a marker: the body lacks the marker and its JSON properties are exactly the six; a person outside the room → 404, and
  `GateLoaderTests` shows no read before the gate).
- [ ] **Step 2: Run** → FAIL: route not found.
- [ ] **Step 3: Implement.** **Step 4: Run** the class, then the Web suite → PASS. Mutations: drop the lease check → the past-lease
  test red; read only `ActiveTurn` → the parked test red; drop the Optional rule → the listening test red; add `ArgumentsJson` to the
  view → the no-arguments test red; gate on org membership instead of room → the 404 row red.
- [ ] **Step 5:** `codegen write` → exit 0. **Commit** `feat(chat): a chat's running turns can be read back`

### Task 2 [Claude]: Live events carry the start and the step; a listening turn's words show (waits for the skills merge)

**Files:** `ITurnNotifier.cs` (interface and `NullTurnNotifier`), `HubTurnNotifier.cs`, `RunTurnHandler.cs`, `DecideNextHandler.cs`,
`ApprovalHandlers.cs`. Test: `HubTests.cs`, `EngagedWorkTests.cs`.

**Interfaces:**
- `TurnStarted(TurnContext ctx, bool listening = false, DateTimeOffset? startedAt = null)`; payload gains `startedAt` when given.
  Callers pass the claim's `now` (`RunTurnHandler`, captured from the claim lambda), `record.StartedAt` (`DecideNextHandler`, passed into
  `DecideWithCallsAsync`; `ApprovalHandlers.cs:547`).
- `ToolStarted(TurnContext ctx, string callId, string tool, int step = 0)`; payload gains `step` (the decision's `cmd.Step`).
- In `DecideWithCallsAsync`, after the commit, when `optional && started.Count > 0 && !stopped` and the step's `unposted` text is not
  blank: `TurnStarted(listening)`, then `notifier.Delta(ctx, unposted)`, then the `ToolStarted`s. Not posted, not in the next prompt
  (G7 stays); the comments at `DecideNextHandler.cs:122` and on `AskOptionalAsync` say "shown live to the audience, never posted".

- [ ] **Step 1: Failing tests.** `a_listening_turns_words_beside_its_calls_show_live` (G7's script: `send_message "On it"` + `write_tool`;
  a member's hub order is `turnStarted` < `turnDelta "On it"` < `toolStarted`; G7's never-posted and never-read-back asserts kept);
  `a_listening_turns_words_go_to_its_audience_only` (`f.Model.HoldCall` on the listening step; a person added to the room meanwhile, as
  `HubTests.someone_added_mid_turn_gets_none_of_that_turns_stream`, gets `toolStarted` but no `turnDelta`, fenced; control: the member
  who was there gets it); `a_sent_away_listening_turn_shows_no_words` (send away while held → no `turnDelta`, fenced);
  `turn_started_carries_the_turns_start_and_tool_started_its_step` (a listening turn whose first call is held while `f.Clock` advances
  5 min: `turnStarted.startedAt` equals `TurnRecord.StartedAt`; `toolStarted.step` is 1, then 2).
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement.** **Step 4: Run** `*Hub*`, `*EngagedWork*`, `*OptionalTurn*`, then the Web suite → PASS.
  Mutations: skip the delta → the show-live test red; send the words before `TurnStarted` → its order assert red; send them to the
  room through `SendAsync` instead of `Delta` → the audience test red; send them before the `stopped` check → the send-away test red;
  send them on a pass too → `OptionalTurnTests.engaged_agent_passes_by_default_and_posts_nothing` red; pass the decision's `now` as
  `startedAt` → the start-equality assert red.
- [ ] **Step 5: Commit** `feat(turns): a listening turn's words beside its calls show live; live events carry start and step`

### Task 3 [Sonnet]: The status line, rebuilt after a reload or reconnect

**Files:** `web/src/features/chat/{store.ts,types.ts,api.ts,components/TypingBubble.vue,components/Conversation.vue}`, create
`web/src/features/chat/lib/elapsed.ts`. Test: `web/tests/{chatStore,ChatReconnect,TypingBubble}.spec.ts`, `elapsed.spec.ts`.

**Interfaces:**
- `api.ts`: `listRunningTurns(threadId): Promise<RunningTurn[]>`; `types.ts`: `RunningTurn` (Task 1's six fields, camelCase);
  `TurnStartedEvent.startedAt?: string`, `ToolStartedEvent.step?: number`.
- `Typing` gains `startedAt: number` (event's `startedAt`, else receipt time) and `step?: number` (set by `toolStarted`).
- `openThread` (both paths), after approvals: `const askedAt = Date.now()`, then `listRunningTurns(threadId).catch(() => null)`; on an
  answer for the still-open thread, **reconcile**: each listed turn not in `endedTurns` updates its bubble (start, step, listening, the
  server's tool when no live one) or adds one; a bubble not listed goes unless it arrived after `askedAt`. `endedTurns` is a `Set`
  filled by `onTurnCompleted`, `onTurnFailed` and `onMessagePosted` (with a `turnId`), cleared where `startedCalls` is.
- `elapsedLabel(ms: number): string`: `< 60 000` (and negative) → `under a minute`; `< 1 h` → `{m} min`; else `{h} h {m} min`.
- `TypingBubble` takes `startedAt` and `step`; the now-line reads `Using terminal… · step 3 · 4 min` (or `{agent} is thinking ●●● · …`,
  or the waiting line `· 4 min`); step only when > 1; the elapsed text is `aria-hidden` and ticks every 15 s (`useNow`, `@vueuse/core`);
  `VISIBLE = 1` (R4).

- [ ] **Step 1: Failing tests.** `a_reload_mid_turn_shows_the_running_turn` (the list returns one turn → a typing item with its agent,
  tool, step and start); `a_reconnect_drops_a_bubble_whose_turn_ended_while_away` (the ghost: a bubble, reconnect, the list is empty → no
  typing item); `a_turn_that_started_while_the_list_was_on_its_way_is_kept`; `a_turn_that_ended_while_the_list_was_on_its_way_does_not_come_back`;
  `a_failure_after_a_reload_is_shown` (reconcile, then `turnFailed` → a failed item); `a_listening_bubble_rebuilt_after_a_reload_offers_send_away`;
  `TypingBubble`: `the_now_line_shows_step_and_elapsed`, `step_one_is_not_shown`, `only_the_latest_narration_line_shows_until_expanded`
  (replaces `keeps_the_last_four_lines_and_folds_the_rest`), `the_elapsed_time_is_not_announced`; `elapsed.spec.ts`: the boundaries above.
- [ ] **Step 2: Run** `pnpm test` → FAIL. **Step 3: Implement.** **Step 4:** `pnpm test && pnpm typecheck` → exit 0. Mutations: skip the
  list read → the reload test red; keep every live bubble on reconcile → the ghost test red; drop the `askedAt` guard → the started-while
  test red; drop `endedTurns` → the ended-while test red; drop the clamp → the negative row red; `VISIBLE = 4` → the latest-line test red.
- [ ] **Step 5: Commit** `feat(web): a running turn shows its step and time, and comes back after a reload`

### Task 4 [Sonnet]: The prompt: progress at milestones, and a roster in shared rooms (waits for the skills merge)

**Files:** `PlatformPrompt.cs` (Tools block), `PromptBuilder.cs` (`Tail`, the tail lines of `Build`), `AgentPlatformPrompt.cs:19-20`,
the spec's §4.2 and §4.6. Test: `PlatformPromptTests.cs`, `PromptBuilderTests.cs`, `AgentPlatformPromptTests.cs`; fix the pins below.

**Interfaces:**
- Tools block, a new line after the first paragraph, exactly:
  `On a job of several steps, say in one line what you are about to do before you start, and after each milestone give a one-line update: what is done and what is next. What you write beside a tool call is shown while you work and then goes; only your final answer stays, so put everything that matters in it.`
- `Tail(ctx, names, timeZones, now, string? selfName = null, IReadOnlyList<RoomMate>? mates = null)`; `Build` passes
  `agent.DisplayName` and `others?.Mates`. When `ctx.Audience.Count > 1` or there is a mate, the second line becomes
  `You are talking with {speaker}. People in this room: {speaker} (speaking now), {others as today}. Agents in this room: you ({self}), {mates}.`
  People: the speaker first, then `Listed` entries ordered as today. Agents: mates by id, each `MateName`, the first 12 then `and {n} more`;
  `{self}` is the agent's name through `OneLine` and the name cap. One person and no mate (a private chat) keeps
  `Also here: nobody else.` byte for byte. Headings unchanged (`## This turn`, `## Other agents here`).
- Admin example (`ThisTurnExample`): `## This turn\nYou are talking with {speaker}. People in this room: {speaker} (speaking now), {others}. Agents in this room: you ({your name}), {other agents}.\nIt is {date and time} in {zone}, {speaker}'s time zone.`

- [ ] **Step 1: Failing tests.** `PlatformPromptTests`: `ToolsText` gets the line (exact); `the_progress_rule_comes_only_with_tools`
  (core alone lacks `one-line update`). `PromptBuilderTests`: `a_shared_room_names_every_person_and_every_agent` (people Jeff and a
  person named Claude, agent Scout with mate Bill: the exact line above, with `America/New_York` on Claude);
  `a_person_named_like_an_agent_is_listed_under_people` (a person and a mate both named Bill: each list holds Bill);
  `one_person_with_other_agents_reads_people_then_agents` (`People in this room: Jeff (speaking now). Agents in this room: you (Scout), Bill.`);
  `the_roster_is_the_same_whatever_order_people_and_agents_come_in`; `a_private_chat_tail_is_unchanged` (one person, no mates: today's
  string, as a constant); `an_agent_name_cannot_break_the_roster_line` (self name `Scout\n## Listening` → no extra heading).
  `AgentPlatformPromptTests`: the new example, exact.
- [ ] **Step 2: Run** Core, then `*AgentPlatformPrompt*` → FAIL.
- [ ] **Step 3: Implement**, and update the pins whose room shape now has a roster: `PromptBuilderTests.cs:157-171` (three people),
  `:177-178` `ThisTurn` (used with mates), `:1095`, `:1134` (two people), `AgentPlatformPromptTests.cs:27`; and
  `ModelLeakTests.cs:58` only if the family room has a second agent (one person left; check, don't guess). Unchanged and kept as
  controls: `PromptBuilderTests.cs:891` (`Today`, one person, no mate), the prefix checks (`SpeakerTests`, `TurnTests`,
  `CompactionTests`) and the heading check (`PromptBuilderTests.cs:994`).
- [ ] **Step 4: Run** Core; `*Prompt*`, `*Speaker*`, `*ModelLeak*`, `*RoomMates*`, then the Web suite → PASS. Mutations: drop the
  new line → `ToolsText` red; put it in the core → the tools-only test red; leave `you` out of the agents → the every-agent test red;
  leave the speaker out of the people → the same red; merge names seen in both lists → the named-like test red; skip the mate sort →
  the order test red; add the roster for one person and no mate → the private-chat test red; skip `OneLine` on the self name → the
  break test red.
- [ ] **Step 5: Commit** `feat(prompt): say what you will do and report milestones; shared rooms name everyone`

---

## Live check (Jeff, after both PRs are deployed)

1. Room "Bill/Scout", untagged: "Go ahead and tidy the notes folder, step by step." **See:** nothing while they decide; then
   `Scout` with "On it…"-style words, `Using terminal… · step 2 · under a minute`, a one-line update at each milestone.
2. Reload mid-turn, and lock the phone for a minute and unlock it. **See:** the same line, with the true elapsed time.
3. After the reply: no bubble left beside it. A turn that times out shows its failure, also after a reload.
4. "@scout who is in this room?" **See:** Jeff and Claude as people; Scout and Bill as agents.

## Not in this plan (notes)

- Per-agent "how long may it work on its own" time budget.
- Chunked or continued long runs (a turn that carries on in a new turn).
- A cost ceiling per turn or per job.
- Steps-per-turn changes: `MaxSteps` stays 12.
- Restoring narration after a reload (the line comes back; the words said so far do not).
- Presence (who has the room open now); the roster is members when the turn started (`room-awareness.md` §6).

## What can we delete?

- The shared-room `Also here:` sentence (replaced by the roster; private chats keep theirs).
- The client keeping a bubble across a reconnect (`store.ts:517`, now reconciled), and so the ghost.
- G7's "never shown" for a listening turn's words beside its calls (still never posted, never read back).
- The engaged-agents plan's residual ("the bubble ... for someone who loads the page later") and the handoff's separate
  running-turns queue item: this plan is that fix.
- Considered and **not** added: a heartbeat event, a stored "current activity" field, a status-line component, server time in payloads.

## Questions for the owner

1. R1: a person added to a shared room mid-turn sees the line (agent, tool name, step, time) but none of the words, as the hub
   already sends them tool names. Fine, or should the line be the turn's audience only?
2. R2: an engaged agent shows nothing while it decides whether to speak, and appears with its first tool call. Keep, or show a quiet
   "Scout is reading…" for each engaged agent on every message?
3. Milestone updates live in the bubble and go when the turn ends; only the final reply stays. Enough, or should each update be
   posted as a short message (a larger change: posting mid-turn)?
