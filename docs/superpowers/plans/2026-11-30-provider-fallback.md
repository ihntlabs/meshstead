# Provider fallback Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** An agent can name up to two backup provider-and-model pairs; when its provider is down or unusable, the step moves to the
next one, a failed provider is skipped for 10 minutes, and the reply says so in one quiet line.

**Architecture:** The chain lives on `AgentDefinition` (`Fallbacks`). Pure pieces in `Meshstead.Agent/Providers` decide whether an
error moves the chain (`ProviderFallback.ReasonFor`), which entry to use (`ProviderChain.Pick`) and what the line says
(`FallbackLine.For`); an in-memory `ProviderSkips` remembers failures for 10 minutes. `DecideNextHandler` runs each step on
`agent.On(entry)`, records a move as a `TurnProviderSwitched` event (projected onto `TurnRecord.ProviderEntry`, so the rest of the
turn stays there; every step reads its entry from the record), and stamps the reply's
`MessagePosted.Fallback` line. A step made by another provider is shown to the model as context, never as tool calls, since a
provider can refuse calls it did not make. Background work picks its entry the same way and feeds the skips.

**Tech Stack:** .NET 10, Wolverine, Marten (inline projections), Vue 3 + TanStack Query, xUnit + Shouldly, Vitest.

**Spec:** `docs/superpowers/specs/2026-11-30-provider-fallback-design.md`

## Global Constraints

- At most **two** backups per agent; empty by default, and an agent with none behaves exactly as today (retries 2 s, 8 s, 30 s).
- Moves on: a transient error after the retries allowed, a timeout, a usage limit, HTTP 401, 403 or 404, a provider that can't be
  used (`CreateAsync` throws). Never on context full (`Compress`) or any other request error.
- With a later entry available, a transient error is retried **once** (`settings.RetryDelays[0]`, 2 s in production), then moves.
  The last entry of a chain keeps the full retries (ruling: nothing is left to move to, so waiting beats failing).
- A move publishes the step again with `Attempt = 0` and the step's own `Compacted` kept (ruling: resetting it could summarize the
  same step twice, and the summary's id is per step; cost: a backup with a smaller window that overflows after this step's summary
  fails as context full). With a backup and `RetryDelays` empty, no retry: `hasNext ? Math.Min(1, RetryDelays.Count) : RetryDelays.Count`.
- A redelivered step runs on the record's entry, as every redelivery does today (`Live` guards its writes); its `Attempt` may be the
  previous entry's (ruling: rare, costs the backup a retry).
- A provider-and-model that failed in a way that moves the chain is skipped for **10 minutes** (`ProviderSkips.For`), by turns and
  background work alike. Provider names compare `OrdinalIgnoreCase`, models `Ordinal`.
- The rest of a turn stays on the entry it moved to; the next turn starts from the top (unless skipped).
- The line, exactly: `Answered with {answering}: {first failed} {phrase}.` Each name is the model id; when the two model ids are
  equal, the provider names instead. Phrases: NotAnswering `isn't answering`, UsageLimit `hit its usage limit`, KeyRefused
  `refused its key`, ModelMissing `isn't available`, Unusable `can't be used`. Example:
  `Answered with deepseek-flash: gpt-6-luna hit its usage limit.` "First failed" and the reason are the turn's first move's, kept
  across later moves and edits.
- The provider's own error text never goes in the line (it is admin-only detail, `ITurnNotifier.TurnFailed`).
- A backup's context window is the one its provider reports; the agent's own `ContextWindow` setting applies to the primary only.
- Tests are proportionate (owner): one or two cases per rule. Full suites run on appsvr2 (`ssh jeff@10.0.0.11`), never on the laptop.

## Review Focus

- **The watchdog at the lease boundary during a move:** the move is one write under `Live` like a retry's, so a turn the watchdog
  closed first stays closed (the write returns false and nothing is published).
- **Text streamed by the failing call:** the move must void it as a retry does (`notifier.StepRetrying(ctx)`).
- **A provider named as a backup is deleted:** that entry is Unusable and the chain moves past it, or the turn fails with its reason.
- **An earlier turn's steps by the previous provider** (not only this turn's) are shown as context too, which also helps when an admin
  changes an agent's provider: check nothing else in the prompt depended on those calls being calls.
- **An agent with no backups:** every path must be exactly today's (retries, compaction, failure text); the existing turn suites guard it.

---

### Task 1: The chain, the decision, the skips and the line (pure)

**Files:**
- Create: `src/Meshstead.Core/Agents/ProviderChoice.cs`, `src/Meshstead.Core/Agents/FallbackReason.cs`
- Modify: `src/Meshstead.Core/Agents/AgentDefinition.cs`
- Modify: `src/Meshstead.Agent/Providers/ProviderException.cs`, `src/Meshstead.Agent/Providers/ScrubbingChatClient.cs:73-74`,
  `src/Meshstead.Agent/Providers/ChatGpt/ChatGptChatClient.cs:151,164`
- Create: `src/Meshstead.Agent/Providers/ProviderFallback.cs` (holds `ProviderFallback`, `ProviderChain`, `FallbackLine`),
  `src/Meshstead.Agent/Providers/ProviderSkips.cs`
- Test: `tests/Meshstead.Core.Tests/ProviderFallbackTests.cs`

**Interfaces:**
- Produces (namespace `Meshstead.Agents`, Core):
  - `public sealed record ProviderChoice(string Provider, string Model);`
  - `public enum FallbackReason { NotAnswering, UsageLimit, KeyRefused, ModelMissing, Unusable }`
  - `AgentDefinition.Fallbacks : List<ProviderChoice>` (default `[]`; agents stored before it load empty), `public const int MaxFallbacks = 2;`
  - `AgentDefinition.Chain : IReadOnlyList<ProviderChoice>` — `[new(Provider, Model), .. Fallbacks]`
  - `AgentDefinition On(int entry)` — entry 0 returns `this`; otherwise a copy of every property with `Provider`/`Model` from
    `Chain[entry]` and `ContextWindow = null`. Also used by `CompactThreadHandler`'s summarizer copy (Task 4).
- Produces (namespace `Meshstead.Providers`, Agent):
  - `ProviderException(string message, ErrorDecision decision, int? status, bool usageLimit = false)`, `bool UsageLimit { get; }`
  - `static FallbackReason? ProviderFallback.ReasonFor(Exception e, bool timedOut)`
  - `sealed class ProviderSkips(TimeProvider clock)` (singleton): `static readonly TimeSpan For = TimeSpan.FromMinutes(10)`,
    `void Fail(string provider, string model, FallbackReason reason)`, `FallbackReason? Skipped(string provider, string model)`
  - `static ChainPick ProviderChain.Pick(AgentDefinition agent, int from, ProviderSkips skips)` with
    `public readonly record struct ChainPick(int Entry, int? PassedOver, FallbackReason? SkippedBecause)`: `PassedOver` is the first
    skipped entry passed over (the switch's "from"), null when none was
  - `static string FallbackLine.For(ProviderChoice answering, ProviderChoice firstFailed, FallbackReason reason)`

- [ ] **Step 1: Write the failing tests** in `ProviderFallbackTests.cs` (use the existing `ManualTime` for the clock):

```csharp
[Fact] public void a_usage_limit_moves() =>
    ProviderFallback.ReasonFor(new ProviderException("limit", ErrorDecision.Fail, null, usageLimit: true), false).ShouldBe(FallbackReason.UsageLimit);
[Fact] public void a_transient_error_moves_as_not_answering() =>
    ProviderFallback.ReasonFor(new ProviderException("HTTP 503: busy", ErrorDecision.Retry, 503), false).ShouldBe(FallbackReason.NotAnswering);
[Fact] public void a_timeout_moves_as_not_answering() =>
    ProviderFallback.ReasonFor(new OperationCanceledException(), timedOut: true).ShouldBe(FallbackReason.NotAnswering);
[Theory, InlineData(401, FallbackReason.KeyRefused), InlineData(403, FallbackReason.KeyRefused), InlineData(404, FallbackReason.ModelMissing)]
public void an_auth_or_missing_model_answer_moves(int status, FallbackReason reason) =>
    ProviderFallback.ReasonFor(new ProviderException("no", ErrorDecision.Fail, status), false).ShouldBe(reason);
[Fact] public void a_bad_request_or_a_full_context_does_not_move()
{
    ProviderFallback.ReasonFor(new ProviderException("HTTP 400: bad", ErrorDecision.Fail, 400), false).ShouldBeNull();
    ProviderFallback.ReasonFor(new ProviderException("context length", ErrorDecision.Compress, 400), false).ShouldBeNull();
}
[Fact] public void a_failure_is_skipped_for_ten_minutes()  // Fail("Chat", "m", UsageLimit); Skipped("chat","m") == UsageLimit;
                                                          // at +9:59 still; at +10:00 null; Skipped("chat","M") null (model is Ordinal)
[Fact] public void pick_passes_a_skipped_entry()           // chain primary/b1/b2, primary skipped: Pick(agent,0) == (1, 0, UsageLimit)
[Fact] public void pick_starts_from_the_top_when_from_is_past_the_chain()   // Pick(agent with no fallbacks, from: 1) == (0, null, null);
                                                                            // chain p/b1, from 2, p skipped == (1, 0, UsageLimit)
[Fact] public void pick_keeps_from_when_every_entry_left_is_skipped()       // all three skipped: Pick(agent,1).Entry == 1
[Fact] public void the_line_names_who_answered_and_why() =>
    FallbackLine.For(new("deepseek", "deepseek-flash"), new("chatgpt", "gpt-6-luna"), FallbackReason.UsageLimit)
        .ShouldBe("Answered with deepseek-flash: gpt-6-luna hit its usage limit.");
[Fact] public void the_line_names_providers_when_the_models_match() =>
    FallbackLine.For(new("openrouter", "m"), new("halo", "m"), FallbackReason.NotAnswering).ShouldBe("Answered with openrouter: halo isn't answering.");
[Fact] public void a_backup_entry_uses_its_providers_window()  // agent ContextWindow 50_000, fallback ("b","m2"): On(1) has Provider "b",
                                                              // Model "m2", ContextWindow null, same Id/Tools; On(0) is the same instance
[Fact] public void scrubbing_keeps_the_usage_limit_mark()      // a ScrubbingChatClient over a client that throws
                                                              // ProviderException(usageLimit: true) rethrows one with UsageLimit true
```

- [ ] **Step 2: Run them to see them fail**

Run: `dotnet test tests/Meshstead.Core.Tests --filter FullyQualifiedName~ProviderFallbackTests`
Expected: FAIL to compile (`ProviderChoice`, `ProviderFallback` … not defined).

- [ ] **Step 3: Implement**

`ReasonFor`: `timedOut` → NotAnswering; `ProviderException { UsageLimit: true }` → UsageLimit; `ErrorDecisions.Decide(e)` Compress →
null, Retry → NotAnswering; status (from `ProviderException.Status`) 401/403 → KeyRefused, 404 → ModelMissing; else null. The caller
asks only once the retries it allows are spent. `Pick`: if `from >= Chain.Count` use 0; the first entry ≥ `from` whose
`Skipped(...)` is null, with `PassedOver`/`SkippedBecause` the first skipped entry passed over and its reason; if all from `from` on
are skipped, `(from, null, null)`. `ProviderSkips` keys on provider (`OrdinalIgnoreCase`) and model (`Ordinal`). `ScrubbingChatClient.Scrubbed` passes `(e as ProviderException)?.UsageLimit ?? false`; both `UsageLimit.Message`
sites in `ChatGptChatClient` pass `usageLimit: true`. Register `ProviderSkips` as a singleton where `ContextWindows` is registered.

- [ ] **Step 4: Run them to see them pass** — same command. Expected: PASS.

- [ ] **Step 5: Commit** — `git commit -m "feat(providers): the fallback chain, its decision, skips and line"`

---

### Task 2: An admin sets the backups

**Files:**
- Modify: `src/Meshstead.Web/Admin/UpdateAgent.cs`, `src/Meshstead.Web/Admin/CreateAgent.cs`, `src/Meshstead.Web/Admin/AgentRules.cs`,
  `src/Meshstead.Web/Admin/AgentView.cs`, `src/Meshstead.Web/Admin/ListAgents.cs` (`GET /api/agents`, where the admin view is built)
- Modify: `web/src/features/admin/api.ts` (`AgentInput`), `web/src/features/chat/types.ts:39` (`AgentSummary.fallbacks?`),
  `web/src/features/admin/pages/AgentsPage.vue` (`blank()`, `show()`, the baseline and the save path: rows are copied, never shared
  with the saved baseline)
- Test: `tests/Meshstead.Web.Tests/Api/AgentFallbackTests.cs` (new), `web/tests/AgentsPage.spec.ts`

**Interfaces:**
- Consumes: `ProviderChoice`, `AgentDefinition.Fallbacks`, `MaxFallbacks` (Task 1).
- Produces: `UpdateAgent(..., List<ProviderChoice>? Fallbacks = null)` (null leaves them as they are), `CreateAgent(..., List<ProviderChoice>? Fallbacks = null)`
  (null is none); `AgentView.Fallbacks : IReadOnlyList<ProviderChoice>?`, always set for an admin (`[]` when none), never for a member.
  `static Task<ProblemDetails?> AgentRules.CheckFallbacksAsync(string provider, string model, IReadOnlyList<ProviderChoice>? fallbacks, IAgentChatClientFactory providers, CancellationToken ct)`,
  run in both endpoints' validation after `CheckModelAsync`. Update validates the list it will store, `cmd.Fallbacks ?? agent.Fallbacks`,
  against the new primary, so promoting a backup to primary without resending the list is refused as a repeat. Stored entries are trimmed.

Refusals (400), exactly: more than two → `An agent has at most two backups.`; unknown provider → `Unknown provider '{p}'.`; blank model
→ `A backup needs a model.`; an entry equal (provider OrdinalIgnoreCase, model Ordinal) to the agent's own or another backup →
`A backup can't repeat the agent's own model or another backup.`; a model the provider says it doesn't offer → `CheckModelAsync`'s sentence.

- [ ] **Step 1: Write the failing tests**
  - `AgentFallbackTests.an_admin_saves_two_backups_and_reads_them_back`: PUT with two entries on the fake provider → 204; GET (admin)
    returns them in order; a member's GET has no `fallbacks`.
  - `AgentFallbackTests.a_third_backup_or_a_repeat_is_refused`: three entries → 400 with the "at most two" title; an entry equal to
    the agent's own provider and model → 400 with the "can't repeat" title; a PUT that makes the saved backup the primary and leaves
    `fallbacks` out → 400 with the "can't repeat" title.
  - `AgentFallbackTests.an_agent_saved_before_backups_loads_with_none`: in the style of `AgentTests.an_agent_saved_before_roles_loads_with_none`
    (save one with a backup, remove the stored `Fallbacks` property in SQL); it loads with none, and the admin view has `fallbacks: []`.
  - `AgentsPage.spec.ts` › `adds a backup and saves it`: open an agent, click "Add a backup", choose a provider, type a model, save →
    the PUT body has `fallbacks: [{ provider, model }]`; with two rows the "Add a backup" button is gone.
- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/Meshstead.Web.Tests --filter FullyQualifiedName~AgentFallbackTests`
  and `cd web && npx vitest run tests/AgentsPage.spec.ts`. Expected: FAIL.
- [ ] **Step 3: Implement.** The page: under Model, a "Backups" field: one row per entry (provider `Select` over the same provider
  names, model `Input`, a remove button labelled "Remove backup"), an "Add a backup" button while fewer than two, and the description
  `If this model fails, the agent answers with these, in order. Each one is sent the conversation.`
- [ ] **Step 4: Run them to see them pass** — same commands. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(agents): an admin sets up to two backup models"`

---

### Task 3: The turn moves to the next entry

**Files:**
- Modify: `src/Meshstead.Core/Rooms/TurnStepEvents.cs` (new event), `src/Meshstead.Core/Rooms/TurnRecord.cs` (fields + projection case),
  `src/Meshstead.Core/Rooms/TurnStepRecord.cs` (`Provider`, from `d.Usage?.Provider`), and the two places that build a new
  `TurnStepRecord` from a stored one and must copy it: `src/Meshstead.Core/Rooms/MartenConversationReader.cs:~187` (`ForAudience`)
  and `src/Meshstead.Core/Rooms/StepWithholding.cs:~37` (`Silenced`)
- Modify: `src/Meshstead.Core/Rooms/ThreadEvents.cs` (`MessagePosted.Fallback`), `src/Meshstead.Core/Rooms/MessageRecord.cs`,
  `src/Meshstead.Core/Rooms/MessageRecordProjection.cs`
- Modify: `src/Meshstead.Agent/Turns/DecideNextHandler.cs`, `src/Meshstead.Agent/Turns/PromptBuilder.cs:535-563` (`AddStep`)
- Modify: `src/Meshstead.Web/Chat/MessageView.cs`, `src/Meshstead.Web/Chat/ReadMessages.cs:30`, `src/Meshstead.Web/Chat/HubTurnNotifier.cs:149-159`
- Modify: `tests/Meshstead.Web.Tests/FakeChatClient.cs`: `FakeAwareChatClientFactory` treats `fake` and any provider named `fake-…`
  as the fake (so a backup can be another provider), and appends `(provider, model)` to `FakeChatClient.CreatedFor` per client
  (cleared by `Reset`)
- Test: `tests/Meshstead.Web.Tests/Api/ProviderFallbackTurnTests.cs` (new), `tests/Meshstead.Core.Tests/PromptBuilderTests.cs` (one case)

**Interfaces:**
- Consumes: Task 1's `On`, `Chain`, `ReasonFor`, `Pick`, `ProviderSkips`, `FallbackLine.For`.
- Produces:
  - `public sealed record TurnProviderSwitched(Guid TurnId, int Step, int Entry, string FromProvider, string FromModel, FallbackReason Reason, DateTimeOffset At) : ITurnEvent;`
    (an `ITurnEvent`, not an `ITurnStepEvent`, so `TurnStepRecordProjection` ignores it).
  - `TurnRecord.ProviderEntry : int` (0 by default), and the first move's `SwitchFromProvider`, `SwitchFromModel` (`string?`) and
    `SwitchReason` (`FallbackReason?`); the projection sets `ProviderEntry = p.Entry`, the three first-move fields only while null,
    and `LastActivityAt = p.At`.
  - `TurnStepRecord.Provider : string?` (null on steps stored before it).
  - `MessagePosted(..., string? Fallback = null)` (last parameter), `MessageRecord.Fallback`, `MessageView(..., string? Fallback = null)`
    (last parameter), and `fallback` in the hub's `messagePosted` payload.
  - `FakeChatClient.CreatedFor : IReadOnlyList<(string Provider, string Model)>`, one per client the factory made for the fake provider.

In `DecideNextHandler.Handle` (add `ProviderSkips? skips = null` as a last, optional parameter, as `accounts` is, so the direct test
callers in `StepTurnTests` and `StepCancellationTests` stay as they are; null means a fresh `ProviderSkips(clock)`), keeping
`primary = agent` (the loaded definition) and `attempt = cmd.Attempt`:
1. `pick = ProviderChain.Pick(primary, record.ProviderEntry, skips)`. When `pick.PassedOver is { } over`, write
   `TurnProviderSwitched(cmd.TurnId, cmd.Step, pick.Entry, primary.Chain[over].Provider, primary.Chain[over].Model, pick.SkippedBecause!.Value, now)`
   under `r => Live(r) && r.ProviderEntry == record.ProviderEntry` (a lost write returns) and set `attempt = 0`. A chain an edit made
   shorter than `record.ProviderEntry` starts from the top with no write and no reset. Then `agent = primary.On(pick.Entry)`, so the
   window, the usage, the reasoning source, `windows.Learn` and the prompt all use the entry.
   `hasNext = pick.Entry + 1 < primary.Chain.Count`.
2. `CreateAsync` throws `ProviderException`: `skips.Fail(agent.Provider, agent.Model, Unusable)`; if `hasNext`, **move**; else fail as today.
3. In the call's catch, after the Compress branch: the retry branch uses `attempt` and allows
   `hasNext ? Math.Min(1, settings.RetryDelays.Count) : settings.RetryDelays.Count` attempts. After it, if
   `ProviderFallback.ReasonFor(e, timedOut) is { } why`: `skips.Fail(agent.Provider, agent.Model, why)` (also on the last entry, so
   another agent's chain skips it), and if `hasNext`, **move**.
4. **Move** = `ProviderMoves.MoveAsync`: one write under `r => Live(r) && r.ProviderEntry == pick.Entry` that appends
   `TurnProviderSwitched(cmd.TurnId, cmd.Step, pick.Entry + 1, agent.Provider, agent.Model, why, now)` and publishes
   `new DecideNext(cmd.ThreadId, cmd.TurnId, cmd.Step, 0, cmd.Compacted)` through the outbox; then `notifier.StepRetrying(ctx)`.
   Signature: `static Task<bool> ProviderMoves.MoveAsync(TurnWriter writer, Guid threadId, Guid turnId, int step, bool compacted, int fromEntry, ProviderChoice from, FallbackReason why, DateTimeOffset now, Func<TurnRecord?, bool> live, CancellationToken ct)`
   in `src/Meshstead.Agent/Turns/ProviderMoves.cs`; Task 4's summary uses it too.
5. The reply: when `pick.Entry > 0`, `Fallback: FallbackLine.For(primary.Chain[pick.Entry], firstFrom, firstReason)`, where the first
   move's values are those written in item 1 if the record has none yet, else the record's.
6. When the last entry fails, the turn fails as today, with that entry's reason.

`PromptBuilder.AddStep`: a step whose `Provider` is set and differs (`OrdinalIgnoreCase`) from `agent.Provider` is shown as the check
step is shown: a user message with its text (if any) and each call's tool name and result in the untrusted wrapper, never as
`FunctionCallContent`, and with none of its reasoning.

- [ ] **Step 1: Write the failing tests** in `ProviderFallbackTurnTests.cs`, in the style of `StepTurnTests` (fake provider for every
  entry; give every test its own model names, e.g. `$"primary-{Guid.NewGuid():N}"`, so the shared `ProviderSkips` can't leak between
  tests; set the agent's `Fallbacks`, or its provider, by updating its document after `FamilyAsync`; tell entries apart by
  `f.Model.CreatedFor`):
  - `a_usage_limit_moves_the_step_to_the_backup`: script `Throw: new ProviderException("limit", Fail, null, usageLimit: true)`, then
    `"ok"`. Then: `TurnCompleted`; one `TurnProviderSwitched` with `Entry == 1`, `Reason == UsageLimit`; no `TurnStepRetried`;
    `CreatedFor` is primary then backup; the agent message's `Fallback` is `Answered with {backup}: {primary} hit its usage limit.`,
    in the read endpoint's view too.
  - `a_transient_error_with_a_backup_is_retried_once_then_moves`: `RetryDelays = [1 h, 1 h, 1 h]`; script two
    `HttpRequestException`s, then `"ok"`; play the scheduled retry. Then: one `TurnStepRetried`, one switch with `NotAnswering`,
    three calls, `TurnCompleted`.
  - `a_bad_request_does_not_move`: script `Throw: ProviderException("HTTP 400: bad", Fail, 400)`. Then: `TurnFailed`, no switch.
  - `the_next_turn_skips_a_provider_that_just_failed`: after the usage-limit turn, a second message with script `"ok"`. Then: one call,
    `CreatedFor` adds only the backup, its switch's reason is `UsageLimit`, its message has the line.
  - `a_provider_that_cant_be_used_moves_to_the_backup`: primary provider `"missing"` (not configured), backup on the fake. Then:
    `TurnCompleted`, switch reason `Unusable`.
  - `when_the_last_entry_fails_the_turn_fails_with_its_reason`: both entries throw usage-limit exceptions with different messages.
    Then: `TurnFailed` whose reason is the backup's message.
  - `a_backup_with_no_retry_delays_moves_at_once`: `RetryDelays = []`, one `HttpRequestException`, then `"ok"`. Then: no
    `TurnStepRetried`, one switch, `TurnCompleted`.
  - `a_move_after_a_tool_step_shows_the_earlier_calls_as_context`: the backup is on provider `fake-b`; step 1 on the primary calls a
    read tool; step 2's call throws a usage limit; the backup answers. Then: the backup's prompt (through the real read path) has no
    `FunctionCallContent` and holds the tool's result as text.
  - `PromptBuilderTests.a_step_by_another_provider_is_context_not_calls`: one step record with `Provider = "a"` and a call; built for an
    agent on `"b"` there is no `FunctionCallContent`; built for `"a"` there is.
- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/Meshstead.Web.Tests --filter FullyQualifiedName~ProviderFallbackTurnTests`
  and `dotnet test tests/Meshstead.Core.Tests --filter FullyQualifiedName~PromptBuilderTests`. Expected: FAIL.
- [ ] **Step 3: Implement** as listed above.
- [ ] **Step 4: Run them to see them pass**, then the existing turn suites that must not move:
  `dotnet test tests/Meshstead.Web.Tests --filter "FullyQualifiedName~ProviderFallbackTurnTests|FullyQualifiedName~StepTurnTests|FullyQualifiedName~CompactionTests|FullyQualifiedName~SecretScrubSpecs|FullyQualifiedName~JobCheckTests"`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(turns): a failed provider moves the step to the agent's next model"`

---

### Task 4: Background work and summaries use the chain

**Files:**
- Modify: `src/Meshstead.Agent/Memories/MemoryLearner.cs:~104-134`, `src/Meshstead.Agent/Skills/SkillReviewer.cs:~84-91`,
  `src/Meshstead.Agent/Turns/CompactThreadHandler.cs:78-104,151-176`
- Test: `tests/Meshstead.Web.Tests/Memories/LearningTests.cs` (one case), `tests/Meshstead.Web.Tests/Api/ProviderFallbackTurnTests.cs` (one case)

**Interfaces:**
- Consumes: `ProviderChain.Pick`, `On`, `ProviderSkips`, `ProviderFallback.ReasonFor` (Task 1); `TurnRecord.ProviderEntry`,
  `ProviderMoves.MoveAsync`, `DecideNext.Entry` (Task 3).

- **Learning and skill review** run on `found.Agent.On(ProviderChain.Pick(found.Agent, 0, skips).Entry)`, before the window, the
  sizing and the client, and record usage with that entry. A failure whose `ReasonFor(e, timedOut)` is set, or a `ProviderException`
  from `CreateAsync` (Unusable), calls `skips.Fail`. Neither moves inside its run (ruling: a failed learning run keeps its cursor and
  runs again later, and a review is several calls and low stakes; the next run picks the backup; a loop inside the run would also
  meet the handler's execution limit and a transcript sized for the primary).
- **Summaries** run on `agent.On(record.ProviderEntry)` (clamped to the chain, as `Pick` does), so the summarizer that defaults to the
  agent's model uses the turn's entry; a configured `compaction.Provider` still wins and never moves. On the agent's own model: a
  `ProviderException` from `CreateAsync` is Unusable; with a later entry the transient retries are `Math.Min(1, RetryDelays.Count)`;
  a failure with a reason calls `skips.Fail`, and with a later entry `ProviderMoves.MoveAsync` (`compacted: false`: no summary was
  saved) republishes the step, which sizes its prompt for the new entry and summarizes again if it must.

- [ ] **Step 1: Write the failing tests**
  - `LearningTests.learning_uses_the_backup_while_the_primary_is_skipped`: an agent with a backup, its primary marked in
    `ProviderSkips`; run learning on a quiet thread. Then: the recorded call's model is the backup's.
  - `ProviderFallbackTurnTests.a_summary_that_fails_moves_the_turn`: a turn that must summarize first; the summary call throws a usage
    limit; then the backup summarizes and answers. Then: one switch, `TurnCompleted`, a `ThreadCompacted` whose usage model is the backup's.
- [ ] **Step 2: Run them to see them fail.** Expected: FAIL.
- [ ] **Step 3: Implement** as above.
- [ ] **Step 4: Run them, and the learner's, reviewer's and compaction's existing tests, to see them pass.**
- [ ] **Step 5: Commit** — `git commit -m "feat(agents): background work and summaries use the fallback chain"`

---

### Task 5: The chat shows the line

**Files:**
- Modify: `web/src/features/chat/types.ts` (`ChatMessage.fallback?: string | null`), `web/src/features/chat/components/MessageView.vue`
- Test: `web/tests/MessageView.spec.ts`

- [ ] **Step 1: Write the failing test** `shows the fallback line under an agent's reply`: a message with
  `fallback: 'Answered with b: a hit its usage limit.'` renders that text in an element with `data-fallback`; one without renders none.
- [ ] **Step 2: Run it to see it fail** — `cd web && npx vitest run tests/MessageView.spec.ts`. Expected: FAIL.
- [ ] **Step 3: Implement**: under the bubble, `<p v-if="message.fallback" data-fallback class="px-1 text-xs text-muted-foreground">`.
- [ ] **Step 4: Run it, then `npx vue-tsc --noEmit`.** Expected: PASS, no type errors.
- [ ] **Step 5: Commit** — `git commit -m "feat(chat): show which model answered after a fallback"`

---

### Gate

Full suites on appsvr2 on the branch head (Core, Web, Vue + typecheck); the sandbox suites are untouched by this change. Then the PR to
`dev`. Merge and deploy are the owner's.

## Codex review (2026-11-30)

Nine findings, all taken: a stale delivery is ignored by `DecideNext.Entry` and the move's write checks the record's entry; a move
always starts fresh (`Attempt 0`, `Compacted false`) and the last entry's failures feed the skips; a step by another provider is shown
as context, not calls (DeepSeek refuses calls it did not make, `FakeChatClient.ForeignCallRefusal`); learning moves inside its run and
summaries move the turn, while skill review only picks and feeds (ruling); a shortened chain starts from the top without a write, and
the line keeps the first move's model and reason; the line uses provider names when the model ids match; update validates the stored
list against the new primary, and the list endpoint, `AgentSummary` and the page's copies are named; the fixture records which
provider-and-model each client was made for, and `missing` is set on the document after setup; `skips` is an optional parameter, and
one legacy-load test covers the new field. Not taken: a test that the line never carries a key: the line is built only from model
ids and provider names (no error text), and the first turn test asserts it exactly.

Second round (2026-11-30), seven findings, all taken by simplifying: `DecideNext.Entry` and the stale-delivery rule are gone (a
redelivery after the skip write would have been dropped and stranded the turn); every step reads its entry from the record. `Pick`
returns the entry it passed over, so a shortened chain never indexes past its end, and a shortened chain neither writes nor resets. A
move keeps the step's `Compacted` (ruling above). Summaries: create-time failure is Unusable, one retry with a later entry, skips fed.
Learning picks and feeds instead of looping. The read path's two step copies carry `Provider`, and the fixture serves `fake-…`
providers so the context test crosses providers. The retry allowance can't index an empty delay list.
