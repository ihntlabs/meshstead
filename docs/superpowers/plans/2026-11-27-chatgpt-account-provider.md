# ChatGPT-account provider Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** An admin links one ChatGPT account for the org by device-code sign-in, and agents run on it like any other provider.

**Architecture:** A new provider kind `chatgpt-account`. Its tokens live encrypted in their own Marten document,
managed by one singleton (`ChatGptAccounts`) that hands out a current access token and refreshes it one at a time.
The chat client is MEAI's `ResponsesClient(...).AsIChatClient(model)` pointed at the Codex endpoint, wrapped so every
call streams and so errors are scrubbed and mapped. Encrypted reasoning is stored beside the existing reasoning text
and replayed within the live turn.

**Tech Stack:** .NET 10, Marten, Wolverine.HTTP, Microsoft.Extensions.AI 10.11 + `Microsoft.Extensions.AI.OpenAI`,
OpenAI SDK, Vue 3 + vitest.

**Spec:** `docs/superpowers/specs/2026-11-27-chatgpt-account-provider-design.md`

## Global Constraints

- Kind string: `chatgpt-account`. Stored only; at most one per org.
- Endpoint `https://chatgpt.com/backend-api/codex` (the SDK appends `/responses`).
- Headers: `Authorization: Bearer <access>`, `chatgpt-account-id: <account id>`, `OpenAI-Beta: responses=experimental`, `originator: codex_cli_rs`.
- `RetryPolicy = new ClientRetryPolicy(0)`; the turn's own retries only.
- Per call: `CreateResponseOptions { StoredOutputEnabled = false, IncludedProperties = { ReasoningEncryptedContent }, ReasoningOptions = { ReasoningSummaryVerbosity = Auto } }`; no reasoning effort set.
- Tokens are never stored in the clear, serialized, logged or printed; any record holding them overrides `ToString()` to leave them out.
- Copy, verbatim:
  - Sign-in lost: *"The ChatGPT account needs to be signed in again. An admin can do that on the Providers page."*
  - Usage limit: *"The ChatGPT account has reached its usage limit. It resets in about {N hours | N minutes}."*, or *"The ChatGPT account has reached its usage limit."* when no time is given. (Relative time: the builder's choice the spec allowed, so no time zone is needed.)
- Jeff's `~/.codex/auth.json` may be read by hand, never printed, **never refreshed**.
- Tests proportionate (CLAUDE.md): one or two cases per rule; credentials, persistence and concurrency tested properly.
- Laptop: run one test suite at a time. Web tests: `dotnet test tests/Meshstead.Web.Tests --filter "FullyQualifiedName~<Class>"`; core: `dotnet test tests/Meshstead.Core.Tests --filter ...`; Vue: `cd web && pnpm vitest run tests/<file>`.

## Review Focus

1. A turn running while a token expires mid-turn: the next step refreshes, the turn goes on. (Task 3 test: expired token → one refresh → call carries the new token.)
2. An agent whose provider is switched mid-turn from DeepSeek to the ChatGPT account (or back): reasoning from one provider must not be sent to the other in a shape it rejects. (Task 6 tests: ChatGPT client drops reasoning without `ProtectedData`; the DeepSeek replay ignores `ProtectedData`.)
3. The admin closes the Providers page during sign-in: the pending sign-in expires on its own and leaves no provider half-made. (Task 4 test: an expired pending sign-in stores nothing.)
4. A second "Sign in again" while a turn is mid-refresh: the newer sign-in wins and the refresh doesn't overwrite it. (Task 3 test: save of a refresh after a newer sign-in is refused, the newer tokens remain.)
5. Removing the provider deletes its tokens, so they stop being held secrets and can't be used. (Task 4 test.)

---

### Task 1: Live checks (stop-and-wait with Jeff)

Spec §8. Nothing in Tasks 3–5 is built until this passes. Throwaway code only, in the session scratchpad; the only
committed output is the facts file.

**Files:**
- Create: `docs/research/2026-11-27-chatgpt-account-facts.md`

**Interfaces:**
- Produces: the facts file, with exact values Tasks 2–5 use: device-code start URL, poll URL, token-exchange URL,
  refresh URL, client id, request/response field names, the verification URL shown to people, the code's lifetime and
  poll interval, the refused-refresh status and body shape, the models-listing URL and query, and the usage-limit
  error's status, `type`/`code` and reset field(s).

- [ ] **Step 1:** Read the Codex CLI's source (github.com/openai/codex, `codex-rs/login` and the model-listing and
  error-parsing code) and write down the values above, each with the file it came from.
- [ ] **Step 2:** Tell Jeff a sign-in is about to start and that it may log his Codex CLI out. Run a throwaway
  device-code sign-in; Jeff approves the code. Record whether his CLI still works (`codex login status` and one prompt).
  **If it was logged out: stop, Jeff signs it back in, report, wait for his decision.**
- [ ] **Step 3:** With the throwaway tokens (never his `auth.json`): call the models listing; do one refresh and
  confirm the old refresh token is refused afterwards (single-use or not: write it down).
- [ ] **Step 4:** Jeff revokes this throwaway session only (ChatGPT → Settings → Security, or wherever the session
  appears). Refresh again; record the status and body.
- [ ] **Step 5:** Usage limit: take the shape from the source (Step 1); do not try to exhaust the subscription.
- [ ] **Step 6:** Commit the facts file. If any check found a blocker, stop and bring it to Jeff.

```bash
git add docs/research/2026-11-27-chatgpt-account-facts.md
git commit -m "Research: ChatGPT-account sign-in, refresh, models and usage-limit facts"
```

### Task 2: The ChatGPT chat client (static token)

**Files:**
- Create: `src/Meshstead.Agent/Providers/ChatGpt/ChatGptEndpoint.cs` (every endpoint-specific constant and the
  per-call options; one place, spec §7)
- Create: `src/Meshstead.Agent/Providers/ChatGpt/StreamingOnlyChatClient.cs`
- Create: `src/Meshstead.Agent/Providers/ChatGpt/ChatGptChatClient.cs`
- Create: `src/Meshstead.Agent/Providers/ChatGpt/UsageLimit.cs`
- Test: `tests/Meshstead.Core.Tests/ChatGptChatClientTests.cs`

**Interfaces:**
- Consumes: Task 1 facts (usage-limit shape).
- Produces:
  - `sealed class StreamingOnlyChatClient(IChatClient inner) : DelegatingChatClient` — `GetResponseAsync` returns
    `await base.GetStreamingResponseAsync(...).ToChatResponseAsync(ct)`.
  - `static class ChatGptEndpoint { const string BaseUrl; const string Originator = "codex_cli_rs"; static ChatOptions WithResponseOptions(ChatOptions? options); }`
    — sets `RawRepresentationFactory` to the Global Constraints options, keeping the caller's tools/tool mode.
  - `sealed record ChatGptCredential(string AccessToken, string AccountId)` with a `ToString()` that leaves the token out.
  - `sealed class ChatGptChatClient(string model, Func<bool, CancellationToken, Task<ChatGptCredential>> credential, HttpClient? http) : IChatClient`
    — `credential(forceRefresh, ct)`; builds a `ResponsesClient` per call with the current credential's headers (a
    pipeline policy adds the three non-auth headers); on a 401 before any update was yielded, calls
    `credential(true, ct)` once and retries once. Every failure leaves as a `ProviderException` scrubbed of every token
    it used (`ProviderErrors.Scrub` once per token), with its decision from `ErrorDecisions.Decide(e)`, except a usage
    limit, which is `ProviderException(UsageLimit.Message(resetsIn), ErrorDecision.Fail, status)`. Drops any
    `TextReasoningContent` with no `ProtectedData` from the prompt (Review Focus 2).
  - `static class UsageLimit { static bool TryRead(ClientResultException e, out TimeSpan? resetsIn); static string Message(TimeSpan? resetsIn); }`

- [ ] **Step 1: Write the failing tests** (fake `HttpMessageHandler` serving canned SSE for `/responses`):
  - `Non_streaming_call_is_sent_as_a_stream_and_assembled`: `GetResponseAsync` → request body has `"stream":true`; response text equals the SSE's text.
  - `Request_carries_the_account_headers_and_response_options`: headers `chatgpt-account-id`, `OpenAI-Beta: responses=experimental`, `originator: codex_cli_rs`; body has `"store":false` and `"include":["reasoning.encrypted_content"]`.
  - `Unauthorized_refreshes_once_and_retries`: first 401, second 200 → `credential` called with `forceRefresh: true` exactly once; second request carries the new token.
  - `Usage_limit_fails_without_retry_and_says_when`: the Task 1 shape with a reset 2 h away → `ProviderException` with `Decision == Fail` and message `"The ChatGPT account has reached its usage limit. It resets in about 2 hours."`.
  - `Errors_never_carry_a_token`: a 400 whose body quotes the access token → exception message does not contain it.
  - `Reasoning_without_protected_data_is_not_sent`: a prompt with `new TextReasoningContent("x")` → no `reasoning` item in the request body.
- [ ] **Step 2:** `dotnet test tests/Meshstead.Core.Tests --filter "FullyQualifiedName~ChatGptChatClientTests"` → FAIL (types missing).
- [ ] **Step 3:** Implement the four files per Interfaces.
- [ ] **Step 4:** Same command → PASS.
- [ ] **Step 5:** Commit: `git commit -m "feat: ChatGPT-account chat client"`

### Task 3: Token store and refresh

**Files:**
- Create: `src/Meshstead.Agent/Providers/ChatGpt/ChatGptAccountTokens.cs` (Marten document)
- Create: `src/Meshstead.Agent/Providers/ChatGpt/ChatGptAuth.cs` (HTTP calls to OpenAI's auth server: device code, poll, exchange, refresh)
- Create: `src/Meshstead.Agent/Providers/ChatGpt/ChatGptAccounts.cs`
- Modify: `src/Meshstead.Web/Program.cs:168-172` (register `ChatGptAuth`, `ChatGptAccounts`, and `ChatGptAccounts` as an `IKnownSecrets`; Marten: `UseOptimisticConcurrency` on `ChatGptAccountTokens`)
- Test: `tests/Meshstead.Web.Tests/Api/ChatGptAccountTests.cs` (Postgres-backed, `MeshsteadFixture`)

**Interfaces:**
- Consumes: Task 1 facts (URLs, client id, field names); Task 2 `ChatGptCredential`.
- Produces:
  - `sealed class ChatGptAccountTokens { string Id /* provider name */; Guid OrgId; string ProtectedTokens /* ISecretProtector over JSON {access, refresh, id} */; string AccountId; DateTimeOffset AccessExpiresAt; string? Email; string? Plan; bool NeedsSignIn; Guid SignInId; DateTimeOffset UpdatedAt; }`
    — `SignInId` is new on every sign-in; a refresh's save checks it is unchanged (Review Focus 4).
  - `sealed class ChatGptAuth(HttpClient http)` with `StartDeviceCodeAsync`, `PollAsync`, `RefreshAsync(string refreshToken, ct)` returning records whose `ToString()` hide tokens; `RefreshAsync` returns a distinct `Refused` result for the Task 1 refused shape.
  - `sealed class ChatGptAccounts(IDocumentStore store, ISecretProtector protector, ChatGptAuth auth, TimeProvider clock) : IKnownSecrets`
    - `Task<ChatGptCredential> CredentialAsync(string provider, bool forceRefresh, CancellationToken ct)` — refreshes when
      forced or when `AccessExpiresAt - now < 5 min` *(builder's call)*. One refresh at a time: an in-process
      `SemaphoreSlim` per provider, then, inside a Marten session transaction, `pg_advisory_xact_lock` keyed on the
      provider name (read `marten-*` skills for running raw SQL on the session); after taking the lock, re-load the
      document and skip the refresh if another holder already did it. A `Refused` refresh sets `NeedsSignIn = true` and
      throws `ProviderException(SignInLost, Fail, 401)`. `NeedsSignIn` set → throws the same at once.
    - `const string SignInLost` = the Global Constraints copy.
    - `Task SaveSignInAsync(string provider, Guid orgId, SignedIn tokens, ct)` — writes a fresh `SignInId`, clears `NeedsSignIn`.
    - `IKnownSecrets.ListAsync`: every decryptable access, refresh and id token.

- [ ] **Step 1: Write the failing tests** (fake auth server via a test `HttpMessageHandler`, `TestClock`):
  - `Two_expired_callers_cause_one_refresh`: two concurrent `CredentialAsync` with an expired token → fake auth counts exactly 1 refresh; both get the new access token.
  - `Refused_refresh_marks_sign_in_lost`: refresh refused → `ProviderException` message `== ChatGptAccounts.SignInLost`; document `NeedsSignIn == true`; a second call fails without calling auth.
  - `Refresh_does_not_overwrite_a_newer_sign_in`: refresh in flight, `SaveSignInAsync` lands, refresh finishes → stored tokens are the sign-in's.
  - `Tokens_are_never_stored_or_logged_in_the_clear`: after a sign-in and a refresh, the raw `mt_doc_chatgptaccounttokens` row and `CapturedLogs` contain none of the token strings; `ListAsync` returns all three.
- [ ] **Step 2:** `dotnet test tests/Meshstead.Web.Tests --filter "FullyQualifiedName~ChatGptAccountTests"` → FAIL.
- [ ] **Step 3:** Implement per Interfaces.
- [ ] **Step 4:** Same command → PASS.
- [ ] **Step 5:** Commit: `git commit -m "feat: ChatGPT-account tokens, refreshed one at a time"`

### Task 4: Sign-in endpoints and the admin view

**Files:**
- Create: `src/Meshstead.Web/Admin/ChatGptSignIn.cs` (endpoints + an in-memory pending-sign-in holder, singleton; Durability is Solo, so one process)
- Modify: `src/Meshstead.Agent/Providers/IAgentChatClientFactory.cs` (`ProviderKinds.ChatGptAccount = "chatgpt-account"`)
- Modify: `src/Meshstead.Web/Admin/PutProvider.cs` (still accepts only `openai-compatible`: a ChatGPT account is made by signing in)
- Modify: `src/Meshstead.Web/Admin/ProviderView.cs`, `AdminProviderSettings.cs` (add `ChatGptAccountView? Account`)
- Modify: `src/Meshstead.Web/Admin/DeleteProvider.cs` (also deletes the provider's `ChatGptAccountTokens`)
- Test: `tests/Meshstead.Web.Tests/Api/ChatGptAccountTests.cs` (same class as Task 3)

**Interfaces:**
- Consumes: Task 3 `ChatGptAuth`, `ChatGptAccounts.SaveSignInAsync`.
- Produces (all `[Authorize(Policy = Policies.Admin)]`):
  - `POST /api/admin/providers/{name}/chatgpt-sign-in` → 200 `{ signInId, userCode, verificationUrl, expiresAt }`. 400 when the name is invalid (`ProviderRules.ValidName`), configured, already a different kind, or the org already has another `chatgpt-account` provider (*"The org already has a ChatGPT account."*).
  - `GET /api/admin/providers/{name}/chatgpt-sign-in/{signInId}` → `{ state: "waiting" | "done" | "expired" }`. The server polls OpenAI on each call, no faster than the code's interval. On `done` it stores the `StoredProvider { Kind = chatgpt-account, BaseUrl = null }` and the tokens in one session commit.
  - `DELETE /api/admin/providers/{name}/chatgpt-sign-in/{signInId}` → 204, drops the pending sign-in.
  - `sealed record ChatGptAccountView(string? Email, string? Plan, bool NeedsSignIn)`; `ProviderView` gains `ChatGptAccountView? Account = null` (null for other kinds).
  - TS: `ProviderSetting.account?: { email: string | null; plan: string | null; needsSignIn: boolean } | null`.

- [ ] **Step 1: Write the failing tests:**
  - `Sign_in_stores_the_provider_and_shows_the_account`: start → poll (fake auth answers pending, then approved) → `done`; `/api/admin/provider-settings` shows kind `chatgpt-account`, `account.email`, `account.plan`, `needsSignIn: false`, and its JSON contains no token.
  - `An_org_has_one_chatgpt_account`: second start under another name → 400 with that title.
  - `Expired_sign_in_stores_nothing`: clock past `expiresAt` → `expired`; no provider stored.
  - `Removing_the_provider_drops_its_tokens`: delete → `ChatGptAccountTokens` gone; `ListAsync` no longer returns them.
  - `Members_cannot_sign_in`: a member's POST → 403.
- [ ] **Step 2:** Run `ChatGptAccountTests` → new tests FAIL.
- [ ] **Step 3:** Implement per Interfaces.
- [ ] **Step 4:** Run → PASS.
- [ ] **Step 5:** Commit: `git commit -m "feat: ChatGPT-account sign-in by device code"`

### Task 5: The factory uses the kind

**Files:**
- Modify: `src/Meshstead.Agent/Providers/OpenAiCompatibleClientFactory.cs` (`CreateAsync`, `HasProviderAsync`, `ListModelsAsync`, `ContextWindowAsync`)
- Modify: `src/Meshstead.Web/Program.cs:170` (pass `ChatGptAccounts` to the factory)
- Test: `tests/Meshstead.Web.Tests/Api/ChatGptAccountTests.cs`

**Interfaces:**
- Consumes: Task 2 `ChatGptChatClient`, `StreamingOnlyChatClient`; Task 3 `ChatGptAccounts.CredentialAsync`; Task 1 models-listing facts.
- Produces: `CreateAsync` for `chatgpt-account` returns
  `new ScrubbingChatClient(new StreamingOnlyChatClient(new ChatGptChatClient(agent.Model, (force, ct) => accounts.CredentialAsync(p.Name, force, ct), http)), null)`
  (the inner client scrubs its own tokens; `null` keeps `ScrubbingChatClient`'s decision mapping). `ListModelsAsync`:
  listed slugs where `supported_in_api` and `visibility == "list"`, ordinal order. `ContextWindowAsync`:
  `context_window * effective_context_window_percent / 100`, cached as now.

- [ ] **Step 1: Write the failing tests:**
  - `A_turn_runs_on_the_chatgpt_account`: signed-in account (seeded via `SaveSignInAsync`), an agent on it, `ProviderStub` serving SSE for one tool call then an answer → the reply is posted (follow `ProviderKeyTests`' turn helpers).
  - `Lost_sign_in_fails_the_turn_with_the_plain_reason`: `NeedsSignIn` → the turn's failure reason equals `ChatGptAccounts.SignInLost`.
  - `Models_and_window_come_from_the_listing`: canned listing with one hidden and one listed model → only the listed slug; window = 500000 × 95 / 100.
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run → PASS.
- [ ] **Step 5:** Commit: `git commit -m "feat: agents can run on the ChatGPT account"`

### Task 6: Encrypted reasoning across a turn's steps

**Files:**
- Modify: `src/Meshstead.Core/Rooms/TurnStepEvents.cs:43-56` (`string? ReasoningProtected = null` after `Reasoning`; update the doc comment)
- Modify: `src/Meshstead.Core/Rooms/TurnStepRecord.cs:70,106`
- Modify: `src/Meshstead.Core/Rooms/MartenConversationReader.cs:199` (`ReasoningProtected = live ? step.ReasoningProtected : null`)
- Modify: `src/Meshstead.Agent/Turns/PromptBuilder.cs:527` (`new TextReasoningContent(step.Reasoning ?? "") { ProtectedData = step.ReasoningProtected }` when either is set, live only)
- Modify: `src/Meshstead.Agent/Turns/DecideNextHandler.cs:317,343,640,676,800` (capture `ProtectedData` alongside the text, same rule: only steps with tool calls)
- Modify: `src/Meshstead.Agent/Providers/SecretScrubbingChatClient.cs:87-91` (keep `ProtectedData` and `AdditionalProperties` on the scrubbed copy)
- Modify: `src/Meshstead.Agent/Providers/ReasoningReplayChatClient.cs` (only if needed so a reasoning item with empty text and `ProtectedData` is not replayed as empty `reasoning_content`)
- Test: `tests/Meshstead.Core.Tests/PromptBuilderTests.cs`, `SecretScrubbingChatClientTests.cs`, `ReasoningReplayTests.cs`

**Interfaces:**
- Consumes: nothing new. If the model returns several reasoning items in one step, `ProtectedData` of the last one is kept *(builder's call: the spike saw one per step; revisit if Task 8 shows several)*.
- Produces: `TurnStepDecided.ReasoningProtected`, `TurnStepRecord.ReasoningProtected`.

- [ ] **Step 1: Write the failing tests:**
  - `PromptBuilderTests.Live_turn_gets_its_encrypted_reasoning_back`: a live step with `ReasoningProtected = "blob"` → assistant message holds `TextReasoningContent` with `ProtectedData == "blob"`; the same step on a non-live turn holds none.
  - `SecretScrubbingChatClientTests.Scrubbing_reasoning_keeps_its_encrypted_part`: reasoning text containing a held secret, `ProtectedData = "blob"` → inner client sees scrubbed text and `ProtectedData == "blob"`.
  - `ReasoningReplayTests.Encrypted_reasoning_alone_is_not_replayed_to_deepseek`: `TextReasoningContent("") { ProtectedData = "blob" }` → no `reasoning_content` field.
- [ ] **Step 2:** `dotnet test tests/Meshstead.Core.Tests --filter "FullyQualifiedName~PromptBuilderTests|FullyQualifiedName~SecretScrubbingChatClientTests|FullyQualifiedName~ReasoningReplayTests"` → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Same → PASS; then run the whole Core suite once.
- [ ] **Step 5:** Commit: `git commit -m "feat: keep a turn's encrypted reasoning between steps"`

### Task 7: Providers page

**Files:**
- Modify: `web/src/features/admin/api.ts` (`startChatGptSignIn`, `pollChatGptSignIn`, `cancelChatGptSignIn`; `ProviderSetting.account`)
- Modify: `web/src/features/admin/pages/ProvidersPage.vue`
- Test: `web/tests/ProvidersPage.spec.ts`

**Interfaces:**
- Consumes: Task 4 endpoints and `account` field.
- Produces: the UI in spec §6.2: a Kind choice (OpenAI-compatible / ChatGPT account, the latter disabled with
  *"This org already has a ChatGPT account."* when one exists); "Sign in with ChatGPT" → link + code + "Waiting for you
  to approve…" + Cancel, polling every 5 s *(builder's call)*; on `expired`, *"The code expired."* with "Start again";
  a ChatGPT provider shows "Signed in as {email} · {plan}", "Sign in again", "Remove"; `needsSignIn` shows
  *"Signed out. Sign in again to keep using it."*

- [ ] **Step 1: Write the failing tests:**
  - `signs in with a device code`: click → shows the code and the link; poll answers `done` → provider list reloaded.
  - `shows a lost sign-in`: a provider with `account.needsSignIn: true` → the signed-out line and "Sign in again".
- [ ] **Step 2:** `cd web && pnpm vitest run tests/ProvidersPage.spec.ts` → FAIL.
- [ ] **Step 3:** Implement (follow the page's existing form and button patterns).
- [ ] **Step 4:** Same → PASS; `pnpm vue-tsc --noEmit` (or the repo's typecheck script) clean.
- [ ] **Step 5:** Commit: `git commit -m "feat: sign in to a ChatGPT account on the Providers page"`

### Task 8: End to end by hand (with Jeff)

- [ ] **Step 1:** Run the app locally (the `run` skill / repo's dev script). Jeff signs in on the Providers page with a code.
- [ ] **Step 2:** Point a test agent at it with a listed model; in a room, ask something that needs a tool, then a follow-up. Confirm the reply, the tool call, and that a multi-step turn's second request carried an encrypted reasoning item (log the request shape, not its content).
- [ ] **Step 3:** Run the full .NET and Vue suites, one at a time.
- [ ] **Step 4:** Push the branch, open a PR to `dev` with the facts and results. Merge and deploy are Jeff's.
