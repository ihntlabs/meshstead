# Credential-brokered Git Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let a person connect GitHub once and let their agent clone, fetch, pull, and push with ordinary Git commands without exposing the credential to the model or workspace.

**Architecture:** A shipped GitHub plugin describes the provider and validates its PAT. The core resolves speaker-owned, short-lived leases, rewrites only Git transport through non-secret per-command configuration, and replaces the opaque relay only for an allowlisted Git smart-HTTP path. The broker attaches Basic auth in core memory, streams over verified HTTPS, and reuses `NetworkUse` for visibility-protected credential-use history.

**Tech Stack:** .NET 10 / C#, Wolverine 6.64 + Marten, ASP.NET Core, Docker/Podman and cloud-hypervisor microVMs, Vue 3 + TypeScript + TanStack Query, xUnit v3 + Bobcat + Alba, Vitest + Playwright.

**Spec:** `docs/superpowers/specs/2026-11-23-credential-brokered-git-design.md` - read it with this plan. The spec is the authority for behavior; this plan supplies files, interfaces, tests, and order.

## Global Constraints

- Start from `origin/dev` `dea60d3`; never stack this work on another feature branch. Every commit, push, and merge needs Jeff's explicit confirmation at that step. PRs target `dev`; never push `dev` or `main`.
- GitHub only in this slice, through a shipped plugin. Core code contains no GitHub-specific provider setup and no new dynamic plugin loader.
- Ordinary `git clone`, `fetch`, `pull`, and `push` are required. GitHub token permissions are the whole repository scope: no Meshstead repository ACL and no new per-push card. Existing force-push approval is unchanged.
- No real or placeholder token in `RunRequest`, guest environment/argv/files/output, logs, spans, Wolverine messages, or audit records. No CA, host mount, SSH, Git LFS, arbitrary provider API, generic C6 run mode, or Microsandbox work.
- `SandboxProtocol.Current = 6`; core and sandbox deploy together. At most eight non-secret Git transport descriptors per run. No container seal golden changes and no runtime-image change.
- Connection management has exactly three endpoints, one per file. `NotBodyTests.EndpointCount` moves 61 → 64. All loader-supplied values have `[NotBody]`. Connection and secret documents remain owned by `ConnectionStore` alone.
- Use response-first tuples for Wolverine.HTTP: `(GitConnectionView, IMartenOp[, OutgoingMessages])`; `[EmptyResponse]` for delete. Refusals come only from `Validate`/`Load`, never a main-method `ProblemDetails` or a new `IResult` path.
- New rule-stating tests follow `docs/testing.md`. Every new row has RED evidence against a deliberate production mutation and a verified restore; full mutation proofs cover security, privacy, persistence, and concurrency. Retain raw RED/restoration output with the task evidence.
- Tests wait on conditions, never machine speed. Use deterministic gates for concurrent windows and streaming. Real sandbox fixtures always set a unique `Sandbox:Prefix` and pin the backend. Run Vitest from `web/`, not the repository root.
- Keep the production test surface unchanged for tests: use existing transport/dial/delay fixtures and test-only helpers, not new `InternalsVisibleTo` or production behavior whose only purpose is test access.
- No new package dependencies. The GitHub plugin references only `Meshstead.Abstractions`. Update the architecture model and layout pins deliberately.
- No hidden Unicode or secrets in source/docs. Golden diffs are never regenerated silently. No host changes, reboot, background test waits, or unapproved deployment actions.
- **Before any implementation:** Claude Code must critically review the entire spec and this entire plan. Resolve its findings before starting Task 1. Every task still receives an independent implementation review before merge.

## Review Focus

1. **Two commands sharing one workspace:** same connection works; different/missing leases produce `GitAmbiguous`, never a newest-window credential. Pinned by `GitWindowTests` in Task 5 and a live two-window broker row in Task 7.
2. **Hostile HTTP framing:** ambiguous Content-Length/Transfer-Encoding, pipelining, `Expect: 100-continue`, and truncated responses are refused or aborted, never accepted as complete. Pinned in Tasks 6 and 7, with the real relay/curl truncation proof in Task 9.
3. **Revocation races:** remove/replace while resolving, dialling, or streaming cuts the old connection and blocks a late lease. Pinned in Task 5 and exercised through the real listener in Task 7.
4. **Sensitive Git-use metadata:** repository/account details inherit the command's exact visibility, old rows still load, and overflow is explicit. Pinned in Task 8.
5. **Real Git/GitHub variability:** protocol v2, chunked and gzip requests, large packs, redirects, and actual GitHub response behavior work, not just the hand-built parser's examples. Pinned by real Git on both backends in Task 9 and live acceptance in Task 10.

### Required mutation ownership

Every row below retains its raw failing output, the exact production mutation, checksum-verified restoration, and a restored GREEN run under the SDD task evidence. A compile failure on first test creation is not mutation evidence.

| Spec mutation | Owning proof |
|---|---|
| 1. Sign a disallowed path/host | Task 7 `GitHttpBrokerTests`: disallowed-target rows see no Authorization; Task 6 owns the underlying target-classification mutation. |
| 2. Forward workspace Authorization/Cookie/Host | Task 7 `GitHttpBrokerTests`: exact upstream headers, with no credential on the refused request. |
| 3. Accept ambiguous framing or a pipelined second request | Task 6 `GitRequestContentTests`/reader rows for framing; Task 7 listener/broker row for the unsigned queued second request. |
| 4. Treat truncation as complete | Task 7 `GitResponseWriterTests`: no full length/final chunk after truncation; Task 9 real-Git relay row must turn curl/Git red. |
| 5. Omit tombstone or fail to cut a live stream | Task 5 `GitWindowTests`: late-lease/revocation rows; Task 7 real listener mid-dial/mid-stream cut rows. |
| 6. Expose token in a request, printed form, log, or record | Tasks 2/5 input and lease printed-form rows; Task 7 raw/`login:token`/Basic-value sink scans; Task 9 real request/guest/log scans. |
| 7. Drop audit visibility or overflow | Task 8 `GitNetworkActivitySpecs`, `NetworkUseRowTests`, and `GitUseTests`: exact scope/tags and 32nd/33rd-entry behavior. |
| 8. Let protocol 5 count as broker-capable | Task 4 `SandboxClientTests`: no run request reaches a protocol-5 sandbox with descriptors; no-descriptor control adds no status call. |
| 9. Select newest window's lease | Task 5 `GitWindowTests`: pending, different-id, mixed-missing and same-id deterministic gates. |
| 10. Change anonymous/no-connection or CONNECT behavior | Task 9 `GitSandboxContract` real public/no-connection and unrelated-HTTP controls plus existing Core Egress CONNECT regressions. |

---

### Task 1: Git provider descriptor and shipped GitHub plugin

**Files:**
- Modify: `src/Meshstead.Abstractions/Connections/ConnectionContracts.cs`
- Create: `src/Meshstead.Plugins.GitHub/Meshstead.Plugins.GitHub.csproj`
- Create: `src/Meshstead.Plugins.GitHub/GitHubPlugin.cs`
- Create: `src/Meshstead.Plugins.GitHub/GitHubKind.cs`
- Modify: `Meshstead.slnx`
- Modify: `src/Meshstead.Web/Meshstead.Web.csproj`
- Modify: `src/Meshstead.Web/Program.cs:131-133`
- Modify: `src/Meshstead.Tools/ToolsServices.cs:86-99`
- Create: `src/Meshstead.Tools/Git/GitProviderCatalog.cs`
- Test: `tests/Meshstead.Web.Tests/Connections/GitHubKindTests.cs`
- Test: `tests/Meshstead.Core.Tests/Git/GitProviderCatalogTests.cs`
- Modify: `tests/Meshstead.Web.Tests/Architecture/{ArchitectureModel.cs,PluginBoundaryTests.cs}`
- Modify: `tests/Meshstead.Web.Tests/LayoutTests.cs:36-47`

**Interfaces:**
- Produces:
  ```csharp
  public interface IGitConnectionKind : IConnectionKind
  {
      string GitHost { get; }
      string HttpsRemotePrefix { get; }
      GitConnectionAuth GitAuthentication { get; }
  }

  public enum GitConnectionAuth { BasicAccountPassword }

  public sealed class GitProviderCatalog(IEnumerable<IConnectionKind> kinds)
  {
      public IReadOnlyList<IGitConnectionKind> All { get; }
      public IGitConnectionKind? ForKind(string id);
      public IGitConnectionKind? ForHost(string host);
  }
  ```
- `GitHubKind`: `Id = "github"`, `GitHost = "github.com"`, `HttpsRemotePrefix = "https://github.com/"`, `GitAuthentication = BasicAccountPassword`, catalog hosts `api.github.com` and `github.com`, `Auth = Bearer`.
- `CheckAsync` requests exactly `GET https://api.github.com/user` (path `/user`) with `User-Agent: Meshstead` and `Accept: application/vnd.github+json`. It returns the unchanged login only for the spec's 1–39 ASCII letter/digit/hyphen shape, otherwise a fixed problem; it never flattens a malformed login into a different Basic username, nor returns a provider body or exception message.

- [ ] **Step 1: Write the failing provider and boundary tests**

`GitHubKindTests` covers a valid login, 401/403, another status, malformed/missing login, transport failure, and hidden/format characters, underscores, or over-length in a login. Assert the exact descriptor, absolute `/user` URI, `User-Agent`, and `Accept`. `GitProviderCatalogTests` proves lookup by id/host, canonical-prefix validation, duplicate refusal, and no provider-name requirement in the catalog.

Example assertion:

```csharp
kind.GitHost.ShouldBe("github.com");
kind.HttpsRemotePrefix.ShouldBe("https://github.com/");
kind.GitAuthentication.ShouldBe(GitConnectionAuth.BasicAccountPassword);
check.Account.ShouldBe("jeffcj");
requested.Single().ShouldBe("/user");
```

Update the architecture expectations deliberately: Web references the new plugin; the architecture model loads it; the plugin boundary proves only the composition root names it; the registered kinds are `home_assistant` and `github`.

- [ ] **Step 2: Run the tests RED**

Run: `dotnet test --project tests/Meshstead.Web.Tests --filter-class "*GitHubKindTests"` and `dotnet test --project tests/Meshstead.Core.Tests --filter-class "*GitProviderCatalogTests"`.
Expected: FAIL because the descriptor/plugin/catalog do not exist.

- [ ] **Step 3: Implement the descriptor, plugin, registration, and catalog**

Model the csproj strictly on Home Assistant's. Register `new GitHubPlugin()` beside the existing plugin in `Program.cs`. Register `GitProviderCatalog` as a singleton in `ToolsServices`. Validate each Git kind once in the catalog: canonical host, exact `https://{host}/` prefix, unique kind and host.

- [ ] **Step 4: Run provider, architecture, and layout checks GREEN**

Run the Step 2 commands plus `dotnet test --project tests/Meshstead.Web.Tests --filter-class "*PluginBoundaryTests" --filter-class "*LayoutTests"`.
Expected: PASS, including only-Abstractions plugin references and no core GitHub setup literal.

- [ ] **Step 5: Commit after confirmation**

```bash
git add src/Meshstead.Abstractions src/Meshstead.Plugins.GitHub src/Meshstead.Tools src/Meshstead.Web Meshstead.slnx tests
git commit -m "feat(connections): add the GitHub Git provider plugin"
```

---

### Task 2: Connection store side effects and three authenticated endpoints

**Files:**
- Modify: `src/Meshstead.Tools/Connections/{Connection.cs,ConnectionStore.cs}`
- Create: `src/Meshstead.Web/Connections/GitConnectionViews.cs`
- Create: `src/Meshstead.Web/Connections/ListGitConnections.cs`
- Create: `src/Meshstead.Web/Connections/PutGitConnection.cs`
- Create: `src/Meshstead.Web/Connections/DeleteGitConnection.cs`
- Modify: `src/Meshstead.Web/Program.cs` (connection unique-race 409 mapping)
- Test: `tests/Meshstead.Web.Tests/Connections/GitConnectionSpecs.cs`
- Modify: `tests/Meshstead.Web.Tests/Architecture/{NotBodyTests.cs,CallerMiddlewareTests.cs}`

**Interfaces:**
- Produces:
  ```csharp
  public sealed record GitConnectionInput(string Secret)
  {
      public override string ToString() => nameof(GitConnectionInput);
  }
  public sealed record GitConnectionView(
      Guid? Id, string Kind, string DisplayName, string SecretLabel, string SecretHelp,
      string? HelpUrl, string? Account, DateTimeOffset? ConnectedAt);

  public sealed record GitConnectionPlan(
      IGitConnectionKind Kind, ConnectionCheck Check, Connection? Earlier);
  public sealed record ConnectionChange(Connection Connection, Guid? ReplacedId, IMartenOp Op);
  public ConnectionChange ConnectionStore.Replacement(
      OrgId org, PersonId owner, IConnectionKind kind, string account,
      IReadOnlyList<Origin> origins, string secret, Connection? earlier);
  public Task<Connection?> ConnectionStore.FindAsync(
      OrgId org, PersonId owner, Guid connectionId, CancellationToken ct);
  ```
- `GET /api/me/git/connections`, `PUT /api/me/git/connections/{kind}`, `DELETE /api/me/git/connections/{id}`.
- `Replacement` is the pure builder used by existing `SaveAsync` and the new PUT. Its op deletes the earlier connection/blob when present and inserts the new pair, preserving the unique index and old `SaveAsync` behavior.
- PUT's loader validates the candidate through `ConnectionAccess.SignedClient` and `kind.CheckAsync`, loads the earlier row through `ConnectionStore.FindAsync`, and supplies one `[NotBody] GitConnectionPlan`. A missing install secrets key is the fixed 503 `GitConnectionProblems.NoKey` before any provider request or PAT transmission. The candidate URI is absolute `https://api.github.com/user` (its path is exactly `/user`), because catalog kinds have no `BaseAddress`. Main returns `(GitConnectionView, IMartenOp)`.
- LIST and DELETE read only through `ConnectionStore`; DELETE's loader uses the id overload above. DELETE returns `IMartenOp` with `[EmptyResponse]`; cross-owner/missing ids are the same fixed 404. No endpoint injects a session to read `Connection` or `SecretBlob`.
- `ConnectionRaceException.Race` holds the existing fixed race sentence and is the 409 title; the middleware branch filters the actual Marten unique violation on `ConnectionStore.UniqueIndex`, because a returned op does not pass through `SaveAsync`'s catch.

- [ ] **Step 1: Write failing real-store/endpoint specs**

Cover unauthenticated 401, list with no connection, connected list after a successful PUT (exact id/account/timestamp), valid connect, invalid PAT, replace, delete/reconnect, another person's 404, missing-id 404, missing secrets key returning the fixed 503 before any provider request/write, and a same-kind save race returning 409. Assert one connection/blob after every path and no raw token in response JSON, `GitConnectionInput.ToString()`, Marten records, tracked envelopes, logs, or spans. Update `NotBodyTests` to 64 and add the three routes to `CallerMiddlewareTests.Converted` intentionally.

- [ ] **Step 2: Run the specs RED**

Run: `dotnet test --project tests/Meshstead.Web.Tests --filter-class "*GitConnectionSpecs" --filter-class "*NotBodyTests" --filter-class "*CallerMiddlewareTests"`.
Expected: routes 404 and the replacement builder absent.

- [ ] **Step 3: Refactor the store builder and implement the endpoints/race mapping**

Keep `SaveAsync` semantics unchanged by making it use `Replacement`. Do not add a second document reader/writer. Return response first, op second. Add a connection-index branch to the existing unique-race middleware, with the fixed `ConnectionRaceException` 409 text and no token logging.

- [ ] **Step 4: Run the endpoint, existing connection, and architecture suites GREEN**

Run: `dotnet test --project tests/Meshstead.Web.Tests --filter-class "*Connection*" --filter-class "*NotBodyTests" --filter-class "*CallerMiddlewareTests" --filter-class "*LayoutTests"`.
Expected: PASS, including every pre-existing `ConnectionSpecs` row and one-endpoint-per-file.

- [ ] **Step 5: Commit after confirmation**

```bash
git add src/Meshstead.Tools/Connections src/Meshstead.Web/Connections src/Meshstead.Web/Program.cs tests/Meshstead.Web.Tests
git commit -m "feat(connections): manage a person's Git connections"
```

---

### Task 3: Settings → Connections UI

**Files:**
- Create: `web/src/features/settings/connectionsApi.ts`
- Create: `web/src/features/settings/pages/ConnectionsPage.vue`
- Modify: `web/src/app/router.ts:23-26`
- Modify: `web/src/app/settingsNav.ts`
- Modify: `web/src/shared/query/keys.ts`
- Test: `web/tests/ConnectionsPage.spec.ts`
- Modify: `web/tests/settingsNav.spec.ts`

**Interfaces:**
- Consumes Task 2's `GitConnectionView`.
- Produces `listGitConnections()`, `connectGit(kind, secret)`, `removeGitConnection(id)`, and `keys.connections.{root,mine}`.
- Connect/replace/remove invalidate the connections root. Secret input is `type=password`, `autocomplete=off`, never written to query state, and cleared after a successful save.

- [ ] **Step 1: Write failing component/navigation tests**

Cover loading/error/empty states, server-rendered help/link, the shared-workspace/token-scope and active-connection LFS warnings, connect, a blank token refused without an API call, a server-declined PAT showing the fixed error, a successful connect clearing the field, replacement, removal, and phone-usable controls. Assert no token appears in the DOM after success or in query data. Add `/settings/connections` to the personal-nav expectations.

- [ ] **Step 2: Run the tests RED**

Run: `cd web && pnpm test -- ConnectionsPage.spec.ts settingsNav.spec.ts`.
Expected: FAIL because the route/page/API does not exist.

- [ ] **Step 3: Implement the route, nav entry, API, and page**

Use the existing `AdminPage`, card, field, button, skeleton, and TanStack Query patterns. Keep a failed refetch's stale cards visible with an error line. Do not add token suffixes, reveal buttons, GitHub-specific route names, or a second settings store.

- [ ] **Step 4: Run focused tests and typecheck GREEN**

Run: `cd web && pnpm test -- ConnectionsPage.spec.ts settingsNav.spec.ts && pnpm build`.
Expected: PASS and clean TypeScript production build.

- [ ] **Step 5: Commit after confirmation**

```bash
git add web/src web/tests/ConnectionsPage.spec.ts web/tests/settingsNav.spec.ts
git commit -m "feat(settings): connect Git providers in the web UI"
```

---

### Task 4: Protocol-6 non-secret Git transport environment

**Files:**
- Modify: `src/Meshstead.SandboxProtocol/SandboxContracts.cs:39-44,101-113`
- Create: `src/Meshstead.SandboxProtocol/GitHostName.cs` (one shared DNS-only Git-host grammar for catalog and sandbox)
- Create: `src/Meshstead.Sandbox/Git/GitEnvironment.cs`
- Modify: `src/Meshstead.Tools/Git/GitProviderCatalog.cs` (uses the same shared host grammar)
- Modify: `src/Meshstead.Sandbox/{RunSpec.cs,SandboxApi.cs}`
- Modify: `src/Meshstead.Sandbox.Abstractions/Machines.cs:276-283`
- Modify: `src/Meshstead.Sandbox/SandboxRunner.cs:255-268`
- Modify: `src/Meshstead.Sandbox.Containers/PodmanBackend.cs:93-125`
- Modify: `src/Meshstead.Sandbox.MicroVm/MicroVmBackend.cs:542-549`
- Modify: `src/Meshstead.Tools/Sandbox/SandboxClient.cs` (protocol preflight only for Git-transport runs)
- Test: `tests/Meshstead.Sandbox.Tests/Git/GitEnvironmentTests.cs`
- Modify: `tests/Meshstead.Sandbox.Tests/Api/SandboxApiTests.cs`
- Test: `tests/Meshstead.Sandbox.Containers.Tests/Seal/ExecEnvironmentTests.cs`
- Modify: `tests/Meshstead.Sandbox.MicroVm.Tests/VmDecisionTests.cs:334-356`
- Modify: `tests/Meshstead.Core.Tests/SandboxClientTests.cs`
- Modify: `tests/Meshstead.Core.Tests/Git/GitProviderCatalogTests.cs` (shared host-grammar parity rows)

**Interfaces:**
- Produces:
  ```csharp
  public sealed record GitTransport(string Kind, string Host);
  public sealed record RunRequest(..., IReadOnlyList<GitTransport>? GitTransports = null);
  public sealed record RunSpec(..., IReadOnlyList<string>? ExtraEnvironment = null);

  Task<IPendingExec> IMachineBackend.PrepareExecAsync(
      string id, ExecUser user, IReadOnlyList<string> argv, ExecKind kind,
      CancellationToken budget, IReadOnlyList<string>? extraEnvironment);
  ```
- `GitEnvironment.For(IReadOnlyList<GitTransport>? transports)` validates at most eight unique canonical kind/host pairs and emits the spec's exact `GIT_CONFIG_*` entries plus `GIT_TERMINAL_PROMPT=0`. `GitHostName` in SandboxProtocol is the only DNS-only Git-host grammar, used by both this validation and `GitProviderCatalog`; null Kind/Host members receive the same fixed BadKind/BadHost 400 as other invalid shapes. Non-Git `Origin` behavior is unchanged.
- Container exec supplies `Env = extraEnvironment` only when non-null; microVM appends it to `MachineProfile.Variables`. Root/service exec behavior is unchanged. Scratch runs with a descriptor receive a fixed 400.
- Protocol 6 is reported in `/status`; old JSON with no `GitTransports` reads as null and emits no new environment. `SandboxClient.RunAsync` first reads `/status` only when the request has at least one Git transport: a sandbox below 6 gets the fixed `GitUnsupported` unavailable error and no run request is sent; 6 or later runs; a run with no descriptors makes no added status call. This prevents a mixed deployment from silently downgrading a private clone to anonymous Git. The cost is one status call per descriptor-bearing command (even a non-Git command), with no cache in this slice. A status transport failure/timeout uses the existing `SandboxUnavailableException` path and sends no run; it does not continue anonymously.

- [ ] **Step 1: Write failing wire/API/backend tests**

Pin the exact one- and two-provider environment, invalid host/kind, duplicate and ninth descriptor, absent-field JSON, scratch refusal, container `Env`, and microVM base-plus-extra environment. `SandboxClientTests` proves protocol 5 with a descriptor refuses before any run request, protocol 6 runs, no descriptor adds no status call, and a status transport failure/timeout sends no run and uses the existing unavailable error. `ExecEnvironmentTests` owns the real Git probe inside the runtime image (not merely the host's Git): it retains `https://github.com/...` as the saved remote while emitting the absolute-form HTTP request.

- [ ] **Step 2: Run the focused tests RED**

Run: `dotnet test --project tests/Meshstead.Sandbox.Tests --filter-class "*GitEnvironmentTests" --filter-class "*SandboxApiTests"`, `dotnet test --project tests/Meshstead.Sandbox.Containers.Tests --filter-class "*ExecEnvironmentTests"`, and `dotnet test --project tests/Meshstead.Sandbox.MicroVm.Tests --filter-class "*VmDecisionTests"`.
Expected: FAIL on missing contract/environment.

- [ ] **Step 3: Implement the contracts and both exec paths**

Keep the new `RunRequest`/`RunSpec` fields additive so old JSON and goldens remain byte-identical. Make `PrepareExecAsync`'s new parameter required on the interface and both implementations, and pass null at every existing caller, so static type cannot change a default. Validate in `SandboxApi` before the runner; do not accept arbitrary environment names or values from the request. Add the narrow protocol preflight in `SandboxClient.RunAsync`, with no caching or new background state.

- [ ] **Step 4: Run focused tests and golden comparison GREEN**

Run the Step 2 commands plus `dotnet test --project tests/Meshstead.Sandbox.Containers.Tests --filter-class "*ClientCallGoldenTests"` and `dotnet test --project tests/Meshstead.Core.Tests --filter-class "*SandboxClientTests"`.
Expected: PASS and no changed file under `tests/Meshstead.Sandbox.Containers.Tests/Seal/Golden`.

- [ ] **Step 5: Commit after confirmation**

```bash
git add src/Meshstead.SandboxProtocol src/Meshstead.Sandbox src/Meshstead.Sandbox.Abstractions src/Meshstead.Sandbox.Containers src/Meshstead.Sandbox.MicroVm src/Meshstead.Tools/Sandbox/SandboxClient.cs tests
git commit -m "feat(sandbox): describe Git transports in protocol 6"
```

---

### Task 5: Speaker leases, window intersection, and durable revocation

**Files:**
- Create: `src/Meshstead.Tools/Git/{GitTransportOption.cs,GitConnectionLease.cs,IGitBrokerAccess.cs,GitBrokerAccess.cs}`
- Modify: `src/Meshstead.Tools/Egress/{EgressWindows.cs,EgressDecision.cs,EgressListener.cs}`
- Modify: `src/Meshstead.SandboxProtocol/EgressWire.cs`
- Modify: `src/Meshstead.Messages/EgressMessages.cs`
- Modify: `src/Meshstead.Tools/Egress/CutRelaysHandler.cs`
- Modify: `src/Meshstead.Web/Program.cs` (route `GitConnectionRevoked` to the egress queue)
- Modify: `src/Meshstead.Web/Connections/{PutGitConnection.cs,DeleteGitConnection.cs}`
- Modify: `src/Meshstead.Tools/ToolsServices.cs`
- Test: `tests/Meshstead.Core.Tests/Git/GitWindowTests.cs`
- Test: `tests/Meshstead.Web.Tests/Connections/GitBrokerAccessSpecs.cs`
- Test: `tests/Meshstead.Web.Tests/Connections/GitConnectionRevocationSpecs.cs`
- Modify: `tests/Meshstead.Core.Tests/Egress/{EgressHarness.cs,EgressWireTests.cs,EgressGateTests.cs}`

**Interfaces:**
- Produces:
  ```csharp
  public sealed record GitTransportOption(
      GitTransport Transport, IGitConnectionKind Provider, Guid? ConnectionId, GitConnectionLease? Lease);

  public interface IGitBrokerAccess
  {
      Task<IReadOnlyList<GitTransportOption>> ResolveAsync(TurnContext ctx, CancellationToken ct);
  }

  public Task<EgressWindow> EgressWindows.OpenAsync(
      string key, OrgId org, RoomId room,
      Func<CancellationToken, Task<IReadOnlyList<GitTransportOption>>> resolveGit,
      CancellationToken ct);
  ```
- Existing `OpenAsync(key, org, room, ct)` delegates with an already-resolved empty resolver. The resolving overload marks the window pending before the first await and resolves it under `_gate` afterward. The window exposes `IReadOnlyList<GitTransport> GitTransports`; an admitted `EgressConnection` exposes the selected `GitTransportOption` internally to the broker.
- Resolver authority is exactly `Initiators.BySpeaker(ctx.InitiatedBy, ctx.Speaker)`, or one Job initiator in `Room.PrivateRoomId(ctx.Speaker, ctx.Agent)` with audience exactly `{ctx.Speaker}`. The latter relies on `TurnContextBuilder`'s job `ActsFor` binding; multiple initiators, agent roots, shared-room job shapes, and another person's job return no lease. No job lookup or model-supplied identity is added.
- A store/read failure returns an unavailable descriptor for every registered Git provider, never an empty list that could look like "no connection".
- `GitConnectionLease.Sign(HttpRequestMessage request)` has one caller: internal `EgressConnection.Sign(request)`. That method runs under the same `_gate` as `CutConnection`, requires the connection to be open, uncut, and admitted for a non-tombstoned connection id shared by every open window, and takes the secret from any still-open window's live lease with that id (replacement always creates a new id). It does not compare lease object identity: if window A closes while same-id window B stays open, B's lease signs. Only then is Basic attached, atomically with respect to revocation. False means the fixed `GitUnavailable` refusal, no Authorization header, and no upstream send (never unsigned forwarding). Window close and revocation clear/dispose leases under that same gate, so disposal cannot race a sign. The lease is a sealed class whose secret is private; its `ToString()` and every containing record's printed form are pinned token-free. Dispose drops references.
- `EgressRefusal` gains `GitUnavailable`, `GitAmbiguous`, and `GitRefused` (a post-`OK` request is not one of the four smart-Git rows); `EgressEnd` gains `ConnectionRevoked`. Their `Says`/note text is fixed and non-sensitive. `CutAnswer` maps `ConnectionRevoked` to `GitUnavailable`, never `NoCommand`. Before `Open`, the broker's cancellation/error path calls `connection.Refuse` so a dialling cut is recorded just as today's dial path is; after `Open`, normal cut/end accounting applies. `EgressGateTests` pins `GitRefused` text, revoked mapping, and the pre-Open cancellation row.
- `EgressWindows.CutConnection(Guid id)` tombstones, captures affected connections before clearing their leases, cuts active and dialling broker connections, and rejects late leases. Cleared connection/window options drop their lease references immediately. Every open window must have the same provider and connection id; otherwise `GitAmbiguous`. No newest-window selection.
- Admission is explicit: all windows resolved with no descriptor for the provider fall through to today's `HttpNotOpen`; a window whose org policy has arrived but whose Git lease is still resolving is `GitAmbiguous` (a window still reading its org policy keeps today's `Off`); all-unavailable/revoked descriptors are `GitUnavailable`; mixed missing/unavailable/valid or different-id windows are `GitAmbiguous`; only the same readable connection id on every open window is admitted. Existing attempt-rate/open-count limits still apply after a successful Git intersection, including `TooMany`. A late-arriving revoked lease is disposed and becomes unavailable under the lock.
- `GitConnectionRevoked(Guid ConnectionId)` is ids-only, on `WorkspaceNetworkTurnedOff.Queue`. PUT adds the old id on replacement; DELETE adds the removed id. Messages ride the same Marten outbox commit as the op.

- [ ] **Step 1: Write failing resolver/window/revocation tests**

Resolver specs use the real store: person, shared-room speaker, own job, multiple initiators, agent root, a job-shaped shared-room/other-audience context, another person's job, other person's connection, unreadable secret, and store failure. Window rows prove same-id concurrency (including window A closing while B stays open and B's request then signs), different-id ambiguity, a still-pending window, mixed no-descriptor/valid ambiguity, all-anonymous fall-through to `HttpNotOpen`, all-unavailable/revoked behavior, and late arrival after a cut. Endpoint specs prove replacement/delete emits exactly one ids-only revocation in the same outbox commit, and that a failed replacement commit emits none. Wire/gate rows pin the three new refusal texts, `ConnectionRevoked` → `GitUnavailable`, and a pre-Open cancelled broker dial/read being recorded rather than disappearing.

- [ ] **Step 2: Run the tests RED**

Run: `dotnet test --project tests/Meshstead.Core.Tests --filter-class "*GitWindowTests" --filter-class "*EgressWireTests" --filter-class "*EgressGateTests"` and `dotnet test --project tests/Meshstead.Web.Tests --filter-class "*GitBrokerAccessSpecs" --filter-class "*GitConnectionRevocationSpecs"`.
Expected: FAIL on missing lease/intersection/revocation behavior.

- [ ] **Step 3: Implement resolution, window registration/intersection, and revocation**

Register the window before resolving. On arrival, re-check tombstones under the window lock and dispose any newly revoked lease without retaining it. Preserve descriptors for the fixed unavailable refusal. Do not wire `CommandRun` yet; this task adds no user-facing rewrite before the broker exists.

- [ ] **Step 4: Run focused and existing egress tests GREEN**

Run the Step 2 commands plus `dotnet test --project tests/Meshstead.Core.Tests --filter-class "*Egress*" --filter-class "*AttemptCapTests"` and `dotnet test --project tests/Meshstead.Web.Tests --filter-class "*WorkspaceNetworkTests" --filter-class "*Connection*"`.
Expected: PASS, including old `OpenAsync` callers and switch cuts. In scratch copies, prove the exact `GitWindowTests` pending/same-id/different-id rows go RED when pending is treated as anonymous or newest-window selection replaces intersection; the late-arrival/revoked rows go RED without the tombstone or late-lease disposal; and the real endpoint revocation spec goes RED when the op commits but its message is removed. Retain each raw RED/restoration log and verify restored checksums.

- [ ] **Step 5: Commit after confirmation**

```bash
git add src/Meshstead.Tools src/Meshstead.SandboxProtocol src/Meshstead.Messages src/Meshstead.Web tests
git commit -m "feat(egress): lease and revoke Git credentials per command"
```

---

### Task 6: Bounded smart-HTTP request parsing and classification

**Files:**
- Create: `src/Meshstead.Tools/Git/{GitOperation.cs,GitRequestHead.cs,GitRequestHeadReader.cs,GitSmartRequest.cs,GitRequestContent.cs}`
- Test: `tests/Meshstead.Core.Tests/Git/{GitRequestHeadReaderTests.cs,GitSmartRequestTests.cs,GitRequestContentTests.cs}`

**Interfaces:**
- Produces:
  ```csharp
  public enum GitOperation { Fetch, Push }

  public sealed record GitRequestTarget(
      IGitConnectionKind Provider, GitOperation Operation, bool Discovery,
      string Repository, Uri UpstreamUri, bool ExpectContinue);

  public static Task<GitRequestHead?> GitRequestHeadReader.ReadAsync(
      Stream source, TimeSpan idle, TimeProvider time, CancellationToken ct);

  public static bool GitSmartRequest.TryCreate(
      GitRequestHead head, Stream bodySource, IGitConnectionKind provider,
      out GitRequestTarget? target, out HttpRequestMessage? request, out string? refusal);

  public sealed class GitRequestContent : HttpContent
  // Content-Length uses a bounded stream; chunked input is decoded and re-chunked upstream.
  ```
- Header limit is 16 KiB and header read uses the supplied idle/time source. `GitRequestHead.After` preserves any bytes the reader took past the head's blank line; `GitRequestContent` consumes that prefix before `bodySource`, so a coalesced head/body read cannot lose the first body bytes. Accepted requests are exactly the spec's four rows. `UpstreamUri` is the one canonical HTTPS URI used by validation and forwarding.
- `GitRequestContent` reads only the declared body, supports content-length and final sole chunked framing, and never interprets trailing bytes as another request. `TryCreate` attaches that content to a service POST; discovery has no content.

- [ ] **Step 1: Write failing parser/framing tests**

Use a table for all valid rows and every refusal in the spec, plus duplicate/conflicting lengths, unsupported transfer codings, caller Authorization/Cookie refusal, workspace Host replacement rather than rejection, encoded separators, dot segments, pipelining, and early EOF. Accept `Content-Encoding: gzip` and `identity` with unchanged bytes; refuse `deflate`, `br`, lists, and duplicates. Prove `Expect` is absent upstream and `ExpectContinue` is false even when the workspace head carried it. Include a coalesced head-plus-body write and prove the content wrapper returns every body byte in order before reading the source's remainder. Prove `Git-Protocol: version=2`, correct service content types, and that the returned repository is only `owner/repository`, normalized to lowercase without an optional `.git` suffix for audit aggregation while `UpstreamUri` retains the requested path.

- [ ] **Step 2: Run the parser tests RED**

Run: `dotnet test --project tests/Meshstead.Core.Tests --filter-class "*GitRequestHeadReaderTests" --filter-class "*GitSmartRequestTests" --filter-class "*GitRequestContentTests"`.
Expected: FAIL because parser/types do not exist.

- [ ] **Step 3: Implement the bounded reader, target classifier, and request body content**

Use `HttpVersion.Version11` and `HttpVersionPolicy.RequestVersionExact`. Implement exactly the spec's header allowlist, including gzip/identity `Content-Encoding`; forward `Accept-Encoding` unchanged and consume `Expect` locally. Never mutate and reuse a workspace Authorization, Cookie, Host, Proxy-Authorization, Upgrade, or Connection value. Disable automatic redirect following in the broker task, not by dropping a 3xx here.

- [ ] **Step 4: Run parser tests and their security mutations GREEN**

Run the Step 2 command. Then run the same tests with path-validation, header-allowlist, preserved-prefix, and bounded-body mutations in a scratch copy, retain the RED output, verify checksum-identical restoration, and rerun GREEN.

- [ ] **Step 5: Commit after confirmation**

```bash
git add src/Meshstead.Tools/Git tests/Meshstead.Core.Tests/Git
git commit -m "feat(git): parse bounded smart HTTP requests"
```

---

### Task 7: Streaming Git broker, listener activation, and CommandRun wiring

**Files:**
- Create: `src/Meshstead.Tools/Git/{IGitUpstreamTransport.cs,GuardedGitUpstreamTransport.cs,GitHttpBroker.cs,GitResponseWriter.cs}`
- Modify: `src/Meshstead.Tools/Egress/EgressListener.cs`
- Modify: `src/Meshstead.Tools/ToolsServices.cs`
- Modify: `src/Meshstead.Tools/Sandbox/CommandRun.cs:173-191`
- Modify: `src/Meshstead.Agent/Turns/PlatformPrompt.cs` (provider-neutral Settings → Connections guidance)
- Modify: `src/Meshstead.SandboxProtocol/SandboxContracts.cs` only if a compatibility fix is exposed by tests
- Test: `tests/Meshstead.Core.Tests/Git/{GitHttpBrokerTests.cs,GitResponseWriterTests.cs,GitUpstreamTransportTests.cs}`
- Modify: `tests/Meshstead.Core.Tests/PlatformPromptTests.cs`
- Modify: `tests/Meshstead.Core.Tests/Egress/{EgressHarness.cs,EgressGateTests.cs}`
- Modify: `tests/Meshstead.Web.Tests/Api/WorkspaceToolTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  public interface IGitUpstreamTransport { HttpMessageHandler Create(); }

  public sealed class GitHttpBroker(
      IGitUpstreamTransport transport, TimeProvider time)
  {
      public Task ServeAsync(
          Stream workspace, EgressConnection connection,
          TimeSpan idle, CancellationToken stopping);
  }
  ```
- `GuardedGitUpstreamTransport.Create()` uses `GuardedConnectionTransport.CreateHandler(connector, [])`, then forces `AutomaticDecompression = None`, no redirects, no proxy, no cookies, no pooling reuse, and HTTP/1.1 behavior from Task 6. `GitHttpBroker` creates each client with `Timeout = Timeout.InfiniteTimeSpan`; an internal production factory used by the broker lets `GitUpstreamTransportTests` pin that setting without a 100-second test.
- `EgressListener` branches to `GitHttpBroker` only after ordinary admission and a Git transport decision. CONNECT retains its current dial/answer/relay path. For the broker path only, admission is followed by the transport-level `OK` that releases the sandbox's already-read request head; no upstream dial has happened yet. The sandbox currently waits for that answer before forwarding the head, so validating before this `OK` would deadlock.
- The broker then reads and validates the head before `connection.Open()`, upstream dialing, or credential attachment. Malformed/disallowed requests get the fixed HTTP 400/403 after that transport `OK`; upstream failures get a fixed HTTP 502, not a false wire refusal. `connection.Open()` rechecks cuts/windows. The final revocation check and `lease.Sign` are one internal `EgressConnection.Sign` operation under the window gate, not a check-then-act on `connection.Cut`; no header may be attached after revocation. Every upstream/workspace operation links `stopping` and `connection.Cut`.
- `CommandRun` uses Task 5's resolver and puts `window.GitTransports` on `RunRequest`. No connection still produces `GitTransports = null`. `PlatformPrompt` tells agents that a private provider repository requires the person to connect that provider in Settings → Connections; it does not resurrect the deferred `ask_for_secret` flow.
- `GitResponseWriter` streams status/end-to-end headers/body, strips hop-by-hop headers, writes `Connection: close` on every final response (not on the local interim 100), preserves exact declared length, re-chunks a chunked response with a terminating zero only on clean upstream EOF, refuses an unframed response body as 502, and never uses close-delimited framing. It rewrites relative/absolute same-provider `Location` values to the workspace transport prefix and leaves off-provider locations unchanged. After the final response it shuts down send, drains at most 16 KiB for at most one second using the supplied time/cut tokens, and closes. Truncation aborts before complete framing.

- [ ] **Step 1: Write failing broker/listener/CommandRun tests**

Cover valid fetch and push, wrong host/path receiving no credential, Basic header shape, redirect not followed upstream, same-provider relative/absolute `Location` rewritten for a fresh brokered request, off-provider redirect left unsigned, upstream 401/403 passthrough, `100-continue` with no upstream `Expect`, content-length and chunked streaming, multi-megabyte bodies, unframed upstream-body refusal, pipelining, upstream truncation, idle cut, window close, revocation during resolution/dial/stream, and a cut held at the pre-sign seam (the upstream must see no Authorization header). A real listener/socket row proves the initial transport `OK` releases the request head without deadlock, while a disallowed head still receives no credential. Another row proves every final response says `Connection: close`, the send side closes after one response, and a queued/reused second request is not signed. A refused body smaller than 16 KiB proves the bounded drain preserves that response; no claim is made for an arbitrary larger body. Use gates to prove request and response bytes start before the whole body is consumed. Assert no token, `login:token`, or derived Basic base64 value in workspace bytes, request/record printed forms, `RunRequest`, logs, or spans.

`WorkspaceToolTests` additionally pins descriptor-on-connected-command and null-on-no-connection without requiring the real sandbox.

- [ ] **Step 2: Run the tests RED**

Run: `dotnet test --project tests/Meshstead.Core.Tests --filter-class "*GitHttpBrokerTests" --filter-class "*GitResponseWriterTests" --filter-class "*GitUpstreamTransportTests" --filter-class "*EgressGateTests" --filter-class "*PlatformPromptTests"` and `dotnet test --project tests/Meshstead.Web.Tests --filter-class "*WorkspaceToolTests"`.
Expected: FAIL on missing broker/activation.

- [ ] **Step 3: Implement upstream transport, streaming broker, listener branch, and CommandRun wiring**

Register the production transport/broker in `ToolsServices`; use the existing `EgressHarness` test-edge replacement everywhere else. On an admitted broker path, send the transport `OK` before reading the head, then validate and call `connection.Open()`. Atomically sign immediately before the single upstream send. For `Expect`, the exact order is validate → Open → sign → one local `100 Continue` → `SendAsync`, so HttpClient cannot wait for a body the workspace is still holding. Count bytes through `EgressConnection.Moved`; reset idle on each actual read/write. Close after exactly one response so trailing or pipelined bytes can never become a second signed request. Never retry a request automatically.

- [ ] **Step 4: Run focused/existing egress tests and high-risk mutations GREEN**

Run the Step 2 commands plus all Core Egress tests. Prove RED for signing a disallowed target, forwarding workspace auth, dropping gzip `Content-Encoding`, accepting a second request, omitting final `Connection: close`, writing a terminating chunk after truncation, and losing atomic revocation/signing; restore byte-for-byte and rerun GREEN. Task 5 owns the newest-lease/tombstone mutations. Task 9 additionally proves truncation through the real sandbox relay, not only the core socket.

- [ ] **Step 5: Commit after confirmation**

```bash
git add src/Meshstead.Tools src/Meshstead.Agent/Turns/PlatformPrompt.cs src/Meshstead.SandboxProtocol/SandboxContracts.cs tests/Meshstead.Core.Tests tests/Meshstead.Web.Tests/Api/WorkspaceToolTests.cs
git commit -m "feat(git): broker smart HTTP with core-held credentials"
```

---

### Task 8: Bounded Git-use audit and Network activity presentation

**Files:**
- Create: `src/Meshstead.Tools/Git/GitUse.cs`
- Modify: `src/Meshstead.Tools/Egress/{EgressWindows.cs,NetworkUse.cs,NetworkUseStore.cs}`
- Modify: `src/Meshstead.Tools/Git/GitHttpBroker.cs`
- Modify: `src/Meshstead.Web/Egress/NetworkActivityView.cs`
- Modify: `web/src/features/settings/{networkActivityApi.ts,pages/NetworkActivityPage.vue}`
- Test: `tests/Meshstead.Core.Tests/Git/GitUseTests.cs`
- Modify: `tests/Meshstead.Core.Tests/Egress/NetworkUseRowTests.cs`
- Modify: `tests/Meshstead.Web.Tests/Api/NetworkUseTests.cs`
- Test: `tests/Meshstead.Web.Tests/Egress/GitNetworkActivitySpecs.cs`
- Modify: `web/tests/NetworkActivityPage.spec.ts`

**Interfaces:**
- Produces:
  ```csharp
  public sealed record GitUse(
      string Kind, Guid ConnectionId, string Account, string Repository,
      GitOperation Operation, int Requests);

  public sealed record NetworkActivityGitUse(
      string Kind, string Account, string Repository, string Operation, int Requests);
  ```
- `EgressRecord` and `NetworkUse` gain default-empty `GitUses` plus `MoreGitUses = 0`. At most 32 unique connection/repository/operation entries per command; additional unique entries increment the overflow count.
- The broker records an attempt only after `connection.Open()` and successful atomic `EgressConnection.Sign`, immediately before upstream send. Every open window gets the entry, as with bytes. It never implies Git success.
- `NetworkUseStore` remains the only reader/writer. Existing scope/tag filtering, 30-day retention, deletion, and no-special-admin behavior are unchanged.

- [ ] **Step 1: Write failing persistence/API/UI tests**

Cover aggregation (including case and optional `.git` variants of one GitHub repository), the 32nd/33rd unique entry, historical JSON with no Git fields, scope/tag visibility, no admin arm, chat/room deletion, no repository in console logs/Network line, and exact API/UI lines. Include a real endpoint spec for two viewers with different visibility.

- [ ] **Step 2: Run the tests RED**

Run: `dotnet test --project tests/Meshstead.Core.Tests --filter-class "*GitUseTests" --filter-class "*NetworkUseRowTests"`, `dotnet test --project tests/Meshstead.Web.Tests --filter-class "*NetworkUseTests" --filter-class "*GitNetworkActivitySpecs"`, and `cd web && pnpm test -- NetworkActivityPage.spec.ts`.
Expected: FAIL on missing fields/lines.

- [ ] **Step 3: Implement bounded recording, projection, and UI lines**

Add default initializers so old documents load. Append `GitUses`/`MoreGitUses` as optional trailing `EgressRecord` constructor values without reordering its existing positional values or changing existing call sites. Update page copy to describe the additional Git metadata honestly, including the overflow line.

- [ ] **Step 4: Run focused tests and privacy mutations GREEN**

Run the Step 2 commands. Prove RED when dropping visibility labels, hiding overflow, logging repository/account details, or treating a broker attempt as push success; restore and rerun GREEN.

- [ ] **Step 5: Commit after confirmation**

```bash
git add src/Meshstead.Tools src/Meshstead.Web/Egress web/src/features/settings tests web/tests/NetworkActivityPage.spec.ts
git commit -m "feat(network): show credential-brokered Git use"
```

---

### Task 9: Real Git contract on both backends, real UI, and documentation

**Files:**
- Create: `tests/Shared/{TestCertificates.cs,TestGitServer.cs,GitBrokerRig.cs,GitSandboxContract.cs}`
- Create: `tests/Meshstead.Web.Tests/Seal/GitWorkspaceNetworkTests.cs`
- Create: `tests/Meshstead.Sandbox.MicroVm.Tests/VmGitTests.cs`
- Modify: `tests/Meshstead.Sandbox.MicroVm.Tests/Meshstead.Sandbox.MicroVm.Tests.csproj` (test-only Tools/GitHub references)
- Modify: `tests/Meshstead.Web.Tests/Seal/WorkspaceEndToEndTests.cs` (reuse shared certificate helper)
- Modify: `web/e2e/meshstead.spec.ts` (Settings connection flow and Network activity)
- Modify: `README.md`
- Modify: `docs/handoff/roadmap.md` only to record pre-deploy implementation status, not Live/done

**Interfaces:**
- `TestGitServer`: loopback Kestrel HTTPS with a `github.com` certificate, exact required Basic credential, real bare repositories served through a CGI bridge to `git http-backend` (including `HTTP_CONTENT_ENCODING` and `GIT_PROTOCOL`), and counters for auth, chunked, and gzip negotiation; the protocol-v2 count requires the CGI bridge to receive `GIT_PROTOCOL=version=2`, not merely the client header. It can rename/redirect a repository and truncate a declared-length or chunked response on demand. No real GitHub token.
- `GitBrokerRig`: real `EgressListener`/windows/broker with a unique test prefix, strict resolver, loopback dial, and test-only upstream certificate trust. Its transport calls the production `GuardedGitUpstreamTransport.Create()` and overrides only `ConnectCallback` and certificate validation on that handler, so no-redirect/no-decompression/no-pooling/HTTP-1.1 settings stay in the end-to-end path. Production address/certificate rules are unchanged.
- `GitSandboxContract`: clone a credential-required fixture, commit a multi-megabyte file, push, clone a second copy, create enough local commits (50+) to force an over-1-KiB gzip `have` negotiation, fetch/pull, follow a same-provider renamed-repository redirect, and assert the new commit and no raw or derived token in request/guest/logs. Include public/no-connection, unrelated-plain-HTTP, and real-Git truncation-failure controls. Raw-socket `100-continue` remains in Task 7 unless real Git demonstrably emits it.

- [ ] **Step 1: Add the shared real-Git contract and prove it RED by disabling the production credential attachment**

Write the contract first. Run it on containers with `GitConnectionLease.Sign` deliberately replaced by a no-op: the credential-required clone must fail and the test must be RED. Restore the production file byte-for-byte and verify its checksum. This is the acceptance test's required failing proof, not a fixture-only green.

- [ ] **Step 2: Run the real contract GREEN on containers**

Run: `dotnet test --project tests/Meshstead.Web.Tests --filter-class "*GitWorkspaceNetworkTests"`.
Expected: private clone/commit/push/fetch/pull and same-provider redirect succeed; the server sees only the expected Basic credential; saved remotes remain HTTPS; raw token, `login:token`, and derived Basic value are absent from `RunRequest`, guest argv/environment/files/output and core logs; protocol v2, chunked, gzip-negotiation, and large-pack counters are exercised. A separately truncated upstream response makes real Git/curl fail through the real relay.

- [ ] **Step 3: Run the same contract on real KVM microVMs**

Run: `/home/jeff/source/porchlight/.superpowers/remote-test-vm.sh "$PWD" tests/Meshstead.Sandbox.MicroVm.Tests --filter-class "*VmGitTests"`.
Expected: same behavior with the documented environment-conditional skips only. Missing `git`/`git http-backend` on the APPSVR2 remote-test account is a failed fixture, never a KVM/environment skip. No host disk-image parsing and no installation-default prefix.

- [ ] **Step 4: Run the real Playwright flow and update docs**

Add a real-browser Settings connection/removal and Network activity scenario using Playwright `page.route` fixtures for `/api/me/git/connections*` and `/api/network-activity`; no production-only e2e hook is added, and Alba owns real PAT validation. Run the repository's real Playwright command. Update README with PAT setup, token-scope/shared-workspace responsibility, supported/excluded operations (LFS refusal while connected and `sudo git` losing the fixed environment), audit meaning, protocol-6 lockstep deployment, and no-CA/no-mount behavior. Record only implementation/pre-deploy status in the roadmap.

- [ ] **Step 5: Run the complete exact-revision gate and independent review**

Run sequentially:
- `/home/jeff/source/porchlight/.superpowers/remote-test.sh "$PWD" tests/Meshstead.Core.Tests`
- `/home/jeff/source/porchlight/.superpowers/remote-test.sh "$PWD" tests/Meshstead.Sandbox.Tests`
- `/home/jeff/source/porchlight/.superpowers/remote-test.sh "$PWD" tests/Meshstead.Sandbox.Containers.Tests`
- `/home/jeff/source/porchlight/.superpowers/remote-test-vm.sh "$PWD" tests/Meshstead.Sandbox.MicroVm.Tests`
- `/home/jeff/source/porchlight/.superpowers/remote-test.sh "$PWD" tests/Meshstead.Web.Tests`
- `/home/jeff/source/porchlight/.superpowers/remote-web.sh "$PWD"`

Also run `git diff --check`, hidden-Unicode and added-line secret scans, and verify an empty golden diff. Obtain independent implementation review, fix every Critical/Important finding with its failing scenario, and rerun affected gates. Do not claim merge readiness in the implementer's own report.

- [ ] **Step 6: Commit and open the PR after confirmation**

```bash
git add tests web/e2e README.md docs/handoff/roadmap.md
git commit -m "test(git): prove brokered clone and push on both backends"
```

Follow the per-PR recipe: fresh fetch, confirm `origin/dev` ancestry and conflict-free `git merge-tree --write-tree`, scans, push with confirmation, `gh pr create --base dev` with evidence, then merge only with Jeff's confirmation.

---

### Task 10: Lockstep deploy, live GitHub acceptance, and final roadmap record

**Files:**
- Modify: `docs/handoff/roadmap.md` (actual deployed revision, verification, and item 5 done only after acceptance)
- No production files unless live acceptance exposes a defect; any such fix returns to Task 1-9 TDD/review rather than a live patch.

- [ ] **Step 1: Deploy the reviewed exact merge with the documented routine**

Read `docs/handoff/deployment-reference.md`. Build and deploy core+sandbox together with the established backup/rollback tags and database dump. No reboot, host change, runtime-image rebuild, or unapproved action.

- [ ] **Step 2: Run deployment smoke and protocol checks**

Verify `/` and `/healthz` 200, protected APIs 401, all three containers healthy with restarts 0, dead letters 0, unchanged data counts, and sandbox status reporting protocol 6 with no new warnings. Confirm rollback artifacts exist before changing traffic.

- [ ] **Step 3: Have Jeff enter a disposable PAT and run real GitHub acceptance**

Using a disposable private GitHub repository and a fine-grained PAT entered only in Settings:
1. Connect GitHub and verify the account is shown without a token.
2. Through a real agent turn, clone privately, commit, push, and fetch/pull into a second local clone.
3. Inspect Network activity for the account/repository/operation and no token.
4. Remove the connection and verify the private operation fails while public anonymous clone still works.
5. Revoke the disposable PAT at GitHub.

If any step differs from the fixture, stop and return to a RED test; do not mark the feature done.

- [ ] **Step 4: Record and commit the deployed result**

Update item 5 and Live with the exact deployed revision, gate results, live evidence, rollback artifacts, and anything not verified. Commit after confirmation. Report plainly what is live and what remains for Jeff's judgment; do not self-certify the implementation as approved.

## Plan Self-Review Result

- Every spec section has an owning task: provider/plugin (1), connection surface (2-3), protocol/environment (4), leases/revocation (5), smart HTTP (6-7), audit (8), real verification (9), rollout/live acceptance (10). Prompt guidance and Settings/README warnings are owned, not orphaned prose.
- No generic C6 placeholder/CA path, repository ACL, dynamic plugin SDK, Microsandbox, or new approval subsystem is introduced.
- Earlier-task interfaces are consumed by later tasks; `GitTransportOption`, `IGitConnectionKind`, `GitConnectionLease.Sign`, `GitRequestTarget`, `IGitUpstreamTransport`, and `GitUse` each have one definition. Head over-read, body-source ownership, response closing, and sign/dispose locking are explicit across task boundaries.
- Each Review Focus item and all ten required mutations have named owning tests, including real relay/real Git rows where a core-only test would be vacuous. Steps retain exact commands and expected results; the plan remains comparable in size to the spec rather than transcribing implementation bodies.
- Claude Code's original whole-plan findings and their resolutions are retained in the SDD review/response files. Each task ends with a testable deliverable and a commit gate; no commit occurs without Jeff's confirmation. Implementation is authorized by Jeff only after this review-alignment gate.
