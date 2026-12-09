---
name: meshstead-backend-patterns
description: >-
  Use when adding or modifying Wolverine HTTP endpoints, message handlers,
  sagas, durable messages, or Marten queries and stores in src/.
---

# Meshstead Backend Patterns (Wolverine 6.64 & Marten 9.59)

Follow these canonical patterns enforced by `tests/Meshstead.Web.Tests/Architecture/IdiomGuardTests.cs`.

## 1. HTTP Endpoints & Handlers (A-Frame)
- Structure endpoints as `LoadAsync` -> `Validate` (returning `ProblemDetails` or `WolverineContinue.NoProblems`) -> synchronous endpoint/handler method.
- Keep endpoint classes single-endpoint unless every HTTP method consumes all class-level `LoadAsync`/`Validate`/`Before` outputs.
- Return concrete types (`IStorageAction<T>`, `IMartenOp`, `CreationResponse`, `AcceptResponse`, `[EmptyResponse]`, `OutgoingMessages`, or concrete DTOs/tuples) instead of `IResult` + manual persistence.
- Never inject `IMessageBus` in HTTP endpoints — return `OutgoingMessages` or tuple elements.
- Never call `session.SaveChangesAsync()` on an injected `IDocumentSession` (`AutoApplyTransactions()` commits it).
- Canonical examples: `src/Meshstead.Web/Admin/PutSlackChannel.cs`, `src/Meshstead.Web/Admin/PutSearch.cs`.

## 2. Read Paths & Batching
- Inject `IQuerySession` on `[WolverineGet]` endpoints and read-only handlers; mark `[NonTransactional]` if `[Entity]`/`[Aggregate]` is used on a GET.
- Never return `OutgoingMessages` from a handler that only injects `IQuerySession` unless marked `[Transactional]`.
- Collapse multi-document reads into `IQuerySession.CreateBatchQuery()` instead of sequential `LoadAsync`/LINQ round-trips (see `src/Meshstead.Agent/Turns/TurnLoader.cs`).

## 3. Concurrency, Streams, Outbox & 409 Races
- **Sagas:** `Wolverine.Saga` declares `int Version`, giving numeric-revision optimistic concurrency in Marten automatically — do not call `.UseOptimisticConcurrency(true)` on a `Saga`. Route saga messages through a partitioned durable queue (see `src/Meshstead.Agent/Boards/CardWorkflowSaga.cs`).
- **Mutable documents:** Configure `.UseOptimisticConcurrency(true)` in `src/Meshstead.Web/Program.cs`.
- **Thread stream locking:** Always write `ConversationThread` via `session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct)` (checking `stream.Aggregate is { Closed: false }`), never raw `Events.Append(threadId, ...)`.
- **Manual sessions:** When opening a manual `LightweightSession`/`DirtyTrackedSession` outside Wolverine middleware, enroll `IMartenOutbox` on the session before publishing messages.
- **Durable messages:** Annotate every queued/durable message with `[MessageIdentity("meshstead.<area>.<name>.v1")]`.
- **Unique index 409 races:** Register named unique indexes in `uniqueConflicts` + `UniqueConstraintConflictTransform` (`src/Meshstead.Core/StoreRaces.cs`, `src/Meshstead.Web/Program.cs`), which unwraps `DocumentAlreadyExistsException` / `AggregateException` to `UniqueConstraintConflictException`.
