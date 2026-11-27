# Turns That Loop Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A turn stops re-answering itself: the model gets its own reasoning back on the turn's next step, is told that text written beside a tool call is a progress note and not its reply, and any person in the chat can stop a running turn.

**Architecture:** Each step keeps the model's reasoning on its `TurnStepDecided` event and step record. The step's reasoning is sent back as `reasoning_content` only on later steps of the same turn, through a small client in the provider factory. Stop extends the existing stop rule (`ConversationThread.SentAway`, enforced under the chat lock in six places) into `ConversationThread.StopReason`, which is set either by a send-away or by a new `TurnStopRequested` event. A Stop button on the running-turn bubble posts it.

**Tech Stack:** .NET 10, Microsoft.Extensions.AI 10.11 + OpenAI 2.14 (`JsonPatch` on SDK models), Marten 9 events and inline projections, Wolverine HTTP, Vue 3 + Vitest.

**Spec:** None written. The decisions are the ones Jeff approved in conversation on 2026-11-26 after Scout's 32-step turn (`879cd8bd…`, steps 25–31 each rewording "podman is there"). They are restated here, so rulings made without a separate spec are provisional.

Evidence behind the decisions:
- Every one of the 32 steps had tool calls. The model wrote reply-like text on most of them and then made another call. That text was replayed to it as assistant text; its reasoning was not.
- DeepSeek's guide (api-docs.deepseek.com/guides/thinking_mode): thinking mode is on by default; with `tools`, "`reasoning_content` must be fully passed back to the API in all subsequent requests". But `FakeChatClient.OwnCallsOnly` records that on 2026-11-17 DeepSeek accepted its own calls coming back without reasoning. So whether the model loses its thinking is **likely but not proven**. Task 1 follows the docs anyway; Task 2 and Task 3 help whatever the cause.
- `TurnSettings.DefaultMaxSteps` is 60, so the step limit never caught it.

## Global Constraints

- Generic names only: nothing after a person, household or agent.
- Tests are proportionate: one or two per rule, testing what a person would. Privacy, authorization and concurrency get the real test.
- Reasoning is never shown in the UI, never sent on a turn other than its own, never summarised into compaction, and is scrubbed of held secrets like any text (`SecretScrubbingChatClient` already scrubs `TextReasoningContent`).
- The copy is fixed by this plan, word for word: the Stop button is `Stop`; while it waits it reads `Stopping…`; the refusal is `Stopped by a person, so this was not run.`; the reason is `stopped`.
- One stop rule: every place that reads `SentAway(turn)` today reads `StopReason(turn)` instead. No new place reads stop state outside the chat lock, except the pre-call check in Task 3, which re-checks under the lock before writing.

## Review Focus

1. A step whose reasoning came from a turn the current audience may not see: the reasoning is sent only on the turn's own later steps (`live`), never for an earlier turn's steps, whose arguments may be withheld already.
2. A provider that returns no reasoning (llama-swap, OpenRouter models without it): nothing is added to the request, so a strict server never sees an unknown `reasoning_content` field.
3. Stop pressed while a tool call is running: the call finishes (it can't be cancelled mid-run), no next model call is made, and the turn ends `stopped`.
4. Stop pressed on a turn waiting on a card (Scout's case): the card is withdrawn with the stopped refusal and the turn ends. It does not sit until the card expires.
5. Stop pressed twice, or on a turn that just ended: 204, nothing written.

---

### Task 1: The model gets its own reasoning back within a turn

**Files:**
- Modify: `src/Meshstead.Core/Rooms/TurnStepEvents.cs` (`TurnStepDecided`), `src/Meshstead.Core/Rooms/TurnStepRecord.cs` (record and projection)
- Modify: `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (both the streamed path and `AskOptionalAsync`)
- Modify: `src/Meshstead.Agent/Turns/PromptBuilder.cs` (`AddStep`), `src/Meshstead.Agent/Turns/Compaction.cs` (size estimate only), `src/Meshstead.Core/Rooms/MartenConversationReader.cs` (`ForAudience`)
- Create: `src/Meshstead.Agent/Providers/ReasoningReplayChatClient.cs`; wire it in `OpenAiCompatibleClientFactory.Chat`, inside the `ScrubbingChatClient`
- Test: `tests/Meshstead.Core.Tests/ReasoningReplayTests.cs` (new), one test in the existing turn tests in `tests/Meshstead.Web.Tests/Api/`

**Interfaces:**
- Produces: `TurnStepDecided(..., string? Reasoning = null)` as the last optional parameter; `TurnStepRecord.Reasoning` (`string?`); `ReasoningReplayChatClient(IChatClient inner) : DelegatingChatClient`.

- [ ] **Step 1: Write the failing wire test** in `ReasoningReplayTests`, using a capturing `HttpMessageHandler` as `ContextWindowTests.Canned` does and a factory built the same way:

```csharp
[Fact]
public async Task a_steps_reasoning_goes_back_as_reasoning_content()
{
    // history: user, then assistant [TextReasoningContent("checked the socket"), FunctionCallContent("c1","terminal",{})], then tool result c1
    await client.GetResponseAsync(history, new ChatOptions { Tools = [terminal] });
    var assistant = captured.RootElement.GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("role").GetString() == "assistant");
    assistant.GetProperty("reasoning_content").GetString().ShouldBe("checked the socket");
}

[Fact]
public async Task a_step_with_no_reasoning_sends_no_reasoning_field()
{
    // same history without the TextReasoningContent
    assistant.TryGetProperty("reasoning_content", out _).ShouldBeFalse();
}
```

- [ ] **Step 2: Run them.** `dotnet test --project tests/Meshstead.Core.Tests -- --filter-class "*ReasoningReplayTests"`. Expected: the first FAILS (no `reasoning_content`); the second passes. If the first already passes, MEAI 10.11 sends it itself: write `Ruling:` in the ledger, skip Step 3, and keep the test.

- [ ] **Step 3: Implement `ReasoningReplayChatClient`.** (Codex checked against the pinned packages: MEAI 10.11 passes an input `OpenAI.Chat.ChatMessage` RawRepresentation through as-is, and OpenAI 2.14 serializes the patch beside `tool_calls`. Suppress `SCME0001` locally at the `Patch` call; warnings are errors.) For each assistant `ChatMessage` that holds a `TextReasoningContent`, replace it with one whose `RawRepresentation` is an `OpenAI.Chat.AssistantChatMessage`. Build that from the message's text parts and function calls (`ChatToolCall.CreateFunctionToolCall(id, name, BinaryData.FromString(argsJson))`), then call `raw.Patch.Set("$.reasoning_content"u8, text)`. Leave every other message untouched. It sits innermost, so it reads contents that the outer `SecretScrubbingChatClient` has already scrubbed. Streaming goes through the same rewrite.

- [ ] **Step 4: Run** the same command. Expected: both PASS.

- [ ] **Step 5: Write the failing turn test.** In the turn tests, script `FakeChatClient` so step 1 returns `TextReasoningContent("plan: check podman")` plus one `terminal` call and step 2 returns a plain answer.

```csharp
[Fact]
public async Task a_turns_own_reasoning_comes_back_on_its_next_step_and_never_on_a_later_turn()
{
    // turn A: two steps as scripted; then turn B in the same chat, one plain answer
    stepRecord.Reasoning.ShouldBe("plan: check podman");
    fake.Calls[1].Single(m => m.Role == ChatRole.Assistant && m.Contents.OfType<FunctionCallContent>().Any())
        .Contents.OfType<TextReasoningContent>().Single().Text.ShouldBe("plan: check podman");
    fake.Calls[2].SelectMany(m => m.Contents).OfType<TextReasoningContent>().ShouldBeEmpty(); // turn B
}
```

`FakeChatClient` gains the smallest addition that lets a scripted step return reasoning, for example an optional `Reasoning` on `FakeStep`.

- [ ] **Step 6: Run it.** Expected: FAIL (`Reasoning` is null).

- [ ] **Step 7: Implement.**
  - `DecideNextHandler`: reasoning is `string.Concat` of the response's `TextReasoningContent` texts, or null when there are none, **scrubbed with the same held secrets as the call arguments, and null when those could not be listed**. Pass it to the `TurnStepDecided` written in `DecideWithCallsAsync`; no other `TurnStepDecided` carries it.
  - `MartenConversationReader.ForAudience` builds a fresh step record: copy `Reasoning` only for the live turn's own steps, and never in `StepWithholding.Silenced`.
  - The projection copies it.
  - `PromptBuilder.AddStep`: when `live` and `step.Reasoning` is not empty, put a `TextReasoningContent` first in the assistant contents.
  - `Compaction`: count reasoning in the estimate for live steps only; summaries never include it.

- [ ] **Step 8: Run** the test, then `dotnet test --project tests/Meshstead.Web.Tests -- --filter-namespace "*Api*"`. Expected: PASS.

- [ ] **Step 9: Commit:** `feat: a turn's model gets its own reasoning back on the turn's next step`.

### Task 2: Text beside a tool call is a progress note, not the reply

**Files:**
- Modify: `src/Meshstead.Agent/Turns/PlatformPrompt.cs` (`Tools` block)
- Test: none new. Codex found no test pins the old sentence, so this is a copy change with no failing test to watch (ledger it as a ruling).

- [ ] **Step 1: Change the copy.** In the `## Tools and approvals` paragraph, replace `Say in a sentence what the action will do before you call it. ` with exactly:

`Text you write beside a tool call shows as a short progress note, not as your reply. Your reply is the message you write with no tool call: write it once, when you are done, and don't start it early or repeat it in progress notes. Before an action that waits for approval, say in a sentence what it will do. `

- [ ] **Step 2: Run** `dotnet test --project tests/Meshstead.Core.Tests -- --filter-class "*PlatformPrompt*"`. Expected: PASS.

- [ ] **Step 3: Commit:** `fix: tell the model text beside a tool call is a progress note`.

### Task 3: Any person in the chat can stop a running turn (server)

**Files:**
- Modify: `src/Meshstead.Core/Rooms/ConversationThread.cs`. Add `StoppedTurns` (`HashSet<Guid>`), `Apply(TurnStopRequested)`, and removal in `End(turnId)`. Add `public string? StopReason(TurnRecord turn)`: `StopReasons.SentAway` when `SentAway(turn)`, `StopReasons.Stopped` when `StoppedTurns` contains the turn, else null. `StopReasons` (`SentAway = "sent-away"`, `Stopped = "stopped"`) lives in Core beside it; `Approvals.SentAwayReason` and `Approvals.StoppedReason` alias them (Agent references Core, not the reverse).
- Create: `TurnStopRequested(Guid TurnId, Guid By, DateTimeOffset At)` beside the thread's other events.
- Modify: `src/Meshstead.Agent/Turns/ApprovalHandlers.cs`. Add `Approvals.Stopped = "Stopped by a person, so this was not run."` and `Approvals.StoppedReason = "stopped"`. Each of the three `SentAway` reads (grant at about line 150, ask time at about 381, and the `ExpireApproval` verdict at about 624, which accepts either reason) uses `StopReason` and refuses with the matching sentence.
- Modify: `src/Meshstead.Agent/Turns/DecideNextHandler.cs`. Its three `SentAway` reads (reply write about 448, failure write about 524, step write about 614) use `StopReason`, and the `TurnPassed` carries that reason. Add the pre-call check **for an explicit Stop only** (`StoppedTurns`; a send-away keeps today's behaviour, which `SendAwayApprovalTests` pins): just before the provider call, if the chat shows the turn stopped, write `TurnPassed(turn, "stopped")` through `writer.WriteAsync`, deciding under that lock, then send the turn's end notice after commit (a named turn on step 1 too) so the bubble goes. Return without calling the model. In the reply write, check an explicit Stop before the `posted is null` branch so the pass carries `stopped`.
- Create: `src/Meshstead.Web/Chat/StopTurn.cs`, `POST /api/threads/{threadId}/turns/{turnId}/stop`. It follows `SendAwayEndpoint` exactly: the member gate, then the lock taken in the method, with 404 for a closed chat. Return 204 with nothing written when the turn isn't the chat's, has ended, or is already stopped. Otherwise append `TurnStopRequested(turnId, caller.Id, now)` and cascade `ExpireApproval(threadId, turnId, callId, Approvals.StoppedReason)` for each of that turn's `PendingApprovals`.
- Test: `tests/Meshstead.Web.Tests/Api/StopTurnTests.cs` (new). Add the route to `WireSurfaceTests.Routes` and update its count, and add `POST /api/threads/{threadId}/turns/{turnId}/stop` = Member in `EndpointAuthorizationTests`.

**Interfaces:**
- Produces: `ConversationThread.StopReason(TurnRecord) : string?`, `Approvals.StoppedReason`, `Approvals.Stopped`, and the route above (used by Task 4).

- [ ] **Step 1: Write the failing tests:**

```csharp
[Fact]
public async Task stopping_a_turn_between_steps_ends_it_without_another_model_call()
{
    // script: step 1 = one terminal call held open in FakeSandbox; POST stop; release the call
    (await post($"/api/threads/{t}/turns/{turn}/stop")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    record.Status.ShouldBe(TurnStatus.Passed);
    fake.Calls.Count.ShouldBe(1);
}

[Fact]
public async Task stopping_a_turn_waiting_on_a_card_withdraws_the_card_and_ends_it()
{
    // a call that asks first; turn is AwaitingApproval; POST stop
    thread.PendingApprovals.ShouldBeEmpty();
    record.Status.ShouldBe(TurnStatus.Passed);
    step.Calls.Single().Content.ShouldBe(Approvals.Stopped);
}

[Fact]
public async Task someone_not_in_the_chat_cannot_stop_its_turn() // 404 with the fixed body; nothing written
```

- [ ] **Step 2: Run** `dotnet test --project tests/Meshstead.Web.Tests -- --filter-class "*StopTurnTests"`. Expected: FAIL (404 route not found).

- [ ] **Step 3: Implement** as listed under Files. `StopReason` replaces `SentAway` at all six reads; `SentAway` stays as the rule inside it.

- [ ] **Step 4: Run** `StopTurnTests`, the send-away tests (`ListeningTests`, `EngagedWorkTests`, `OptionalTurnTests`), `WireSurfaceTests` and `EndpointAuthorizationTests`. Expected: PASS. Send-away behaviour is unchanged.

- [ ] **Step 5: Commit:** `feat: a person in the chat can stop a running turn`.

### Task 4: The Stop button

**Files:**
- Modify: `web/src/features/chat/api.ts` (`stopTurn(threadId, turnId)`), `web/src/features/chat/components/TypingBubble.vue`, `web/src/features/chat/components/Conversation.vue`
- Test: `web/tests/TypingBubble.spec.ts`, `web/tests/Conversation.spec.ts`

- [ ] **Step 1: Write the failing specs:**
  - TypingBubble: every non-`neutral` bubble has a `[data-stop]` button reading `Stop`. Clicking it emits `stop`, then the button reads `Stopping…` and is disabled. A listening bubble still has `Send away` too.
  - Conversation: clicking `[data-stop]` on a running turn posts `/api/threads/{threadId}/turns/{turnId}/stop`.

- [ ] **Step 2: Run** `cd web && pnpm exec vitest run tests/TypingBubble.spec.ts tests/Conversation.spec.ts`. Expected: FAIL.

- [ ] **Step 3: Implement.** The bubble takes a `stopping` state and emits `stop`. Conversation passes the row's `turnId` to `stopTurn` and keeps the bubble `stopping` until the turn's end event removes it. On failure it shows the error the way `sendAwayWithNotice` does and clears `stopping`, so the person can press Stop again. Delete the comment line "a named turn's cannot".

- [ ] **Step 4: Run** the same command, then the whole Vue suite. Expected: PASS.

- [ ] **Step 5: Commit:** `feat: a Stop button on a running turn`.

## Rulings from the plan review (Codex, 2026-11-26)

- Ruling: a stopped turn waiting on a card while another turn holds the chat ends when the chat frees, not at once (its resume queues behind the holder) — not built: it needs a second end path in the resume claim for a two-turn edge — cost if wrong: in a busy room the bubble reads "Stopping…" until the other turn finishes.
- Ruling: a tool call already sent to the workspace when Stop lands still runs; Stop ends the turn after it — not built: the gap between dispatch and start is the tool start window, and a check there means a chat lock in the tool handler — cost if wrong: one more command runs after Stop.

## After the tasks

Codex reviews the branch once. Make one fix pass, open the PR to `dev`, then merge and deploy as usual. After the deploy, check live: a DeepSeek turn with tool calls keeps working (no 400 from the new field), and Stop on a waiting card ends the turn.
