# Group Addressing Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Agents in group rooms speak only when named or while engaged in a thread, stay silent by default, and stop listening when sent away, idle or drifted past — replacing the room "default responder".

**Architecture:** A pure `Addressing.Decide` function turns (message, room, thread engagement) into engage/disengage events and planned turns. The post endpoint locks the thread stream, appends those events, and cascades one `RunTurn` per planned turn (Optional ones delayed by the debounce). `RunTurnHandler` gains an Optional mode: a non-streamed call offering one `send_message` tool, where doing nothing is a recorded pass. Engagement is part of the thread snapshot, shown in the web app as "Carlos is listening" chips with "Send away".

**Tech Stack:** .NET 10, WolverineFx 6.64 + Marten 9.59 (event-sourced thread stream, inline snapshot), Microsoft.Extensions.AI 10.11 (tools via `AIFunctionFactory`, `FunctionCallContent`), SignalR, Vue 3 + Pinia + shadcn-vue, xunit.v3 on MTP, Vitest, Playwright.

**Spec:** `docs/superpowers/specs/2026-11-10-group-addressing-design.md` (amends `docs/superpowers/specs/2026-11-09-porchlight-design.md` §10).

## Global Constraints

- Defaults: idle 60 minutes, drift 15 people-messages, debounce 3 seconds; config keys `Porchlight:Engagement:IdleMinutes`, `:DriftMessages`, `:DebounceSeconds`.
- Agent messages never trigger a turn. Private rooms: the room's single agent always answers, mode Required.
- Optional turns show no typing bubble; their failures reach admins only. Silence = no `send_message` call; plain text without the call is a pass.
- Ending engagement posts nothing into the thread.
- The visibility rule is untouched: prompts are still built only from messages visible to the whole audience.
- "Jules" appears only in seed/test data, never in product code. API keys come from config only.
- A test that cannot fail on the bug it is named for is a finding. Every new rule's test must fail if its rule is removed.
- Test commands: `dotnet test --solution Porchlight.slnx` (filters: `--filter-method "*name"`), `cd web && pnpm test`, `cd web && pnpm build`, `cd web && pnpm e2e`.

## Review Focus

1. **`@` inside an email or URL** (`jeff@carlos.com`, `https://x.io/@carlos`) must not address the agent — Task 1 test `at_mention_inside_a_word_or_address_does_not_count`.
2. **An agent's display name equal to a person's name in the room** (agent "Carlos", person "Carlos") — a bare name is ambiguous, so only `@carlos` addresses the agent — Task 1 test `bare_name_shared_with_a_person_does_not_address_the_agent`.
3. **Dismissed or expired while an Optional turn is queued** — the turn must be skipped at run time, not answer anyway — Task 3 test `optional_turn_skipped_when_no_longer_engaged`.
4. **Agent removed from the room while engaged** — no further turns, even if named — Task 2 test `agent_not_in_room_is_never_addressed`.
5. **Punctuation and case around a name** (`CARLOS!`, `carlos,`, `Carlos's`, `Carloss`) — Task 1 test `display_name_matches_whole_words_only`.

---

### Task 1: Addressing rules and engagement state

**Files:**
- Create: `src/Porchlight.Agent/Addressing/Addressing.cs`, `src/Porchlight.Agent/Addressing/EngagementSettings.cs`
- Modify: `src/Porchlight.Core/Rooms/ThreadEvents.cs`, `src/Porchlight.Core/Rooms/ConversationThread.cs`
- Test: `tests/Porchlight.Core.Tests/AddressingTests.cs`, `tests/Porchlight.Core.Tests/ConversationThreadTests.cs`

**Interfaces:**
- Produces (Core, `Porchlight.Rooms`):
  - `enum TurnMode { Required, Optional }`
  - `enum DisengageReason { Dismissed, Idle, Drift }`
  - `record AgentEngaged(string Agent, Guid By, Guid TriggerMessageId, DateTimeOffset At)`
  - `record AgentDisengaged(string Agent, DisengageReason Reason, Guid? By, DateTimeOffset At)`
  - `record TurnQueued(Guid TurnId, string Agent, Guid TriggerMessageId, TurnMode Mode)`
  - `record TurnPassed(Guid TurnId)`
  - `record TurnSkipped(Guid TurnId, string Agent, Guid TriggerMessageId, string Reason)` — reasons `"superseded"`, `"not-engaged"`
  - `TurnStarted` gains a trailing `TurnMode Mode = TurnMode.Required` (old events load as Required).
  - `class Engagement { DateTimeOffset EngagedAt; DateTimeOffset LastActivity; int PeopleMessagesSince; }`
  - `ConversationThread.Engaged : Dictionary<string, Engagement>` and `ConversationThread.LastQueued : Dictionary<string, Guid>` (agent → latest queued trigger message).
- Produces (Agent, `Porchlight.Addressing`):
  - `sealed class EngagementSettings { TimeSpan Idle = 60 min; int DriftMessages = 15; TimeSpan Debounce = 3 s; }` (mutable singleton, like `TurnSettings`)
  - `record RoomAgent(string Id, string DisplayName)`
  - `record PlannedTurn(string Agent, TurnMode Mode, bool NamedPlainly)`
  - `record Ending(string Agent, DisengageReason Reason, DateTimeOffset At)`
  - `record AddressingDecision(IReadOnlyList<Ending> Ended, IReadOnlyList<string> Engage, IReadOnlyList<PlannedTurn> Turns)`
  - `static AddressingDecision Addressing.Decide(string text, RoomKind kind, IReadOnlyList<RoomAgent> agents, IReadOnlyCollection<string> otherPeopleNames, IReadOnlyDictionary<string, Engagement> engaged, DateTimeOffset now, EngagementSettings settings)` — `otherPeopleNames` = display names of the room's people except the speaker.

Snapshot rules (`ConversationThread.Apply`): `AgentEngaged` sets/replaces `Engaged[agent]` with `EngagedAt = LastActivity = At`, count 0. `AgentDisengaged` removes it. A person's `MessagePosted` increments `PeopleMessagesSince` on every engagement; an agent's `MessagePosted` by an engaged agent sets its `LastActivity = At` and count 0. `TurnQueued` sets `LastQueued[agent] = trigger`. `TurnPassed` clears `ActiveTurn` like `TurnCompleted`.

Decide rules, in order:
1. Private room → `Turns = [(agents[0], Required, false)]`, nothing else.
2. For each engagement: idle if `now - LastActivity >= Idle` → `Ending(Idle, At = LastActivity + Idle)`; otherwise drift if `PeopleMessagesSince >= DriftMessages` and the message doesn't name that agent → `Ending(Drift, now)`. Engagements for agents not in `agents` are ignored.
3. Naming: `@id` counts when the `@` is at the start or after a non-word, non-`@` character and the id is followed by a non-word character or the end (`[A-Za-z0-9_-]` is word). Display name counts as a whole word, case-insensitive, possessive allowed — unless the same name (case-insensitive) is in `otherPeopleNames`, in which case only `@id` counts. A display name is "another person named" when any `otherPeopleNames` entry appears as a whole word.
4. `@`-named → Required, engage. Bare-named → Optional with `NamedPlainly = true`, engage. Still engaged (after step 2), not named, and the message names no other person or agent → Optional, `NamedPlainly = false`.
5. Order: Required turns first, then Optional, each by first appearance in the text (unnamed engaged agents last, by agent id).

- [ ] **Step 1: Write the failing tests** — `AddressingTests`:
  - `private_room_always_answers`: kind Private, text "hi" → one Required turn for the room agent, no engage.
  - `group_message_naming_nobody_is_silent`: "anyone seen my keys?", no engagements → no turns, no engage.
  - `at_mention_requires_an_answer_and_engages`: "what time is pickup @carlos" → `[(carlos, Required, false)]`, `Engage = [carlos]`.
  - `bare_name_is_optional_and_engages`: "Carlos said it's at 3" → `[(carlos, Optional, true)]`, engage.
  - `display_name_matches_whole_words_only`: "CARLOS!", "ok carlos,", "Carlos's idea" each → turn for carlos; "Carloss" → none.
  - `at_mention_inside_a_word_or_address_does_not_count`: "mail jeff@carlos.com", "see x.io/@carlos" → no turns.
  - `bare_name_shared_with_a_person_does_not_address_the_agent`: otherPeopleNames ["Carlos"], "Carlos is late" → no turns; "@carlos is Carlos late?" → Required.
  - `engaged_agent_gets_optional_turn_for_unnamed_message`: engaged carlos (fresh), "how about 4?" → `[(carlos, Optional, false)]`, no engage.
  - `engaged_agent_stays_out_when_someone_else_is_named`: engaged carlos, otherPeopleNames ["Amanda"], "Amanda, can you?" → no turns, no ending.
  - `idle_engagement_ends_dated_at_expiry`: LastActivity = now − 61 min → `Ending(carlos, Idle, LastActivity + 60 min)`, no turn for "how about 4?"; with "carlos, 4?" → ending **and** a new engage + Optional turn.
  - `drift_ends_engagement_after_fifteen_unnamed_messages`: count 15 → `Ending(Drift, now)`, no turn; count 14 → Optional turn.
  - `two_agents_named_required_first`: agents carlos, sage; "Carlos, ask @sage" → `[(sage, Required), (carlos, Optional, true)]`.
  - `agent_not_in_room_is_never_addressed` (pure half): "@carlos" with agents [sage] → no turns.
  - `ConversationThreadTests.engagement_counts_people_and_resets_on_agent_post`: apply AgentEngaged, 2 person posts → count 2; agent post by carlos → count 0, LastActivity = post time; AgentDisengaged → removed.

- [ ] **Step 2: Run to verify they fail**
  Run: `dotnet test --solution Porchlight.slnx --filter-class "*AddressingTests" --filter-class "*ConversationThreadTests"`
  Expected: build errors for the missing types, then (after empty stubs) assertion failures.

- [ ] **Step 3: Implement** the events, snapshot applies and `Addressing.Decide` as specified above. Regexes compiled once; matching on the raw text.

- [ ] **Step 4: Run to verify they pass** — same command. Expected: all pass; full Core suite green.

- [ ] **Step 5: Commit** — `feat(rooms): addressing rules and thread engagement state`

### Task 2: Posting decides who answers; the default responder goes

**Files:**
- Modify: `src/Porchlight.Core/Rooms/Room.cs` (remove `DefaultAgent`), `src/Porchlight.Agent/Turns/RunTurn.cs`, `src/Porchlight.Agent/Turns/TurnIds.cs`, `src/Porchlight.Agent/Turns/TurnContextBuilder.cs`, `src/Porchlight.Agent/Turns/RunTurnHandler.cs` (agent from the command), `src/Porchlight.Web/Chat/ThreadEndpoints.cs` (PostMessageEndpoint), `src/Porchlight.Web/Chat/RoomEndpoints.cs`, `src/Porchlight.Web/Admin/RoomAdminEndpoints.cs`, `src/Porchlight.Web/Admin/AdminListEndpoints.cs`, `src/Porchlight.Web/Program.cs` (register `EngagementSettings` bound from config)
- Modify tests: `tests/Porchlight.Web.Tests/RoomTestData.cs` (`FamilyAsync(string provider = "echo")`, `CreateGroupRoomAsync` without default agent), every test that used `groupDefaultAgent: "jules"` now posts with `@jules`; `tests/Porchlight.Core.Tests/PromptBuilderTests.cs`; `PorchlightFixture.ResetAsync` resets `EngagementSettings` and sets `Debounce = TimeSpan.Zero`.
- Test: `tests/Porchlight.Web.Tests/Api/AddressingApiTests.cs`

**Interfaces:**
- Consumes: Task 1's `Addressing.Decide`, events, `EngagementSettings`.
- Produces:
  - `record RunTurn(Guid ThreadId, Guid TriggerMessageId, string Agent, TurnMode Mode = TurnMode.Required, bool NamedPlainly = false)`
  - `TurnIds.ForTrigger(Guid triggerMessageId, string agent) : TurnId` (hash input `porchlight:turn:{trigger:N}:{agent}`)
  - `TurnContextBuilder.Build(MessageRecord trigger, Room room, CircleSnapshot c, AgentId agent)` — throws if the agent isn't in `room.Agents`.
  - `RoomView(Guid Id, RoomKind Kind, string Name, List<string> Agents, List<Guid> People)`; `CreateGroupRoom(string Name, List<Guid>? People, List<string>? Agents)`.
  - Cascaded message `EngagementChanged(Guid ThreadId)` (handled in Task 4; here only emitted when `Ended` or `Engage` is non-empty).

PostMessageEndpoint: `FetchForExclusiveWriting<ConversationThread>(threadId)` replaces `AppendExclusive`; append `MessagePosted`, then `AgentDisengaged` per ending (By null), `AgentEngaged` per engage, and per planned turn `TurnQueued(TurnIds.ForTrigger(msg, agent), …)`; cascade `RunTurn` per planned turn — Optional ones `DelayedFor(settings.Debounce)` when the debounce is non-zero. Names come from the circle's people and agents (`AuthorNames` already loads both).

- [ ] **Step 1: Write the failing tests** — `AddressingApiTests` (group room G with Jeff, Amanda, agent jules on the fake provider):
  - `unnamed_group_message_runs_no_turn`: post "dinner at 6?" → no `TurnStarted`, no `TurnQueued`.
  - `at_mention_runs_a_required_turn_and_engages`: post "@jules hi" → `AgentEngaged(jules)`, `TurnStarted(Mode Required)`, one agent reply.
  - `private_room_still_answers_everything`: Jeff's private room, "hi" → one reply.
  - `two_agents_named_get_two_turns_with_distinct_ids`: add agent sage (fake) to G; "@jules and @sage" → two `TurnStarted`, distinct ids, jules first.
  - `agent_not_in_room_is_never_addressed`: remove jules from G's agents; "@jules hi" → no turn.
  - `idle_engagement_is_closed_when_the_next_message_arrives`: seed `AgentEngaged` 61 min ago; post "ok" → `AgentDisengaged(Idle)` dated engagedAt + 60 min; no turn.
  - `agent_messages_never_trigger_a_turn`: after an `@jules` reply, the reply itself produced exactly one turn total.
- [ ] **Step 2: Run** `dotnet test --solution Porchlight.slnx --filter-class "*AddressingApiTests"` — Expected: fail (compile, then assertions).
- [ ] **Step 3: Implement** the interfaces above; delete `DefaultAgent` everywhere; migrate the existing tests to `@jules` (their assertions on prompt text adjust for the `@jules ` prefix, nothing else).
- [ ] **Step 4: Run** the full .NET suite — Expected: all green, including Leak/ and Speaker/.
- [ ] **Step 5: Commit** — `feat(chat): agents answer when named; remove the default responder`

### Task 3: Optional turns — silence by default

**Files:**
- Modify: `src/Porchlight.Agent/Turns/RunTurnHandler.cs`, `src/Porchlight.Agent/Turns/PromptBuilder.cs`, `src/Porchlight.Agent/Turns/ITurnNotifier.cs`, `src/Porchlight.Web/Chat/HubTurnNotifier.cs`, `tests/Porchlight.Web.Tests/FakeChatClient.cs`
- Test: `tests/Porchlight.Web.Tests/Api/OptionalTurnTests.cs`, `tests/Porchlight.Core.Tests/PromptBuilderTests.cs`

**Interfaces:**
- Consumes: Task 2's `RunTurn` (Mode, NamedPlainly), Task 1's events and snapshot.
- Produces:
  - `PromptBuilder.Build(..., TurnMode mode = TurnMode.Required, bool namedPlainly = false)` — Optional appends one trailing `ChatRole.System` message (the system head stays byte-stable): it says the agent is listening in a group conversation, was not asked directly (or, when `namedPlainly`, was named and may be talked about rather than to), may reply only by calling `send_message`, and should do nothing unless asked something or clearly needed. The text starts with the fixed line `## Listening, not asked` (tests assert on it).
  - `ITurnNotifier.TurnFailed(TurnContext ctx, string userMessage, string detail, bool everyone)` — `everyone = false` sends to admins only.
  - `FakeChatClient.SendMessage : Func<int, string?>?` — when set and the call offers tools, the n-th call returns a `FunctionCallContent("send_message", {text})` (null → plain text "thinking out loud", no call); `FakeChatClient.OfferedTools : IReadOnlyList<IList<AITool>>`.

Handler, Optional mode: before `TurnStarted`, load the snapshot; skip with `TurnSkipped("not-engaged")` if `Engaged` lacks the agent (unless `NamedPlainly`, which engaged it in the same append), and with `TurnSkipped("superseded")` if `LastQueued[agent] != TriggerMessageId`. Then `TurnStarted(Mode Optional)` without notifying; call `GetResponseAsync` (not streaming) with `ChatOptions { Tools = [send_message], ToolMode = Auto }`, never invoking the function; a `send_message` call with non-blank `text` posts the reply (`MessagePosted` + `TurnCompleted`, notify `MessagePosted` only); anything else → `TurnPassed`. Errors/timeouts/interrupts → `TurnFailed`, notified with `everyone: false`. Required mode is unchanged and notifies with `everyone: true`. Idempotency treats `TurnPassed` as finished.

- [ ] **Step 1: Write the failing tests** — `OptionalTurnTests` (G engaged with jules via a prior `@jules` turn; debounce zero unless stated):
  - `engaged_agent_passes_by_default_and_posts_nothing`: post "how about 4?", fake `SendMessage = _ => null` → `TurnPassed`, no new agent message, and the hub client saw no `turnStarted` / `turnDelta` for that turn.
  - `engaged_agent_speaks_only_through_send_message`: `SendMessage = _ => "4 works"` → agent message "4 works"; the call offered exactly one tool named `send_message`.
  - `plain_text_without_the_tool_is_a_pass`: fake returns plain text with no call → `TurnPassed`, no message.
  - `optional_failure_reaches_admins_only`: fake throws → Jeff (admin) gets `turnFailed` with detail; Amanda gets no `turnFailed`.
  - `optional_turn_skipped_when_no_longer_engaged`: debounce 1 s; post "how about 4?", then append `AgentDisengaged(Dismissed)` before it runs → `TurnSkipped("not-engaged")`, model never called.
  - `burst_of_messages_is_one_turn`: debounce 1 s; Jeff posts "how about" then "4?" → first `TurnSkipped("superseded")`, one model call whose history contains both.
  - `PromptBuilderTests.optional_turn_adds_a_trailing_note_and_keeps_the_head`: same ctx, Required vs Optional → identical first message; Optional's last message is System and starts with `## Listening, not asked`; Required has no such message.
- [ ] **Step 2: Run** `dotnet test --solution Porchlight.slnx --filter-class "*OptionalTurnTests" --filter-method "*optional_turn_adds_a_trailing_note*"` — Expected: fail.
- [ ] **Step 3: Implement** as specified.
- [ ] **Step 4: Run** the full .NET suite — Expected: green.
- [ ] **Step 5: Commit** — `feat(turns): optional turns speak only through send_message`

### Task 4: Listening state over the API — list, send away, live updates

**Files:**
- Modify: `src/Porchlight.Web/Chat/ThreadEndpoints.cs` (ThreadView, new dismiss endpoint), `src/Porchlight.Web/Chat/LiveMessages.cs` (EngagementChanged handler), `src/Porchlight.Agent/Turns/RunTurnHandler.cs` (cascade `EngagementChanged` after an agent post, since it moves `expiresAt`)
- Test: `tests/Porchlight.Web.Tests/Api/ListeningTests.cs`

**Interfaces:**
- Consumes: Task 1 snapshot, Task 2 `EngagementChanged(Guid ThreadId)`.
- Produces:
  - `ThreadView(Guid Id, string Title, DateTimeOffset StartedAt, IReadOnlyList<Listening> Listening)`, `record Listening(string Agent, DateTimeOffset ExpiresAt)` — `ExpiresAt = LastActivity + Idle`; entries already past it are omitted.
  - `POST /api/threads/{threadId}/agents/{agentId}/send-away` → 204 (also when not engaged — idempotent); 404 for non-members. Appends `AgentDisengaged(Dismissed, By = caller)` when engaged and cascades `EngagementChanged`.
  - Hub event `listeningChanged { threadId, listening: [{ agent, expiresAt }] }` to joined connections of current room members (same per-connection membership check as `HubTurnNotifier.SendAsync`).
- [ ] **Step 1: Write the failing tests**: `listening_agents_are_listed_with_expiry`; `send_away_ends_engagement_and_is_recorded` (event has By = Amanda); `non_member_cannot_send_away` (404, engagement intact); `listening_change_is_pushed_to_room_members` (hub client receives `listeningChanged` after `@jules` and after send-away).
- [ ] **Step 2: Run** `dotnet test --solution Porchlight.slnx --filter-class "*ListeningTests"` — Expected: fail.
- [ ] **Step 3: Implement** as specified.
- [ ] **Step 4: Run** the full .NET suite — Expected: green.
- [ ] **Step 5: Commit** — `feat(chat): listening state, send away, live updates`

### Task 5: Web app — chips, @ menu, hint; "Who answers" removed

**Files:**
- Create: `web/src/features/chat/components/ListeningChips.vue`, `web/src/features/chat/components/MentionMenu.vue`
- Modify: `web/src/features/chat/types.ts`, `web/src/features/chat/api.ts`, `web/src/features/chat/store.ts`, `web/src/features/chat/components/Composer.vue`, `web/src/features/chat/components/Conversation.vue`, `web/src/features/chat/pages/ChatPage.vue`, `web/src/features/admin/api.ts`, `web/src/features/admin/pages/RoomsAdminPage.vue`, `web/e2e/porchlight.spec.ts`
- Test: `web/tests/listening.spec.ts`, `web/tests/mentionMenu.spec.ts`

**Interfaces:**
- Consumes: Task 4's `ThreadView.listening`, `listeningChanged`, send-away endpoint.
- Produces: store `listening` (current thread, expired entries filtered by a 30 s clock tick), `onListeningChanged(e)`, `sendAway(agentId)`; `Composer` emits the same `send` and inserts `@id ` from the menu.

UI copy (exact): chip "{Name} is listening" with a button labelled "Send away"; hint in a group thread with nobody listening: "Mention {Name} to ask." (agents joined with " or "); toast after send-away: "{Name} stopped listening."

- [ ] **Step 1: Write the failing tests**:
  - `listening.spec.ts` `listening_chip_hides_after_expiry`: store gets `listeningChanged` with expiresAt = now + 1 min → listed; advance fake timers 2 min → empty.
  - `listening.spec.ts` `send_away_calls_the_api_and_clears_the_chip`: stub `POST /api/threads/t1/agents/carlos/send-away` 204 → chip gone, call made.
  - `mentionMenu.spec.ts` `typing_at_offers_room_agents_and_inserts_the_id`: Composer with agents [carlos] — type "hey @ca" → menu shows "Carlos"; Enter → textarea value "hey @carlos ".
- [ ] **Step 2: Run** `cd web && pnpm test` — Expected: the new tests fail.
- [ ] **Step 3: Implement**; remove "Who answers" and `defaultAgent` from the admin page and API; update the e2e flow to create the room without it and post `@jules …` in the shared room.
- [ ] **Step 4: Run** `cd web && pnpm test && pnpm build && pnpm e2e` — Expected: all pass.
- [ ] **Step 5: Commit** — `feat(web): listening chips, @ mentions, no more "Who answers"`

### Task 6: Spec amendment and docs

**Files:** Modify `docs/superpowers/specs/2026-11-09-porchlight-design.md` §10 (replace the "Claude's call on the protocol" sentence with a pointer to the addressing design), `README.md` (the three `Porchlight__Engagement__*` settings).

- [ ] **Step 1:** Edit both. **Step 2:** Run the full .NET suite and `cd web && pnpm test` — Expected: green. **Step 3: Commit** — `docs: group addressing replaces the default responder`
