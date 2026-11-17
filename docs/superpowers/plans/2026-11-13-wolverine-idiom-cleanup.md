# Wolverine Idiom Cleanup Implementation Plan

> **Status: executed 2026-11-13** on `refactor/idiom-cleanup` (worktree `porchlight-wt/idiom`, from `origin/dev` `a7b211b`; `origin/dev` merged before the final review). Tasks 1-13 shipped (`348345a`..`51fe78a`, then the final fix wave); the per-task commits and every ruling are in the ledger `.superpowers/sdd/2026-11-13-wolverine-idiom-cleanup/progress.md`. Optional Tasks 14-17 were not run (14 and 15 are open; 16 and 17 are skipped). Tasks 1-9 were implemented by Sonnet and Tasks 10-13 by Opus (the owner allowed Opus implementers for risky tasks). **Where a task's text disagrees with an "as shipped" note or a Template note, the note wins** (the notes record what the reviews found while it ran); the lines that prescribed rejected designs are corrected in place below.

> **Superseded in part (2026-11-16, Task 1.4 of `2026-11-16-idiom-cleanup-2.md`).** This plan does not outrank the skills: where it and a skill differ, the skill wins. What an endpoint, a gate, a loader or a `Validate` returns, and where the caller comes from, now follow `docs/superpowers/plans/2026-11-16-idiom-cleanup-2.md` and the local skill `wolverine-http-return-types` (`~/.claude/skills/wolverine-http-return-types`); Template note 54 says how, and the lines it supersedes are marked in place. The `(IResult, Room?, Person)` gates and the hand `LoadCallerAsync` they used are deleted.

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make the room, chat and lifecycle code read as idiomatic Wolverine. Refusals are decided in `LoadAsync`/`Validate`. Writes are returned as side effects. Cascades are returned instead of published. Nothing calls `SaveChangesAsync` on a Wolverine-managed session by hand, except one documented race. The HTTP wire, the stored names and every tested behaviour stay the same, except in tasks flagged otherwise.

**Architecture:**
- One shared room gate. It runs from each endpoint's `LoadAsync`, in the documented `(IResult, Room?, Person)` shape (superseded by note 54: the gate takes the caller middleware's `Person` and returns a `ProblemDetails` first). The verdict is a reference type, so it can never be bound from the request.
- `Validate` remains only where an endpoint has rules of its own.
- One side effect, `RoomChange : IMartenOp`, stores a room together with its audit and notice records.
- Lifecycle notices are built by factory methods on the message.
- The erase handlers return their messages and let the transactional middleware commit. Their redaction moves into an `OnException` hook, if the spike shows that hook wraps the commit.
- Endpoints whose success status never varies drop `IResult` for `[EmptyResponse]` (widened by note 54: a fixed success is the resource, `void`, `[EmptyResponse]`, an `int` or `CreationResponse`/`AcceptResponse`).
- Two places keep their explicit code, each with a comment that says why:
  - the room-delete race keeps its explicit commit;
  - write endpoints that must lock a stream after authorising keep their manual exclusive fetch.
- The turn engine and the tool runtime keep owning their sessions, on purpose.

**Tech Stack:** .NET 10, WolverineFx 6.64.0 (HTTP, Marten integration, durable local queues), Marten 9.59.0, Postgres, xunit.v3 + Alba + Testcontainers. No new package.

**Spec:** There is no separate design document. This plan argues from four sources:
1. **The owner's request:** "this app should be a shining example of high quality Wolverine code", with the idiom slop removed. It is recorded in the lifecycle ledger, `.superpowers/sdd/2026-11-12-chat-and-room-lifecycle/progress.md`, under "REQUEST".
2. **The final Opus review's idiom table:** the same file, line 223, "A IDIOM TABLE".
3. **The survey below.**
4. **Fable's plan review:** APPROVE WITH CHANGES. See "Review response" at the end.

The code planned against is `feat/lifecycle` at `f6f80a6`. It merges into `dev` before this plan runs. Every `path:line` below is from that tree. **Re-read each file before you change it.** Each task says "verify the current shape first".

The owner added two rules while the plan was written:
- Settle claims from the Wolverine and Marten documentation, cited by URL, before calling anything unverified.
- Extracting a shared service is fine when it is clearer. Slop means code that fights the framework or hides a rule in boilerplate. It does not mean "any service".

Where this plan says *decompiled*, the source is ilspy output of the pinned `Wolverine.Http.dll` 6.64.0: `scratchpad/decomp/` (Fable's) and `scratchpad/mydecomp/` (the planner's).

---

## Survey (repo-wide, counted on `f6f80a6`; Fable re-verified the counts)

Counts are GNU grep over `src/**/*.cs`, excluding `obj/` and `Internal/Generated/`.

| What | Count | Where |
|---|---|---|
| Wolverine HTTP endpoints | 67, one per file | all in `Meshstead.Web`: `Admin/` 25, `Chat/` 17, `Lifecycle/` 17, `Auth/` 6, `Setup/` 2 |
| Wolverine message handlers | 22 | Web 13; Agent 8 (`Agent/Turns`); Tools 1 (`ExecuteToolHandler`); Core 0 |
| `LoadCallerAsync(user, ct)` | 53 occurrences, 52 files | defined at `Web/Auth/CurrentPerson.cs:10` |
| Inline room gate in a **write** endpoint | 14 endpoints | `ManagedRoomAsync`, 7: `Lifecycle/RenameRoom`, `ArchiveRoom`, `RestoreRoom`, `TransferRoom`, `SetRoomAgents`, `DeleteRoomEndpoint`, `Admin/SetRoomPeople`. `MemberRoomAsync`, 2: `LeaveRoom`, `Chat/StartThread`. `MemberThreadAsync`, 4: `Chat/PostMessage`, `SendAway`, `Lifecycle/HideThread`, `UnhideThread`. Hand-rolled, 1: `DeleteThreadEndpoint.cs:38-46` |
| Inline gate in a **read** endpoint | 11 GETs | `ListThreads`, `RoomLoss`, `ListRoomNotices`, `DownloadRoom`, `ReadMessages`, `ListCheckpoints`, `ListFiles`, `ListApprovals`, `FetchArtifact`, `DownloadThread`, `ThreadLoss` |
| Hand-rolled admin gate | 1 | `AdminRoomThreads.cs:26` |
| `var none = new OutgoingMessages()` | 10 files | the six managed endpoints other than `DeleteRoomEndpoint`, plus `PostMessage`, `SendAway`, `DeleteThreadEndpoint`, `LeaveRoom` |
| `(IResult, OutgoingMessages)` return | 11 files | |
| `session.Store(` | 22 occurrences, 20 files | |
| `RoomRecords.Note(session, …)`, which writes into the caller's session | 11 occurrences, 9 files | defined at `Core/Rooms/RoomRecords.cs:49-54` |
| `new LifecycleNotice(…)` built by hand | 9 sites | 7 of them the same "roomChanged" shape |
| `IMessageBus` injected | 5 files | `DeleteRoomEndpoint`, `DeleteThreadHandler`, `SweepDeletedThreadHandler`, `DeleteRoomHandler`; service-located in `Tools/Sandbox/Workspaces.cs:207` |
| Explicit `SaveChangesAsync` on the **Wolverine-managed** session | 5 sites, 4 files | `DeleteRoomEndpoint.cs:60`, `DeleteThreadHandler.cs:106`, `SweepDeletedThreadHandler.cs:39`, `DeleteRoomHandler.cs:112,138` |
| Explicit `SaveChangesAsync` on a self-opened session | 11 sites | `TurnWriter`, `Workspaces`, `CheckpointStore` ×4, `ListStore`, `ArtifactStore`, `ExecuteToolHandler` ×2, `RoomUpgrade` (all KEEP: K1–K3) |
| `EjectAllPendingChanges` / `MessageContext.ClearAllAsync` | 1 each | `DeleteRoomEndpoint.cs:70-71` |
| `IDocumentStore` injected into a Wolverine handler or endpoint | 15 chains | the 8 turn-engine handlers and `ExecuteToolHandler`; `GrantApproval`, `DenyApproval`; `BroadcastMessageHandler`, `RoomPeopleChangedHandler`, `RoomArchivedHandler`, `DeleteRoomEndpoint` |
| Empty-bodied `Results.StatusCode(403)` | 5 | `RoomAccess.cs:56`, `CreateSharedRoom.cs:24`, `DeleteThreadEndpoint.cs:46`, `ApprovalDecisions.cs:67`, `CheckpointView.cs:86` |
| `Results.*` in Web | 85 occurrences, 32 files | `TypedResults.*` only in `FetchArtifact` (and the sandbox service) |
| `[Entity]` | 4 occurrences, 2 files | `PutProvider`, `DeleteProvider` |
| `[WriteAggregate]` / `[Aggregate]` / `[ReadAggregate]` | 0 | |
| Manual `FetchForExclusiveWriting` in a chain | 4 | `PostMessage.cs:39`, `SendAway.cs:20`, `DeleteThreadEndpoint.cs:50`, `DeleteRoomHandler.cs:128`; plus `TurnWriter.cs:54` |
| `Validate`/`ValidateAsync` already in use | 7 endpoints | `CreateAgent`, `CreatePerson`, `UpdateAgent`, `PutProvider`, `DeleteProvider`, `OrgEndpoints`, `Setup` |
| Query N+1 in an endpoint | 1 | `AdminRoomThreads.cs:33-34` |
| `Guid.Empty` used as "no turn" | 1 | `RoomArchivedHandler.cs:41` |
| Stored documents returned as the API shape | 2 | `AdminRoomAudit.cs:15` (`RoomAudit`), `AdminThreadDeletions.cs:15` (`ThreadDeletion`) |
| Test helpers | | Alba `Scenario(` 241 occurrences in 60 files; `TrackActivity()` 84/35; `InvokeMessageAndWaitAsync` 75/25; `Task.Delay(` 91/34 (polling loops, out of scope). No OpenAPI anywhere in `src` |

These are all idiomatic, and this plan leaves every one of them **unchanged**:
- `AutoApplyTransactions()` (`Program.cs:268`);
- durable local queues partitioned by thread (`:245-260`);
- Solo mode (`:236`);
- dead-letter expiry (`:239-240`);
- `MapMartenConcurrencyFailuresToConflict(_ => true)` (`:303`), with its comment;
- Static codegen with `AssertAllPreGeneratedTypesExist` in production (`:276-279`).

## Verdicts: slop versus justified

**What counts as slop:**
- Code that fights the framework: a hand-written commit, or publishing through the bus when a return value would do.
- Code that hides a rule in boilerplate: a gate copied into fourteen methods.

A justified departure stays, and gets a comment that says why.

| # | Departure | Verdict | Grounds |
|---|---|---|---|
| 1 | `DeleteRoomEndpoint`: it publishes through `IMessageBus`, commits itself, catches everything, ejects, clears the context and opens a second session (`DeleteRoomEndpoint.cs:32-81`) | **Fix the shape; keep the explicit commit, narrowed and commented** (Task 4) | The docs say: "it is very strongly recommended that you do not call `IDocumentSession.SaveChangesAsync()` yourself" ([transactional-middleware.md](https://wolverinefx.net/guide/durability/marten/transactional-middleware.md), top warning). Here the tested behaviour forces the exception. The loser of two simultaneous deletes answers 202, like the winner (`RoomDeleteTests.cs:805,828`). Wolverine's own catch cannot express that. Catch blocks are sorted by inheritance depth, most derived first (decompiled `TryCatchFinallyFrame.SortCatchBlocks`, `TryCatch.cs:98-105`). The 409 mapping's `catch (JasperFx.ConcurrencyException)` would therefore always run before an endpoint's `catch (Exception)`, and a catch cannot hand on to a sibling. The docs' own advice applies: "don't depend on the conventions. Write an explicit try/catch in your handler or endpoint method instead" ([http/exception-handling.md](https://wolverinefx.net/guide/http/exception-handling.md), tip). What goes: the catch-everything, the gate boilerplate and the hand-built notice. |
| 2 | Gate boilerplate in 14 write endpoints | **Fix** (Tasks 3, 5–8) | The docs show `LoadAsync` returning a tuple that contains an `IResult`, which stops the request unless it is a `WolverineContinue` ([http/integration.md](https://wolverinefx.net/guide/http/integration.md), the `UpdateTodoEndpoint` sample). "Prefer `Validate()` methods for business rule validation" ([best-practices.md](https://wolverinefx.net/introduction/best-practices.md)). An `IResult` that is not `WolverineContinue.Result()` stops the request ([http/middleware.md](https://wolverinefx.net/guide/http/middleware.md), "Conditional Endpoint Continuations"). |
| 3 | The erase handlers publish and schedule through the bus, then commit inside a redacting `try` (`DeleteThreadHandler.cs:53-106`, `SweepDeletedThreadHandler.cs:30-39`, `DeleteRoomHandler.cs:48-138`) | **Challenge the reviewer's KEEP, gated on spike S4** (Tasks 11–12) | The handler-class `OnException` hook "runs in the catch block around the handler … before any error-handling policy would otherwise retry" ([error-handling.md](https://wolverinefx.net/guide/handlers/error-handling.md), "Sending Messages from an OnException Hook"). Fable read the decompiled code: the try frame is inserted at middleware index 0 and wraps the postprocessors (`Chain.GetOrCreateTryCatchFinallyFrame`). If S4 confirms, redaction moves into the hook. If not, the KEEP stands, with a comment citing both docs. |
| 4 | `session.Store(room)` plus `RoomRecords.Note(session, …)` in 9 files | **Fix** (Tasks 3–6) | "Two things earn an `ISideEffect` … The action is repeated … Audit, notification, telemetry … are the recurring cases" (skill `wolverine-handlers-pure-functions`). A custom `IMartenOp` is the documented escape hatch (skill `marten-operation-side-effects`, "Writing your own"). Side effects should be "apparent from the root handler" ([best-practices.md](https://wolverinefx.net/introduction/best-practices.md)). |
| 5a | `IResult` returns everywhere | **Partly fix**, in the tasks that touch a file | A success that is always 204 becomes `[EmptyResponse]`. The docs: "return an empty response with a `204` status code" ([http/endpoints.md](https://wolverinefx.net/guide/http/endpoints.md)). Bodies that must not change keep `IResult` (superseded by note 54). `CreationResponse` would add `url` to the body: `public record CreationResponse(string Url)` ([http/metadata.md](https://wolverinefx.net/guide/http/metadata.md)). Skill conflict, noted: `wolverine-http-fundamentals` says to avoid `IResult` *for OpenAPI*, and this app has no OpenAPI. (Superseded by note 54: the skill wins; `IResult` is avoided whatever the OpenAPI.) |
| 5b | Empty-bodied 403 | **Optional; changes the wire** (Task 16). Superseded by note 54: the owner's default 1 (2026-11-16) made the fixed RFC problem body the rule, rolled out by `2026-11-16-idiom-cleanup-2.md` Task 1.3 | A ProblemDetails body changes what the web app shows (`web/src/shared/api/client.ts:22-30`). |
| 6 | Manual `FetchForExclusiveWriting` instead of `[WriteAggregate(LoadStyle = Exclusive)]` | **KEEP**, with a comment (Tasks 7, 8, 12) | The aggregate is loaded before `Validate` receives it (skill `wolverine-handlers-a-frame-architecture`, "A-Frame with Marten aggregate handlers"). An exclusive load would take the stream lock before the gate decides. In `DeleteRoomHandler.RetireAsync`, the stream id is found at run time. |
| 7 | `AdminRoomThreads`: a hand-rolled gate and N+1 counts | **Fix** (Task 9) | The gate is `ManagedRoomAsync`'s not-found clause, copied (`RoomAccess.cs:49` against `AdminRoomThreads.cs:26`). The Admin policy reads the role from the database (`OrgAuthorization.cs:18`). Marten translates `GroupBy(...).Select(g => new { g.Key, Count = g.Count() })` to `GROUP BY` ([martendb.io/documents/querying/linq/operators.md](https://martendb.io/documents/querying/linq/operators.md), "GroupBy()"; `T:Marten.Linq.GroupByData` is in `Marten.xml` 9.59). |
| 8 | `RoomArchivedHandler`: `IDocumentStore`, and `Guid.Empty` passed as a turn id | **Fix** (Task 13) | An injected `IQuerySession` is enough. `TurnWriter` gets a thread-only overload, in its own commit. |
| 9 | `POST /archive` and `/restore` next to `PUT`/`DELETE /hidden` | **Optional; changes the wire; recommend skip** (Task 17) | Consistency only. It would need a web-app change and three spec files (`web/src/features/chat/api.ts:49-50`). |
| 10a | Member-facing endpoints under `Admin/` | **Optional** (Task 14) | No wire change. A layout decision. |
| 10b | Stored documents returned as API shapes | **Fix** (Task 9) | "Ids only" is a rule of the API. A view enforces it. |

**Kept on purpose.** These are named so a reviewer does not re-raise them.

- **K1, the turn engine** (`Agent/Turns`: 8 handlers, `TurnWriter`, `ThreadClaim`, `TurnLoader`). A turn step spans model and tool calls. `TurnWriter` opens a fresh session for each attempt, because "a session whose lock attempt failed is unusable" (`Agent/Turns/TurnWriter.cs:20-21`). The transactional middleware assumes "a single, atomic transaction for the entire message handler" ([transactional-middleware.md](https://wolverinefx.net/guide/durability/marten/transactional-middleware.md)). Its `store.QuerySession()` reads (`TurnLoader.cs:36,81` and the eight handler signatures) are out of scope.
- **K2, `ExecuteToolHandler`.** Its claim must commit before the tool runs, and its finish uses `CancellationToken.None` (`ExecuteToolHandler.cs:365-403`).
- **K3, services that own their unit of work with optimistic retries:** `Workspaces` (taint), `CheckpointStore`, `ListStore`, `ArtifactStore`. `ReadPathTests.cs:18-37` makes each the only reader of its document. The skill allows this: "Need explicit session control → inject `IDocumentSession` / `DbContext` directly" (`wolverine-handlers-declarative-persistence`, "Choosing how to write").
- **K4, GET endpoints that query the session directly** (about 30). The docs: "don't put Wolverine as a 'mediator' underneath GET endpoints. Use the persistence tooling directly in the query endpoint" ([best-practices.md](https://wolverinefx.net/introduction/best-practices.md), "Vertical Slice Architecture"). A `null` from a GET is a documented 404 ([http/endpoints.md](https://wolverinefx.net/guide/http/endpoints.md), "When the Response Body is Null").
- **K5, the exclusive fetch after the gate,** in `PostMessage`, `SendAway`, `DeleteThreadEndpoint` and `DeleteRoomHandler`. See #6.
- **K6, `WorkspaceRemoval.Run`'s log-then-rethrow on the last attempt** (`WorkspaceMessages.cs:42-54`), and `StopWorkspaceHandler`'s catch-and-log (`:73-87`).
- **K7, `LoadCallerAsync` stays a static helper,** called from the new gate loaders.
- **K8, `StandingApprovalRevocation`:** one rule shared by two routes. One of the routes finds the stream by a handle query.
- **K9, approvals and checkpoints** (`ApprovalDecisions`, `CheckpointView`) go through `TurnWriter` and `CheckpointStore`. Only their bare 403s are in Task 16.
- **K10, what the final review called exemplary:**
  - tombstone and explicit deletes in one unit of work, with its pin test (`ChatDeleteTests.cs:79`);
  - `[MessageIdentity]` on every message;
  - per-chain `Configure(HandlerChain)` retries with redacted exceptions;
  - durable outbox messages for sandbox work;
  - dead letters that expire with the backups;
  - optimistic concurrency with deterministic race tests (`CommitFailure`, `SaveGate<T>`);
  - pure `RoomOwnership`, `ThreadCloser` and `ThreadDeleteAuthority`;
  - the streaming `DownloadZip.Result`;
  - 202 for a background erase;
  - tracked sessions with a custom `ITrackedCondition`.
- **K11, noted but not planned:** `Workspaces.NoteCallEndedAsync` service-locates `IMessageBus` (`Tools/Sandbox/Workspaces.cs:207`). That is inside the tool runtime's plugin contract, not in a handler.

## Shapes for the repeated patterns (the owner's service question)

Three shapes were considered for each pattern:
- **(a)** Wolverine-native: `Load`/`Validate` and side-effect return values.
- **(b)** A named service injected into thin endpoints.
- **(c)** A hybrid: a service does the work, and the endpoint returns Wolverine side effects.

How codegen treats an injected service:
- **Singletons** are inlined as constructor arguments on the generated handler.
- **Scoped and transient services** with a public constructor are built with `new`, inline (skill `wolverine-handlers-ioc-and-service-optimization`, the singleton/scoped table). Today's generated `DeleteThreadHandler*.cs` shows `new Meshstead.Web.Lifecycle.ThreadEraser(checkpointStore)`.
- **A lambda-factory registration** falls back to service location, which Wolverine 6 refuses by default (same skill; `wolverine-observability-code-generation`).

The docs warn: "Don't let a shared 'services' layer grow up because several slices happen to look alike. Use Wolverine middleware and compound handlers for shared concerns instead." They also say: "Use services to *decide*, then return the decision" ([best-practices.md](https://wolverinefx.net/introduction/best-practices.md)).

| Pattern | Pick | Why | Testing | Codegen |
|---|---|---|---|---|
| Room gate (caller, room, verdict) in 14 write endpoints | **(a)** A one-line `LoadAsync` returning `(IResult, Room?, Person)`, from a shared *static* loader in `RoomAccess`. `Validate` only where the endpoint has more rules. | This is the documented `Load` shape ([http/integration.md](https://wolverinefx.net/guide/http/integration.md)). The verdict is an `IResult`, a reference type, so it cannot be bound from the query string; an enum can (Global Constraints). It removes a one-line `Validate` from six endpoints. A DI service would add a registration and still leave a branch in every endpoint. A shared `[Middleware]` class would need more spike work to save one line per class. The cost is that the refusal decision lives in the async loader; it is tested through the pure `RoomGate` predicates and `Answer()`, and through Task 1's pins. | `RoomGate.Answer()` and the endpoint methods are pure. Alba pins cover the wire. | `LoadAsync` becomes a generated call before the endpoint method. Its `IResult` is checked for `WolverineContinue` (spike S1). |
| Audit and notice (`RoomRecords.Note`), 11 sites | **(a)** `RoomChange : IMartenOp` | A repeated action (audit). The side effect becomes visible in the method's signature. | Assert on `RoomChange.Audits` and `.Notices`. | `Execute(session)` runs on the chain's session before `SaveChangesAsync` (S2). |
| Erase steps (`ThreadEraser`) | **(c)** The scoped service stays; the handlers return their messages. | It reads before it deletes, and two handlers share it. | Integration (`ChatDeleteTests.cs:79`). | Constructed inline. |
| Lifecycle notices, 9 sites | **(a)** Static factories on `LifecycleNotice` | One place for the audience rule. | Unit-test the audience. | None: static members change neither serialisation nor `[MessageIdentity]`. |
| "Asked again" delete answers, 2 endpoints | **(a)** Static `DeletionAnswer` | One `MayHear` predicate (`DeleteRoomEndpoint.cs:97-98`, `DeleteThreadEndpoint.cs:71-72`). | Unit tests. | None. |
| Caller lookup | Keep the static helper (K7). | | | |

**Gate naming.** `ManagedAsync`, `MemberAsync` and `MemberOfThreadAsync` are new. Each is `LoadCallerAsync`, then the existing `ManagedRoomAsync`/`MemberRoomAsync`/`MemberThreadAsync`, then `RoomGate.Answer()`. So every gate still has one predicate.

The existing three stay, because they are used by:
- the 11 GETs;
- `ChatHub.cs:35`, `ApprovalDecisions.cs:27`, `CheckpointView.cs:63`;
- `AdminRoomThreads` (Task 9);
- `tests/…/Leak/LifecycleLeakTests.cs:28-38`.

`RoomGate.Refusal()` stays as it is.

## Global Constraints

- **Branch.** `refactor/wolverine-idioms` (as executed: `refactor/idiom-cleanup`), from a freshly fetched `origin/dev` after `feat/lifecycle` has merged, in a new worktree at `/home/jeff/source/porchlight-wt/wolverine-idioms` (as executed: `porchlight-wt/idiom`). Never push, merge or deploy.
- **Model policy.** Every task is implemented by **[Sonnet]** (as executed, Tasks 10-13 by Opus implementers, which the owner allowed for risky tasks). Opus reviews every task before the next starts. Fable has reviewed this plan. Pi is not used.
- **Read the named skills before changing Wolverine or Marten code.** Where a skill and the docs disagree, the docs for the pinned version win, then the assembly XML docs under `~/.nuget/packages/wolverinefx*/6.64.0` and `marten/9.59.0`, then the decompiled source. Record the ruling.
- **Test-first, with a mutation proof per guarded line.**
  - Behaviour-preserving work starts with a *characterisation* test. It must pass before the change and fail under the named mutation.
  - New behaviour starts with a failing test.
  - Name the line you broke, and what went red, in the task report.
  - "A test that cannot fail on the bug it is named for is a finding, not a nit."
- **Where tests run.** Always in the foreground:
  - Web: `/home/jeff/source/porchlight/.superpowers/remote-test.sh <worktree> tests/Meshstead.Web.Tests --filter-class "*Name*"`.
  - Core: `dotnet test --project tests/Meshstead.Core.Tests`.
  - **Before every commit, run the full Web suite** (the same script with no `--filter-class`), plus Core when Core changed. Named suites are only for the red/green loop.
  - Use Alba for HTTP and tracked sessions for messages. Never add a `Task.Delay` wait (skill `wolverine-testing-integration-marten`).
- **Codegen after every signature change.** Run:

  ```
  rm -rf src/Meshstead.Web/Internal/Generated && (cd src/Meshstead.Web && dotnet run -- codegen write)
  ```

  It must exit 0. Then **read the generated file of every chain you touched** and quote the lines the task asks for. Why:
  - A stale copy of the folder is compiled into the Web assembly. It is gitignored.
  - `deploy/Dockerfile:22` runs the same command.
  - Production runs Static with `AssertAllPreGeneratedTypesExist` (`Program.cs:276-279`).
  - `dotnet run -- wolverine-diagnostics codegen-preview --route "PUT /api/rooms/{roomId}/name"` previews a single chain.
- **Wire compatibility.**
  - Routes, verbs, status codes and bodies do not change. That includes which answers are empty. (Superseded by note 54: an empty 403/404 refusal became the fixed RFC problem body.)
  - Stored document and event names do not change. Nor do `[MessageIdentity]` aliases.
  - Task 1's pins and `MessageNameTests` guard this.
  - Only Tasks 16 and 17 change the wire. Task 10 changes behaviour. Each is flagged, and needs the owner's yes.
- **Template rules.** Every migrated endpoint follows the template file in Task 3.
  - `LoadAsync` returns an `IResult` first, in one of three shapes (superseded by note 54: a `ProblemDetails` first, and the caller is the middleware's, never in the tuple):
    - the gate tuple `(IResult, Room?, Person)` from a `RoomAccess` loader, optionally followed by **one record** of further reads (Tasks 3, 5–7, `PostMessage`);
    - `(IResult, <one decision record>)` from a hand-written loader (`DeleteRoomEndpoint`, `DeleteThreadEndpoint`);
    - `CreateSharedRoom` has no room gate: its `LoadAsync` returns `Task<Person>`, and its refusal is in `ValidateAsync`.
  - **Declare `LoadAsync` first in the class, before `Validate`.** Where `Validate` consumes nothing from `Load`, as in `RenameRoom`, the order of the two rests on declaration order alone.
  - `Validate` (where it exists) returns `IResult`: `WolverineContinue.Result()` or today's exact refusal (superseded by note 54: a `ProblemDetails`, `WolverineContinue.NoProblems` to go on). A 400 or 409 is the same `Results.Problem(...)` as today.
  - The endpoint method takes values, not a session, unless it must lock a stream (K5) or commit explicitly (Task 4).
  - A fixed 204 is `[EmptyResponse]`.
- **A loader or `Validate` never returns a `null` `IResult`.** It returns `WolverineContinue.Result()` or a refusal. The generated check is `if (result != null && !(result is WolverineContinue))` (decompiled `recheck/MaybeEndWithResultFrame.cs:45`), so a `null` *continues*. (Superseded by note 54: a `null` `ProblemDetails` throws, a 500; never return one.)
  - On a refusal, every other value in the tuple is still non-null and holds nothing beyond the gate's own reads. Each loader's task tests this in `GateLoaderTests`.
  - `TransferTarget`: empty `Roles`.
  - `OrgPeople`: `Ids = []`, `People = null`.
  - `RoomDeleteAsk`: `Room = null`, `Chats = 0`, and `Asked` as read (the record is the gate's first read).
  - `ThreadDeleteAsk`: `Asked` as read, and `Room` as far as it was read before the refusal.
- **Never return an enum, a string, a `Guid`, a number or a `bool` from `Load` to be matched by type.** Return a record or the verdict (a `ProblemDetails`, note 54) instead.
  - `HttpChain`'s constructor runs every middleware method through the HTTP parameter strategies (decompiled `HttpChain.cs:1562-1566`, `HttpGraph.TryMatchParameter` `HttpGraph.cs:486-509`).
  - `RouteParameterStrategy.CanParse` accepts enums and any type with a `TryParse` (`mydecomp/Route.cs:143-155`).
  - So `QueryStringParameterStrategy` (`mydecomp/Query.cs:10-19`) binds such a parameter from `?name=`. For `RoomGate`, that would default to `Allowed`, and the gate would fail open.
- **Every parameter that `Load` supplies carries `[NotBody]`**, in `Validate` and in the endpoint method, in every chain. Why:
  - `JsonBodyParameterStrategy.TryMatch` takes the first concrete, non-service parameter of a non-GET chain as the JSON body, until the chain has a request type (decompiled `JsonBody.cs:24-60`). `Room`, `Person` and the records are concrete.
  - `[NotBody]` is honoured earlier, by `FromServicesParameterStrategy`, which returns a match with no variable (`mydecomp/FromServices.cs`). The argument is then resolved by type from `Load`.
  - In a chain that has a body, the **body parameter comes first** in the endpoint method's signature.
  - **Never put `[NotBody]` on a route value, a query value, an `HttpContext` element or the body parameter itself.** It switches off all HTTP binding for that parameter.
  - `[NotBody]` matters most in a bodyless chain's endpoint method. In `Load` and `Validate` it is harmless and protective: middleware is matched after `MapToRoute` sets the request type (decompiled `HttpChain.cs:1625-1640`). It is kept there for uniformity.
- **No read before the gate decides.** A loader reads only what the gate needs until the gate has allowed the caller: the caller, the room, and (for a thread) the thread. Anything else is read only after a continue: org people, a transfer target, a thread's starter, chat counts. This is the same argument as lock-after-gate (#6).
- **Never return two values of one type from `Load`.** Wrap the second in the record.
- **Types in a `Load`, `Validate` or endpoint signature are public.**
- **Never load a document that `ReadPathTests` rules through `[Entity]`, `[All]` or a query plan** (`tests/Meshstead.Web.Tests/Architecture/ReadPathTests.cs:18-37`).
- **One endpoint per file** (`LayoutTests`). One message type per handler class.
- **No personal names in tests.** No new package.
- **Commit style:** `refactor(rooms): …`, `refactor(lifecycle): …`, `test(web): …`. A body of a few `-` bullets, ending with the session trailer the controller gives.

## Template notes (from Opus's reviews of Tasks 3-12; binding for the later tasks)

1. **Atomicity.** A test named "... in one commit" needs a failing-commit half that can fail in both orders: `f.CommitFailure.ArmInsert` on the audit (expect 500) and `ArmDocuments<Room>()` on the room (expect 409), each asserting nothing was stored and no `LifecycleNotice` was sent. Copy `a_rename_that_fails_to_commit_changes_nothing_and_tells_no_one`. When you mutate to a split commit, the second session must LOAD the room first (a save of a room it never loaded answers 409 for the wrong reason).
2. **Load/Validate order rests only on declaration order** (generated lines verified). Every migrated endpoint with a `Validate` needs a refusal row in `refusals_keep_their_status_and_empty_body` where a refused caller also sends something `Validate` would refuse: an invalid body, or for bodyless chains whose `Validate` checks the room, a room state it refuses (archived, for StartThread and PostMessage).
3. **Stale-write mutation.** The named mutation for every "stale ... refused, not merged" test is `Program.cs:167` `UseOptimisticConcurrency(false)` on `Room`, not a separate query session (which also fails an un-raced write with a 409). Race tests wait on `f.RoomGate.FirstHeld.WaitAsync(...)`, never a `Task.Delay` loop.
4. **First callers pin what Task 3 left unpinned:** Task 4: `LifecycleNotice.RoomDeleted`'s audience, including an owner who is not in `People`. Task 6: `RoomChange.Created` (assert `IsNew`; a second create fails rather than overwrites) and the `before` argument of `RoomChanged` where `before != room.People` (snapshot `[.. room.People]` before mutating the list). Tasks 7 and 8: `MemberAsync` and `MemberOfThreadAsync`, both shapes (non-member: empty 404 with a null room and the caller set; member: continues, and for the thread gate the room is the chat's own). Task 11: `ThreadDeleted` has no owner in its audience (today's rule): state it, do not change it.
5. **`GateLoaderTests` was never created** (the File Structure line 252 is wrong). Task 4 creates it first.
6. **Each decision test asserts the audit list** (`Audits.ShouldHaveSingleItem()` or the exact list), so a forgotten `.Noted` is caught there and not only by an integration test.
7. **Decision tests:** reuse the one `FixedClock` in `RoomEndpointDecisionTests`; keep the concrete audience assertion (`[member, owner.Id]`) beside the `Audience(...)` comparison (the comparison alone is tautological); test name boundaries at `MaxLength` and padded.
8. **Alba query strings** go through `s.ConfigureHttpContext(...)`.

9. **GateLoaderTests assert reads, not just values** (Task 4's review). Each refusal row sets the shared `QueryCounter` (`tests/Meshstead.Web.Tests/QueryCounter.cs`) as the loader session's `Logger` and asserts that no command touches the tables that may be read only after a continue (Task 5: the transfer target, `OrgPeople`; Task 6: the org's people; Task 7: the thread's starter; Task 8: whatever follows the gate); the allowed control asserts the same read happens. `Touched(table)` matches the whole identifier (a substring match made `mt_doc_room` match `mt_doc_roomdeletion`). The named mutation: perform the read before the gate and discard the result on a refusal.
10. **A narrowed catch is guarded by an integration test**, not by the pure predicate test (`a_lost_race_is_only_a_conflict` stays green when the catch is widened); that holds for Task 4's room delete. **`DeleteThreadEndpoint` has no catch and needs none** (Task 8's review, verified against the origin code): every writer that CREATES a `ThreadDeletion` (this endpoint and `DeleteRoomHandler.RetireAsync`) writes under the chat's stream lock (two writers UPDATE an existing record outside it: the erase's completion store, whole record, and Task 10's `ThreadEraseResent` patch, `ResentAt` only; neither can create a record, so the chat delete still has no lost-race path at its insert and needs no catch), and the endpoint re-reads the record under it, so a loser answers at the raced check and never reaches a commit. A commit failure is answered as the failure. Do not add a catch, and do not port Task 4's non-race test to the chat delete.
11. **`[NotBody]` in a bodyless chain is proved by the refusal rows** (they answer 400 when it is removed, in milliseconds). Race and retry tests also go red but only after their 30 s / 60 s waits, so a full-class run under that mutation looks hung: run `WireSurfaceTests` for it.
12. **Task 10 keeps Task 4's asked-again pin green** (`a_room_delete_asked_for_again_whose_commit_loses_...`) and adds the real race: a second re-send, and `DeleteRoomHandler` completing the record.

13. **Decision tests call the endpoint as someone who is not the owner** (an org admin) wherever the endpoint records an actor, and assert that admin is the actor (Task 5's review: recording `room.Owner ?? caller.Id` left all 61 tests green). Keep `Owner()` for the room and use the `Admin(owner)` helper.
14. **Read pins use `Bound` (which flattens array parameters) plus a command count.** A refused loader's commands are pinned to the gate's own reads (the caller and the room); name two mutations: the read as `LoadAsync`/`Query`, and the same read as a batch or `Contains` load.
15. **No control assertion that the gate itself satisfies.** A control must fail if the post-gate read is removed.
16. **`[NotBody]` in a chain that has a body cannot be proved by a request** (the generated code is byte-identical without it). Do not spend a mutation on it per task. One structural reflection test lands at the end of the migration (Task 13's last step): for each `*Endpoint` class with a `LoadAsync`, every parameter of `Validate*` and of the `[Wolverine*]` method whose type is one of the values `LoadAsync` supplies (its tuple elements, or its one value for `CreateSharedRoom`; other than `IResult`) carries `NotBodyAttribute`; the rule discovers every type with a `[Wolverine*]` method and fails on one whose loader shape (`Load`, `Before`, `BeforeAsync`, or a `LoadAsync` on a class not named `*Endpoint`) it does not read.
17. **Stale-write and atomicity theories per endpoint** are needed only where the endpoint itself takes a session or a store, or its commit is not the generated `RoomChange` path (`PostMessage` and `DeleteThreadEndpoint` in Task 8, and anything that commits explicitly). For value-returning endpoints the shared path is pinned by rename's theories; say so in the report instead of copying them. The cheapest split-commit mutation is a second session inside `RoomChange.Execute` that loads the room first.

18. **Declaration order matters even when `Validate` consumes the loader's values** (Task 6's review). Wolverine calls the loader first to produce the values, but checks the verdicts (the `IResult`s then, `ProblemDetails` since note 54) in declaration order, so a `Validate` declared first runs on a refused caller's null room and its answer (or a `NullReferenceException` 500) wins. Keep `LoadAsync` first; the refusal rows catch a swap (keep note 2's rows for StartThread and PostMessage: an archived room for a non-member).
19. **One allowed row per clause of a conditional post-gate read.** Where a loader reads X only when A, B and C hold, give each clause a row where it alone stops the read; name the per-clause mutation. A clause that is unreachable by construction is said so in the report and not counted as coverage.
20. **A conditional read that a later `Validate` refusal makes useless is acceptable** when avoiding it would repeat `Validate`'s rules; name every such refused case in the loader's doc comment.
21. **Refusal rows also assert `Bound(x)` false** for an id that only a post-gate read would bind (neither the caller nor the room), beside the counts; choose the request so such an id exists (a thread's starter in Task 7).
22. **G (audit actor as owner) is equivalent where the caller is the owner by construction** (create): say so and do not count it as coverage.
23. **Task 7 owns the `GateLoaderTests` rows for `MemberAsync` and `MemberOfThreadAsync`, both shapes** (LeaveRoom already uses `MemberAsync`, and its outsider refusal row pins an empty 404; the fixed RFC 404 body since note 54).

24. **Pin lock-after-gate for PostMessage and DeleteThreadEndpoint** like Task 7's `an_outsider_is_refused_a_send_away_without_waiting_for_the_chats_lock`: a refused caller answers while another session holds the chat's stream lock (wait with `EventuallyAsync(() => refused.IsCompleted || WaitingOnALockAsync() > 0)` and assert `IsCompleted`). For DeleteThread use both the outsider (404) and the member who may not delete (403: `ThreadDeleteAsk` refuses before `ThreadStarter.OfAsync` and before the lock). The named mutation: the exclusive fetch placed before the gate.
25. **A refused caller's `Validate` always gets a null room**, so the archived-room row for PostMessage catches a declaration swap only as the plain row does; its unique value is against a loader that checks `room.Archived` before membership (an outsider would be answered 409). Say so in the row's comment.
26. **Verify every brief-named mutation before citing it** (Task 7's Step 5 named a test that cannot see the bug). Add the test that can, and say so in the report.
27. **Read-under-the-lock tests** follow `a_send_away_that_was_waiting_for_the_lock_when_another_dismissed_the_agent_...`: pass the gate on state A, wait on the held lock, the holder commits state B, assert the request acted on B. For PostMessage the existing closed-while-waiting test is the B = closed case; add a B the gate does not check if Post reads one under the lock.
28. **`EventuallyAsync` reuse is acceptable for Postgres lock waits only.** Message completion uses tracked sessions, and room saves use `RoomGate.FirstHeld`.

29. **Check a plan premise against the origin code before writing its test** (`git log -S catch -- <file>`, `git show <base>:<file>`). Note 10 assumed a catch that never existed in the chat delete; a test written for a premise that does not hold is a finding.
30. **In a race test, seed the winner's state as it really is at the moment of the race:** a just-committed `ThreadDeletion` is unfinished (`CompletedAt = null`). A finished record makes every "sends nothing" assertion unable to fail. The same applies to Tasks 11-12's erase tests: choose the state in which the mutation would act.
31. **A clause only a loader test sees can often be pinned at the wire** by seeding the store straight in (another org's person in `People`, `DeletingAt` on the room). Choose a caller for whom the clause is the only refusal on the whole path (the owner, not a member), so the mutation shows as a write, not a different refusal code.
32. **A guard repeated in the endpoint method hides the loader's own copy at the wire** (`Delete` re-checks `MayHear`): the loader test is then the only guard of the loader's copy; keep that row and name it in the report.
33. **Tasks 11-12:** `DeleteRoomHandler.RetireAsync` is the second `ThreadDeletion` writer and is safe only because it takes the chat lock before its store: keep the `FetchForExclusiveWriting` before the `LoadAsync<ThreadDeletion>`/`Store` when the commit moves to the framework, or the erase's upsert silently overwrites the record the chat's own delete inserted (corrected by Task 12's review: not a duplicate key; the chat delete re-reads under the lock).
34. **Task 10, thread side:** the asked-again branch is now `Delete`'s first statement and its pure test passes a null session; Task 10's `session.Store(asked)` will touch the session, so update `a_delete_asked_again_answers_only_who_may_hear` (stub the session, or split the "inside the window" rows from the store). The raced path must keep sending nothing; Task 8's fixed test pins that.

35. **A policy behind a gate needs its own rows.** Where an `[Authorize(Policy = ...)]` route gains or keeps a room gate, give the policy a refusal row for a caller the gate alone would allow, and one it would answer differently: the non-admin owner (200 without the policy) and the outsider (404 without it). Name the mutation "drop the attribute". Applies to Task 14 and Task 15 if they run.
36. **A filter line you touch needs a sibling it must exclude.** For every rewritten `Where` that scopes a list (to a room, an org or a thread), seed one row the filter must drop (another room's chat, a private room's chat) before asserting the exact set. Name the widening mutation.
37. **Pin the order of a list the client renders as sent.** No `ignoreOrder` where the endpoint sorts.
38. **Task 10:** `ResentAt` must not reach `GET /api/admin/thread-deletions`. The guard is `the_deletion_list_keeps_its_json`'s exact-names assertion: do not add the field to `ThreadDeletionRow`; seed one of that test's rows with `ResentAt` set; name the mutation "`ThreadDeletionRow` gains `ResentAt`".
39. **N+1 rules are pinned at the caller.** A reader- or service-level one-query test cannot see a loop in the endpoint that calls it: call the endpoint method directly on a `QueryCounter` session and name that test for the mutation.
40. **Harness:** a fresh scratch worktree per mutation gets its own remote folder and therefore a full build, which sidesteps the stale-mtime problem (rsync keeps old mtimes, so a reused scratch folder can keep the previous mutation's binary). Remove `~/remote-tests/<prefix>-*` afterwards.

41. **Task 11 (the chat erase returns its messages; the framework commits).**
   - The erase's completion write may stay a whole-record store, through `MartenOps.Store` or the session. It must stay in the handler's own session, after its `LoadAsync<ThreadDeletion>`.
   - `a_repeated_delete_held_while_the_erase_completes_leaves_the_completion_as_the_erase_wrote_it` must stay green. It is the only test that sees a re-send overwriting the erase, and the only test that sees the erase running twice.
   - Do **not** "simplify" `ThreadEraseResent` into a `Store` of the read record: R5 shows that the erase then really runs twice.
   - If the erase changes to a patch of `CompletedAt`, say so. The comment beside the asked-again branch ("an erase that read the record before this write stores it with the old ResentAt") would then be out of date.
42. **Task 12 (`DeleteRoomHandler` returns its messages; the framework commits).**
   - The closing step's `RoomDeletion` store must stay version-checked: stored in the session that loaded it at the top of `EraseAsync`, not stored fresh from another session. A re-send can now commit `ResentAt` between that load and the step's commit.
   - The closing step losing that race is what keeps a re-send from overwriting `Lists`, `StandingApprovals` and `CompletedAt` (or being overwritten by them).
   - If the commit moves outside the handler's `try`, a `ConcurrencyException` from it is no longer logged redacted by `RoomEraseFailedException`. Keep the redaction; Task 12 already owns this.
   - Add, or name, a test where a re-send commits while a closing step is held at its commit. Expected: the step's commit loses, nothing of it is sent, and the record is completed once.
43. **A bound that silences a path hides the other guards on that path.** Wherever a later task adds a gate before an existing "sends nothing" or "writes nothing" assertion, every existing test of a *different* guard on the same path must be moved outside the new gate's reach, as I1 shows. Name a mutation of the other guard and run it.
44. **Integration tests cannot stand on a time edge.** `TestClock` is the system clock plus an offset, so real time passes between two asks. Pin `>` versus `>=` with a pure test, and keep integration offsets at least a second away from the edge (`PastTheBudget = ResendAfter + 1 s`).

45. **A returned-messages handler pins "a failed commit sends nothing" for every kind of message it returns,** not just one. For each message type the handler returns on the failing path, assert `Tracked.Sent.MessagesOf<T>()` empty, and `Tracked.Scheduled.MessagesOf<T>()` empty for delayed ones, after `until: new FirstRetry()`. The named mutation sends one of them on `new Wolverine.Runtime.MessageBus(runtime)` (non-transactional; add an `IWolverineRuntime` parameter). For Task 12 that is the room notices, `DeleteThread`, the delayed `DeleteRoom` and both `RemoveWorkspace`s.
46. **Count delayed self-sends.** Task 12's `DeleteRoom.DelayedFor(SweepDelay)` (under `:136`'s condition and under `firstTime`) needs a test that sees it scheduled exactly once per step. A doubled one should fail by a count, not by a side effect that a second run happens to repeat. Name the mutation "scheduled twice".
47. **R4 holds for Task 12 as written.** The generated `catch (System.Exception)` wraps `OperationCanceledException` exactly as an unfiltered hand-written catch does. `Executor` has no OCE rule, and `ClearAllAsync` runs before the retry is scheduled, so a failed commit's cascades are dropped. Task 12 does not need to re-prove this. It does need to read its own generated file and keep `=> throw …`.
48. **Mutations that change a handler's signature** need no codegen in a fresh scratch worktree. It has no `Internal/Generated` folder, and the test host runs `Dynamic`. Never copy a Generated folder into a worktree whose handler signature you changed.

49. **A returning `OnException` hook does two things wrong.** It swallows the failure, and it also flushes the failed commit's cascades.
    - The reason: `Executor` calls `ClearAllAsync` only in its `catch`, and `MessageSucceededContinuation` flushes `_outstanding`.
    - Any handler that gains a hook keeps `=> throw …`, and its doc comment says both effects.
    - Task 13's planned handlers have no hook. This applies only if one is added.
50. **Task 13 Commit A makes two cascading handlers transactional** (R5). Their cascades (`ExpireApproval`, and whatever
    `RoomPeopleChangedHandler` returns) now go through the Marten outbox. So a commit failure in that chain sends none of them. Nothing there
    stages writes, though, so the generated commit is a no-op. Do not add "sends nothing on a failed commit" tests for a commit
    that has nothing to fail. Do say in the report that the cascade's delivery now rides the outbox.
51. **A stale-write mutation is `UseOptimisticConcurrency(false)`** (note 3), never `session.Eject(doc); session.Store(doc)`.
    - My M5b (eject, then store) left every version-dependent test green, 42/42. That fits the session's version tracking
      surviving `Eject`, so it is not a version-off mutation. Do not cite it as one.
    - `Patch` is no substitute either. Test predicates on `AllChangedFor<T>()` do not see it, so holds and arms stop matching for
      the wrong reason.
52. **Lock-order pins** (Task 13 Commit B, the shared closed-thread check under `TurnWriter`'s lock). Use I1's shape:
    1. a holder session takes `FetchForExclusiveWriting`;
    2. the request waits (`WaitUntilWaitingOnAsync("mt_streams")` or `ThreadCloseTests.WaitingOnALockAsync`);
    3. the holder commits the competing writer's state;
    4. assert that the waiter acted on that state.

    The named mutation moves the guarded read before the lock.
53. **`PlayScheduledMessagesAsync` ignores delays, and `ScheduledCount` counts envelopes.** Where a delay matters, assert the
    envelope's `ScheduledTime` (M2).

54. **Return types and the caller (owner, 2026-11-16; supersedes the `IResult` template).** Gates, loaders and `Validate` return
    `ProblemDetails` (`WolverineContinue.NoProblems` to go on, by reference; refusals from `Refusals`, never `null`). The caller is the
    middleware's `[NotBody] Person`. Refusals carry the fixed RFC problem body. `IResult` remains only under the three defaults of
    `2026-11-16-idiom-cleanup-2.md`, in the files that say why at the code (`// Idiom deviation:`), and `ReturnTypeTests` holds the list.
    (`2026-11-16-idiom-cleanup-2.md` calls this note 28; 28 was taken, so it is 54 here.) What it supersedes is marked in place: the
    Architecture lines on the gate's shape and `[EmptyResponse]`, survey rows 5a/5b, the wire rule "which answers are empty", the template
    rules on `LoadAsync`'s and `Validate`'s `IResult` and on a `null` `IResult`, the `Load` rule's "or the `IResult`", Review Focus 1, and
    notes 18 and 23. The task texts below (Tasks 1-13) record what shipped then, in the old shape; read them as history, not as the
    template. Where this plan and a skill differ, the skill wins.

## Review Focus

1. **A refused caller on any migrated route.** They get exactly today's answer: an empty 403 for a member who may not, and an empty 404 for an outsider or for a private room under the managed gate (superseded by note 54: the fixed RFC problem bodies, `ProblemBodies.Forbidden`/`NotFound`). The order holds: gate, then 400, then 409. Nothing outside the gate is read for them. Covered by Task 1, `refusals_keep_their_status_and_empty_body`, and every task re-runs it. On a policy-guarded route behind the managed gate, the gate's 403 for a member hides the policy's 403: the policy needs refusal rows for callers the gate would allow (the non-admin owner) or answer 404 (an outsider).
2. **The gate cannot be talked past.** A request that adds `?gate=Allowed`, or a JSON body for a bodyless route, changes nothing. This is the class Fable found. Covered by:
   - Task 3: `a_query_string_cannot_open_the_gate`, proven able to fail by spike S1 (vi);
   - Task 1: the refusal row that sends a `Room` body to `POST archive`;
   - Task 1: the refusal rows that send an invalid body to body routes.
3. **Two writers on one room.** A stale save is refused with 409, never merged. That holds only if `RoomChange` stores the room in the same session that loaded it: "a session will now only be able to update a document if the document has been unchanged in the database since it was initially loaded" ([martendb.io/documents/concurrency.md](https://martendb.io/documents/concurrency.md)). Covered by Task 3, `a_stale_rename_is_refused_not_merged`, and `RoomManageTests.cs:462`.
4. **Delete races.**
   - The loser of two simultaneous room deletes answers 202 and sends nothing.
   - A delete that loses to a rename still answers 409.
   - Any other failure is not answered as a win.

   Covered by Task 1, Step 4, and Task 4.
   The chat delete's loser is answered from the winner's record under the stream lock (Task 8, `ThreadCloseTests.a_delete_that_waited_for_the_lock_while_another_deleted_the_chat_...`, with an UNFINISHED winner record so that "sends nothing" can fail); it has no catch to narrow.
5. **An erase whose commit fails.** The log holds ids and types only. The erase is retried and finishes. Covered by Task 1, Step 5, and Tasks 11–12.

## File Structure

```
src/Meshstead.Web/Chat/RoomAccess.cs          + ManagedAsync, MemberAsync, MemberOfThreadAsync (each (IResult, Room?, Person)), Answer(this RoomGate)
src/Meshstead.Web/Chat/LiveMessages.cs        + LifecycleNotice.RoomChanged / RoomDeleted / ThreadDeleted factories
src/Meshstead.Web/Lifecycle/RoomChange.cs     (new) RoomChange : IMartenOp
src/Meshstead.Web/Lifecycle/DeletionAnswer.cs (new) MayHear, IsLostRace
src/Meshstead.Core/Rooms/RoomRecords.cs       + For(...) (pure); Note(IDocumentSession, ...) deleted with its last caller (Task 6)
src/Meshstead.Core/Rooms/IConversationReader.cs, MartenConversationReader.cs   + CountMessagesAsync(IReadOnlyCollection<Guid>)
src/Meshstead.Agent/Turns/TurnWriter.cs       + WriteThreadAsync (no turn guard), own commit
src/Meshstead.Web/Lifecycle/*.cs, Chat/{StartThread,PostMessage,SendAway}.cs, Admin/{SetRoomPeople,CreateSharedRoom,AdminRoomAudit}.cs   migrated
tests/Meshstead.Web.Tests/Api/WireSurfaceTests.cs                (new) route surface, refusal table, no-op table, query-string gate
tests/Meshstead.Web.Tests/Rooms/RoomEndpointDecisionTests.cs     (new) pure tests of Validate and endpoint methods, no host
tests/Meshstead.Web.Tests/Rooms/DeletionAnswerTests.cs           (new, Task 4) MayHear, IsLostRace
tests/Meshstead.Web.Tests/Api/GateLoaderTests.cs                 (new in Task 4, extended by Tasks 5-9) a refused caller is read nothing more
src/Meshstead.Web/Admin/AdminRoomAudit.cs, Lifecycle/AdminThreadDeletions.cs   + RoomAuditRow, ThreadDeletionRow (Task 9)
src/Meshstead.Core/Rooms/ThreadDeletion.cs, RoomDeletion.cs      + trailing DateTimeOffset? ResentAt (Task 10)
tests/Meshstead.Web.Tests/QueryCounter.cs                        (moved out of Leak/ReaderPrefilterTests.cs:284)
```

## Spike rulings

*Filled in by Task 2 (2026-11-13). Tasks 3–8 read R1 and R2 first; Tasks 11–12 read R4; Task 13 reads R5. All four are GO; no fallback applies.*

Generated by Task 2 on throwaway branch `spike/wolverine-idioms` (cut from `2b43463`; deleted afterwards). Wolverine 6.64, Marten 9.59. Generated files are quoted as written, whitespace trimmed; the `Meshstead.Web.Lifecycle.` prefix is dropped from the endpoint class names for width only.

- R1 (S1, compound endpoint: the `Load` gate, `Validate`'s arguments, `[NotBody]`, a body type in `LoadAsync`, the query-string control): **GO** (i)-(vi) all confirmed on `PUT_api_rooms_roomId_name.cs`, `POST_api_rooms_roomId_archive.cs` and `PUT_api_rooms_roomId_owner.cs`. `RoomManageTests` + `RoomArchiveTests` + `WireSurfaceTests`: 70/70 green on the templates. `LoadAsync` takes `roomId`, `httpContext.User` and `((Marten.IQuerySession)documentSession)`, the same `documentSession` that later runs the op and `SaveChangesAsync` (R2). The `WolverineContinue` check follows every loader (and `Validate`) before anything else runs. Every `[NotBody]` argument of `Validate` and of the endpoint method is the loader's tuple variable; no `Query[...]`, route read or `ReadJsonAsync<Room|Person>` appears in any of the three files. In `TransferRoom` the one `cmd` (the single `ReadJsonAsync`) goes to both `LoadAsync` and `Validate`. Rename/Archive `LoadAsync` lines have the same shape as Transfer's, minus `cmd`.
  - (v) negative control: removing `[NotBody]` from `ArchiveRoom.Post`'s `Room` gives a **silent** `ReadJsonAsync<Room>`, not an error; the loaded room is then deconstructed over that variable. A request with no body answers 400 (14 tests red: every `PostArchive` refusal row, `no_op_changes_write_and_send_nothing`, 10 `RoomArchiveTests`). A request that does carry a `Room` body is still handled correctly, because the loader's value overwrites it (see report). Restored.
  - (vi) mutation proof of `a_query_string_cannot_open_the_gate`: with `Validate(RoomGate gate, RenameRoom cmd)` and a loader that also returns the `RoomGate`, `gate` is bound from the query (`Validate(gate, cmd)` is passed that variable, not the loader's `roomGate`, and an absent `?gate` defaults to `Allowed`, so it fails open). The test's member row went red answering **204** (expected 403); the outsider row also red (204, expected 404). Collateral: the 3 `PutName` rows of `refusals_keep_their_status_and_empty_body` went red (400 instead of 403/404) and `the_owner_renames_a_room_and_a_member_cannot` too. Discarded.

```csharp
var (cmd, jsonContinue) = await ReadJsonAsync<Meshstead.Web.Lifecycle.TransferRoom>(httpContext);     // Transfer: the one body read
(var result1, var room, var person, var transferTarget) = await TransferRoomEndpoint.LoadAsync(roomId, cmd, httpContext.User, ((Marten.IQuerySession)documentSession), httpContext.RequestAborted).ConfigureAwait(false);
if (result1 != null && !(result1 is Wolverine.Http.WolverineContinue))
var result2 = TransferRoomEndpoint.Validate(cmd, room, transferTarget);
(var roomChange, var lifecycleNotice) = TransferRoomEndpoint.Put(cmd, room, person, _timeProvider);
var result2 = RenameRoomEndpoint.Validate(cmd);                                                          // Rename
(var roomChange, var outgoingMessages) = ArchiveRoomEndpoint.Post(room, person, _timeProvider);         // Archive
var (room, jsonContinue) = await ReadJsonAsync<Meshstead.Rooms.Room>(httpContext);                      // (v) control, Archive without [NotBody]
string gate_rawValue = httpContext.Request.Query["gate"];                                                // (vi) mutation, Rename
```

- R2 (S2, side-effect return: `RoomChange` and `RoomChange?`, a null `LifecycleNotice?`, `OutgoingMessages` under `[EmptyResponse]`): **GO** In all three files `roomChange.Execute(documentSession)` comes before the cascade and before `SaveChangesAsync`; the custom `IMartenOp` is executed under a `roomChange != null` guard, so `ArchiveRoom`'s `RoomChange?` and `TransferRoom`'s are null-guarded by Wolverine, not by us. A null `LifecycleNotice?` (`TransferRoom` to the current owner) is skipped: decompiled `MessageContext.EnqueueCascadingAsync(object? message)` returns on `message == null` (the HTTP context has no `Envelope`, so the response-type branch is not taken), and the no-op test `no_op_changes_write_and_send_nothing` (owner to current owner) is green. `OutgoingMessages` is enqueued (iterated, one message each) before the commit, under `[EmptyResponse]`, and flushed after it; status 204 is set after `SaveChangesAsync`.

```csharp
if (roomChange != null)
    roomChange.Execute(documentSession);                  // "Placed by Wolverine's ISideEffect policy"
await messageContext.EnqueueCascadingAsync(lifecycleNotice).ConfigureAwait(false);      // Archive: (outgoingMessages)
await documentSession.SaveChangesAsync(httpContext.RequestAborted).ConfigureAwait(false);
if (httpContext.Response is { HasStarted: false, StatusCode: 200 }) httpContext.Response.StatusCode = 204;
await messageContext.FlushOutgoingMessagesAsync().ConfigureAwait(false);
// decompiled Wolverine.Runtime.MessageContext.EnqueueCascadingAsync: if (message == null) { return; }
```

- R4 (S4, handler `OnException` around the commit): **GO** `DeleteThreadHandler` with `public static void OnException(Exception e, DeleteThread m, Envelope envelope, ILogger<DeleteThread> log) => throw Failed("Erasing", m.ThreadId, envelope, log, e)`, `Handle` returning `Task<OutgoingMessages>` and no explicit commit. (i) the `catch` encloses `documentSession.SaveChangesAsync` and the outbox flush (they sit inside the same `try`). (ii) the hook is the whole `catch` body and throws, so the replacement `ThreadEraseFailedException` leaves `HandleAsync` (a non-throwing hook would swallow the exception: keep the `throw`). (iii) `Envelope` binds to `context.Envelope`, the logger to the message's `ILogger<DeleteThread>`. (iv) `catch (System.Exception exception)`, so an `OperationCanceledException` goes through the hook exactly as today's `catch (Exception)` does. `ChatDeleteTests` 27/27 green, including `a_failed_erase_commit_logs_no_store_text_and_finishes_when_tried_again` and `a_failed_erase_logs_no_path_and_finishes_when_tried_again` (`:570`, the file-store failure). The class-level `chain.OnException<Exception>().ScheduleRetry(...)` in `Configure` is untouched and still applies after the replacement exception leaves.

```csharp
await documentSession.SaveChangesAsync(cancellation).ConfigureAwait(false);
await context.FlushOutgoingMessagesAsync().ConfigureAwait(false);
catch (System.Exception exception)
Meshstead.Web.Lifecycle.DeleteThreadHandler.OnException(exception, deleteThread, context.Envelope, _loggerForMessage);
var outgoing1 = await DeleteThreadHandler.Handle(deleteThread, documentSession, _artifactFileStore, threadEraser, _timeProvider, _loggerForMessage, cancellation).ConfigureAwait(false);
```

- R5 (S5, message handler with `IQuerySession`): **GO** `RoomArchivedHandler.Handle(RoomArchived m, IQuerySession q, ...)` makes the generated handler transactional: `documentSession` is the outboxed Marten session (a writable session passed as the `IQuerySession`), followed by an extra `SaveChangesAsync` that is a no-op (nothing is staged: the work goes through `TurnWriter`'s own commits) and an outbox flush. Today's (`IDocumentStore`) generated handler is not transactional: the cascade is enqueued bare, with no session, no commit and no flush. The cascades (`ExpireApproval`) are flushed. `RoomArchiveTests` 16/16 green, including `archiving_cancels_waiting_cards_and_lets_a_running_step_finish` (`:215`, which needs the cascaded `ExpireApproval`).

```csharp
// before: var outgoing1 = await RoomArchivedHandler.Handle(roomArchived, _documentStore, _turnWriter, _loggerForMessage, cancellation)
// after:  var outgoing1 = await RoomArchivedHandler.Handle(roomArchived, ((Marten.IQuerySession)documentSession), _turnWriter, _loggerForMessage, cancellation)
await context.EnqueueCascadingAsync(outgoing1).ConfigureAwait(false);
await documentSession.SaveChangesAsync(cancellation).ConfigureAwait(false);       // after only; the extra no-op commit
await context.FlushOutgoingMessagesAsync().ConfigureAwait(false);                 // after only
```

Notes carried into later tasks (from the spike report): (1) without `[NotBody]` the loaded room overwrites the body-read variable, so a missing `[NotBody]` shows as a pointless body read (a 400 on a bodyless request), caught by the no-body refusal rows, not by `a_body_cannot_stand_in_for_the_loaded_room`; (2) in a chain with a body the body is read before the gate, as today; (3) in Alba put a query string with `s.ConfigureHttpContext(...)`: `.ToUrl("…?gate=…")` answered 405; (4) an `OnException` hook that does not throw swallows the failure, so Tasks 11–12 keep `=> throw …`; (5) R5 is a mild behaviour change: the cascade now goes through the Marten outbox.

S3 (endpoint `OnException` for the delete race) was dropped. The review settled it against: see verdict #1 and Review response, item 3.

---

### Task 1 [Sonnet]: Wire and behaviour pins (tests only)

**Skills:** `wolverine-testing-alba`, `wolverine-testing-integration-marten`.

**Files:**
- Create `tests/Meshstead.Web.Tests/Api/WireSurfaceTests.cs`.
- Add tests to `tests/Meshstead.Web.Tests/Api/RoomDeleteTests.cs` and `ChatDeleteTests.cs`.
- No production change.

**Interfaces:**
- Produces the pins every later task re-runs.
- Reuses `RoomManageTests` `OrgAsync`/`OwnedRoomAsync`, `RoomTestData`, `f.CommitFailure`, `f.RoomGate` (`SaveGate<Room>`) and `f.Logs`.

- [ ] **Step 1: `the_routes_are_unchanged`.**
  - Read the route table: `f.Host.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()`.
  - For each endpoint, take `HttpMethodMetadata.HttpMethods` × `RoutePattern.RawText`. Keep the ones starting `/api/`, and sort ordinally.
  - The result must equal a literal list of **67** `"VERB /route"` strings. Build the list from `grep -rhoE '\[Wolverine(Get|Post|Put|Delete)\("[^"]*"' src --include=*.cs | grep -v Generated`.
  - Mutation: rename one route. The test goes red.
- [ ] **Step 2: `refusals_keep_their_status_and_empty_body`.** A theory over (method, URL, caller, expected status). For every row, also assert:
  - the body is empty (`result.ReadAsText()` is `""`);
  - the room is unchanged, and its audit count is unchanged.

  The rows:
  - **Managed routes**, each three times: a member (403), an outsider (404), and the owner on their private room (404). The routes: `PUT name`, `PUT agents`, `PUT owner`, `PUT people`, `POST archive`, `POST restore`, `DELETE /api/rooms/{id}`.
  - **Member-write routes**, as an outsider (404): `POST leave`, `POST /api/rooms/{id}/threads`, `POST messages`, `POST send-away`, `PUT hidden`, `DELETE hidden`, `DELETE /api/threads/{id}`.
  - `DELETE /api/threads/{id}` by a member who neither started the chat nor owns the room: 403.
  - `POST /api/rooms` by a guest: 403.
  - **Routes that take a body send an invalid one**, so a check that ran before the gate would show as a 400 instead of the 403 or 404:
    - `PUT name`: a blank name;
    - `PUT agents`: an unknown agent;
    - `PUT owner`: a guest's id;
    - `PUT people`: an unknown person;
    - `POST messages`: empty text;
    - `POST threads`: a 201-character title;
    - `POST /api/rooms` as a guest: a blank name.
  - **A bodyless route sent a body:** `POST archive` as an outsider, with a JSON `Room` document as the body: 404, empty, nothing changed.

  Expected: PASS today. Mutation: make `RoomAccess.Refusal` (`Chat/RoomAccess.cs:55-56`) return 404 for `Forbidden`. The 403 rows go red.
- [ ] **Step 3: `no_op_changes_write_and_send_nothing`.** In a tracked session:
  - archive an archived room;
  - restore a live room;
  - `PUT owner` to the current owner;
  - send away an agent that is not listening.

  Each answers 204. Afterwards the `RoomAudit` and `RoomNotice` counts are unchanged, and `tracked.Sent` holds no `LifecycleNotice`, `RoomArchived` or `EngagementChanged`. Expected: PASS today. Mutation: delete the archived guard at `ArchiveRoom.cs:29`. The test goes red.
- [ ] **Step 4: race and failure characterisation in `RoomDeleteTests`.**
  - **`a_room_delete_that_loses_to_a_rename_answers_409`.** Arm `f.RoomGate`. A rename by the owner is held as the first save; then a delete. Expected:
    - the rename answers 204 and the delete answers 409;
    - no `RoomDeletion` is stored;
    - no `DeleteRoom` is sent.
  - **`a_room_delete_that_fails_for_another_reason_is_not_answered_as_a_win`.** `f.CommitFailure.ArmInsert(o => o is RoomDeletion)`. Expected:
    - the request fails, with no `RoomDeletion` stored and no `DeletingAt` set;
    - pin the status the host gives on the first run (`UndoTests.cs:378` shows 500 for a refused store write).

  Both PASS today. Mutation: at `DeleteRoomEndpoint.cs:67`, answer `Accepted` even when `AskedAsync` finds nothing. **Both tests go red:** the 409 test gets 202, and the other gets 202.

  These two tests do not guard the narrowing of the catch in Task 4. Today's catch is already the widest one possible. Task 4 adds its own test for the one case the narrowing changes.
- [ ] **Step 5: commit-failure redaction.**
  - **`ChatDeleteTests.a_failed_erase_commit_logs_no_store_text_and_finishes_when_tried_again`**, modelled on `:570`:
    - `f.CommitFailure.ArmCommit(u => u.AllChangedFor<ThreadDeletion>().Any(d => d.CompletedAt != null))`. This throws `ConcurrencyException("Test: this commit lost a race.")` in `BeforeSaveChangesAsync`, so it also hits a framework commit.
    - Delete with `until: new FirstRetry()`.
    - `f.Logs.Entries` contains `nameof(ThreadEraseFailedException)` and `$"Erasing deleted thread {thread} failed on attempt 1"`, and no entry contains `"lost a race"`.
    - Then `PlayScheduledMessagesAsync`: `CompletedAt` is set.
  - **`RoomDeleteTests.a_failed_room_erase_commit_logs_no_store_text_and_finishes_when_tried_again`**: the same for the commit that sets `RoomDeletion.CompletedAt`, with "Erasing deleted room".

  Expected: PASS today. Mutation: delete `await session.SaveChangesAsync(ct)` at `DeleteThreadHandler.cs:106`, so the generated commit runs outside the `try`. The chat test goes red.
- [ ] **Step 6.** Run the full Web suite. Commit: `test(web): pin the HTTP surface, the gates' refusals, no-op writes, delete races and redacted commits`.

### Task 2 [Sonnet]: Codegen spike (throwaway code; the rulings are kept)

**Skills:** `wolverine-handlers-a-frame-architecture`, `wolverine-http-fundamentals`, `wolverine-troubleshooting-http`, `marten-operation-side-effects`, `wolverine-observability-code-generation`.

**Docs:** [http/integration.md](https://wolverinefx.net/guide/http/integration.md), [http/middleware.md](https://wolverinefx.net/guide/http/middleware.md), [handlers/error-handling.md](https://wolverinefx.net/guide/handlers/error-handling.md), [transactional-middleware.md](https://wolverinefx.net/guide/durability/marten/transactional-middleware.md).

**Depends on:** Task 1, whose tests S4 runs.

**Files:**
- A throwaway branch `spike/wolverine-idioms`, cut from the task branch, that is never merged.
- The only lasting change is the "Spike rulings" section of this file.

**Already settled by docs or decompile, so the spike only confirms these:**
- A `Load` tuple's `IResult` stops the request unless it is a `WolverineContinue` (http/integration.md).
- Loaded values pass to later methods by type.
- `[EmptyResponse]` gives 204 and treats every return value as a side effect or cascade.
- A custom `IMartenOp` is executed.
- A returned `null` side effect is skipped (skill `wolverine-handlers-pure-functions`).
- The HTTP `try` encloses `SaveChangesAsync` and the flush (today's generated `DELETE_api_rooms_roomId.cs`).
- Catch order is by inheritance depth (`TryCatch.cs:98-105`).

**VERIFY BY SPIKE:**
- **S1. Prototype three endpoints from the templates:**
  - `RenameRoomEndpoint` (has a body), from Task 3.
  - `ArchiveRoomEndpoint` (no body), from Task 5.
  - `TransferRoomEndpoint` (its body type is also a `LoadAsync` parameter), from Task 5.

  In their generated files, confirm:
  - (i) `LoadAsync` receives the route's `roomId`, `httpContext.User` and `((Marten.IQuerySession)documentSession)`, the same `documentSession` that later runs the op and `SaveChangesAsync`.
  - (ii) The loaded `IResult` is checked for `WolverineContinue` before anything else runs.
  - (iii) Every `[NotBody]` parameter of `Validate` and of the endpoint method is the loader's tuple variable. It is **never** `httpContext.Request.Query[...]`, a route read, or a `ReadJsonAsync<Room>`/`<Person>`.
  - (iv) In `TransferRoom`, the `cmd` given to `LoadAsync` is the one `ReadJsonAsync<TransferRoom>` variable.
  - (v) Negative control: remove `[NotBody]` from `ArchiveRoom.Post`'s `Room` parameter, and record what codegen does. Fable expects a silent `ReadJsonAsync<Room>` rather than an error; the "request type … from middleware … use [NotBody]" error is the other possibility. Restore it.
  - (vi) Mutation proof for `a_query_string_cannot_open_the_gate`. Task 3 adds that test for real, after this spike, so write it on the spike branch first.
    - Give `RenameRoomEndpoint` a `Validate(RoomGate gate, RenameRoom cmd)` that refuses unless `gate == RoomGate.Allowed`.
    - Make `LoadAsync` also return the `RoomGate`.
    - Read the generated code: `gate` is bound from `httpContext.Request.Query`.
    - Run the test. Its member row (`?gate=Allowed`) must go red, answering 204.
    - Record this, then discard the change.

  Run `RoomManageTests` and `RoomArchiveTests`: both green.
- **S2.** In the same files, confirm:
  - `roomChange.Execute(documentSession)` comes before `SaveChangesAsync`;
  - `ArchiveRoom`'s `RoomChange?` has a null guard;
  - a null `LifecycleNotice?` (`TransferRoom` to the current owner) is skipped, not sent;
  - `OutgoingMessages` is enqueued under `[EmptyResponse]` before the commit;
  - the status is 204.
- **S4.** Prototype `DeleteThreadHandler` with `public static void OnException(Exception e, DeleteThread m, Envelope envelope, ILogger<DeleteThread> log) => throw DeleteThreadHandler.Failed("Erasing", m.ThreadId, envelope, log, e);`, with `OutgoingMessages` returned and no explicit commit. In the generated `DeleteThreadHandler*.cs`, confirm:
  - (i) the `catch` encloses `documentSession.SaveChangesAsync`;
  - (ii) the replacement exception leaves `HandleAsync`;
  - (iii) `Envelope` and the logger bind;
  - (iv) an `OperationCanceledException` goes through the same hook, as today's `catch (Exception)` does.

  Run Task 1's `a_failed_erase_commit_logs_no_store_text_and_finishes_when_tried_again` and `ChatDeleteTests.cs:570`.
- **S5.** Change `RoomArchivedHandler` to take `IQuerySession`. Record whether the generated handler becomes transactional (an extra no-op `SaveChangesAsync`) or uses a bare query session, and whether its cascades are flushed. Run `RoomArchiveTests.cs:215`.

- [ ] **Step 1.** S1 and S2: codegen, read, run, then record R1 and R2 (≤ 10 quoted lines each).
- [ ] **Step 2.** S4 and S5: record R4 and R5. A FALLBACK names the plan's fallback that applies.
- [ ] **Step 3.** Fill in "Spike rulings" on the task branch, and delete the spike branch. Run the full Web suite, which must show no change. Commit: `docs(plan): Wolverine idiom spike rulings`.

### Task 3 [Sonnet]: The room template (gate, `RoomChange`, notice factories) and `RenameRoom`

**Skills:** `wolverine-handlers-a-frame-architecture`, `wolverine-handlers-railway-programming`, `marten-operation-side-effects`, `wolverine-handlers-pure-functions`, `wolverine-http-fundamentals`.

**Read first:** R1 and R2. If either is FALLBACK, stop and report.

**Files:**
- Modify `src/Meshstead.Web/Chat/RoomAccess.cs`, `Chat/LiveMessages.cs` (`LifecycleNotice`, `:70`), `src/Meshstead.Core/Rooms/RoomRecords.cs` and `Lifecycle/RenameRoom.cs`.
- Create `Lifecycle/RoomChange.cs`.
- Tests:
  - `tests/Meshstead.Web.Tests/Rooms/RoomEndpointDecisionTests.cs` (new; a plain class with no `[Collection]`, so no host);
  - `tests/Meshstead.Core.Tests/Rooms/RoomRecordsTests.cs` (new);
  - `RoomManageTests` and `WireSurfaceTests` (add).

**Interfaces (produced, used by Tasks 4–9):**

```csharp
// Chat/RoomAccess.cs (internal static class). ManagedRoomAsync, MemberRoomAsync, MemberThreadAsync and Refusal() stay unchanged.
public static async Task<(IResult, Room?, Person)> ManagedAsync(this IQuerySession session, Guid roomId, ClaimsPrincipal user, CancellationToken ct);
//   caller = LoadCallerAsync; (gate, room) = ManagedRoomAsync(roomId, caller); return (gate.Answer(), room, caller)
public static async Task<(IResult, Room?, Person)> MemberAsync(this IQuerySession session, Guid roomId, ClaimsPrincipal user, CancellationToken ct);         // MemberRoomAsync: continue or empty 404
public static async Task<(IResult, Room?, Person)> MemberOfThreadAsync(this IQuerySession session, Guid threadId, ClaimsPrincipal user, CancellationToken ct); // MemberThreadAsync: continue or empty 404; Room is the thread's room
public static IResult Answer(this RoomGate gate);   // Allowed → WolverineContinue.Result(); otherwise Refusal() (today's empty 403 / 404)

// Core/Rooms/RoomRecords.cs
public static (RoomAudit Audit, RoomNotice? Notice) For(Room room, RoomEventKind kind, Guid actor, Guid? subject, DateTimeOffset at);
// Note(IDocumentSession, …) is re-implemented on For; it is deleted with its last caller (Task 6)

// Lifecycle/RoomChange.cs
public sealed class RoomChange : IMartenOp                     // Wolverine.Marten
{
    public static RoomChange Of(Room room);                    // session.Store, as today's endpoints do (see Risks, Store vs Update)
    public static RoomChange Created(Room room);               // session.Insert (CreateSharedRoom)
    public Room Room { get; }
    public bool IsNew { get; }
    public IReadOnlyList<RoomAudit> Audits { get; }
    public IReadOnlyList<RoomNotice> Notices { get; }
    public RoomChange Noted(RoomEventKind kind, Guid actor, Guid? subject, DateTimeOffset at);   // appends RoomRecords.For(...)
    public void Execute(IDocumentSession session);             // Store/Insert the room, then Insert each audit and notice
}

// Chat/LiveMessages.cs, static members on the record (no change to the wire or the identity)
public static LifecycleNotice RoomChanged(Room room, IEnumerable<Guid> before);   // (RoomChanged, room.Id, null, HubRoomNotifier.Audience(room, before))
public static LifecycleNotice RoomDeleted(Room room);                             // (RoomDeleted, room.Id, null, Audience(room, room.People))
public static LifecycleNotice ThreadDeleted(Room room, Guid threadId);            // (ThreadDeleted, room.Id, threadId, [.. room.People]), as DeleteThreadHandler.cs:101
```

**The template.** Every migrated endpoint looks like this complete target `src/Meshstead.Web/Lifecycle/RenameRoom.cs`:

```csharp
using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Setup;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public sealed record RenameRoom(string Name);

public static class RenameRoomEndpoint
{
    public const string NameTitle = "A room name is required (up to 100 characters).";

    /// <summary>
    /// The managed-room gate (<see cref="RoomAccess.ManagedAsync"/>): the owner, or any admin of the room's org. Anything but
    /// a continue stops here, as an empty 403 (another member) or 404 (anyone else, a private room).
    /// </summary>
    public static Task<(IResult, Room?, Person)> LoadAsync(Guid roomId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) =>
        session.ManagedAsync(roomId, user, ct);

    /// <summary>After the gate: 400 for a blank name or one over <see cref="Names.MaxLength"/>.</summary>
    public static IResult Validate(RenameRoom cmd) =>
        Names.Invalid(cmd.Name) ? Results.Problem(statusCode: 400, title: NameTitle) : WolverineContinue.Result();

    /// <summary>
    /// Renames a shared room to the trimmed name, audited as <see cref="RoomEventKind.Renamed"/> and announced with
    /// <see cref="HubRoomNotifier.RoomChanged"/>, in the endpoint's one commit. 204.
    /// </summary>
    [WolverinePut("/api/rooms/{roomId}/name"), EmptyResponse]
    public static (RoomChange, LifecycleNotice) Put(RenameRoom cmd, [NotBody] Room room, [NotBody] Person caller, TimeProvider clock)
    {
        room.Name = cmd.Name.Trim();
        return (RoomChange.Of(room).Noted(RoomEventKind.Renamed, caller.Id, null, clock.GetUtcNow()),
            LifecycleNotice.RoomChanged(room, room.People));
    }
}
```

**Before:** `RenameRoom.cs:24-38`, one method taking `Guid roomId, …, IDocumentSession session` with an inline gate, `var none`, `session.Store`, `RoomRecords.Note` and a hand-built notice.

**Wire:**
- The 204 has an empty body.
- The refusals are the same `IResult`s.
- The 400 is the same `Results.Problem`.
- The order is gate, then 400, as today.

**Clock:** `TimeProvider` stays, rather than Wolverine's `now` convention. The tests advance a `TestClock`. The docs do not say that `now` reads `TimeProvider` ([http/endpoints.md](https://wolverinefx.net/guide/http/endpoints.md), "The Current Time").

- [ ] **Step 1: verify the current shape.** Check that the files are as cited, and run `RoomManageTests`: green.
- [ ] **Step 2: failing tests.**
  - **`RoomRecordsTests`** (Core):
    - `every_kind_is_audited_and_only_the_announced_kinds_are_noticed`: a theory over `RoomEventKind`. Only `OwnerChanged`, `Archived`, `Restored` and `AdminJoined` are noticed (`RoomRecords.cs:41-42`).
    - `the_records_hold_ids_and_the_time_given`.
  - **`RoomEndpointDecisionTests`** (pure):
    - `the_gate_answers_continue_403_or_404`:
      - `RoomGate.Allowed.Answer()` is a `WolverineContinue` (`result is WolverineContinue`; it is a struct, so never compare by reference);
      - `Forbidden` gives a `StatusCodeHttpResult` with `StatusCode == 403`;
      - `NotFound` gives `Microsoft.AspNetCore.Http.HttpResults.NotFound`.
    - `a_blank_or_long_name_is_a_400`: `Validate` gives a `ProblemHttpResult` with status 400 and `NameTitle`.
    - `a_good_name_continues`: `result is WolverineContinue`.
    - `renaming_trims_notes_and_tells_the_room`. Calling `Put(new("  New  "), room, owner, clock)` gives:
      - `Room.Name == "New"`;
      - one `Renamed` audit by the owner, and no notice;
      - a `LifecycleNotice` with `Event == "roomChanged"` and `People == HubRoomNotifier.Audience(room, room.People)`.
  - **`RoomManageTests`** (integration):
    - `a_rename_stores_the_room_and_its_audit_stores_no_notice_and_tells_the_room`: replaces any unit check of `Execute`. There is no mocking package and no practical fake `IDocumentSession`.
    - `a_stale_rename_is_refused_not_merged`, modelled on `:462`, with `f.RoomGate` armed. Expected: 204, then 409. The first name is stored, with one `Renamed` audit.
  - **`WireSurfaceTests.a_query_string_cannot_open_the_gate`:**
    - `PUT /api/rooms/{id}/name?gate=Allowed&Gate=0` as a member: 403, empty;
    - as an outsider: 404, empty;
    - no change and no audit.

  Expected: the unit tests fail to compile, and the integration tests pass today.
- [ ] **Step 3: implement** the interfaces and the template. Move the audience expression into the factories. The other eight notice sites are converted in their own tasks.
- [ ] **Step 4: codegen and read** `PUT_api_rooms_roomId_name.cs`. Quote:
  - the `LoadAsync` call and its session argument;
  - the `WolverineContinue` check on the loaded `IResult`;
  - the `Validate` stop;
  - `roomChange.Execute(documentSession)` before `SaveChangesAsync`;
  - the cascade;
  - that no `Query[...]` read appears.
- [ ] **Step 5: run** `RoomManageTests`, `RoomEndpointDecisionTests`, `WireSurfaceTests` and Core `RoomRecordsTests`: all PASS. Mutation proofs:
  - Load the room through a separate `store.QuerySession()` in `ManagedAsync` (inject `IDocumentStore` for the experiment). `a_stale_rename_is_refused_not_merged` goes red.
  - Drop `.Noted(...)`. The audit assertion goes red.
  - Declare `Validate` before `LoadAsync`. The `PUT name` rows of `refusals_keep_their_status_and_empty_body`, which send a blank name, go red: 400 instead of 403/404. If they do not, record that Wolverine orders `Load` before `Validate` on its own, and keep the rule anyway.

  Restore both, and run the full Web suite and Core.
- [ ] **Step 6: commit:** `refactor(rooms): a room endpoint is a gate, a check and a returned change (RenameRoom first)`.

### Task 4 [Sonnet]: `DeleteRoomEndpoint`: the gate in `Load`, one explicit commit narrowed and commented

**Skills:** `wolverine-http-fundamentals`, `critterstack-troubleshooting-concurrency`.

**Docs:**
- [http/exception-handling.md](https://wolverinefx.net/guide/http/exception-handling.md): "More than one middleware catching the same exception type", and its tip;
- [transactional-middleware.md](https://wolverinefx.net/guide/durability/marten/transactional-middleware.md).

**Read first:** R1 and R2.

**Verify the current shape:** `DeleteRoomEndpoint.cs:31-101`.

**Files:**
- Modify `Lifecycle/DeleteRoomEndpoint.cs`.
- Create `Lifecycle/DeletionAnswer.cs` and `tests/Meshstead.Web.Tests/Rooms/DeletionAnswerTests.cs`.
- Tests: `RoomDeleteTests`, `WireSurfaceTests`, `GateLoaderTests`.

**Interfaces:**
- Consumes: `RoomAccess.ManagedRoomAsync`, `RoomGate.Answer`, `RoomChange`, `LifecycleNotice.RoomDeleted` (Task 3).
- Produces:

```csharp
public static class DeletionAnswer
{
    /// The person who asked, or an admin of the record's org (DeleteRoomEndpoint.cs:97-98; DeleteThreadEndpoint.cs:71-72).
    public static bool MayHear(Person caller, Guid requestedBy, Guid orgId);
    /// ConcurrencyException, DocumentAlreadyExistsException, or an AggregateException of only those (the rule of Tools/Sandbox/Workspaces.cs:155-160).
    public static bool IsLostRace(Exception e);
}
```

**Target.** `Load` returns one decision record. **Both branches end in the same commit-or-lose block**, so whatever a branch stages:
- a lost race is answered as the winner's record says (202 to someone who may hear it), with nothing sent;
- any other failure is not ours.

Today's asked-again branch publishes and returns (`DeleteRoomEndpoint.cs:87-92`), and the generated commit stores the envelope. Routing it through the block changes nothing yet. It is what lets Task 10 store `ResentAt` on that branch and still answer a loser 202, both against a second re-send and against `DeleteRoomHandler` completing the record. `RoomDeletion` is optimistic (`Program.cs:182`).

```csharp
public sealed record RoomDeleteAsk(Person Caller, RoomDeletion? Asked, Room? Room, int Chats);

public static class DeleteRoomEndpoint
{
    // In today's order. The caller; then an earlier RoomDeletion (:36). If there is one: continue when DeletionAnswer.MayHear,
    // else Results.NotFound(); the gate is not consulted, as today. Otherwise ManagedRoomAsync: a refusal stops with gate.Answer()
    // and returns (refusal, new(caller, null, null, 0)) having read nothing more; an allowed caller has the chats counted (:50).
    public static Task<(IResult, RoomDeleteAsk)> LoadAsync(Guid roomId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct);

    [WolverineDelete("/api/rooms/{roomId}")]
    public static async Task<IResult> Delete([NotBody] RoomDeleteAsk ask, IDocumentSession session, IDocumentStore store, IMessageBus bus,
        TimeProvider clock, CancellationToken ct)
    {
        // Stage the branch. Asked: when CompletedAt is null, bus.PublishAsync(new DeleteRoom(asked.Id)); answer = Accepted(asked).
        // New: room.DeletingAt = now; RoomChange.Of(room).Noted(Deleted, caller, null, now).Execute(session); session.Insert(deletion);
        //      bus.PublishAsync: RoomPeopleChanged, LifecycleNotice.RoomDeleted(room), DeleteRoom; answer = Accepted(deletion).
        // Then the one block, for both branches:
        //   try { await session.SaveChangesAsync(ct); return answer; }
        //   catch (Exception e) when (DeletionAnswer.IsLostRace(e))
        //   { won = fresh store.QuerySession() load of the RoomDeletion; null → throw (the 409 mapping answers, as today);
        //     session.EjectAllPendingChanges(); if (bus is MessageContext c) await c.ClearAllAsync(); return Again(won, ask.Caller); }
    }

    private static IResult Accepted(RoomDeletion d) => Results.Accepted((string?)null, RoomDeletionView.Of(d));   // today's call, unchanged
}
```

**The comment on the commit**, replacing `:64-69` and `:54`:

```
// The one commit this endpoint makes itself, for both branches. A delete that loses a race with another delete must answer 202 as
// the winner did (RoomDeleteTests: two_deletes_at_the_same_moment_answer_the_same), and that is decided only after a failed commit.
// Wolverine's catch blocks are ordered by inheritance (the 409 mapping's ConcurrencyException catch runs first) and cannot hand on,
// so the docs' advice applies: "Write an explicit try/catch in your handler or endpoint method instead" (wolverinefx.net/guide/
// http/exception-handling). The messages above were published before this commit, so they are in its outbox; a lost commit stored
// none of them, and ClearAllAsync drops them from the context the generated flush would send. Any other failure is not ours.
```

**What changes:**
- **The catch is narrowed.**
  - For a non-race failure with no other delete's record, the answer is the same as today. Today's `catch (Exception)` finds no record and rethrows; the new code rethrows at once, with one read fewer.
  - **The one case that changes:** the commit fails for a non-race reason *while another delete's record exists*. Today that answers 202 as the winner, because `catch (Exception)` finds the record. After this task it answers as the failure, which is pinned at its first run (500 for a refused store write, as `UndoTests.cs:378`). That is intended: a failure that is not a lost race is not ours to call a win. The test is below.
- The gate, the record, the notice factory and the shared `MayHear` follow the template, and the asked-again branch goes through the same block.
- `IMessageBus`, `ClearAllAsync`, the second session and `Results.Accepted` stay.
- `RoomRecords.Note` is gone from this file, so Task 6's no-hits check holds.

**Collision note, `ResentAt` (Task 10).** Task 10 adds its bound in the asked-again branch's staging, and relies on that branch already going through the block.

- [ ] **Step 1: verify the current shape.** Run `RoomDeleteTests`: green, with Task 1's two characterisation tests.
- [ ] **Step 2: tests.**
  - `DeletionAnswerTests` (pure; failing to compile at first):
    - `may_hear_is_the_asker_or_an_admin_of_that_org`: another org's admin may not.
    - `a_lost_race_is_only_a_conflict`: `InvalidOperationException` is not one, nor is a mixed `AggregateException`.
  - `RoomDeleteTests.a_failure_that_is_not_a_lost_race_is_not_answered_as_the_winner`. **Fails today:** it answers 202.
    - `f.CommitFailure.ArmInsert(o => o is RoomDeletion d && d.RequestedBy == org.Admin)`. Its predicate is copied at the start of `BeforeSaveChangesAsync`, before the hold.
    - `HoldNextCommit(u => u.AllChangedFor<RoomDeletion>().Any())`. Start a delete as the admin, and await `Reached`.
    - Advance the clock 30 s. A delete by the owner commits and wins with 202.
    - Release the admin's delete. Its commit throws `InvalidOperationException`.
    - Expected after this task: the admin's answer is the pinned failure status, not 202, and `tracked.Sent` has no `DeleteRoom` from it.
  - `GateLoaderTests.a_refused_room_delete_reads_no_chats`. Call `DeleteRoomEndpoint.LoadAsync` directly, as a member of a room with two chats, using a query session and a `ClaimsPrincipal` carrying `ClaimsPrincipalExtensions.PersonClaim`. Assert:
    - the `IResult` is the empty 403;
    - `ask.Chats == 0` and `ask.Room` is null;
    - control: as the owner, `Chats == 2`.
- [ ] **Step 3: implement.**
- [ ] **Step 4: codegen and read.** Quote the loaded `IResult` check. Confirm that `RoomDeleteAsk` is the loader's variable, not a `ReadJsonAsync`.
- [ ] **Step 5: run** `RoomDeleteTests`, `WireSurfaceTests`, `GateLoaderTests`, `DeletionAnswerTests` and the full Web suite. All must PASS, including:
  - `:805`, `:828`, `:563` and `:493-544`;
  - Task 1's 409 and other-failure tests;
  - the new test.

  Mutation proofs:
  - Widen the filter to every exception. `a_failure_that_is_not_a_lost_race_is_not_answered_as_the_winner` goes red (202).
  - Drop `ClearAllAsync`. `:828` goes red.
  - Count chats before the gate. `a_refused_room_delete_reads_no_chats` goes red.
- [ ] **Step 6: commit:** `refactor(lifecycle): the room delete gates in Load; both branches end in its one explicit commit, narrowed to a lost race`.

### Task 5 [Sonnet]: Managed batch: `ArchiveRoom`, `RestoreRoom`, `TransferRoom`, `SetRoomAgents`

**Skills:** as Task 3.

**Read first:** R1 and R2.

**Verify the current shape:** `ArchiveRoom.cs:22-42`, `RestoreRoom.cs:19-34`, `TransferRoom.cs:22-42`, `SetRoomAgents.cs:23-39`.

**Files:**
- Modify those four files.
- Tests: `RoomArchiveTests`, `RoomManageTests`, `WireSurfaceTests`, `RoomEndpointDecisionTests`, `GateLoaderTests`.

**Interfaces.** All four use `LoadAsync => session.ManagedAsync(roomId, user, ct)` unless stated otherwise.

```csharp
// ArchiveRoom (no body; no Validate)
[WolverinePost("/api/rooms/{roomId}/archive"), EmptyResponse]
public static (RoomChange?, OutgoingMessages) Post([NotBody] Room room, [NotBody] Person caller, TimeProvider clock);
//   archived already → (null, []); else ArchivedAt/By, RoomChange.Of(room).Noted(Archived, …),
//   [new RoomArchived(room.Id), new StopWorkspace(WorkspaceKey.ForRoom(room.Id)), LifecycleNotice.RoomChanged(room, room.People)]

// RestoreRoom (no body; no Validate): the mirror image. Not archived → (null, []).

// TransferRoom: the target is read only after the gate continues (no read before the gate decides)
public sealed record TransferTarget(IReadOnlyDictionary<PersonId, OrgRole> Roles);   // empty for a missing person or one in another org (TransferRoom.cs:31-34), and empty on a refusal (nothing read)
public static async Task<(IResult, Room?, Person, TransferTarget)> LoadAsync(Guid roomId, TransferRoom cmd, ClaimsPrincipal user, IQuerySession session, CancellationToken ct);
public static IResult Validate(TransferRoom cmd, [NotBody] Room room, [NotBody] TransferTarget target);   // 400 CannotOwnTitle
[WolverinePut("/api/rooms/{roomId}/owner"), EmptyResponse]
public static (RoomChange?, LifecycleNotice?) Put(TransferRoom cmd, [NotBody] Room room, [NotBody] Person caller, TimeProvider clock);   // owner already → (null, null)

// SetRoomAgents: the agents rule stays a query (ValidateAsync: "when the rules need services or the current system state")
public static async Task<IResult> ValidateAsync(RoomAgents agents, [NotBody] Person caller, IQuerySession session, CancellationToken ct);   // RoomRules.CheckAgentsAsync → 400
[WolverinePut("/api/rooms/{roomId}/agents"), EmptyResponse]
public static (RoomChange, LifecycleNotice) Put(RoomAgents agents, [NotBody] Room room, [NotBody] Person caller, TimeProvider clock);
```

- [ ] **Step 1: verify the current shape.** Run the suites: green.
- [ ] **Step 2: failing pure tests:**
  - `archiving_an_archived_room_changes_and_sends_nothing`;
  - `archiving_notes_stops_the_workspace_and_tells_the_room`: three messages, in order;
  - `restoring_a_live_room_changes_and_sends_nothing`;
  - `handing_to_the_current_owner_changes_nothing`;
  - `a_target_who_may_not_own_is_a_400`;
  - `the_agents_are_stored_distinct`.
  - `GateLoaderTests.a_refused_transfer_reads_no_target` (integration). Call `TransferRoomEndpoint.LoadAsync` directly, as a member, naming a valid non-guest member as the target. Expected: the empty 403, and `TransferTarget.Roles` is empty. Control: as the owner, it holds the target's role.
- [ ] **Step 3: implement.**
- [ ] **Step 4: codegen and read.** For each chain, quote the null guard, the cascade, and that the `[NotBody]` parameters are the loader's variables.
- [ ] **Step 5: run** the suites, Task 1's no-op test and the full Web suite: all PASS. Mutation proofs:
  - Drop the archived guard. `no_op_changes_write_and_send_nothing` goes red.
  - Skip `CanOwn` in `TransferRoom.Validate`. `RoomManageTests.cs:300` goes red.
  - Read the target before the gate. `a_refused_transfer_reads_no_target` goes red.
- [ ] **Step 6: commit:** `refactor(rooms): archive, restore, hand on and set agents gate in Load and return their change`.

### Task 6 [Sonnet]: People batch: `SetRoomPeople`, `LeaveRoom`, `CreateSharedRoom`; `RoomRecords.Note` goes

**Skills:** as Task 3.

**Read first:** R1 and R2.

**Verify the current shape:** `Admin/SetRoomPeople.cs:25-66`, `Lifecycle/LeaveRoom.cs:21-43`, `Admin/CreateSharedRoom.cs:20-48`, `Admin/RoomRules.cs:9-19`.

**Files:**
- Modify those files and `Core/Rooms/RoomRecords.cs`.
- Tests: `RoomManageTests`, `RoomArchiveTests`, `RoomOwnershipApiTests`, `WireSurfaceTests`, `RoomEndpointDecisionTests`, `GateLoaderTests`.

**Interfaces:**

```csharp
// SetRoomPeople. Reads after the gate continues, and no more than today reads.
// - Always: the org's person ids (as RoomRules.CheckPeopleAsync:11).
// - The org's Person documents (as SetRoomPeople.cs:50-52) only when an admin who is not the owner removes the owner:
//   room.Owner is in room.People, not in the new list, and room.Owner != caller.Id.
//   An owner removing themselves is refused 409 (SetRoomPeople.cs:42) before today's read at :50, so the loader skips it for them.
// - On a refusal: OrgPeople([], null).
public sealed record OrgPeople(IReadOnlyList<Guid> Ids, IReadOnlyList<Person>? People);   // People null unless the owner goes
public static async Task<(IResult, Room?, Person, OrgPeople)> LoadAsync(Guid roomId, RoomPeople people, ClaimsPrincipal user, IQuerySession session, CancellationToken ct);
public static IResult Validate(RoomPeople people, [NotBody] Room room, [NotBody] Person caller, [NotBody] OrgPeople org);
//   400 "Every person must be in this organization." (RoomRules.CheckPeople, pure, the same text); 409 ArchivedRefusal on adding to an archived room; 409 HandOnFirstTitle (SetRoomPeople.cs:35-42 order)
[WolverinePut("/api/rooms/{roomId}/people"), EmptyResponse]
public static (RoomChange, OutgoingMessages) Put(RoomPeople people, [NotBody] Room room, [NotBody] Person caller, [NotBody] OrgPeople org, TimeProvider clock);
//   the same Remove/Join/HandOn/Note order as SetRoomPeople.cs:44-60; [RoomPeopleChanged if removed] + LifecycleNotice.RoomChanged(room, before)

// LeaveRoom (no body)
public static Task<(IResult, Room?, Person)> LoadAsync(Guid roomId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) => session.MemberAsync(roomId, user, ct);
public static IResult Validate([NotBody] Room room, [NotBody] Person caller);   // not Shared → 404; last person → 409; owner → 409 (LeaveRoom.cs:26-30)
[WolverinePost("/api/rooms/{roomId}/leave"), EmptyResponse]
public static (RoomChange, OutgoingMessages) Post([NotBody] Room room, [NotBody] Person caller, TimeProvider clock);

// CreateSharedRoom: 201 with Location and body {roomId}, so it keeps IResult (CreationResponse would add "url")
public static Task<Person> LoadAsync(ClaimsPrincipal user, IQuerySession session, CancellationToken ct) => session.LoadCallerAsync(user, ct);
public static async Task<IResult> ValidateAsync(CreateSharedRoom cmd, [NotBody] Person caller, IQuerySession session, CancellationToken ct);
//   guest → empty 403 before any query; name 400; people/agents 400 (CreateSharedRoom.cs:24-31 order)
[WolverinePost("/api/rooms")]
public static (IResult, RoomChange) Post(CreateSharedRoom cmd, [NotBody] Person caller, TimeProvider clock);   // RoomChange.Created(room).Noted(Created, …)
```

- [ ] **Step 1: verify the current shape.** Run the suites: green.
- [ ] **Step 2: failing pure tests:**
  - `removing_the_owner_hands_on_and_notes_both`: a fallback admin when only guests remain; audit kinds `OwnerChanged`, then `PeopleChanged`;
  - `an_admin_adding_themselves_is_announced`;
  - `the_people_are_stored_in_the_order_asked`;
  - `leaving_notes_the_leaver_and_tells_who_was_there`;
  - `a_guest_cannot_create_a_room`;
  - `the_creator_is_joined_first`;
  - `GateLoaderTests.org_people_are_read_only_when_an_admin_removes_the_owner`. Call `SetRoomPeopleEndpoint.LoadAsync` directly; integration.
    - A refused member: `OrgPeople.Ids` is empty and `People` is null.
    - The owner's plain change: `People` is null.
    - The owner removing themselves: `People` is null.
    - An admin removing the owner: `People` holds the org.
- [ ] **Step 3: implement.** Delete `RoomRecords.Note(IDocumentSession, …)`. Check that `grep -rn "RoomRecords.Note" src` has no hits.
- [ ] **Step 4: codegen and read** the three chains.
- [ ] **Step 5: run** `RoomManageTests` (`:220` both cases, `:260`, `:300`, `:350`, `:462`, `:504`), `RoomArchiveTests.cs:330`, `RoomOwnershipApiTests`, the pins, the pure tests and the full Web suite: all PASS. Mutation proofs:
  - Skip `HandOn`. `:220` goes red.
  - Swap the 400 and 409 checks. Add `a_people_change_with_two_faults_answers_the_400_first` if no existing test goes red.
  - Read org `Person` documents for the owner removing themselves. The loader test goes red.
- [ ] **Step 6: commit:** `refactor(rooms): people, leave and create gate in Load and return their change; RoomRecords.Note is gone`.

### Task 7 [Sonnet]: Member-write batch: `StartThread`, `HideThread`, `UnhideThread`, `SendAway`

**Skills:** `wolverine-handlers-declarative-persistence`, `marten-operation-side-effects`, `wolverine-http-marten-integration`.

**Read first:** R1 and R2.

**Verify the current shape:** `Chat/StartThread.cs:14-29`, `Lifecycle/HideThread.cs:16-30`, `Lifecycle/UnhideThread.cs:16-24`, `Chat/SendAway.cs:13-27`.

**Files:**
- Modify those four files.
- Tests: `RoomTests`, `HideThreadTests`, `ThreadCloseTests`, `ListeningTests`, `RoomArchiveTests`, `WireSurfaceTests`, `RoomEndpointDecisionTests`.

**Interfaces:**

```csharp
// StartThread (body StartThread first)
public static Task<(IResult, Room?, Person)> LoadAsync(Guid roomId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) => session.MemberAsync(roomId, user, ct);
public static IResult Validate(StartThread cmd, [NotBody] Room room);   // archived → RoomAccess.ArchivedRefusal(); title > Messages.MaxTitleLength → 400 (StartThread.cs:20-24 order)
[WolverinePost("/api/rooms/{roomId}/threads")]
public static (IResult, IStartStream) Post(StartThread cmd, [NotBody] Room room, [NotBody] Person caller);
//   Results.Created($"/api/threads/{id}", new ThreadCreated(id)), MartenOps.StartStream<ConversationThread>(id, new ThreadStarted(...))

// HideThread / UnhideThread (no body; no Validate)
public static Task<(IResult, Room?, Person)> LoadAsync(Guid threadId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) => session.MemberOfThreadAsync(threadId, user, ct);
[WolverinePut("/api/threads/{threadId}/hidden"), EmptyResponse]    public static Store<HiddenThread> Put(Guid threadId, [NotBody] Person caller, TimeProvider clock);
[WolverineDelete("/api/threads/{threadId}/hidden"), EmptyResponse] public static Delete<HiddenThread> Delete(Guid threadId, [NotBody] Person caller);   // Storage.Delete(new HiddenThread { Id = IdFor(...) }), as UnhideThread.cs:22

// SendAway (no body). The gate moves out and the lock stays (K5). A thread closed while waiting for the lock still answers 404
// (SendAway.cs:22, ThreadCloseTests.cs:139), so it keeps an IResult.
public static Task<(IResult, Room?, Person)> LoadAsync(Guid threadId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) => session.MemberOfThreadAsync(threadId, user, ct);
[WolverinePost("/api/threads/{threadId}/agents/{agentId}/send-away")]
public static async Task<(IResult, EngagementChanged?)> Post(Guid threadId, string agentId, [NotBody] Person caller, IDocumentSession session, TimeProvider clock, CancellationToken ct);
```

- [ ] **Step 1: verify the current shape.** Run the suites: green.
- [ ] **Step 2: failing pure tests:**
  - `starting_a_thread_defaults_and_trims_the_title`;
  - `a_long_title_is_a_400_after_the_archive_check`;
  - `hiding_stores_the_persons_record_for_that_thread`.
- [ ] **Step 3: implement.**
- [ ] **Step 4: codegen and read.** Quote the `StartStream` op before `SaveChangesAsync`, and confirm the 201 still carries `Location`. Confirm the bodyless chains read no JSON.
- [ ] **Step 5: run** the suites and the full Web suite: all PASS, including `ThreadCloseTests.cs:139` and `HideThreadTests.cs:41-91`. Mutation: key `HiddenThread` by thread only. (Correction from Task 7's review: `hiding_a_chat_hides_it_for_one_person_and_deletes_nothing` stays green because only one person hides in it; the pins that go red are `two_people_hide_a_chat_separately_and_unhiding_is_one_persons_own`, `hiding_stores_the_persons_record_for_that_thread` and `unhiding_deletes_the_persons_record_for_that_thread`.)
- [ ] **Step 6: commit:** `refactor(threads): start, hide, unhide and send-away gate in Load and return their writes`.

### Task 8 [Sonnet]: Lock-after-gate endpoints: `PostMessage` and `DeleteThreadEndpoint`

**Skills:** `wolverine-handlers-a-frame-architecture`, `marten-aggregate-handler-workflow` (on why `[WriteAggregate]` is not used, #6), `critterstack-troubleshooting-concurrency`.

**Read first:** R1 and R2.

**Verify the current shape:** `Chat/PostMessage.cs:22-69`, `Lifecycle/DeleteThreadEndpoint.cs:30-75`.

**Files:**
- Modify those two files.
- Tests: `RoomTests`, `ThreadCloseTests`, `ChatDeleteTests`, `RoomArchiveTests`, `AddressingApiTests`, `WireSurfaceTests`, `GateLoaderTests`.

**Interfaces:**

```csharp
// PostMessage (body PostMessage first). The gate and two refusals move to Load/Validate; the lock, the append and Addressing stay.
public static Task<(IResult, Room?, Person)> LoadAsync(Guid threadId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) => session.MemberOfThreadAsync(threadId, user, ct);
public static IResult Validate(PostMessage cmd, [NotBody] Room room);   // archived 409; text 400 (PostMessage.cs:31-34 order)
[WolverinePost("/api/threads/{threadId}/messages")]
public static async Task<(IResult, OutgoingMessages)> Post(Guid threadId, PostMessage cmd, [NotBody] Room room, [NotBody] Person caller,
    IDocumentSession session, TimeProvider clock, EngagementSettings engagement, CancellationToken ct);

// DeleteThreadEndpoint (no body). Load makes the whole decision in today's order and stops reading at the first refusal:
// asked (MayHear ? continue : 404); thread missing/closed 404; room missing/gone/other org 404; not in room and not a
// shared-room admin 404; only then ThreadStarter.OfAsync, and !CanDelete → empty 403 (DeleteThreadEndpoint.cs:36-46).
public sealed record ThreadDeleteAsk(Person Caller, ThreadDeletion? Asked, Room? Room);   // on a refusal: Asked as read, Room only if it was read before the refusal
public static Task<(IResult, ThreadDeleteAsk)> LoadAsync(Guid threadId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct);
[WolverineDelete("/api/threads/{threadId}")]
public static async Task<(IResult, OutgoingMessages)> Delete(Guid threadId, [NotBody] ThreadDeleteAsk ask, IDocumentSession session,
    IConversationReader reader, TimeProvider clock, CancellationToken ct, bool clearWorkspace = false);
//   asked → again (DeleteThreadEndpoint.cs:62-70 with DeletionAnswer.MayHear); clearWorkspace in a shared room → 400; then the lock,
//   the raced check, ThreadCloser.Close, ThreadDeletions.NewAsync, [new DeleteThread(threadId)]
```

The `clearWorkspace` 400 stays in the endpoint method: after the gate, before the lock, as today (`:47-50`). The comment on the exclusive fetch:

```
// Locked here, after the gate, not by [WriteAggregate(LoadStyle = Exclusive)]: that loads the stream before Validate, so a caller who may not delete would take the chat's lock.
```

**Collision note, `ResentAt` (Task 10):** keep the asked-again branch as one visible block, as in Task 4.

- [ ] **Step 1: verify the current shape.** Run the suites: green.
- [ ] **Step 2: failing tests:**
  - `a_delete_asked_again_answers_only_who_may_hear`: pure, on `DeletionAnswer` and the `Delete` again-branch;
  - `a_post_to_an_archived_room_is_refused_before_its_text_is_checked`: pure, on `Validate`;
  - `a_starter_who_left_cannot_delete`: integration.
- [ ] **Step 3: implement.** Both delete endpoints use `DeletionAnswer.MayHear`. Remove the private copies.
- [ ] **Step 4: codegen and read** both chains.
- [ ] **Step 5: run** the suites, `ChatDeleteTests` (the whole class), `ThreadCloseTests.cs:108`, `RoomArchiveTests.cs:175` and the full Web suite: all PASS. Mutation: accept an admin of a *private* room. A `ChatDeleteTests` case goes red; if none does, add `an_admin_cannot_delete_a_chat_in_someone_elses_private_room`.
- [ ] **Step 6: commit:** `refactor(threads): post and delete gate in Load and lock only after it`.

### Task 9 [Sonnet]: Admin reads: `AdminRoomThreads` (the gate, one count query); views for the audit lists

**Skills:** `wolverine-http-fundamentals`, `marten-advanced-indexes-and-query-optimization`, `critterstack-troubleshooting-linq`.

**Docs:** [martendb.io/documents/querying/linq/operators.md](https://martendb.io/documents/querying/linq/operators.md), "GroupBy()".

**Verify the current shape:** `Lifecycle/AdminRoomThreads.cs:13-36`, `Admin/AdminRoomAudit.cs:9-21`, `Lifecycle/AdminThreadDeletions.cs:10-24`, `Core/Rooms/IConversationReader.cs:32`, `MartenConversationReader.cs:18-19`.

**Files:**
- Modify those files.
- Move `QueryCounter` (`tests/…/Leak/ReaderPrefilterTests.cs:284`) to `tests/Meshstead.Web.Tests/QueryCounter.cs`. (DONE in Task 4; the brief's test line numbers are stale: `ChatDeleteTests:707-719` is now about `:764-791`, `RoomManageTests:440` about `:495`.)
- Tests: `ChatDeleteTests:472,707-719`, `RoomManageTests.cs:440`, `Leak/ReaderPrefilterTests.cs`.

**Interfaces:**

```csharp
// IConversationReader (Core), the only reader that may query MessageRecord (ReadPathTests)
Task<IReadOnlyDictionary<Guid, int>> CountMessagesAsync(IReadOnlyCollection<Guid> threadIds, CancellationToken ct);
//   one query: Query<MessageRecord>().Where(m => m.ThreadId.IsOneOf(ids)).GroupBy(m => m.ThreadId).Select(g => new { g.Key, Count = g.Count() }); a missing id reads 0

// AdminRoomThreads: ManagedRoomAsync (an admin is Allowed exactly when RoomAccess.cs:49's not-found clause does not apply) and one count.
// ThreadStarter.OfAsync stays per thread: it reads the stream only for a snapshot older than StartedBy (Core/Rooms/ThreadCloser.cs:49-54); comment it.

public sealed record RoomAuditRow(Guid Id, Guid OrgId, Guid RoomId, RoomEventKind Kind, Guid Actor, Guid? Subject, DateTimeOffset At) { public static RoomAuditRow Of(RoomAudit a); }
public sealed record ThreadDeletionRow(Guid Id, Guid OrgId, Guid RoomId, Guid RequestedBy, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt,
    bool ClearedWorkspace, bool ForgotLearned, int Messages, int Turns) { public static ThreadDeletionRow Of(ThreadDeletion d); }
```

- [ ] **Step 1: verify the current shape.** Write the wire pins first:
  - `the_audit_list_keeps_its_json`:
    - the property names of one row of `GET /api/admin/room-audit` are exactly `id, orgId, roomId, kind, actor, subject, at`;
    - `kind`'s JSON value has today's form. Assert the raw token, e.g. `"Renamed"` if the string-enum converter applies (`Program.cs:57`). Pin whichever the first run shows.
  - `the_deletion_list_keeps_its_json`:
    - property names `id, orgId, roomId, requestedBy, requestedAt, completedAt, clearedWorkspace, forgotLearned, messages, turns`;
    - the raw `requestedAt` format.

  Both pass today.
- [ ] **Step 2: failing test.** `counting_many_threads_messages_is_one_query`: three threads with 2, 0 and 5 messages, read through a `QueryCounter` session. Expected: `{2, 0, 5}` in one query. It fails to compile.
- [ ] **Step 3: implement.** If Marten rejects that `GroupBy` shape at run time, select the thread ids and count in memory. That is still one query. Record the ruling.
- [ ] **Step 4: codegen and read** `GET_api_admin_rooms_roomId_threads.cs`.
- [ ] **Step 5: run** the named tests, `ReadPathTests`, the pins and the full Web suite: all PASS. Mutation: count per thread again. The endpoint-level `GateLoaderTests` `Get` test goes red; the reader-level one-query test cannot see a caller (Task 9's review, note 26/39). Map `kind` through `.ToString().ToLowerInvariant()`: the JSON pin goes red.
- [ ] **Step 6: commit:** `refactor(admin): the admin chat list uses the managed gate and one count; audit lists answer views`.

### Task 10 [Sonnet] (BEHAVIOUR CHANGE; needs the owner's yes; independent of later tasks): Bound the re-sent erase

**Why.** The lifecycle ledger defers this item: "repeated DELETEs can start unbounded parallel room erase chains while a chat is permanently stuck (each adds a 720 s loop with a fresh ~24 h retry budget)". Tasks 4 and 8 touch the same branch. This task follows them, and follows Task 9, so that the new stored field cannot reach `GET /api/admin/thread-deletions`: Task 9's view lists its fields.

**Recommendation:** include it, as this separate small task.

**Skills:** `wolverine-messaging-handler-idempotency`, `critterstack-troubleshooting-concurrency`.

**Files:**
- `Core/Rooms/ThreadDeletion.cs`, `RoomDeletion.cs` (a trailing `DateTimeOffset? ResentAt`).
- The asked-again branches of `DeleteRoomEndpoint` and `DeleteThreadEndpoint`.
- Tests: `RoomDeleteTests`, `ChatDeleteTests`.

**A rate limit, not a fix for the stuck chat.** `ResentAt` limits re-sends to one per 24 h 11 min. It does **not** end the 720 s room loop for a chat that is stuck for good. That loop is a separate deferred item.

**Rule.** An asked-again delete whose record is incomplete re-sends the erase only when `now − (ResentAt ?? RequestedAt) > WorkspaceRemoval.Retries.Sum()`, that is, 24 h 11 min (`WorkspaceMessages.cs:32-33`). It stores `ResentAt = now` in the **same commit** as the outbox message:
- **Room:** inside the asked-again branch's staging, so the store goes through Task 4's single commit-or-lose block, which both branches end in. Two re-sends at once race on `RoomDeletion`'s optimistic concurrency (`Program.cs:182`); so do a re-send and `DeleteRoomHandler` completing the record. The loser takes the lost-race path: 202 as the record now reads, nothing sent.
- **Thread (corrected; see as shipped):** in the framework commit, through `ThreadEraseResent`, an `IMartenOp` that patches ONLY `ResentAt` (NOT `session.Store(asked)`: a whole-record store lets a stale read write back an old `CompletedAt`, so the erase runs again and the room is told twice). The original reasoning, kept for the record: `ThreadDeletion` has no concurrency check, so:
  - two re-sends at once can both send, so at most two go out;
  - a stale store can overwrite a `CompletedAt` the erase has just set (`DeleteThreadHandler.cs:73-74` stores the whole document). The last retry lands at about 24 h 11 min, exactly when the window opens.

  Both cases heal themselves: the record then reads incomplete, the next re-send's erase finds nothing left, and it sets `CompletedAt` again. Write this in the comment beside the store.

- [ ] **Step 1: failing tests.**
  - `a_repeated_delete_inside_the_retry_window_sends_nothing_again`: for a room and for a chat.
  - `a_repeated_delete_after_the_window_sends_once_and_records_when`: advance `f.Clock`.
  - `two_repeated_room_deletes_at_once_send_one_erase_and_both_answer_202`. Past the window, `HoldNextCommit(u => u.AllChangedFor<RoomDeletion>().Any(d => d.ResentAt != null))` holds the first re-send, and a second re-send commits. Release the first. Expected:
    - both answers are 202;
    - exactly one `DeleteRoom` is sent across the two tracked calls;
    - `ResentAt` is the second's.
  - Update `a_room_delete_asked_for_again_while_its_erase_is_unfinished_sends_the_erase_again` (`RoomDeleteTests.cs:493`) and its chat twin to advance past the window first. **This is the behaviour change; name it in the report.**
- [ ] **Step 2: implement.**
- [ ] **Step 3:** run the full Web suite. Mutation proofs:
  - Drop the `ResentAt` store. The "sends once" test goes red: a second re-send after the window sends again.
  - Remove the time bound. The inside-window test goes red.
  - Move the room's `ResentAt` store out of the commit-or-lose block, so it rides the framework commit. The two-at-once test goes red (409).
- [ ] **Step 4: commit:** `fix(lifecycle): a repeated delete re-sends a stuck erase at most once per retry budget`.

   (Task 10 as shipped, from its review: the thread side uses `ThreadEraseResent`, an `IMartenOp` that patches only `ResentAt`, returned as the endpoint's third value and executed before the framework's one `SaveChangesAsync`, NOT `session.Store(asked)`: a stale whole-record store heals itself, but repeats the room notice, the sweep and the completion time. The 'at most two are sent' case stands and generalises to N concurrent asks. Any existing test whose 'sends nothing' assertion relied on a guard other than the time bound must ask past the budget, or it cannot fail: the two 'finished' asked-again tests were fixed that way.)

### Task 11 [Sonnet]: The chat erase handlers return their messages, and the framework commits

**Skills:** `wolverine-handlers-fundamentals`, `wolverine-messaging-message-routing`, `wolverine-messaging-scheduled-messages`, `wolverine-messaging-handler-idempotency`.

**Docs:** [handlers/error-handling.md](https://wolverinefx.net/guide/handlers/error-handling.md), "Sending Messages from an OnException Hook"; [handlers/cascading.md](https://wolverinefx.net/guide/handlers/cascading.md); [transactional-middleware.md](https://wolverinefx.net/guide/durability/marten/transactional-middleware.md).

**Read first:** R4.

**Verify the current shape:** `DeleteThreadHandler.cs:19-121`, `SweepDeletedThreadHandler.cs:19-46`.

**Files:**
- Modify those two files.
- Tests: `ChatDeleteTests`, `RoomDeleteTests`, `ThreadCloseTests`.

**Target (if R4 is GO):**

```csharp
public static class DeleteThreadHandler
{
    public static void Configure(HandlerChain chain) => chain.OnException<Exception>().ScheduleRetry(WorkspaceRemoval.Retries);   // unchanged

    /// In the catch around the handler and its commit. It must throw: an OnException that returns normally swallows the failure,
    /// and the message is acknowledged with the chat half-erased and nothing left to retry it. What it throws is the redacted
    /// exception (ids and a type), which the retry policy sees and stores.
    public static void OnException(Exception e, DeleteThread m, Envelope envelope, ILogger<DeleteThread> log) => throw Failed("Erasing", m.ThreadId, envelope, log, e);

    public static async Task<OutgoingMessages> Handle(DeleteThread m, IDocumentSession session, IArtifactFileStore files, ThreadEraser eraser,
        TimeProvider clock, ILogger<DeleteThread> log, CancellationToken ct);
    //   no try, no IMessageBus, no SaveChangesAsync; EraseAsync's steps (:63-107), with bus.PublishAsync(x) → messages.Add(x),
    //   bus.ScheduleAsync(x, SweepDelay) → messages.Add(x.DelayedFor(SweepDelay)), and LifecycleNotice.ThreadDeleted(room, threadId)
}
// SweepDeletedThreadHandler: the same move (OnException → Failed("Sweeping", …)); Handle returns the RemoveCheckpointFiles
```

**Behaviour:**
- Cascades are enqueued before the one commit, as in today's generated `RunTurnHandler*.cs`.
- `DelayedFor` (`M:Wolverine.ConfiguredMessageExtensions.DelayedFor`) produces scheduled envelopes in that commit.
- Routing is unchanged.
- The only difference is that the generated no-op second commit is gone.

**Fallback (R4):** no structural change. Replace the "Commit inside the try" comments (`DeleteThreadHandler.cs:105`, `SweepDeletedThreadHandler.cs:38`) with a comment saying the commit is inside the redacting `try` on purpose, citing transactional-middleware.md and why the messages are safe (they are published before the commit). Report KEEP.

- [ ] **Step 1: verify the current shape.** Run `ChatDeleteTests`: green, with Task 1's test.
- [ ] **Step 2.** Add `a_failed_sweep_commit_logs_no_store_text`, the sweep twin. It passes today; record that.
- [ ] **Step 3: implement.**
- [ ] **Step 4: codegen and read.** Quote the `try` around `SaveChangesAsync`, the `OnException` call in its `catch`, and the cascades before the commit.
- [ ] **Step 5: run** `ChatDeleteTests`, `RoomDeleteTests`, `ThreadCloseTests` and the full Web suite: all PASS, including `:79`, `:570`, `:604`, Task 1's test and the sweep tests. Mutation proofs:
  - Delete the `OnException` method. The commit-failure tests go red ("lost a race" is logged).
  - Make `OnException` log and return without throwing. `a_failed_erase_commit_logs_no_store_text_and_finishes_when_tried_again` goes red: no retry is scheduled, so `CompletedAt` stays null after `PlayScheduledMessagesAsync`.

  Restore both.
- [ ] **Step 6: commit:** `refactor(lifecycle): the chat erase returns its messages and lets Wolverine commit; failures are redacted in OnException`.

   (Task 11 as shipped, from its review: Step 5's first mutation: deleting `OnException` makes the stored exception the raw one, so `" exception: " && ThreadEraseFailedException` fails first ("lost a race" would be next); the second: an `OnException` that returns leaves no retry scheduled, so the tracked session times out waiting for `FirstRetry` (the delivery ends `MessageSucceeded`) and about ten tests go red after 60 s each: filter by method when running it. The outbox flush and a cancellation after `Handle` are now inside the redacting `try`: strictly more redaction, the same retry. Test line references are stale: use names. Step 2b: the commit-failure test also asserts nothing was sent or scheduled on the failed attempt.)

### Task 12 [Sonnet]: `DeleteRoomHandler` returns its messages, and the framework commits

**Skills and docs:** as Task 11.

**Read first:** R4.

**Verify the current shape:** `DeleteRoomHandler.cs:15-140`.

**Files:**
- Modify `Lifecycle/DeleteRoomHandler.cs`.
- Tests: `RoomDeleteTests`.

**Target:**
- `Handle(DeleteRoom m, IDocumentSession session, IConversationReader reader, TimeProvider clock, CancellationToken ct) → Task<OutgoingMessages>`.
- `OnException` throws `RoomEraseFailedException`, with today's log line (`:54`). Its doc comment says that it must throw, as in Task 11.
- `RetireAsync` returns, without committing:
  - `DeleteThread`;
  - `DeleteRoom.DelayedFor(SweepDelay)` under `:136`'s condition.
- The final step returns `RemoveWorkspace`, plus a delayed `RemoveWorkspace` and `DeleteRoom` under `firstTime` (`:105-110`).
- The exclusive fetch in `RetireAsync` stays (#6), with a comment.

**Fallback (R4):** the comment, as in Task 11.

- [ ] **Step 1: verify the current shape.** Run `RoomDeleteTests`: green.
- [ ] **Step 2.** The net is Task 1's `a_failed_room_erase_commit_logs_no_store_text_and_finishes_when_tried_again`.
- [ ] **Step 3: implement.**
- [ ] **Step 4: codegen and read.**
- [ ] **Step 5: run** `RoomDeleteTests` (`:389`, `:621`, `:659`, `:772`, `:859`, `:900`) and the full Web suite: all PASS. Mutation proofs:
  - Drop the delayed `DeleteRoom` in `RetireAsync`. A late-chat sweep test goes red.
  - Make `OnException` return. The room commit-failure test goes red.
- [ ] **Step 6: commit:** `refactor(lifecycle): the room erase returns its messages and lets Wolverine commit`.

   (Task 12 as shipped, from its review: note 45's list for this handler is `DeleteThread`, both delayed `DeleteRoom`s (closing step and `RetireAsync`) and both `RemoveWorkspace`s: it returns no `LifecycleNotice`. Step 5's second mutation (a returning `OnException`) goes red as a `TrackedSession` timeout after 60 s (no first retry), and `two_closing_steps_at_once_...` goes red in milliseconds (`DeletedWorkspaces` `[key, key]`) because a returning hook also flushes the failed commit's cascades: filter by method. Test line references are stale: use names. Add the Step 5 mutation: move the exclusive fetch after the `ThreadDeletion` read; the lock-order test `a_chat_deleted_on_its_own_while_the_erase_waits_for_its_lock_keeps_its_own_record` goes red at `RequestedBy`. Note 33's consequence is corrected: reading the record before the lock does not give a duplicate key at the chat delete's insert (it re-reads under the lock, and the erase still commits under it); it lets the erase's upsert silently overwrite the chat's own record. A duplicate key would need the lock dropped altogether.)

### Task 13 [Sonnet]: Small handlers, in two commits

**Skills:** `wolverine-handlers-fundamentals`, `wolverine-handlers-declarative-persistence`.

**Read first:** R5.

**Verify the current shape:** `Lifecycle/RoomArchivedHandler.cs:22-52`, `Chat/LiveMessages.cs:25-62`, `Agent/Turns/TurnWriter.cs:43-75`.

**Files:**
- Modify those three files.
- Tests:
  - `RoomArchiveTests`, `HubTests`, `RoomManageTests`, `ThreadCloseTests`;
  - for commit B, also `TurnTests`, `TurnClaimTests`, `TurnCommitRetryTests`, `OptionalTurnTests`, `ParkedTurnTests`, `StepTurnTests`.

**Commit A, the session swaps (no turn-engine change):**
- `RoomPeopleChangedHandler`: `IDocumentStore` → `IQuerySession` (`:41,45`).
- `RoomArchivedHandler`: `IDocumentStore` → `IQuerySession` (`:24,26`). Its `writer.WriteAsync(thread.Id, Guid.Empty, _ => true, …)` stays for now, with a comment that commit B replaces it.
- `BroadcastMessageHandler.Handle(BroadcastMessage m, [Entity("MessageId", Required = false)] MessageRecord? record, ITurnNotifier notifier) => record is null ? Task.CompletedTask : notifier.MessagePosted(record)`. This is a load by id, which `ReadPathTests` allows for `MessageRecord` (`:22-23`, "Queries" only).
- If R5 says the cascades are not sent, or the chain gains an unwanted commit, keep `IDocumentStore` in the two cascading handlers, with a comment, and do only `BroadcastMessageHandler`.

**Commit B, `TurnWriter.WriteThreadAsync(Guid threadId, Func<TurnWrite, ValueTask> write, CancellationToken ct)`:**
- It is the same lock and hand-on as `WriteAsync`, with no `TurnRecord` read and no guard.
- Both methods call one private body, so the closed-thread check and the hand-on (`TurnWriter.cs:54-72`) exist once.
- `RoomArchivedHandler` uses it.
- This touches K1's single write path, so it is its own commit, run against every turn suite.

- [ ] **Step 1: verify the current shape.** Run the suites: green.
- [ ] **Step 2 (A):** implement, codegen and read; run the suites and the full Web suite. Mutation proofs:
  - Return `[]` from `RoomPeopleChangedHandler`. `RoomManageTests`' approval-declined-on-leave case goes red; if none does, add `a_removed_owners_waiting_card_is_declined`.
  - Make `BroadcastMessageHandler` ignore `record` and return `Task.CompletedTask`. A `HubTests` case that waits for `messagePosted` goes red; name it.

  Commit: `refactor(handlers): read through the handler's session; broadcast loads its message by [Entity]`.
- [ ] **Step 3 (B): failing test.** `writing_a_thread_without_a_turn_takes_the_lock_and_hands_on`: seed a waiting turn on a free thread, call `WriteThreadAsync` with a `TurnSkipped` for it, and assert in a tracked session that the next waiting turn's `RunTurn` was sent. It fails to compile.
- [ ] **Step 4 (B):** implement. Run the turn suites above, `RoomArchiveTests` (`:215`, `:254`, `:672`), `ThreadCloseTests` and the full Web suite: all PASS. Mutation: in the shared body, skip the closed-thread check. `ThreadCloseTests.cs:196` goes red. Commit: `refactor(turns): a thread write needs no made-up turn id`.

---

- [ ] **Final step (from Task 5's review): the structural `[NotBody]` reflection test** described in Template note 16, in `tests/Meshstead.Web.Tests/Architecture/`, with the mutation "remove `[NotBody]` from one `Validate` parameter" turning it red.

   (Task 13 as shipped, from its review: add `ApprovalTests` to the file list: it holds the test that goes red when `RoomPeopleChangedHandler` returns nothing (the brief's "`RoomManageTests`' approval-declined-on-leave case" does not exist, and the conditional fallback test is not needed). Test line references have moved: cite `ThreadCloseTests.a_write_to_a_closed_thread_writes_nothing_whatever_its_guard_says`. R5's behaviour change: the two cascading handlers' `ExpireApproval` cascades ride the Marten outbox after an empty commit; `BroadcastMessageHandler` gains a session per message.)

## Optional tail

Each task here is separate. Task 15 is low value: do it last of the non-wire work, or not at all. Tasks 16 and 17 change the wire and run last, each only with the owner's yes.

### Task 14 [Sonnet] (optional, no wire change): Member-facing room endpoints leave `Admin/`

**Files:**
- Move `Admin/CreateSharedRoom.cs`, `Admin/SetRoomPeople.cs` and `Admin/RoomRules.cs` to `Lifecycle/`, namespace `Meshstead.Web.Lifecycle`.
- Update the `using`s in `LeaveRoom.cs`, `SetRoomAgents.cs` and the 3 test references.

**Guard:** `WireSurfaceTests.the_routes_are_unchanged`, then the full Web suite.

**Commit:** `refactor(rooms): member-facing room endpoints live with the room lifecycle`.

### Task 15 [Sonnet] (optional, no wire change, low value): Admin writes in the declarative shape

**Files:** `Admin/UpdateAgent.cs:24-38`, `Admin/ReissueInvite.cs:16-27`, `Admin/DeleteProvider.cs:21-22`.

**Targets:**
- `UpdateAgent`: `[Entity("id")] AgentDefinition agent`, an org check in `Validate`, and `Storage.Store(agent)` with `[EmptyResponse]`.
- `ReissueInvite`: `[Entity("id")] Person person`, with `MartenOps.DeleteWhere<Invite>` plus `MartenOps.Insert(invite)` beside `InviteIssued`.
- `DeleteProvider`: `Storage.Delete(existing!)`.

**Order caution.** Today, `UpdateAgent.ValidateAsync` runs before the agent is loaded, so a request that is both invalid and for a missing agent answers 400. Read the generated chain. If `[Entity]` comes first (404), add a two-faults test, and either keep the load in `Validate` or ask the owner.

**Tests:** `AgentTests`, `PeopleTests`, `ProviderKeyTests`, pure tests for each method, then the full Web suite.

**Commit:** `refactor(admin): agents, invites and providers load by [Entity] and return their writes`.

### Task 16 [Sonnet] (optional, **WIRE CHANGE**): A 403 carries a ProblemDetails body

**Files:** `Chat/RoomAccess.cs:56` (`Refusal`), `CreateSharedRoom`'s `ValidateAsync`, `DeleteThreadEndpoint`'s `LoadAsync`, `Chat/ApprovalDecisions.cs:67`, `Chat/CheckpointView.cs:86`.

**Change:** `Results.Problem(statusCode: 403, title: <the owner's copy>)`.

**Web impact:** `web/src/shared/api/client.ts:22-30` will show the title. Run `cd web && pnpm test` and judge by the exit code.

**Tests:** flip the 403 rows of `refusals_keep_their_status_and_empty_body` to assert the title.

**Commit:** `feat(api): a refused caller is told why in a ProblemDetails body`.

### Task 17 [Sonnet] (optional, **WIRE CHANGE**; recommended: skip): `PUT`/`DELETE /api/rooms/{id}/archived`

**Change:** replace `POST /archive` and `/restore`. The status codes and bodies stay the same.

**Web impact:** `web/src/features/chat/api.ts:49-50`, `web/tests/RoomMenu.spec.ts`, `RoomsAdminPage.spec.ts` and `RoomLifecyclePage.spec.ts`. Old tabs get 404s until they reload. Update the route pin.

**Commit:** `feat(api): archiving a room is PUT/DELETE …/archived`.

---

## Not in scope

- **The web app**, apart from the checks in Tasks 16 and 17.
- **The `Meshstead.Identity` extraction** has its own card.
- **The web flush-wait sweep** (about 160 sites). Also the .NET `Task.Delay` polling loops (91 occurrences in 34 test files); turning those into tracked conditions is a separate card.
- **The Family-fixture rename** (`RoomTestData.cs:13` and nine files).
- **The turn engine's `IDocumentStore` reads** (K1: eight handler signatures, `TurnLoader.LoadAsync`/`NoticeContextAsync`). Its own small plan.
- **The tool runtime's service-located `IMessageBus`** (K11).
- **OpenAPI.** There is none.
- **`[WriteAggregate]` for revoking standing rules** (K8).

## Risks and open questions for the owner

1. **The room-delete race.** Settled, no longer spike-dependent: **the explicit commit, narrowed and commented** (Task 4). Fable agrees. The zero-code alternative is to let the loser answer 409. That would be a separate wire task, and the web app would then show a conflict toast for a double-click while the room is being deleted. **Recommendation: no.**
2. **The gate's shape.** Picked: **`(IResult, Room?, Person)` from `Load`**, the documented shape with less code, and `Validate` only where an endpoint has rules of its own. The alternative, a `RoomEntry` record plus a one-line `Validate`, keeps every refusal in a pure method. Its cost is six extra methods, and the refusal is already pure in `RoomGate.Answer()`. Fable recommends the same.
3. **Tasks 11–12** (the erase handlers): **proceed if S4 is GO.** The decompile says it will be.
4. **Task 9's view records:** **keep.** They are cheap, and the earlier reviewer's row 10 asked for them.
5. **Task 10, bounding re-sent erases:** a behaviour change, from the ledger's deferred list. It is a rate limit, at most one re-send per 24 h 11 min. It does not end the 720 s room loop for a chat stuck for good; that stays a separate deferred item. **Recommendation: yes, as the separate task it is.**
6. **A ProblemDetails body on 403s (Task 16):** **yes, with copy you choose.**
7. **Archive verbs (Task 17):** **skip.**
8. **Moving room endpoints out of `Admin/` (Task 14):** **yes, into `Lifecycle/`.**
9. **Admin writes with `[Entity]` (Task 15):** **last of the non-wire work, or not at all.**
10. **`Store` versus `Update` for a room.** `RoomChange` keeps today's `session.Store`. `Update` would also refuse a write to a room row deleted between the load and the commit. **Recommendation:** a one-line follow-up with its own race test, not part of this plan.
11. **The turn engine's sessions (K1), and the tool runtime's deep publish (K11):** separate, later work.

## Review response: Fable's scoped re-check (APPROVE WITH CHANGES)

I checked the claims this revision relies on against the code at `7328fc0` (server files unchanged since `f6f80a6`) and the decompiles in `scratchpad/recheck/`.
- A `null` `IResult` continues: `MaybeEndWithResultFrame.cs:45` emits `if (result != null && !(result is WolverineContinue))`.
- The request type is set to `void` before middleware is matched: `decomp/HttpChain.cs:1625-1640`.
- `RoomDeletion` is optimistic (`Program.cs:182`).
- `DeleteThreadHandler.cs:73-74` stores the whole `ThreadDeletion`.
- `SetRoomPeople.cs:42` comes before `:50`.
- `ChatDeleteTests.cs:397` is the chat twin of the re-send test.

Nothing was refused.

| Item | Change | Where |
|---|---|---|
| Cross-reference 1 | Fixed: Task 4's commit message no longer says "returns its notice". | Task 4, Step 6 |
| Cross-reference 2 | Verdict #6 now cites Tasks 7, 8 and 12. | Verdicts |
| Cross-reference 3 | Review Focus 2 now names three covering tests: the query-string test, a `Room` body sent to `POST archive`, and invalid bodies on body routes. | Review Focus; Task 1, Step 2 |
| Cross-reference 4 | The Template rules list the three `LoadAsync` shapes. | Global Constraints |
| Cross-reference 5 | "Read first: R1 and R2" is in Tasks 3–8. The rulings header is updated. | Tasks 4, 6, 8; Spike rulings |
| Cross-reference 6 | Added to File Structure: `DeletionAnswerTests`, `GateLoaderTests`, Task 9's row records and Task 10's files. | File Structure |
| Must 1 | **Decided: add the test.** `a_failure_that_is_not_a_lost_race_is_not_answered_as_the_winner` fails today (202). Under the widened-filter mutation it is the test that goes red. The changed case is named under "What changes". Task 1 records that its own two tests do not guard the narrowing. | Task 4; Task 1, Step 4 |
| Must 2 | **Decided: both branches end in one commit-or-lose block** in Task 4, so a room re-send that loses still answers 202, against a second re-send or against `DeleteRoomHandler`. Accepting a 409 would be a visible change for a double-click, and needs no less code. Task 10's room text matches, and has a test and a mutation. | Tasks 4, 10 |
| Should 1 | `Results.Accepted` is kept: today's call, with no reason to change it. | Task 4 |
| Should 2 | Rule added: declare `LoadAsync` first. The refusal rows on body routes now send invalid bodies. Task 3 adds a declaration-order mutation. | Global Constraints; Tasks 1, 3 |
| Should 3 | Rule added: never a `null` `IResult`. Each record's contents on a refusal are stated. | Global Constraints; Tasks 4–6, 8 |
| Should 4 | Rule added: never `[NotBody]` on a route, query, `HttpContext` or body parameter. The note on why it is harmless and protective in `Load`/`Validate` is kept. | Global Constraints |
| Should 5 | Order checks are now tested through `GateLoaderTests`, each with a mutation, replacing "rests on review". | Tasks 4, 5, 6 |
| Should 6 | The full `Person` read is skipped when `room.Owner == caller.Id`, and tested. | Task 6 |
| Should 7 | S1 (vi): a spike mutation proves the query-string test can fail. | Task 2 |
| Should 8 | Refusal row added: a `Room` JSON body sent to `POST archive` as an outsider. | Task 1, Step 2 |
| Should 9 | The thread side's stale-overwrite case and how it heals itself are stated, for the comment beside the store. | Task 10 |
| Should 10 | Mutation wording corrected, plus a time-bound mutation and a commit-or-lose mutation. | Task 10, Step 3 |
| Should 11 | Mutation for `BroadcastMessageHandler`'s `[Entity]` added. | Task 13, commit A |
| Task 10 scope | The "rate limit, not an end to the 720 s room loop" sentence is in Task 10 and in owner question 5. | Task 10; Risks |

The task list did not change: 13 core tasks and the optional 14–17.

## Review response: Fable's first review (APPROVE WITH CHANGES)

**Applied, after checking the claims against the decompiled 6.64 sources.**

**Must-change 1: an enum from `Load` is bound from the query string.** Verified, and applied.
- `HttpChain`'s constructor calls `ApplyParameterMatching` on every middleware call (`decomp/HttpChain.cs:1562-1566`).
- `TryMatchParameter` walks the strategies in order: route, current time, header, query string, JSON body (`decomp/HttpGraph.cs:140-158,486-509`).
- `RouteParameterStrategy.CanParse` returns true for `argType.IsEnum` and for any type with a `TryParse` (`mydecomp/Route.cs:150`).
- `QueryStringParameterStrategy` then creates a query-string variable (`mydecomp/Query.cs:17`).

The template therefore returns the verdict as an `IResult`. The new Global Constraint covers enums, strings, `Guid`s, numbers and `bool`s.

**Must-change 2: `[NotBody]`.** Verified, and applied with one change.
- `JsonBodyParameterStrategy.TryMatch` takes any concrete, non-service parameter of a non-GET chain while `chain.RequestType == null` (`decomp/JsonBody.cs:24-60`).
- Marking only the *first* `Load`-supplied parameter would leave the next one (`Person`) to become the body.
- So the rule is **every** `Load`-supplied parameter, in `Validate` and in the endpoint method.
- `[NotBody]` is honoured by `FromServicesParameterStrategy`, which matches with a null variable (`mydecomp/FromServices.cs`), so the argument is resolved from `Load` by type.
- The rule applies in body chains too, for uniformity. It is harmless there, and S1 checks both kinds of chain.

**Must-change 3: S3.** Verified (`decomp/TryCatch.cs:98-105`: ordered by `InheritanceDepth` descending, filtered first, then by index). Applied: S3 is dropped, and Task 4 keeps the explicit commit. It is staged through `RoomChange.Execute(session)`, so `RoomRecords.Note` still disappears in Task 6.

**Must-change 4: task order.** The pins are now Task 1 and the spike Task 2.

**Must-change 5: tests.** Applied: `result is WolverineContinue`, and `Execute` is checked by an integration test only.

**Should-changes:**
1. **The spike:** `ArchiveRoom` and `TransferRoom` are added to S1 and S2, with an explicit check of where each argument comes from, and a negative control for `[NotBody]`.
2. **No read before the gate:** a Global Constraint, applied in the loaders for `TransferRoom`, `SetRoomPeople`, `DeleteThreadEndpoint` and `DeleteRoomEndpoint`.
3. **`SetRoomPeople`:** ids only, plus the full people only when the owner goes (`OrgPeople`).
4. **The delete endpoints:** one decision record from `Load` (`RoomDeleteAsk`, `ThreadDeleteAsk`). There is no placeholder verdict.
5. **Test runs:** the full Web suite before every commit; the turn suites for Task 13, commit B.
6. **`WriteThreadAsync`:** its own commit (13B), with the commented `Guid.Empty` until then.
7. **Gate naming and delegation:** stated in "Gate naming".
8. **`OnException` semantics:** stated in Tasks 11 and 12, with the return-normally mutation.
9. **The `kind` format:** pinned in Task 9, along with `requestedAt`'s format.
10. **The 409 mutation:** named in Task 1, Step 4.
11. **`ResentAt`:** collision notes in Tasks 4 and 8, and Task 10 added. It is placed after Task 9 rather than straight after Task 8, so that the new stored field cannot reach the admin deletion list before that list returns a view.

**Refused:** nothing.

**Still unverified, and left to the spike or a first test run:**
- S1: that the loaded `IResult` stops the chain, that `[NotBody]` resolves from `Load`, and the body type in `LoadAsync`.
- S2: the null guards for `RoomChange?` and `LifecycleNotice?`.
- S4: that the handler's `OnException` wraps the commit.
- S5.
- Marten `GroupBy` with `IsOneOf` over a `Guid` key (Task 9 has a fallback).
- The status the test host gives a non-race delete failure (pinned on the first run).
- The JSON form of `kind` (pinned on the first run).
- The `[Entity]`-before-`ValidateAsync` order (Task 15).
