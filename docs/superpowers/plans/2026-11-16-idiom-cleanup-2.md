# Wolverine Idiom Cleanup, Tier 1 and 2

> **Status: plan only, not started.** Written 2026-11-16 from `origin/dev` `e38c398`. `src` is unchanged at `983ff8e`,
> which only adds the PR template. Sources: the owner's return-type house rule (2026-11-16) and its evidence skill
> `~/.claude/skills/wolverine-http-return-types`, compiled and run against WolverineFx.Http 6.64.0; the two idiom audits of
> `origin/dev` (A, the HTTP layer and Program.cs; B, handlers, Marten and tests; findings cited as "A H1", "B H4"); and
> the idiom gate `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md`.

> **For agentic workers:** use superpowers:subagent-driven-development. Use one implementer per task, each in a fresh
> worktree from a freshly fetched `origin/dev`, with one PR to `dev` per task (or per folder in the Tier 1 rollout).

## Rules every task carries

- **Idiom gate.** Paste Block 1 of `idiom-gate.md` into the implementer brief and Block 2 into the review prompt. The
  implementer reads the skills the task names, cites a skill and section for every Wolverine/Marten shape used, and
  marks each departure `// Idiom deviation: <why>`. The reviewer gives an **Idiom verdict**. The PR fills in the
  template's "Wolverine idiom review" section (`.github/pull_request_template.md`). No merge until someone other than
  the author has filled it in. A skill outranks this plan: where they differ, amend the plan.
- **Mutation proofs sized to risk.** The gates and the caller/room middleware get full proofs: every named mutation is
  run, and each RED names the test that caught it. Persistence and concurrency get full proofs plus an Opus review. The
  rest are sampled: one named mutation per file changed.
- **Return types: the three decided defaults** (owner, 2026-11-16).
  1. An empty 403/404 refusal becomes the fixed RFC problem body, e.g.
     `{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.5","title":"Not Found","status":404}`. It is the same for
     every request with that status, so it leaks nothing an empty body did not. ASP.NET authorization-policy 403s stay
     empty, because they are not ours.
  2. A verdict decided inside a locked write keeps `IResult`, with a `// Idiom deviation:` comment, and uses the shared
     refusal bytes.
  3. A 201/202 becomes `CreationResponse`/`AcceptResponse`. These add a `url` field to the body; the field is additive,
     and the web client ignores it.
  Everywhere else: a refusal is `ProblemDetails` from `Validate`/`Load`; a fixed success is the record, `void`,
  `[EmptyResponse]` or `CreationResponse`/`AcceptResponse`; a status chosen after the write is `int` /
  `(int, OutgoingMessages)`. `IResult` stays only for a file or stream, raw non-resource content, or default 2.
- **Verified traps** (from the skill): a `ProblemDetails` returned from the **main** method answers 200 and still sends
  its cascades. `int` from `Validate` is silently ignored (fail-open). A `null` `ProblemDetails` throws (500). A
  `ProblemDetails` with no `Status` answers 500. Continuing is `WolverineContinue.NoProblems`, by reference.

## Showcase (already exemplary; point readers here)

Pure endpoints returning side effects: the room-lifecycle endpoints return `RoomChange : IMartenOp` with `OutgoingMessages`
under `[EmptyResponse]`, alongside `Storage.*`, `MartenOps.StartStream` and `SkillChangeOp`. `Validate`, `ProblemDetails`
and `[Entity]` together: CreateAgent, PutProvider, DeleteProvider, CreatePerson, Setup. Projections: the
self-aggregating `ConversationThread`, and the stream-segmenting `TurnRecordProjection`. `ThreadCloser.Close`, a pure
decision tested with `StubEventStream`. Handlers that cascade: `DeleteThreadHandler` (`OutgoingMessages`, `DelayedFor`,
a redacting `OnException`). A versioned `[MessageIdentity]` on every durable message, and deterministic ids.
`CritterStackDefaults` with Static codegen, and authorization that fails closed. Tests on real Postgres with
`TrackActivity` and no mocking library, plus architecture tests.

## Inventory (`origin/dev`, `git grep` on `src`)

- **`IResult` in 43 files.** They fall into four classes.
  - **A, constant-status success:** SignOut (`void`); PasskeySignIn (`int`); AdminRevokeStandingApproval
    (`(int, OutgoingMessages)`); the `Post` of CreateSharedRoom and StartThread (`CreationResponse`, default 3).
    **Amended by Task 1.3's Chat PR (review 1, 2026-11-16):** RevokeStandingApproval is not `int`: an `int` 404 is empty,
    against default 1. It became the aggregate handler workflow (`[WriteAggregate("ruleId", Required = false)]`, a
    `Validate` that answers the fixed 404, and the method returning the `StandingApprovalRevoked` event under
    `[EmptyResponse]`; skill marten-aggregate-handler-workflow). The `Post` of SendAway moved to class D (below).
  - **B, gate/verdict tuples, the `(IResult, …)` loaders in 21 files:** RoomAccess and its 14 callers; the
    DeleteRoom/DeleteThread loaders; the four skill acts (`Validate` becomes `(ProblemDetails, SkillChange?)`, verified);
    and `ValidateAsync` in CreateSharedRoom.
  - **C, refusals pinned as an empty body (default 1).** Test pins: `WireSurfaceTests.cs:275,350,393`,
    `RunningTurnsTests.cs:289,291`, `ChatDeleteTests.cs:409`, `ThreadCloseTests.cs:314,342`. Unit tests coupled to the
    `IResult` types: `GateLoaderTests`, `RoomEndpointDecisionTests`, `ThreadEndpointDecisionTests`, `DecisionTestData`.
    `NotBodyTests.cs:46-63,134` must exclude `ProblemDetails` the way it excludes `IResult`. Web client: only
    `web/src/shared/api/client.ts:22-30` reads a body (`detail || title || statusText`), and status-only checks are
    unaffected. Error lines that show `e.message` for a 403/404 now read "Forbidden"/"Not Found".
  - **D, keeps `IResult`:** FetchArtifact and Download{Room,Thread,Zip} (streams); PasskeyRegisterOptions,
    PasskeySignInOptions, PasskeyRegister and Invites (raw WebAuthn content); default 2: ApprovalDecisions with
    Grant/Deny, CheckpointView with Undo/Redo, the `Post` of PostMessage and of SendAway (amended by Task 1.3's Chat PR:
    its 404 for a chat closed while it waited for the lock is decided inside the lock, and as `(int, OutgoingMessages)`
    it would be empty while the gate's 404 for the same chat carries the fixed body), the `Delete` of DeleteRoom/DeleteThread. Out
    of scope because they are not Wolverine.HTTP: `Meshstead.Sandbox/SandboxApi.cs` (Minimal API) and `Program.cs:346-360`
    (replaced by Task 2.3).
- **`LoadCallerAsync(user, ct)` by hand at 43 call sites in 41 files (A H1).** `OrgPersonHandler`
  (`Auth/OrgAuthorization.cs:24`) has already read the same `Person`. Seven Wolverine routes are `[AllowAnonymous]`:
  `POST /api/auth/signout`, `/api/auth/passkey/{register,register/options,signin,signin/options}`, `/api/setup`, and
  `GET /api/setup/status`.
- **Room/chat gates (A H2):** 34 endpoints. 21 writes gate in `LoadAsync`; 13 reads gate inline in the body:
  ReadMessages, ListApprovals, ListCheckpoints, ListFiles, ListThreads, FetchArtifact, CheckpointView, ApprovalDecisions,
  RoomLoss, ThreadLoss, DownloadRoom, DownloadThread, ListRoomNotices.

## Tier 1: the shapes every new endpoint inherits (do these first, in this order)

**Task 1.0: spike the caller middleware (A H1). No main code.** Opus. The exact brief is below. It gates Tasks 1.2-1.4.

**Task 1.1: `RejectUnparseableQueryValues = true` (A M2).** Sonnet. Sampled proofs. It touches `Program.cs:374` and
adds one test file, and lands **before** Task 1.2 because both edit that lambda. A non-empty value that does not parse
(`?last=abc`, `?days=x`, `?hidden=maybe`, `?workspace=x`, `?clearWorkspace=yes`) gets a 400 `ProblemDetails` naming the
parameter, plus a well-formed control. An **empty** value (`?hidden=`, `?workspace=`, `?clearWorkspace=`) is read as
missing and takes the default (200); only an unparseable non-empty value is a 400. The routes affected are seven:
`last` (messages), `days` (usage), `hidden` (thread list), `workspace` (room download, thread download, thread loss),
`clearWorkspace` (thread delete). `RoomLoss` has no query value, `GrantApproval`'s `mode` is a string, and the sandbox
routes are Minimal API. Observed body: `{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"Invalid
query string value","status":400,"detail":"Query string parameter 'days' has the value 'x' which cannot be parsed to the
expected type int","parameter":"days"}`. Mutation: turn it off, and every 400 row goes red. Skill:
`wolverine-http-fundamentals`, "Unparseable query values bind the default". The 400 for a malformed query is new on the
wire.

**Task 1.2: the shared pieces: caller middleware, one gate, `Refusals`.** Opus. Full proofs. Expand-only: the old
helpers stay until Task 1.4, so the build and every route keep working.
- `Auth/CallerMiddleware.cs`, registered once in `MapWolverineEndpoints` as the spike recorded.
  **Amended from the Task 1.0 spike (2026-11-16, `.superpowers/sdd/2026-11-16-idiom-cleanup-2/spike-caller-middleware.md`).**
  The predicate written above, `chain => !<allows anonymous>`, does **not** compile: 17 chains on `origin/dev` have a
  before-method that returns a `Person` (the 13 `RoomAccess.{Managed,Member,MemberOfThread}Async(user)` callers,
  TransferRoom, SetRoomPeople, Share/UndoSkillChange, CreateSharedRoom), and a second `Person` is a second local named
  `person` (CS0128 in `codegen test`). The registration is predicate B:
  ```csharp
  opts.AddMiddleware(typeof(CallerMiddleware), CallerMiddleware.AppliesTo);
  public static bool AppliesTo(HttpChain chain) =>
      !IsAnonymous(chain)                                   // chain.HasAttribute<AllowAnonymousAttribute>(): method or class
      && TakesTheCaller(chain)                              // the method, or a Before*/Load*/Validate* of its class, has a Person parameter
      && !SuppliesItsOwnCaller(chain);                      // rollout bridge: no before-method of its class returns a Person (bare, Task/ValueTask, tuple)
  ```
  With the bridge, Task 1.2 changes **no** generated chain (all 95 files byte-identical before and after; the middleware is
  on none), and each file picks the middleware up when Task 1.3 converts it, with no edit to `Program.cs`.
  `TakesTheCaller` also keeps the read off the eight authenticated routes that never need a caller. `HasAttribute` reads
  the method and the class, not endpoint metadata, so a graph test (`CallerMiddlewareTests`) holds the predicate's idea of
  anonymous to the `IAllowAnonymous` metadata the authorization middleware reads, and pins the chains that carry the
  middleware (`Converted`, empty here; each Task 1.3 PR adds its routes). The predicate itself is tested on chains built
  with `HttpChain.ChainFor` from fixture classes (anonymous method and class, a caller taken in the method, `LoadAsync` or
  `Validate`, and each bridge shape).
- **`[NotBody]` on every middleware-supplied `Person`**, in `LoadAsync`, `Validate` and the method. It matters only on a
  bodyless POST/PUT, where its absence stops the host at startup ("It's not currently legal in Wolverine to return ...
  the request type for an HTTP chain from middleware"); elsewhere nothing shows it is missing. `NotBodyTests` read only
  what the class's own loaders return, so they gain a rule: every `Person` an HTTP endpoint takes carries `[NotBody]`
  (with a fixture that proves the rule reports a missing one). Its `Loaded` now drops `ProblemDetails` as it drops
  `IResult`.
- **`[NotBody]` does not fail closed** (review 1 of Task 1.2). A chain that takes a `[NotBody] Person` that nothing
  supplies (the predicate left it out, or the route is anonymous) compiles, passes `codegen test`, starts and **runs with a
  blank caller**: Wolverine generates `var person = new Meshstead.Orgs.Person();` (empty `Id` and `OrgId`, role Member).
  What stands between a converted endpoint and that blank caller is the predicate and three guards in
  `CallerMiddlewareTests`, read from Wolverine's own view of each chain rather than the predicate's reflection: no route
  anonymous by endpoint metadata takes a `Person`; every chain whose woven calls or method take a `Person` has a woven call
  that creates one (the middleware, or its own loader); and no generated chain contains `new Meshstead.Orgs.Person()`
  (generated with JasperFx's `DynamicCodeBuilder` in a private host on a database the test creates and drops; generating on
  the shared host breaks it, as later first requests answer 500). The two graph guards each have a fixture control that
  proves the check can fail. The source guard's controls only show the code was generated: its pattern (which also takes
  `new Person()` and `global::` forms) has a test of its own, and a chain built outside the app's graph cannot stand in
  for a blank one (the generator refuses it as unresolvable), so the proof that it catches real output is the review's
  r2/r6/r11 rows. The predicate finds before-methods as Wolverine does,
  `MiddlewarePolicy.FilterMethods<WolverineBeforeAttribute>(chain, type.GetMethods(), MiddlewarePolicy.BeforeMethodNames)`,
  so `[WolverineBefore]` methods count and `[WolverineIgnore]` or messaging-scoped ones do not.
- `Refusals.cs`: `NotFound()`, `Forbidden()`, `Conflict(title)`, `BadRequest(title)`. Each returns a **new**
  `ProblemDetails` with `Status` set.
- In `RoomAccess`, new gates that take the middleware's `Person` and return `ProblemDetails` first:
  `ManagedAsync → (ProblemDetails, Room?)`, `MemberAsync → (ProblemDetails, Room?)`,
  `MemberOfThreadAsync → (ProblemDetails, ConversationThread?, Room?)`. These cover reads and writes. The thread is
  returned, so `ListRunningTurns.cs:58` stops re-reading it.
- A test constant per status for the exact problem body; unit tests use `ShouldBeSameAs(WolverineContinue.NoProblems)`.
  Done as `ProblemBodies.{Forbidden,NotFound,For(status)}`, checked against the bytes Wolverine's own `WriteProblems` writes
  with the test host's services (`ProblemWire`), since no route answers a bare 403/404 problem before Task 1.3.
- What the spike also found, for Task 1.3: the middleware runs first in the delegate, before the body read and the
  route parse, so a malformed body or a non-Guid id now costs one `Person` read before its 400/404; an endpoint whose
  hand load sat after `Validate` (CreateAgent) now reads the caller even when `Validate` refuses (1 read becomes 2). A
  `ProblemDetails` loader before an `IResult` `Validate` works, so a file may mix them while it converts.
- Skills: `wolverine-handlers-middleware` (passing data, the HTTP `AddMiddleware` predicate), `wolverine-http-fundamentals`,
  `wolverine-http-return-types`, `wolverine-handlers-railway-programming`.
- Mutations: (m1) the middleware applied to an anonymous route; (m2) an anonymous predicate that lets every route
  through; (m3) the gate answers `NoProblems` for a member who may not; (m4) 403 and 404 swapped; (m5) `Allowed` returns
  `new ProblemDetails()` rather than `NoProblems`; (m6) a refusal given `Title = room.Name`, which the exact-body pin
  must catch; (m7) the middleware reads the person from a query value rather than the claim. Added: (m8) a route made
  anonymous by convention (`ConfigureEndpoints(... AllowAnonymous())`), which the metadata graph test must catch; (m9)
  the bridge clause removed; (m10) a shared 404 instance; (m11) the chat not handed on; (m12) before-methods ignored by
  `TakesTheCaller`; (m13) tuples not unwrapped by `SuppliesItsOwnCaller`; (m14) `[NotBody]` dropped from a `Person`.

**Task 1.3: folder rollout.** One PR per folder, **in this order**: Lifecycle, Chat, Skills, Admin, Auth/Setup. Sonnet,
and Opus for Chat (the D2 files). Full proofs for each gate row. Each file is touched once and gets three changes:
(a) its hand `LoadCallerAsync` gives way to `[NotBody] Person caller`; (b) its inline gate moves into a `LoadAsync`
that uses the Task 1.2 gate; (c) its `IResult` becomes the defaulted shape (classes A/B/C above). The D files get
their comment and the shared refusal bytes.
- **Before running the tests**, add each converted route to `CallerMiddlewareTests.Converted` by intent (from the files
  the PR converts), never by copying what a failure printed: the list is the record of the PR's reach. Each folder PR also
  adds **one request-level test** that shows the caller arrives on a converted route (for example, the owner's rename
  passes and a member's answers 403 with `ProblemBodies.Forbidden`): until then nothing proves the registration line in
  `Program.cs` at request level (deleting it survives every Task 1.2 test, because no chain carries the middleware yet).
- Rewrite the folder's C pins to the exact-body constants, and add a refusal row for every read moved into `LoadAsync`.
  Keep `LoadAsync` declared before `Validate` (template note 18). **Exception (amended by Task 1.3's Chat PR, review 1):**
  a `Validate` that takes only request values (route, query, body), never a loaded one, may be declared before
  `LoadAsync` when the old behaviour was a 400 before the gate, so the order stays exact. Wolverine runs a class's
  before-methods in declaration order. Say so at the code, and pin the order with a test (GrantApproval's `mode`:
  `ChatCallerTests.an_unknown_grant_mode_is_a_400_before_the_gate`).
- Skills: as for Task 1.2, plus `wolverine-http-marten-integration` for the stream endpoints. Mutations per folder:
  m3/m4/m6 on one write and one read; `Validate` before `LoadAsync`; a moved read's gate removed (its row goes red).
- **Amended by Task 1.3's Skills PR (review 1, 2026-11-16):** the skill delete (`DELETE /api/skills/{skillId}`) stays 204 under
  `[EmptyResponse]`, returning its `SkillChangeOp`. The `TypedResults.Accepted((string?)null, view)` precedent is the room delete's
  202 (Lifecycle), not a rule for every delete. The skill acts gate through `SkillStore`'s own gate inside `LoadAsync`, never `[Entity]`
  (`ReadPathTests`; an explained departure from wolverine-handlers-declarative-persistence's "use `[Entity]` aggressively").
- **Amended by Task 1.3's Admin PR (2026-11-16; accepted by review 1):** AdminRevokeStandingApproval is not `(int,
  OutgoingMessages)` (an `int` 404 is empty, against default 1) and cannot be `[WriteAggregate]`: its route carries the rule's
  handle, the id comes from a query in the caller's org, `FromMethod` must return the id synchronously (6.64.0 refuses an async
  one at startup), and even a synchronous one could not read a loader's value, since a chain applies its parameter attributes (the
  `[WriteAggregate]` load) before it weaves the class's before-methods. Its `LoadAsync` finds the id and fetches the stream for writing (the fixed 404 for a handle that names nothing),
  `Validate` asks `StandingApprovalRevocation.Revocable`, and the method appends to the stream and returns `OutgoingMessages` under
  `[EmptyResponse]` (an `// Idiom deviation:` at the code). `StandingApprovalRevocation.RevokeAsync` (Chat) was left with no caller
  and is deleted, as is `RoomAccess.ArchivedRefusal()`.
  AdminProviderModels, missing from the inventory, answered an empty 404 by returning null; it gets a `ValidateAsync` with the
  fixed 404 (default 1). The writes the folder touches return `Storage.*` actions, and PutTagRules/PutRoomSettings read the org in
  a `LoadAsync` (PutTagRules' body-only `Validate` declared first, the exception above, pinned by
  `AdminCallerTests.the_tag_rules_check_the_body_before_reading_the_org`).
- The folders run **one after another**, not in parallel: `WireSurfaceTests`, `GateLoaderTests` and `NotBodyTests` are
  shared, and every folder edits them. UpdateAgent, AgentPlatformPrompt, ReissueInvite and PrivateRoom get only change
  (a) here. Their loading and refusals are Task 2.4.

**Task 1.4: contract.** Sonnet. Sampled proofs.
- Delete the old `(IResult, Room?, Person)` helpers and `CurrentPerson.LoadCallerAsync` (or keep it for the middleware
  alone).
- Remove the predicate's rollout bridge (`SuppliesItsOwnCaller`), with an architecture test that no `Before*`, `Load*` or
  `Validate*` in `Meshstead.Web` returns a `Person` (bare, in a `Task`/`ValueTask`, or in a tuple).
- Add `Architecture/ReturnTypeTests.cs`: no `[Wolverine*]`, `Validate*`, `Before*` or `Load*` in `Meshstead.Web`
  returns `IResult` or a tuple holding one, outside an allowlist of the class D files; and no `ClaimsPrincipal`
  parameter outside `CallerMiddleware` and the anonymous routes. Mutation: put `IResult` on `RenameRoom.Validate`, and
  the test goes red.
- Then amend `2026-11-13-wolverine-idiom-cleanup.md` (below).
- **Amended by Task 1.4 (2026-11-16, with Task 1.3's Auth/Setup PR; accepted by review 1).** `CurrentPerson.LoadCallerAsync` had no caller left
  but the middleware, so its read was folded into `CallerMiddleware.LoadAsync` (the same two exceptions, word for word) and the file
  deleted; `ClaimsPrincipalExtensions` stays (the authorization handler, the claims factory and `ChatHub` use it). `RoomAccess.Answer` and
  `Refusal` went with the `(IResult, …)` overloads. The "no `Person` from a before-method" test is
  `CallerMiddlewareTests.no_before_method_supplies_a_person_of_its_own` (every Meshstead.Web type, by name or `[WolverineBefore]`, the
  middleware's own `LoadAsync` aside). `ReturnTypeTests`' allow list holds 16 methods in 16 endpoint files, by endpoint type and method
  name (review 1, I2: a list by type let a second, unmarked `IResult` method of a listed type through), each file checked for its
  comment; it treats any type that is an `IResult` (a `TypedResults` type too) as one. The Auth/Setup PR changed 7 generated chains
  (`GET /api/me` and the six Auth/Setup POSTs; `GET /api/setup/status` is unchanged). The principal rule reads the types with a
  `[Wolverine*]` method; `ChatHub` (SignalR) has none. Template note 28 below is note 54 in the old plan: 28 was taken.

## Tier 2: mechanical cleanups (one task each; can run in parallel once Tier 1 is merged)

**2.1 Expected outcomes instead of exceptions (B H2).** Sonnet. Sampled proofs.
- `TurnLoader.LoadAsync` returns `Missing | CannotRun(reason) | Loaded(…)`, not a `TurnCannotRunException`, at four
  catch sites: `DecideNextHandler.cs:81-101`, `ApprovalHandlers.cs:336-344,496-504`, `CompactThreadHandler.cs:58-69`.
- `TurnContextBuilder.TryBuild` returns `(TurnContext?, string? refusal)`, removing three `InvalidOperationException`
  catches: `RunTurnHandler.cs:58-67`, `TurnLoader.cs:67-75`, `ApprovalHandlers.cs:300-308`.
- Skill: `wolverine-handlers-railway-programming`, "Throwing exceptions for validation failures". No behaviour change.
  Mutation: one per catch site, swapping the reason.

**2.2 One retry helper, a fresh session per attempt (B H4).** Opus. Full proofs. Opus review (persistence and
concurrency).
- `StoreRetry.RunAsync(IDocumentStore, Func<IDocumentSession, Task<T>>, …)` generalises the CheckpointStore/TurnWriter
  pattern, with **one** conflict predicate in place of four (`Workspaces.IsConflict`, `CheckpointStore.IsConflict`,
  `StoreRaces.IsLostRace`, the `CommitRetry` filter).
- Move `SkillStore.cs:714-761` and `ListStore.cs:218-235` onto it, so `EjectAllPendingChanges` is gone. Fold in the six
  near-duplicate loops (`CheckpointStore.cs:88-130,152-170,196-230,530-545`, `Workspaces.cs:124-152`, `CommitRetry`).
- SkillStore's HTTP path, which decides purely and returns a `SkillChange`, stays as it is. The session-ownership
  question for an endpoint that calls the store is decided in the task's first step.
- `DeleteRoomEndpoint.cs:119-125` is removed by Tier 3's DeleteRoom rewrite. It adopts the helper only if that rewrite
  slips.
- Skill: `critterstack-troubleshooting-concurrency`. Mutations: the shared session restored (a SaveGate collision test goes red); the predicate widened to any exception;
  the attempt count set to 1.

**2.3 The skill-name race as Wolverine `OnException` (A H4).** Sonnet, after a short spike. Sampled proofs. Run it after
Task 1.3's Skills PR (same files).
- Spike: `codegen-preview` on `POST /api/skills/{skillId}/share` shows the commit inside the generated try; check the
  catch order against `MapMartenConcurrencyFailuresToConflict`; read `OnException` in `wolverine-handlers-middleware`.
- Then a static `SkillNameRace` with `OnException(MartenCommandException, …) → ProblemDetails` (rethrowing anything not
  on `SkillStore.LiveKeyIndex`), attached to ShareSkill and UndoSkillChange only; delete `Program.cs:346-360`. The 409
  `SkillCopy.NameTakenNow` keeps its bytes (pin the body) and is logged once.
- Mutations: the filter widened (another unique violation becomes a 409); the middleware detached (the race test goes red).

**2.4 `[Entity]` for single-entity loads (A M1).** Sonnet. Full proofs on the privacy rows.
- UpdateAgent, AgentPlatformPrompt, ReissueInvite, PrivateRoom: `[Entity(Required = true, OnMissing = …)]` plus a
  `Validate` for the other-org case.
- The missing entity and the other-org entity must give **byte-identical** answers (status, content type, body).
  Otherwise an id in another org can be told apart from a missing one. **Unverified:** whether `[Entity]`'s
  `ProblemDetailsWith404` body matches `Refusals.NotFound()`. Its first step pins both bytes in one test; if they differ,
  use `Required = false` and refuse both cases in `Validate`.
- `UpdateAgent.Put` returns `Storage.Update(agent)`. Skill: `wolverine-handlers-declarative-persistence` ("The `[Entity]`
  attribute", "OnMissing"). Mutation: the org check removed.

**2.5 Two index fixes (B L1, L2).** Sonnet or Pi. Sampled proofs. The schema changes at startup, so it gets a deploy
note. **Amended after the work (review 1): the time index stays.**
- `Schema.For<AgentDefinition>().Index(a => a.OrgId)` is added (a computed index on the cast Guid, as `Person.OrgId`; the
  agents query is planned on it). At startup Marten runs one additive `CREATE INDEX` on a table of a few rows.
- `Program.cs`'s `Index(c => c.At)` on the `DateTimeOffset` **stays a computed index; it does not become `.Duplicate`.**
  Evidence: Marten 9.59.0 emits `mt_immutable_timestamptz(data ->> 'At')` for the index, and the LINQ `>=` and `OrderBy` on
  `At` emit the same expression, so Postgres uses it (an Index Scan at 200k rows for 1, 30 and 200 day windows).
  `.Duplicate` would add a column, backfill every row of a table that grows with each model call, and drop the index first.
  The skill's "Computed indexes don't work with DateTime / DateTimeOffset fields" and the Marten docs are stale on this.
  An `// Idiom deviation:` comment says so in `Program.cs`.
- Proof: `IndexUsageTests` plans the SQL Marten generates for both queries with seq scans disabled; removing either index
  turns its test red.

**2.6 `[MessageIdentity]` on `RunTurn` (B L4).** Sonnet. Full proof, because it touches queued-message persistence.
**Amended after the work (review 1).**
- `[MessageIdentity("alias")]` sets the message **type name only**. It does **not** deduplicate (that is `[Deduplicated]`
  with a `DeduplicationIdentity`, not asked for here); a duplicate or redelivered `RunTurn` is handled as before, by the
  turn's deterministic id.
- The alias is `Meshstead.Turns.RunTurn`, equal to the default name queued messages already carry, so nothing stored is
  stranded; it is pinned on the type so a rename or a move cannot change it. Generated code is unchanged.
- A versioned name (`meshstead.turn.run.v1`, like its siblings) would change what a stored `RunTurn` is called, and would
  need a legacy type forwarding the old name (`IForwardsTo<RunTurn>`). Revisit at the 0.1.0 compatibility floor.
- Mutation: change one character of the alias, and `MessageNameTests` goes red (three tests).

**2.7 The three fixed sleeps (B M4).** Sonnet. Each replaced wait must still fail on its bug.
`RoomDeleteTests.cs:1075`, `LongCallTests.cs:335` and `TurnTests.cs:141` wait on a tracked session, a TestClock
"timer fired" signal, or a gate released from a tracked step (`wolverine-testing-integration`, "Never sleep to wait").
Mutation: one per test, breaking the behaviour it names.

**Parallel worktrees.** 2.1, 2.5, 2.6 and 2.7 touch disjoint files and can run at once. 2.2 shares `SkillStore` with 2.3,
so run 2.3 first, then 2.2. 2.4 goes after Task 1.3's Admin and Chat PRs. Within Tier 1 nothing runs in parallel except
1.1 beside the spike.

**Implementers.** Opus: 1.0, 1.2, 1.3's Chat PR, 2.2. Sonnet: 1.1, the other 1.3 folders, 1.4, 2.1, 2.3, 2.4, 2.6,
2.7. Sonnet or Pi: 2.5. Every review is Opus, with the idiom verdict.

## Tier 3: design (one paragraph each; not tasks yet)

- **The turn engine's own unit of work (B H1).** Nine handlers write through `TurnWriter`/`CommitRetry` with hand-made
  sessions, outside `AutoApplyTransactions`, and carry two retry layers. The design target: the six handlers with no
  outside call become `[WriteAggregate(LoadStyle = Exclusive)]` aggregate-handler workflows, retried by the existing
  Program.cs policies, with the hand-on to the next turn as one pure function. DecideNext and CompactThread split the
  paid model call from the write: the reply cascades as a durable command, so only the write retries. A spike on
  CheckTurn comes first. It needs an Opus implementer and a T3 deep review.
- **Service location in tools (B H3, with M3).** Tools take `IServiceProvider`. The design target is an explicit,
  immutable tool-call context record, constructor dependencies for the singleton tools, and a session per operation from
  `IDocumentStore`. `SettleCheckpoint` is cascaded by `ExecuteToolHandler`, not published through a looked-up bus. This
  comes after the turn-engine design, because ExecuteTool's shape moves.
- **DeleteRoomEndpoint (A H3), decided by the owner's default.** Two simultaneous deletes answer the same way, serialized
  before they write, so the loser reads the winner's `RoomDeletion` and answers "asked again". It takes the DeleteThread
  shape: returned `RoomChange`/`Insert<RoomDeletion>`/`OutgoingMessages`, with no manual commit, no eject and no bus.
  Fall back to a 409 for the loser through the standard concurrency mapping **only if** the idiom cannot serialize them.
  That fallback changes `two_deletes_at_the_same_moment_answer_the_same`, and has to say so.
- **DecideNext as a pure `StepDecision` with batched reads (B M1, M2).** The rules come out of the 400-line method into
  `StepDecision.Decide(...)`, which returns events and messages and is tested with `StubEventStream`.
  `TurnLoader`/`MartenOrgSnapshotSource` drop from about 12 round trips to a dependent chain plus one batch, pinned with
  `QueryCounter`. This lands with the turn-engine split.
- **Grant/deny and undo/redo delegators (A H5).** Their gates move into `LoadAsync` (Task 1.3). Later: the hub announce
  becomes a message in the write's outbox (this needs the TurnWriter design), `mode` binds as `ApprovalMode?` and is
  refused in `Validate`, and the helpers take `ILogger<T>`.
- **Last: the compatibility floor (B M5), a decided default with its own deploy.** About 55 branches serve data stored
  before a field existed. Before 0.1.0: take a backup, rebuild the inline projections once, drain the queues, then delete
  the fallbacks in one sweep. Nullable event and message fields stay, as the upcasting skill prescribes.

## Amending `2026-11-13-wolverine-idiom-cleanup.md` (Task 1.4)

Add as Template note 28 (**done in Task 1.4, as note 54**: note 28 was taken; the lines below are marked superseded in place):

> **28. Return types and the caller (owner, 2026-11-16; supersedes the `IResult` template).** Gates, loaders and
> `Validate` return `ProblemDetails` (`WolverineContinue.NoProblems` to go on, by reference; refusals from `Refusals`,
> never `null`). The caller is the middleware's `[NotBody] Person`. Refusals carry the fixed RFC problem body. `IResult`
> remains only under the three defaults of `2026-11-16-idiom-cleanup-2.md`.

It supersedes, in that plan: line 10 "in the documented `(IResult, Room?, Person)` shape"; line 15 "drop `IResult` for
`[EmptyResponse]`" (widened, not reversed); line 187 "That includes which answers are empty."; lines 192-194 "`LoadAsync`
returns an `IResult` first" and its two `(IResult, …)` shapes; line 197 "`Validate` … returns `IResult`"; line 200 "never
returns a `null` `IResult` … a `null` *continues*" (a `null` `ProblemDetails` throws instead); line 206 "or the `IResult`";
rows 5a/5b (lines 94-95) "Bodies that must not change keep `IResult`", the OpenAPI "Skill conflict", and Task 16 being
optional; line 316 "an empty 403 … an empty 404"; note 18's "the `IResult`s" and note 23's "an empty 404".

## Task 1.0 brief (the spike)

> **Goal.** Prove on WolverineFx.Http 6.64.0, before any rollout, that one HTTP middleware can load the caller once and
> hand it to every authenticated endpoint. Audit A H1 found 43 hand calls to `session.LoadCallerAsync(user, ct)` in 41
> files, plus a second read of the same `Person` after `OrgPersonHandler`.
> **Where.** An **uncommitted** spike: a worktree from a freshly fetched `origin/dev`
> (`git worktree add /home/jeff/source/porchlight-wt/spike-caller -b spike/caller-middleware origin/dev`). Never push it,
> never PR it. Delete it after recording. Record the evidence in
> `/home/jeff/source/porchlight/.superpowers/sdd/2026-11-16-idiom-cleanup-2/spike-caller-middleware.md`.
> **Read first** and cite: `wolverine-handlers-middleware` ("Passing data from middleware to handlers", the HTTP
> `AddMiddleware(type, chain => …)` predicate), `wolverine-http-fundamentals` ("Don't duplicate ... ceremony", the
> `codegen-preview` box), `wolverine-observability-command-line-diagnostics`, `wolverine-http-return-types`. Also the
> idiom gate's Block 1.
> **Build** `Auth/CallerMiddleware.cs`:
> `public static Task<Person> LoadAsync(ClaimsPrincipal user, IQuerySession session, CancellationToken ct) => session.LoadCallerAsync(user, ct);`
> Register it in `Program.cs:374` next to the existing mapping:
> `opts.AddMiddleware(typeof(CallerMiddleware), chain => !<allows anonymous>)`.
> Convert three endpoints:
> - `POST /api/agents` (CreateAgent): no loader; takes `[NotBody] Person caller`.
> - `PUT /api/rooms/{roomId}/name` (RenameRoom): its `LoadAsync` takes the `Person` and returns
>   `(ProblemDetails, Room?)`; `Validate` stays.
> - `GET /api/threads/{threadId}/messages` (ReadMessages): its inline gate moves into a `LoadAsync`.
> Leave `POST /api/rooms/{roomId}/archive` (ArchiveRoom) **untouched**. Its own loader still returns a `Person`.
> **Answer each question with evidence**: quoted generated code from
> `dotnet run --project src/Meshstead.Web -- wolverine-diagnostics codegen-preview --route "<VERB /route>"`, test output
> or `QueryCounter` counts.
> - **Q1, order.** The middleware's `LoadAsync` runs before the class's own `LoadAsync` and `Validate`, and only after
>   authorization has passed.
> - **Q2, one read.** The `Person` reaches the class's `LoadAsync`, its `Validate` and the method as one variable: one
>   `Person` read in the chain, beside the authorization handler's.
> - **Q3, anonymous routes.** The predicate keeps the middleware off all seven `[AllowAnonymous]` routes (quote the
>   generated code for `POST /api/auth/signout` and `GET /api/setup/status`). Say where the predicate reads the attribute
>   from: the method, the class, or the endpoint metadata.
> - **Q4, coexistence.** With the middleware on, ArchiveRoom's own loader still returns a `Person`. Does the chain
>   compile? Which `Person` does the method get? Or does codegen fail? The answer decides whether Task 1.2 can switch
>   the middleware on before the rollout.
> - **Q5, `[NotBody]`.** Is `[NotBody]` needed on a middleware-supplied `Person` in a chain with a body and in a
>   bodyless one? Check by removing it and re-reading the codegen.
> - **Q6, missing person.** For a signed-in principal whose `Person` is gone, give the status and body today and with
>   the middleware. They must match.
> - **Q7, whole app.** `dotnet run -- codegen test` passes with the middleware on, and the Static pre-generated mode
>   still starts (`codegen write`, then `AssertAllPreGeneratedTypesExist`).
> - **Q8, unit tests.** A gate unit test can call RenameRoom's new `LoadAsync(Person, …)` directly.
> **Report.** For each question: PASS or FAIL with its evidence. Give the exact registration and predicate to use,
> go/no-go for Task 1.2, any `// Idiom deviation` needed, and an Idiom section (skills read, shapes with skill and
> section). Commit nothing to any branch that will be pushed.
