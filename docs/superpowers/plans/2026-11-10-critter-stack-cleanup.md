# Critter Stack cleanup — implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Fix what the independent Wolverine/Marten audit found, and make the structural changes Jeff
asked for, before M1b builds on this code. The audit is in this conversation's 2026-11-10
transcript.

**Architecture:**
- Correctness moves from in-process queue ordering to the database. A turn claims its thread under
  the thread stream's exclusive lock, using a per-turn document projected inline.
- The queue still orders the common case.
- Endpoints become one per file.
- First-run setup becomes a link printed in the log.

**Tech stack:** .NET 10, WolverineFx 6.64 (HTTP, durable partitioned local queues), Marten 9.59,
SignalR, Vue 3 + shadcn-vue, xunit.v3 on MTP, Vitest, Playwright.

**Spec:** No separate document. These decisions are the spec, all approved by Jeff on 2026-11-10:

1. **Turn timeout.** Wolverine's default 60 s execution timeout must not cap turns. The turn's own
   limit (`TurnSettings.Timeout`, 120 s) governs.
2. **Turn idempotency.** The check is O(1), scoped to the turn, and runs under the thread lock
   together with `TurnStarted`. It replaces the five unscoped `QueryRawEventDataOnly` scans.
3. **Correctness does not depend on the queue.** Two `RunTurn`s for the same thread running at the
   same moment on any node must not overlap: one runs, the other waits and retries. The app is still
   officially single-node. `DurabilityMode.Solo` is set explicitly, the README says so, and it
   names what scaling out needs (`GlobalPartitioned` with a broker, plus a SignalR backplane).
   Partition slots go from 4 to 16.
4. **Membership checks.** Streamed deltas check room membership once per turn, refreshed at most
   every second and dropped on `RoomPeopleChanged`. Every other send keeps its full send-time
   check.
5. **Finished replies.** A finished reply is not thrown away because its commit hit a lock. The
   commit retries on its own.
6. **The history reader.** It pre-filters in SQL to records that could possibly be visible, and the
   in-memory `VisibilityPolicy` check stays the authority. Only the reader may query
   `MessageRecord` collections, and a test enforces that.
7. **Minor fixes.** `ConversationThread.RoomId` gets an index. A stream lock conflict on an HTTP
   endpoint returns 409, not 500.
8. **Layout.** One HTTP endpoint per file, with the request and response records that only it uses
   in the same file.
9. **Public URL.** `Porchlight:PublicUrl` is required: the app refuses to start without it and says
   why. The passkey `ServerDomain` defaults to its host. The hard-coded
   `porchlight.homelab.familytimeoverland.org` default is removed.
10. **Setup link.** At first start the log prints `{PublicUrl}/setup#token=<secret>`. The setup page
    takes the token from the fragment, strips it from the address bar, and asks only for the circle
    name and the admin's name. `docker compose exec core dotnet Porchlight.Web.dll setup-link`
    reprints the link. With no fragment, the page says where to find the link. There is no token
    field.

**Not in scope:** the step-based turn (the audit's finding 1, the first design decision of M1b);
`GlobalPartitioned`; a Redis backplane; public-release items (git remote, CI, generic docs, security
pass).

## Global constraints

- Branch `chore/critter-cleanup`, cut from `feat/m1a-foundation` at 0d35a9e. `main` holds only docs,
  so this stacks on the feature branch, and Jeff knows that. Never push, merge or deploy.
- Read the relevant `~/.claude/skills/` skill before changing Wolverine or Marten code; each task
  names its skills.
- Every behaviour change gets a test that fails first. "A test that cannot fail on the bug it is
  named for is a finding, not a nit."
- API keys come from config only. "Jules" appears only in seed data and tests.
- No behaviour change for people using the app, apart from the setup page and the required
  `PublicUrl`.
- Suites:
  - `.NET`: `dotnet test --solution Porchlight.slnx` (all green, 177 at the start);
  - web: `cd web && pnpm test` (exit code 0, not just "passed");
  - e2e: `cd web && pnpm e2e`.

## Review focus

1. **Crash mid-turn, then redelivery.** Expected: the redelivered turn waits until the lease runs
   out, then closes the old turn as interrupted. It never answers twice and never blocks the thread
   forever. (Task 3.)
2. **Event data written before this change.** Expected: a `TurnStarted` stored without `At`, and
   turns with no `TurnRecord` document, still behave. A started-but-unfinished turn with no time is
   treated as expired. Existing threads keep working after deploy. (Task 3.)
3. **A person removed during a streamed reply.** Expected: they stop getting deltas within about a
   second, and get no `messagePosted` or `turnCompleted` at all. (Task 5.)
4. **The setup link opened after setup is done, or the fragment missing.** Expected: a clear
   message and a route to sign in. The token never appears in a server log line other than the
   first-run one. (Task 9.)
5. **A misconfigured `PublicUrl`** (missing, not absolute, `http` on a non-localhost host).
   Expected: a startup error naming the setting. Plain `http://localhost` is allowed, for dev and
   e2e. (Task 8.)

---

### Task 1: One endpoint per file

**Skills:** critterstack-arch-vertical-slice-fundamentals, wolverine-http-fundamentals.

**Files.** Split these, keeping the existing folders:
- `src/Porchlight.Web/Auth/PasskeyEndpoints.cs` (6)
- `Chat/ThreadEndpoints.cs` (5)
- `Admin/PeopleEndpoints.cs` (3)
- `Admin/AgentEndpoints.cs` (3)
- `Admin/AdminListEndpoints.cs` (3)
- `Setup/SetupEndpoints.cs` (2)
- `Chat/RoomEndpoints.cs` (2)
- `Admin/RoomAdminEndpoints.cs` (2)

Naming:
- Each endpoint class goes in `<EndpointClassName minus "Endpoint">.cs`, for example
  `Chat/PostMessage.cs` holds `PostMessageEndpoint` and its `PostMessage` / `MessageAccepted`
  records.
- Records shared by several endpoints get their own file named after the record: `ThreadView`,
  `MessageView`, `Messages`, `AuthorNames` (→ `Chat/AuthorNames.cs`), `MeResponse`, `AgentView`,
  `RoomView`, `Names`, `SetupLock`.

**Interfaces:** none change: same class names, namespaces and routes.

- [ ] **Step 1.** Move the code without editing it. Text inside a moved class must be byte-identical
  apart from the `using` lines.
- [ ] **Step 2.** Add `tests/Porchlight.Web.Tests/LayoutTests.cs` with
  `each_http_endpoint_lives_in_its_own_file`. It scans `src/**/*.cs` (skipping `bin`/`obj`) and
  asserts that no file contains more than one `[Wolverine(Get|Post|Put|Delete|Patch)` attribute.
  Run it on the old tree first (`git stash` or check out the base): it must FAIL and list the 8
  files. On the new tree it must PASS.
- [ ] **Step 3.** Run the full .NET suite. Expected: 178/178.
- [ ] **Step 4.** Commit: `refactor: one HTTP endpoint per file`.

### Task 2: The turn's execution timeout

**Skills:** wolverine-handlers-fundamentals, wolverine-messaging-resiliency-policies (execution
timeouts).

**Files:**
- Create `src/Porchlight.Web/RunTurnTimeoutPolicy.cs`.
- Modify `Program.cs`, `src/Porchlight.Agent/Turns/RunTurn.cs`.
- Test `tests/Porchlight.Web.Tests/Api/TurnTests.cs`.

**Interfaces:**
- `TurnSettings.Timeout` is read from `Porchlight:Turns:TimeoutSeconds` (default 120). Bind it the
  way `EngagementSettings` is bound.
- Add `public static TimeSpan Lease(TimeSpan timeout) => timeout + TimeSpan.FromSeconds(60);` to
  `TurnSettings`. Task 3 uses it.
- `RunTurnTimeoutPolicy(int seconds) : IHandlerPolicy` sets `ExecutionTimeoutInSeconds = seconds`
  on the chain whose `MessageType == typeof(RunTurn)`. It is registered in `UseWolverine` with
  `TurnTimeoutSeconds + 30`.

- [ ] **Step 1: failing test.** `run_turn_handler_outlives_the_turn_timeout`: resolve
  `IWolverineRuntime`, get the `RunTurn` handler chain
  (`runtime.Options.HandlerGraph.ChainFor<RunTurn>()`), and assert
  `chain.ExecutionTimeoutInSeconds` is not null and is greater than
  `TurnSettings.DefaultTimeout.TotalSeconds`. Run it. Expected: FAIL (null, which falls back to the
  60 s default).
- [ ] **Step 2.** Implement. If `ExecutionTimeoutInSeconds` isn't the 6.64 property name, read the
  skill or the package's XML docs. Record the name you used as a ruling.
- [ ] **Step 3.** Run the test, then the full suite. Expected: PASS, all green.
- [ ] **Step 4.** README: document `Porchlight:Turns:TimeoutSeconds` next to the engagement
  settings. Commit: `fix: turns are no longer cut off by Wolverine's 60 s default`.

### Task 3: Claim the turn under the thread lock (idempotency and no overlap)

**Skills:** marten-aggregate-handler-workflow, critterstack-troubleshooting-concurrency,
marten-projections-multi-stream, wolverine-messaging-handler-idempotency,
wolverine-messaging-endpoint-modes.

**Files:**
- Create `src/Porchlight.Core/Rooms/TurnRecord.cs`.
- Modify `ThreadEvents.cs` (`TurnStarted`), `RunTurnHandler.cs`, `Program.cs`, `README.md`.
- Test `tests/Porchlight.Web.Tests/Api/TurnClaimTests.cs`.

**Interfaces (produced):**
- `TurnStarted(Guid TurnId, Guid Speaker, string Agent, Guid TriggerMessageId, TurnMode Mode = Required, DateTimeOffset? At = null)`.
  New writes always set `At` from `TimeProvider`.
- `enum TurnStatus { Queued, Started, Completed, Failed, Passed, Skipped }`.
- `TurnRecord { Guid Id (turn id), Guid ThreadId, string Agent, TurnStatus Status, DateTimeOffset? StartedAt }`.
  An inline multi-stream projection keyed by turn id, built from `TurnQueued`, `TurnStarted`,
  `TurnCompleted`, `TurnFailed`, `TurnPassed` and `TurnSkipped`. Give the events a shared
  `ITurnEvent { Guid TurnId }` and use `Identity<ITurnEvent>(e => e.TurnId)`.
- `RunTurnHandler` replaces its idempotency block and its optional-skip block with one
  `ClaimAsync`. It opens one `LightweightSession`, calls `FetchForExclusiveWriting<ConversationThread>`
  on the thread, and decides as follows. Each outcome is a single `SaveChangesAsync`.

```
record = Load<TurnRecord>(turn)
if record.Status in {Completed, Failed, Passed, Skipped}: return Done        // a repeat
if record.Status == Started:
    if record.StartedAt is null or now - StartedAt >= Lease: append TurnFailed(turn,"interrupted"); notify as today; return Done
    else: return RetryAfter(StartedAt + Lease - now)                         // maybe running elsewhere
active = thread.ActiveTurn
if active is not null and active != turn:
    a = Load<TurnRecord>(active)
    if a is null or a.StartedAt is null or now - a.StartedAt >= Lease: append TurnFailed(active,"interrupted")   // free the thread
    else: return RetryAfter(1 s)                                             // another turn is running
if optional: not-engaged / superseded checks as today → append TurnSkipped; return Done
append TurnStarted(..., At: now); return Claimed
```

- `RetryAfter(d)` makes the handler return `RunTurn` (the same message) `.DelayedFor(d)` as a
  cascade, with no events. A turn that only ever waited writes nothing.

**Queue changes in `Program.cs`:**
- `opts.Durability.Mode = DurabilityMode.Solo;` with a comment pointing at the README section.
- Partition slots go from 4 to 16.

**README:** a "Running more than one instance" section:
- turns are safe on any node because of the lock;
- order is best effort across nodes;
- scaling out needs `GlobalPartitioned` with a broker for ordering, and a SignalR backplane.

**Tests.** Each one seeds events directly, as `interrupted_turn_is_closed_not_rerun` does, and calls
`f.Host.InvokeMessageAndWaitAsync(new RunTurn(...))`, which bypasses the partitioned queue.

- [ ] **Step 1: write the failing tests.**
  - `a_second_turn_waits_while_another_is_running`: seed `TurnStarted(A, At: now)` with no ending;
    invoke `RunTurn` B. Assert:
    - no model call;
    - no `TurnStarted` for B;
    - the tracked session has exactly one scheduled `RunTurn` B.
  - `a_stale_active_turn_is_closed_and_the_next_one_runs`: seed `TurnStarted(A, At: now - Lease - 1 s)`;
    invoke B. Assert:
    - `TurnFailed(A, "interrupted")`;
    - B completes;
    - one model call.
  - `a_repeat_of_a_running_turn_waits_out_the_lease`: seed `TurnStarted(B, At: now)`; invoke B.
    Assert no `TurnFailed` and one scheduled `RunTurn` B. This replaces the old behaviour, which
    closed it at once.
  - `a_turn_started_before_this_change_has_no_time_and_counts_as_expired`: seed
    `TurnStarted(B)` with `At` null; invoke B. Assert `TurnFailed(B, "interrupted")` and no model
    call.
  - `idempotency_is_scoped_to_the_turn`: in thread X, seed a `TurnCompleted` for turn id T; in
    thread Y, invoke a `RunTurn` whose computed id differs. Assert it runs. Then re-invoke the
    completed one and assert no model call. This guards against matching by anything but the turn
    id.
  - Keep `interrupted_turn_is_closed_not_rerun`, but seed `At` older than the lease, so the test
    still means what its name says.

  Run them. Expected: the first three fail (today's code has no lease and no busy check). Record
  which fail and why.
- [ ] **Step 2.** Implement `TurnRecord`, the projection, `ITurnEvent`, `TurnStarted.At`,
  `ClaimAsync`, Solo mode and 16 slots. Remove every `QueryRawEventDataOnly` from `RunTurnHandler`.
- [ ] **Step 3.** Run the tests, then the full suite. Expected: all green, including
  `two_quick_messages_get_two_ordered_turns` and the optional-turn tests.
- [ ] **Step 4.** Mutation check. Break each rule once and confirm its test fails: delete the
  `ActiveTurn` busy check; change `>=` Lease to `> 0`. Restore. Commit:
  `fix: turns claim their thread under the stream lock; idempotency by turn document`.

### Task 4: A finished reply survives a lock conflict

**Skills:** critterstack-troubleshooting-concurrency, wolverine-messaging-resiliency-policies.

**Files:**
- Create `src/Porchlight.Agent/Turns/CommitRetry.cs`.
- Modify `RunTurnHandler.cs`.
- Test `tests/Porchlight.Core.Tests/CommitRetryTests.cs` (or wherever Agent unit tests live).

**Interfaces:**
`static Task CommitRetry.RunAsync(Func<Task> commit, IReadOnlyList<TimeSpan> delays, TimeProvider clock, CancellationToken ct)`.
- It retries only on `Marten.Exceptions.StreamLockedException` and
  `JasperFx.ConcurrencyException`, once per delay, then rethrows.
- Production delays: 0.2, 0.5, 1, 2, 4 s.

- [ ] **Step 1: failing tests.**
  - `retries_a_locked_commit_until_it_succeeds`: a commit that throws `StreamLockedException`
    twice and then succeeds. Expect 3 calls and no exception.
  - `gives_up_after_the_last_delay`: always throws. Expect `delays.Count + 1` calls, then the
    exception.
  - `does_not_retry_other_errors`: throws `InvalidOperationException`. Expect 1 call.

  Use `FakeTimeProvider`, or delays of zero. Construct the exception with whatever public
  constructor it has; if there is none, a ruling decides how. Run. Expected: FAIL (the type
  doesn't exist).
- [ ] **Step 2.** Implement. In `RunTurnHandler`, move the final `posted + TurnCompleted` append
  (both the optional and the required branch) out of the `try` that turns errors into
  `TurnFailed`, and wrap it in `CommitRetry.RunAsync`. If it still fails after retries, append
  `TurnFailed(turn, "could not save the reply")`, still with `CancellationToken.None`, and log at
  Error.
- [ ] **Step 3.** Run the tests, then the full suite. Expected: PASS, green. Commit:
  `fix: a finished reply retries its commit instead of being discarded`.

### Task 5: Membership check once per turn for streamed deltas

**Skills:** wolverine-integrations-signalr (to confirm the hand-written notifier still holds).

**Files:**
- Create `src/Porchlight.Web/Chat/RoomMembershipCache.cs`.
- Modify `HubTurnNotifier.cs`, `Program.cs`, and the `RoomPeopleChanged` handler.
- Test `tests/Porchlight.Web.Tests/Api/RoomMembershipCacheTests.cs`.

**Interfaces:** `RoomMembershipCache(Func<Guid, CancellationToken, Task<IReadOnlySet<Guid>?>> load, TimeProvider clock)`,
a singleton with:
- `Task<IReadOnlySet<Guid>?> GetAsync(Guid roomId, CancellationToken ct)`, which reloads when its
  entry is older than `MaxAge = 1 s`;
- `void Evict(Guid roomId)`.

Only `Delta` uses it. `TurnStarted`, `TurnCompleted`, `TurnFailed`, `MessagePosted` and
`ListeningChanged` keep loading the room on each send. The `RoomPeopleChanged` handler calls
`Evict`.

- [ ] **Step 1: failing tests.** Use a counting loader and `FakeTimeProvider`:
  - `many_gets_within_a_second_load_once`: 100 gets, 1 load;
  - `an_entry_older_than_a_second_reloads`;
  - `evict_forces_a_reload`;
  - `a_missing_room_is_not_cached`: the loader returns null twice, giving 2 loads.

  Run. Expected: FAIL (no type).
- [ ] **Step 2.** Implement it and wire it into `Delta`.
- [ ] **Step 3.** Run the full suite; the `HubTests` membership tests must stay green. Mutation:
  make `Delta` use the cache with no `Evict` in the `RoomPeopleChanged` handler and run
  `removed_member_stops_receiving_messages`. Note whether it fails; if it can't, add a test that
  removes a member mid-stream (gate the fake model after its first chunk) and asserts no delta
  reaches them after the eviction. Commit: `perf: streamed deltas check membership once per turn`.

### Task 6: The history reader pre-filters in SQL; one read path is enforced

**Skills:** marten-advanced-indexes-and-query-optimization, critterstack-troubleshooting-linq.

**Files:**
- Modify `src/Porchlight.Core/Rooms/MartenConversationReader.cs` and `Program.cs` (index).
- Tests: `tests/Porchlight.Web.Tests/Leak/` (reader) and `LayoutTests.cs` (guard).

**The rule.** The pre-filter must be a superset of what `VisibilityPolicy.UsableFor` accepts, so it
never hides a usable record. For audience A in circle C, a record passes when:

```
Scope ∈ { "circle:{C}" }
      ∪ { "room:{R}" : every p in A is in C.RoomMembers[R] }
      ∪ { "person:{p}" : A == {p} }
   OR SharedWith is non-empty
```

`VisibilityPolicy` is still applied to every row returned. Use Marten's `IsOneOf` for the scope
set and `SharedWith.Any()` for the shares. Add an index on `MessageRecord.Scope`, or confirm that
`(ThreadId, Version)` plus the filter is enough and record a ruling.

- [ ] **Step 1: failing tests.**
  - `reader_skips_invisible_records_without_paging_through_them`: seed 450 `person:{amanda}`
    records followed by 3 room records, and read for {Jeff} with `last = 3`. Assert:
    - the 3 room records come back;
    - the query count is 1. Count with a Marten `IDocumentSessionListener`, or an
      `opts.Logger` counter registered in the test host.

    Today it pages 3 times.
  - Superset guard, `prefilter_never_hides_a_usable_record`: a table of visibility cases. Cover
    each scope kind × shared/unshared × audience of 1 or 2, plus a tag rule. Assert the reader's
    output equals `history.Where(UsableFor)` computed in memory.

  Run. Expected: the first FAILs (3 queries); the second passes before and after, as the guard.
- [ ] **Step 2.** `single_read_path_for_message_records` in `LayoutTests`: no file under `src/`
  except `MartenConversationReader.cs` contains `Query<MessageRecord>`. Load by id is allowed. It
  should pass today; prove it can fail by adding a `Query<MessageRecord>` line in a scratch copy
  and running it.
- [ ] **Step 3.** Implement the pre-filter and run the full suite, including all `Leak/` tests.
  Commit: `perf: history reader filters visibility candidates in SQL`.

### Task 7: Minor fixes: RoomId index and 409 on lock conflict

**Skills:** wolverine-http-marten-integration, critterstack-troubleshooting-concurrency.

**Files:** `Program.cs`, `tests/Porchlight.Web.Tests/Api/RoomTests.cs` or a new
`ConcurrencyTests.cs`.

- [ ] **Step 1: failing test.** `a_locked_thread_answers_409_not_500`:
  - a test session holds `FetchForExclusiveWriting` on the thread, uncommitted;
  - POST a message from another request;
  - expect 409;
  - dispose the holder.

  First check how Marten 9.59 acquires the lock (NOWAIT or a wait-then-timeout). If it waits, set
  the test host's lock timeout low, or record a ruling on how the conflict is provoked. Run.
  Expected: FAIL with 500.
- [ ] **Step 2.** Add `opts.Policies` / `MapMartenConcurrencyFailuresToConflict()` (check the
  method and its exception coverage in the skill), and
  `opts.Schema.For<ConversationThread>().Index(t => t.RoomId)`.
- [ ] **Step 3.** Run the full suite. Commit: `fix: lock conflicts answer 409; index threads by room`.

### Task 8: Required `Porchlight:PublicUrl`

**Files:**
- Create `src/Porchlight.Web/PublicUrl.cs`.
- Modify `Auth/IdentitySetup.cs`, `Program.cs`, `deploy/.env.example`, `README.md`,
  `web/e2e/start-host.sh`, `tests/Porchlight.Web.Tests/PorchlightFixture.cs`.
- Test `tests/Porchlight.Web.Tests/Api/PublicUrlTests.cs`.

**Interfaces:**
- `sealed record PublicUrl(Uri Value)`, with a `static PublicUrl Read(IConfiguration config)`
  that throws `InvalidOperationException` when the setting is wrong. The messages are fixed:
  - missing: `"Porchlight:PublicUrl is not set. Set it to the address people open Porchlight at, for example https://porchlight.example.org."`
  - not absolute: `"Porchlight:PublicUrl must be an absolute address, for example https://porchlight.example.org."`
  - `http` on a host other than `localhost`: `"Porchlight:PublicUrl must use https (passkeys need it); only localhost may use http."`
- Registered as a singleton.
- `ServerDomain` = `Porchlight:Passkeys:ServerDomain` if set, otherwise `PublicUrl.Value.Host`.
- Remove `IdentitySetup.DefaultServerDomain`.

- [ ] **Step 1: failing tests.**
  - Pure tests of `Read` for the three errors and two valid cases: `https://x.example`, and
    `http://localhost:5180`.
  - `passkey_domain_defaults_to_the_public_url_host`: resolve `IOptions<IdentityPasskeyOptions>`
    in the fixture host, with `PublicUrl = https://porchlight.test`. Expect `porchlight.test`.

  Run. Expected: FAIL (no type).
- [ ] **Step 2.** Implement. Fixture: `Porchlight:PublicUrl = https://porchlight.test`. e2e:
  `Porchlight__PublicUrl=http://localhost:$port`. `.env.example`: a required, uncommented
  `Porchlight__PublicUrl=https://porchlight.example.org`, with the `ServerDomain` line kept as an
  optional override. Run a `grep -r familytimeoverland src web/src deploy/.env.example`. Expected: no
  hits (`traefik-porchlight.yml` is Jeff's deploy file and may keep his host).
- [ ] **Step 3.** Run the full .NET suite and e2e. Commit:
  `feat: Porchlight:PublicUrl is required; passkey domain follows it`.

### Task 9: The setup link

**Skills:** wolverine-http-fundamentals. JasperFx commands: the app already runs through
`RunJasperFxCommands(args)`; check the critterstack command-line skill for how a custom command is
registered.

**Files:**
- Modify `Setup/SetupToken.cs`, `web/src/features/setup/pages/SetupPage.vue`, `web/e2e/porchlight.spec.ts`.
- Create `Setup/SetupLinkCommand.cs`.
- Update `README.md` and `deploy/` notes.
- Tests: `SetupTokenTests.cs`, `web/src/features/setup/*.spec.ts`.

**Interfaces:**
- `SetupToken.Link(PublicUrl url, string token) => $"{url.Value.GetLeftPart(UriPartial.Authority)}/setup#token={token}"`.
  `Issue()` logs `"Open this link to set up Porchlight: {Link}"` once, at Warning, in place of the
  bare token. The 0600 token file stays the source of truth.
- `SetupLinkCommand` (JasperFx command `setup-link`):
  - It reads `Porchlight:DataDir`, `{DataDir}/setup-token` and `PublicUrl`, prints the link, and
    exits 0.
  - When setup is done, or the file is missing, it prints
    `"No setup link: Porchlight is already set up, or hasn't started yet."` and exits 1.
  - It must not start the web host or the Wolverine runtime.
- The `/api/setup` request body is unchanged (`token`, `circleName`, `adminDisplayName`); only the
  page changes.
- `SetupPage.vue`:
  - On mount it reads `token` from `location.hash`, then calls
    `history.replaceState(null, '', '/setup')`.
  - With no token it shows an `Alert`: "Open the setup link from the server log. To print it
    again, run `docker compose exec core dotnet Porchlight.Web.dll setup-link`." It shows no form
    fields.
  - The token field is removed.
  - The 403 message becomes "That setup link has expired or isn't valid. Print a new one with
    `setup-link`."

- [ ] **Step 1: failing tests.**
  - .NET `setup_link_uses_the_public_url_and_a_fragment`: `Link(https://p.example, "abc")` gives
    `https://p.example/setup#token=abc`.
  - `issue_logs_the_link_not_a_bare_token`: a capturing logger; one entry, containing `/setup#token=`.
  - `setup_link_command_prints_the_link_from_the_token_file` and
    `setup_link_command_says_so_after_setup`: run the command class directly against a temp
    `DataDir`.
  - Vitest:
    - `reads_the_token_from_the_fragment_and_clears_it`: set `location.hash`, mount, submit.
      Assert `completeSetup` was called with the token and `history.replaceState` was called.
    - `without_a_link_it_explains_where_to_find_one`: no hash. The alert text is shown and there
      are no inputs.
  - e2e: navigate to `/setup#token=e2e-setup-token` in place of filling the token field.

  Run. Expected: FAIL.
- [ ] **Step 2.** Implement.
- [ ] **Step 3.** Run the full .NET suite, `pnpm test` (exit 0) and `pnpm e2e`. Commit:
  `feat: first-run setup by link instead of a pasted token`.

### Task 10: Deploy notes (no deploy)

- [ ] Add `Porchlight__PublicUrl=https://porchlight.homelab.familytimeoverland.org` to the deploy
  checklist in the README's APPSVR2 section, or the ledger. APPSVR2's `.env` currently has no
  `ServerDomain` line and relies on the removed default, so the next deploy needs that line before
  `compose up`. Don't touch the server; Jeff approves the deploy separately.
- [ ] Run all three suites one last time. Ledger the counts.
