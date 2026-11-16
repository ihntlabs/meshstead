# IResult Cleanup Plan

> **Status: plan only, not started.** Written 2026-11-16 from `origin/dev` `e38c398`. The owner's house rule (2026-11-16):
> Wolverine.HTTP endpoints, `Validate`/`Before`/`Load` methods and gates do not return `IResult`, except for genuinely
> dynamic responses that are not a resource. The evidence is the skill `~/.claude/skills/wolverine-http-return-types`.
> Every wire fact below was compiled and run against WolverineFx.Http 6.64.0 in a throwaway Alba host.

> **For agentic workers:** use superpowers:subagent-driven-development. One task per Sonnet implementer, each from a
> fresh `origin/dev` worktree. Read the skill `wolverine-http-return-types` before writing code.

## Why, honestly

`IResult` is formally supported and documented. The docs never call it discouraged. The docs' own mappings point the
other way: return the value; `[Entity]` for a 404; `CreationResponse`/`AcceptResponse`; `204` or `n` as `int`;
`ProblemDetails` from `Validate`. `IResult` comes last, as "Need full control? IResult works too". The local skill
`wolverine-http-fundamentals` already says "Do **not** start with `IResult`". A refusal whose status a verdict picks
(403, 404 or 409) is exactly the `ProblemDetails`-from-`Validate`/`Load` case. The MVC table's "`NotFound()` -> use
`[Entity]` (auto 404)" is the same idea as our loaders.

## Verified facts the tasks rely on

1. `(ProblemDetails, Room?, Person)` from `LoadAsync` short-circuits on anything but `WolverineContinue.NoProblems` (by
   reference), and passes `Room`/`Person` to the method on the success track. Cascades are sent only on that track.
   `(ProblemDetails, T?)` from `Validate` works the same way, which covers skills Task 7's `(IResult, SkillChange?)`.
2. **A `ProblemDetails` body is never empty.** `new ProblemDetails { Status = 404 }` writes exactly
   `{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.5","title":"Not Found","status":404}` (403: `section-15.5.4`,
   `"Forbidden"`), as `application/problem+json`. With `Status` unset the answer is a 500.
3. `null` from a `ProblemDetails` method throws (500, fail-closed). `int` from `Validate` is **silently ignored** (fail-open).
4. `ProblemDetails` returned from the **main** method is serialized as a 200 resource, and its tuple's cascades are sent.
5. `int` and `(int, OutgoingMessages)` from the main method set the status with an empty body. `void` and `[EmptyResponse]` give 204.
6. Empty-bodied typed results (`StatusCodeHttpResult?`, `NotFound?`) work from `Validate`/`LoadAsync`, but they are still
   `IResult` implementations.
7. No analyzer or codegen warning fires for any of these shapes. Porchlight serves no OpenAPI document.

## Owner decisions (defaults in bold; the plan assumes them)

- **D1. Refusal bodies.** **Default: empty 403/404 refusals become the fixed problem body of fact 2.** That body is the
  same for every request with that status, so it leaks nothing an empty body did not. It is one type everywhere, and the
  rule stays clean. The alternative keeps empty bodies with `StatusCodeHttpResult?`, which is still an `IResult`. ASP.NET
  authorization-policy 403s (`AdminRoomListsTests.cs:118,150`) stay empty either way: they are not ours.
- **D2. Verdicts reached inside a locked write** (see class D2 below). **Default: they keep `IResult`, with a comment
  saying why, and use the shared refusal bytes.** Restructuring them to decide before the lock would move a check out from
  under the lock that makes it true.
- **D3. 201/202 bodies.** **Default: `CreationResponse`/`AcceptResponse`.** These add a `url` field to the body. The field
  is additive, and the web client ignores unknown fields. The alternative is `TypedResults.Created` (an `IResult` again).

## Inventory (`git grep IResult -- src` on `e38c398`, 43 files)

**A: constant-status success becomes a typed resource or an `int`. No wire change unless noted.**
`Auth/SignOut.cs` (always 204: `void`). `Auth/PasskeySignIn.cs` (204/401: `int`). `Chat/RevokeStandingApproval.cs`
(404/204 after the write: `int`). `Admin/AdminRevokeStandingApproval.cs` and `Chat/SendAway.cs` Post
(`(int, OutgoingMessages)`). `Admin/AgentPlatformPrompt.cs` (`PlatformPromptView?`: null gives an empty 404, as today).
`Admin/CreateSharedRoom.cs` Post and `Chat/StartThread.cs` Post (`Results.Created`: a `CreationResponse` subclass, D3).

**B: gate/verdict tuple becomes a `ProblemDetails` tuple.** `Chat/RoomAccess.cs` (shared: `ManagedAsync`, `MemberAsync`,
`MemberOfThreadAsync`, `Answer`, `Refusal`, `ArchivedRefusal`). Its callers' `LoadAsync` (and `Validate`, where present):
`Chat/ListRunningTurns`, `PostMessage`, `SendAway`, `StartThread`; `Lifecycle/AdminRoomThreads`, `ArchiveRoom`,
`HideThread`, `UnhideThread`, `LeaveRoom`, `RenameRoom`, `RestoreRoom`, `SetRoomAgents`, `TransferRoom`;
`Admin/SetRoomPeople`. Hand-written loaders: `Lifecycle/DeleteRoomEndpoint`, `DeleteThreadEndpoint` (`(…, Ask)`).
Skills: `Skills/SkillActAnswers`, `DeleteSkill`, `ShareSkill`, `UndoSkillChange` (the Validate `(IResult, SkillChange?)`
becomes `(ProblemDetails, SkillChange?)`). `Admin/CreateSharedRoom.ValidateAsync` (`Task<ProblemDetails>`).
`Admin/UpdateAgent.cs` (the 404 moves to a `LoadAsync`; `Put` becomes `void`).

**C: refusals pinned as an EMPTY body. These change the wire under D1.** Server: `RoomAccess.Refusal` (403/404),
`SkillActAnswers` (403/404), `CreateSharedRoom` (guest 403), `LeaveRoom.Validate` (private room 404), the two delete
loaders (404/403), `UpdateAgent` (404). Tests that pin `""`:
`WireSurfaceTests.cs:275` (`refusals_keep_their_status_and_empty_body`), `:350` (`a_refused_act_keeps_its_status_and_empty_body`),
`:393` (the gate-from-query rows); `RunningTurnsTests.cs:289,291`; `ChatDeleteTests.cs:409`; `ThreadCloseTests.cs:314,342`.
Unit tests coupled to the `IResult` types: `GateLoaderTests` (about 40 `ShouldBeOfType<NotFound>`/`StatusCodeHttpResult`/
`is WolverineContinue`), `RoomEndpointDecisionTests`, `ThreadEndpointDecisionTests`, `DecisionTestData.Title`, and
`NotBodyTests.cs:46-63,134` (it excludes `IResult` from the loaded values: it must exclude `ProblemDetails` too).
Web client: only `web/src/shared/api/client.ts:22-30` reads a body, setting `message = detail || title || statusText`.
Status-only checks are unaffected: `RoomChats.vue:48`, `RoomMenu.vue:151`, `RoomNotices.vue:23`, `chat/store.ts:502`,
`auth/messages.ts:7`, `auth/store.ts:24`, `chat/lib/sendAway.ts:17`, `SetupPage.vue:29-30`. Visible change: an error line
showing `e.message` for a 403/404 (for example `RoomChats.vue:75`) now reads "Forbidden"/"Not Found".

**D: legitimate, so it stays `IResult`, with a one-line comment saying which reason applies.**
- D1, a file or stream: `Chat/FetchArtifact.cs` (streamed artifact), `Lifecycle/DownloadRoom.cs`, `DownloadThread.cs`,
  `DownloadZip.cs` (a zip `IResult` of its own).
- Raw non-resource content: `Auth/PasskeyRegisterOptions.cs`, `PasskeySignInOptions.cs` (WebAuthn JSON the library
  already serialized); `Auth/Invites.cs` (their shared 403); `Auth/PasskeyRegister.cs` (verdicts after the WebAuthn verify).
- D2, a verdict reached inside a locked write: `Chat/ApprovalDecisions.cs` with `GrantApproval`/`DenyApproval`,
  `Chat/CheckpointView.cs` with `UndoCheckpoint`/`RedoCheckpoint`, the `Post` of `PostMessage` (202, or 404 under the
  stream lock), and the `Delete` of `DeleteRoomEndpoint`/`DeleteThreadEndpoint` (202 view, 400 or 404 after the race).
- Not Wolverine.HTTP: `Meshstead.Sandbox/SandboxApi.cs` (Minimal API `MapGet`/`MapPost`, a separate service);
  `Program.cs:358` (an ASP.NET middleware writing the name-race 409).

## Shared pieces (Task 1 creates them)

- `Meshstead.Web/Refusals.cs`: `NotFound()`, `Forbidden()`, `Conflict(title)`, `BadRequest(title)`. Each returns a **new**
  `ProblemDetails` with `Status` set. Never a shared instance (the writer mutates it), never `null`.
- A test constant per status for the exact body of fact 2, used by every rewritten `""` pin.
- Unit-test idiom: `x.ShouldBeSameAs(WolverineContinue.NoProblems)`; a refusal is `x.Status.ShouldBe(403)` plus
  `x.Title`/`x.Detail` null for the gate refusals.

## Tasks (in order; each is one PR to `dev`)

**Task 1: the shared RoomAccess gate and its room/thread callers (B + C; security gate, full mutation proofs).**
`RoomAccess` loaders return `(ProblemDetails, Room?, Person)`; `Answer`/`Refusal`/`ArchivedRefusal` return
`ProblemDetails`. Every class B caller listed under `RoomAccess` changes its `LoadAsync` type, and its `Validate` to
`ProblemDetails` (same 400/409 bytes: `Results.Problem(statusCode: n, title: t)` and `new ProblemDetails { Status = n,
Title = t }` are byte-identical, as verified). Keep `LoadAsync` declared first. Rewrite the C pins for these routes.
Update `NotBodyTests`, `GateLoaderTests`, the decision tests and `DecisionTestData`.
Mutations, each named in the report with the test that goes red: (m1) `Answer` returns `NoProblems` for `Forbidden`;
(m2) 403 and 404 swapped; (m3) `Allowed` returns `new ProblemDetails()` rather than `NoProblems` (the allowed rows must go
red, which proves the by-reference continue); (m4) a gate refusal given `Title = room.Name` (the exact-body pin must go
red); (m5) `Validate` declared before `LoadAsync` (template note 18's row).

**Task 2: the two delete loaders (B + C; persistence and concurrency, full proofs for the gate).** `DeleteRoomEndpoint`/
`DeleteThreadEndpoint` `LoadAsync` return `(ProblemDetails, …Ask)`. Their `Delete` methods stay `IResult` (D2), but
their 403/404 use `TypedResults.Problem(Refusals.NotFound())`, so every 404 on the wire has the same bytes. Rewrite
`ChatDeleteTests.cs:409` and `ThreadCloseTests.cs:314,342`. Mutations: m1/m2 on each loader; the asked-again path
answering a stranger `NoProblems`. Race and retry tests run unchanged and stay green.

**Task 3: skills (B + C; privacy gate, full proofs).** `SkillActAnswers`, `DeleteSkill`, `ShareSkill`, `UndoSkillChange`:
loaders return `ProblemDetails` first, and `Validate` returns `(ProblemDetails, SkillChange?)`. Rewrite
`WireSurfaceTests.cs:350`. Mutations: m1/m2 per act; `Validate` handing a `SkillChange` on a refusal (the method must not run).

**Task 4: admin refusals (B + C; low risk, sampled proofs).** `CreateSharedRoom.ValidateAsync` becomes
`Task<ProblemDetails>`. `UpdateAgent` gets a `LoadAsync` that returns `(ProblemDetails, AgentDefinition?)`, and `Put`
becomes `void`. One mutation each (guest let through; other-org agent let through).

**Task 5: the no-wire-change conversions (A; low risk, sampled proofs).** `SignOut` (`void`), `PasskeySignIn` (`int`),
`RevokeStandingApproval` (`int`), `AdminRevokeStandingApproval`, and `SendAway.Post` (`(int, OutgoingMessages)`).
`AgentPlatformPrompt` returns `PlatformPromptView?`. The existing status tests must pass unchanged. That is the proof:
run them before and after, and name one mutation per file (the wrong `int`).

**Task 6: 201/202 as resources (A, D3; low risk).** `CreateSharedRoom.Post` and `StartThread.Post` return a
`CreationResponse` subclass plus their side effect. Pin the new body (old fields plus `url`) and the unchanged `Location`.
`PostMessage.Post` stays (D2).

**Task 7: the kept files and a guard (D; low risk).** Each class D file gets its one-line "why `IResult`" comment, and its
403/404 use the shared refusal bytes (`ApprovalDecisions`, `CheckpointView`: wire change under D1). Then add
`tests/.../Architecture/ReturnTypeTests.cs`: no `[Wolverine*]` method, `Validate*`, `Before*` or `Load*` in
`Meshstead.Web` returns `IResult` or a tuple containing one, except an allowlist of the class D files. Mutation: add
`IResult` to `RenameRoom.Validate`, and the test goes red.

## In-flight work adopts the rule now

Skills Task 8 and later, scheduling, approval modes (which touch `ApprovalDecisions`: new branches use `Refusals`), and
sandbox egress (only its Wolverine endpoints in `Meshstead.Web`; the Sandbox's Minimal API is out of scope). One line for
their briefs:

> Wolverine.HTTP endpoints, `Validate`/`Before`/`Load` and gates do not return `IResult`. A refusal is a `ProblemDetails`
> from `Refusals` (never `null`, never from the main method), returned from `Validate` or first in the `Load` tuple. A fixed
> success is the record, `void`/`[EmptyResponse]` or `CreationResponse`/`AcceptResponse`. A status chosen after the write
> is `int`/`(int, OutgoingMessages)`. `IResult` only for a file/stream, raw content or a verdict inside a locked write,
> with a comment saying which (skill `wolverine-http-return-types`).

## House rules paragraph for `2026-11-13-wolverine-idiom-cleanup.md`

Add this under its Template notes as note 28:

> **28. Return types (owner, 2026-11-16; supersedes the `IResult` template).** Gates, loaders and `Validate` return
> `ProblemDetails` (`WolverineContinue.NoProblems` to go on, by reference; a refusal from `Refusals`, never `null`). Their
> tuples are `(ProblemDetails, Room?, Person)` and `(ProblemDetails, <decision record>)`. Refusals carry the fixed RFC
> problem body, not an empty one. `IResult` remains only in the class D files of `2026-11-16-iresult-cleanup.md`.

The sentences it supersedes in that plan:
- line 10: "It runs from each endpoint's `LoadAsync`, in the documented `(IResult, Room?, Person)` shape."
- line 15: "Endpoints whose success status never varies drop `IResult` for `[EmptyResponse]`." (It is widened, not reversed.)
- line 187: "That includes which answers are empty." (Under D1.)
- lines 192-194: "`LoadAsync` returns an `IResult` first, in one of three shapes" and the two `(IResult, …)` shapes.
- line 197: "`Validate` (where it exists) returns `IResult`: `WolverineContinue.Result()` or today's exact refusal."
- line 200: "A loader or `Validate` never returns a `null` `IResult`. … so a `null` *continues*." The `ProblemDetails`
  rule is the reverse: a `null` throws (500).
- line 206: "Return a record or the `IResult` instead." Read "or the `ProblemDetails`".
- line 94, row 5a: "Bodies that must not change keep `IResult`. `CreationResponse` would add `url` …" and "Skill conflict,
  noted: … avoid `IResult` *for OpenAPI*, and this app has no OpenAPI."
- line 95, row 5b: "Optional; changes the wire (Task 16)". It is done by Tasks 1-3 and 7 of this plan.
- line 316: "an empty 403 for a member who may not, and an empty 404 …". Under D1 these become the fixed problem bodies.
- Template note 18's "checks the `IResult`s in declaration order" and note 23's "pins an empty 404": read as
  `ProblemDetails` and as the problem-body 404.
Row 2's grounds stay true: the docs do show an `IResult` in a `Load` tuple. The house rule picks `ProblemDetails` anyway.

## Not verified

- Whether `AddProblemDetails()` would add `traceId` to the bodies. It is not registered today, and a test that pins the
  exact body would catch it.
- Whether a lone `Room?` from `Load` gets Wolverine's empty 404. That was not tried, so the plan does not rely on it.
