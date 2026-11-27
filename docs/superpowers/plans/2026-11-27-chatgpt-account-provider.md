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
- Per call: `CreateResponseOptions { StoredOutputEnabled = false, IncludedProperties = { ReasoningEncryptedContent }, ReasoningOptions = new() { ReasoningSummaryVerbosity = ResponseReasoningSummaryVerbosity.Auto } }` (`new()`: the default is null in OpenAI 2.14.0); no reasoning effort set. `OPENAI001` and `MEAI001` are suppressed with a `#pragma` scoped to the adapter code, since warnings are errors (`Directory.Build.props`).
- A `chatgpt-account` provider is only ever used when `ResolvedProvider.Source == FromStore`: a configured entry with that kind is treated as unsupported.
- One Postgres advisory lock per org, key `chatgpt-account:{orgId}`, transaction-scoped (`pg_advisory_xact_lock(hashtext(...))`), guards every write of an org's providers that can touch a ChatGPT account: refresh, sign-in completion, `PUT` and `DELETE` of any provider. Each re-reads what it decides on after taking the lock. A unique index on `ChatGptAccountTokens.OrgId` backs the one-per-org rule.
- Tokens are never stored in the clear, serialized, logged or printed; any record holding them overrides `ToString()` to leave them out.
- Copy, verbatim:
  - Sign-in lost: *"The ChatGPT account needs to be signed in again. An admin can do that on the Providers page."*
  - Usage limit: *"The ChatGPT account has reached its usage limit. It resets in about {N hours | N minutes}."*, or *"The ChatGPT account has reached its usage limit."* when no time is given. (Relative time: the builder's choice the spec allowed, so no time zone is needed.)
- Jeff's `~/.codex/auth.json` may be read by hand, never printed, **never refreshed**.
- Not done, on purpose (Codex review finding 4, declined twice; Jeff can overrule): scrubbing tokens out of the model's streamed answer. Provider API keys are not scrubbed from answers today either; the tokens never enter a prompt or a tool, so the model has no way to produce them. They are held secrets for prompts and tool output, like keys. Codex's remaining case needs a token already pasted into a chat *and* a concurrent sign-in that makes it current.
- Tests proportionate (CLAUDE.md): one or two cases per rule; credentials, persistence and concurrency tested properly.
- Laptop: run one test suite at a time. Web tests: `dotnet test tests/Meshstead.Web.Tests --filter "FullyQualifiedName~<Class>"`; core: `dotnet test tests/Meshstead.Core.Tests --filter ...`; Vue: `cd web && pnpm vitest run tests/<file>`.

## Review Focus

1. A turn running while a token expires mid-turn: the next step refreshes, the turn goes on. (Task 3 test: expired token → one refresh → call carries the new token.)
2. An agent whose provider is switched mid-turn from DeepSeek to the ChatGPT account (or back): reasoning from one provider must not be sent to the other in a shape it rejects. (Task 6 tests: ChatGPT client drops reasoning without `ProtectedData`; the DeepSeek replay ignores `ProtectedData`.)
3. The admin closes the Providers page during sign-in: the pending sign-in expires on its own and leaves no provider half-made. (Task 4 test: an expired pending sign-in stores nothing.)
4. A second "Sign in again" while a turn is mid-refresh: the newer sign-in wins and the refresh doesn't overwrite it. (Task 3 test: both go through the org lock; the refresh, re-reading after the lock, sees a newer generation and uses it.)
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

- [x] **Step 1:** Read the Codex CLI's source (github.com/openai/codex, `codex-rs/login` and the model-listing and
  error-parsing code) and write down the values above, each with the file it came from.
- [x] **Step 2:** Tell Jeff a sign-in is about to start and that it may log his Codex CLI out. Run a throwaway
  device-code sign-in; Jeff approves the code. Record whether his CLI still works (`codex login status` and one prompt).
  **If it was logged out: stop, Jeff signs it back in, report, wait for his decision.**
- [x] **Step 3:** With the throwaway tokens (never his `auth.json`): call the models listing; do one refresh and
  confirm the old refresh token is refused afterwards (single-use or not: write it down).
- [x] **Step 4:** Jeff revokes this throwaway session only (ChatGPT → Settings → Security, or wherever the session
  appears). Refresh again; record the status and body.
- [x] **Step 5:** Usage limit: take the shape from the source (Step 1); do not try to exhaust the subscription. Record both forms: an HTTP 429 body, and a terminal error inside an HTTP 200 stream (`response.failed` / SSE `error`, `codex-rs/codex-api/src/sse/responses_error.rs`).
- [x] **Step 5a:** Instructions: send one request through MEAI with the system prompt as a `ChatRole.System` message (MEAI turns it into an input item) and one with it in top-level `instructions` (via `RawRepresentationFactory`). Record which the endpoint accepts. Task 2 uses the accepted one; if both are, keep MEAI's default.
- [x] **Step 5b:** Reasoning replay: send a step's reasoning back with and without its item id (`AdditionalProperties["reasoningItemId"]`, which MEAI restores into the input item). Record whether the id is needed.
- [x] **Step 6:** Commit the facts file. If any check found a blocker, stop and bring it to Jeff.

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
- Consumes: Task 1 facts (usage-limit shape; system messages are refused, 5a; replay with the id is accepted, 5b).
- Produces:
  - `sealed class StreamingOnlyChatClient(IChatClient inner) : DelegatingChatClient` — `GetResponseAsync` returns
    `await base.GetStreamingResponseAsync(...).ToChatResponseAsync(ct)`.
  - `static class ChatGptEndpoint { const string BaseUrl; const string Originator = "codex_cli_rs"; static ChatOptions WithResponseOptions(ChatOptions? options); }`
    — sets `RawRepresentationFactory` to the Global Constraints options, keeping the caller's tools/tool mode.
    `ChatGptChatClient` also rewrites system messages (the endpoint answers a system input item with 400 "System
    messages are not allowed", facts 5a): the **leading** run of `ChatRole.System` messages (the platform prompt,
    `PromptBuilder:163`) is removed and its text, joined by a blank line, becomes the options' top-level
    `Instructions`; every later system message (the "This turn" note, `PromptBuilder:213`, and the step-limit note,
    `DecideNextHandler:281`) stays **in place** as `new ChatMessage(new ChatRole("developer"), text)`, so the
    "trusted note is at the very end" rule in `PlatformPrompt` still holds. No leading system message →
    `Instructions = ""`.
  - `sealed record ChatGptCredential([property: JsonIgnore] string AccessToken, [property: JsonIgnore] string AccountId, Guid Revision)` with a `ToString()` that leaves both out.
  - `sealed class ChatGptChatClient(string model, Func<Guid?, CancellationToken, Task<ChatGptCredential>> credential, HttpClient? http) : IChatClient`
    — `credential(failedRevision, ct)`: null for "the current one", or the revision that just got a 401. Builds a
    `ResponsesClient` per call with the current credential's headers (a pipeline policy adds the three non-auth
    headers); on a 401 before any update was yielded, calls `credential(used.Revision, ct)` once and retries once.
    Inspects every streamed update and normalizes the terminal shapes to one error object: an `ErrorContent`; a raw
    `error` event (`error` at the top); a raw `response.failed` (`response.error`). Any of them ends the call with an
    exception before the caller can treat a partial reply or a partial tool call as the answer: usage limit → the
    usage-limit `ProviderException`; `code` `server_is_overloaded` or a 5xx → `Retry`; anything else → `Fail`; all
    scrubbed. A raw `response.incomplete` sets the assembled response's `FinishReason = ChatFinishReason.Length`, so the
    handler's existing cut-off handling applies (MEAI leaves it unset). Every failure leaves as a `ProviderException` scrubbed of every token
    it used (`ProviderErrors.Scrub` once per token), with its decision from `ErrorDecisions.Decide(e)`, except a usage
    limit, which is `ProviderException(UsageLimit.Message(resetsIn), ErrorDecision.Fail, status)`. Drops any
    `TextReasoningContent` with no `ProtectedData` from the prompt (Review Focus 2).
  - `static class UsageLimit { static bool TryRead(string errorJson, DateTimeOffset now, out TimeSpan? resetsIn); static string Message(TimeSpan? resetsIn); }`
    — one parser for the normalized error object from a 429 body or a stream: usage limit when `type` or `code` is `usage_limit_reached`, `insufficient_quota` or `usage_not_included`; `resets_at` as Unix seconds when present.

- [ ] **Step 1: Write the failing tests** (fake `HttpMessageHandler` serving canned SSE for `/responses`):
  - `Non_streaming_call_is_sent_as_a_stream_and_assembled`: `GetResponseAsync` → request body has `"stream":true`; response text equals the SSE's text.
  - `Request_carries_the_account_headers_and_response_options`: headers `chatgpt-account-id`, `OpenAI-Beta: responses=experimental`, `originator: codex_cli_rs`; body has `"store":false` and `"include":["reasoning.encrypted_content"]`.
  - `Unauthorized_refreshes_once_and_retries`: first 401, second 200 → `credential` called with the first credential's revision exactly once; second request carries the new token.
  - `Usage_limit_fails_without_retry_and_says_when`: a 429 with `{"error":{"type":"usage_limit_reached","resets_at":<now+2h>}}` → `ProviderException` with `Decision == Fail` and message `"The ChatGPT account has reached its usage limit. It resets in about 2 hours."`.
  - `Failure_inside_a_200_stream_is_an_error_not_a_reply`: two cases, each after a partial function call: an `error` event with `code: insufficient_quota`, and a `response.failed` with `response.error.code: server_is_overloaded` → usage-limit `ProviderException` (`Fail`), and a `Retry` `ProviderException`; nothing returned.
  - `Incomplete_response_is_a_cut_off`: `response.incomplete` → `FinishReason == Length`.
  - `Errors_never_carry_a_token`: a 400 whose body quotes the access token → exception message does not contain it.
  - `System_messages_become_instructions_and_developer_notes`: prompt `[system A, user U, system B]` → body has `"instructions":"A"`, input items in order user U then a `"role":"developer"` item with text B, and no `"role":"system"` item.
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
- Modify: `src/Meshstead.Web/Program.cs:168-172` (register `ChatGptAuth`, `ChatGptAccounts`, and `ChatGptAccounts` as an `IKnownSecrets`) and `:271` (`opts.Schema.For<ChatGptAccountTokens>()` beside `StoredProvider`)
- Test: `tests/Meshstead.Web.Tests/Api/ChatGptAccountTests.cs` (Postgres-backed, `MeshsteadFixture`)

**Interfaces:**
- Consumes: Task 1 facts (URLs, client id, field names); Task 2 `ChatGptCredential`.
- Produces:
  - `sealed class ChatGptAccountTokens { string Id /* provider name */; Guid OrgId; string Protected /* ISecretProtector over JSON {access, refresh, id, accountId, accessExpiresAt, email, plan} */; Guid Revision; Guid SignIn; bool NeedsSignIn; DateTimeOffset UpdatedAt; }`
    — everything about the account is inside `Protected`; only the two ids and `NeedsSignIn` are plain. `Revision` is a
    new Guid on every save (sign-in or refresh), so it never repeats, even after remove and re-add. `SignIn` is a new
    Guid per sign-in only, and is what reasoning replay matches on (Task 6). The decrypted form is a private wire DTO inside `ChatGptAccounts`,
    never returned.
  - `sealed class ChatGptAuth(HttpClient http)`, values from the facts file: `StartDeviceCodeAsync`, `PollAsync`,
    `ExchangeAsync`, `RefreshAsync(string refreshToken, ct)`. Results are records whose token properties are
    `[JsonIgnore]` and left out of `ToString()`. `RefreshAsync` returns `Refused` for 400/401 with codes
    `refresh_token_expired`, `refresh_token_reused`, `refresh_token_invalidated` or `invalid_grant`. **Every failure
    leaves as a fixed message naming the step and the HTTP status only** (e.g. "ChatGPT sign-in: refresh failed (502)"),
    never a response body or an exception message from the HTTP stack.
    `Task RevokeAsync(ChatGptRevocation revocation, CancellationToken ct)` — `POST https://auth.openai.com/oauth/revoke`,
    JSON `{token: <refresh>, token_type_hint: "refresh_token", client_id}` (facts: ends the whole session). Best effort:
    any failure is logged with a fixed message ("ChatGPT sign-in: revoke failed ({status})") and swallowed. Callers
    pass `CancellationToken.None`; the method applies its own 10-second timeout *(builder's call)*, so a request that
    disconnects right after the commit still revokes.
  - `sealed class ChatGptRevocation` — holds one refresh token, private, no serializable members, `ToString()` without it.
  - `sealed class ChatGptAccounts(IDocumentStore store, ISecretProtector protector, ChatGptAuth auth, TimeProvider clock) : IKnownSecrets`
    - `Task<ChatGptCredential> CredentialAsync(string provider, Guid? failedRevision, CancellationToken ct)` — loads the
      document; returns its credential when no refresh is needed: not `failedRevision`, and
      `accessExpiresAt - now >= 5 min` *(builder's call)*. Otherwise: an in-process `SemaphoreSlim` per org, then a
      Marten session with the org lock (Global Constraints) held for the whole refresh-and-save; re-load inside the
      lock; if `Revision` differs from what was seen (or from `failedRevision`) return the stored credential;
      else refresh and save in that same transaction. From the moment the lock is held, the refresh request, its
      response read and the commit run on one token independent of the caller (`CancellationToken.None` plus a
      30-second timeout, *builder's call*), so a cancelled turn never loses a rotated token. A `Refused` refresh commits `NeedsSignIn = true` and then throws `ProviderException(SignInLost, Fail, 401)`.
      `NeedsSignIn` already set → throws the same at once. No document (removed) → `ProviderException("Provider '{name}' is not configured.", Fail, null)`.
    - `const string SignInLost` = the Global Constraints copy.
    - `Task<(bool Saved, ChatGptRevocation? Replaced)> CompleteSignInAsync(IDocumentSession session, Guid orgId, string provider, SignedIn tokens, ct)` — runs
      inside the caller's session (Task 4 commits provider and tokens together): takes the org lock, re-checks that
      the org has no other `chatgpt-account` provider and the name is free or already this account; false when not.
      Writes new `Revision` and `SignIn`, clears `NeedsSignIn`; `Replaced` is the overwritten sign-in's refresh token, if any. "false" below means `Saved == false`. Also false when the pending sign-in was started for a provider that has since been removed (Task 4 drops such pending sign-ins).
    - `Task<ChatGptRevocation?> DeleteAsync(IDocumentSession session, Guid orgId, string provider, ct)` — under the org
      lock; returns the removed account's refresh token for revoking, or null when there was none.
    - Revoking only ever happens **after** the caller's commit, so a failed commit never leaves a revoked live account;
      only refresh tokens this product obtained are ever revoked, never the Codex CLI's.
    - `Task<ChatGptAccountView?> ViewAsync(string provider, ct)` — email, plan, needs-sign-in.
    - `Task<Guid?> SignInIdAsync(string provider, ct)` — the current `SignIn`, for reasoning replay.
    - `Task LockOrgAsync(IDocumentSession session, Guid orgId, ct)` — takes the org lock in that session's transaction (used by `PUT`/`DELETE`).
    - `IKnownSecrets.ListAsync`: every decryptable access, refresh and id token.

- [ ] **Step 1: Write the failing tests** (fake auth server via a test `HttpMessageHandler`, `TestClock`):
  - `Two_expired_callers_cause_one_refresh`: two concurrent `CredentialAsync` with an expired token, **from two `ChatGptAccounts` instances** (as two processes would be) → fake auth counts exactly 1 refresh; both get the new access token.
  - `Two_401s_on_the_same_revision_cause_one_refresh`: two concurrent `CredentialAsync(provider, failedRevision: r)` → 1 refresh.
  - `A_cancelled_caller_still_saves_the_rotated_token`: cancel the caller's token while the fake refresh is mid-answer (the fake delays its body) → the new tokens are stored; the next call does not refresh.
  - `Refused_refresh_marks_sign_in_lost`: refresh refused → `ProviderException` message `== ChatGptAccounts.SignInLost`; document `NeedsSignIn == true`; a second call fails without calling auth.
  - `Refresh_does_not_overwrite_a_newer_sign_in`: a sign-in completes while a caller waits on the lock → the caller returns the sign-in's credential and auth sees no refresh.
  - `Tokens_are_never_stored_or_logged_in_the_clear`: after a sign-in and a refresh, the raw `mt_doc_chatgptaccounttokens` row and `CapturedLogs` contain none of the token strings, nor the account id; `ListAsync` returns all three tokens.
  - `Auth_failures_never_carry_a_token`: the fake auth answers poll, exchange and refresh with 500 bodies that quote the tokens → each exception message is the fixed one and contains no token.
- [ ] **Step 2:** `dotnet test tests/Meshstead.Web.Tests --filter "FullyQualifiedName~ChatGptAccountTests"` → FAIL.
- [ ] **Step 3:** Implement per Interfaces.
- [ ] **Step 4:** Same command → PASS.
- [ ] **Step 5:** Commit: `git commit -m "feat: ChatGPT-account tokens, refreshed one at a time"`

### Task 4: Sign-in endpoints and the admin view

**Files:**
- Create: `src/Meshstead.Web/Admin/ChatGptSignIn.cs` (endpoints + an in-memory pending-sign-in holder, singleton; Durability is Solo, so one process)
- Modify: `src/Meshstead.Agent/Providers/IAgentChatClientFactory.cs` (`ProviderKinds.ChatGptAccount = "chatgpt-account"`)
- Modify: `src/Meshstead.Web/Admin/PutProvider.cs` (still accepts only `openai-compatible`; now refuses when the stored provider's kind is not `openai-compatible`, decided after `ChatGptAccounts.LockOrgAsync` and a re-read in the same session, since today `Put` overwrites `Kind` at :49 and its `[Entity]` load happens before any lock)
- Modify: `src/Meshstead.Web/Admin/ProviderView.cs`, `AdminProviderSettings.cs` (add `ChatGptAccountView? Account`)
- Modify: `src/Meshstead.Web/Admin/DeleteProvider.cs` (also `ChatGptAccounts.DeleteAsync` in the same session. `Delete` becomes async and commits explicitly with `await session.SaveChangesAsync(ct)`, then calls `ChatGptAuth.RevokeAsync(revocation, CancellationToken.None)`: Wolverine's own commit runs after the handler returns, which would be too late to revoke after. A revocation is never put in a message or the outbox. The check endpoint does the same with `Replaced`.)
- Test: `tests/Meshstead.Web.Tests/Api/ChatGptAccountTests.cs` (same class as Task 3)

**Interfaces:**
- Consumes: Task 3 `ChatGptAuth`, `ChatGptAccounts.CompleteSignInAsync`, `LockOrgAsync`, `DeleteAsync`, `ViewAsync`.
- Produces (all `[Authorize(Policy = Policies.Admin)]`):
  - `POST /api/admin/providers/{name}/chatgpt-sign-in` → 200 `{ signInId, userCode, verificationUrl, expiresAt }`. 400 when the name is invalid (`ProviderRules.ValidName`), configured, already a different kind, or the org already has another `chatgpt-account` provider (*"The org already has a ChatGPT account."*).
  - `POST /api/admin/providers/{name}/chatgpt-sign-in/{signInId}/check` → `{ state: "waiting" | "done" | "expired" | "refused" }`. POST because it may exchange and store. The pending sign-in is bound to the admin who started it, their org and the provider name; anyone else, or another name → 404. Removing a provider drops its pending sign-ins. Checks for one pending sign-in are serialized (a per-sign-in `SemaphoreSlim`), and OpenAI is asked no faster than the code's interval. A 5xx from OpenAI's poll (seen live: a Cloudflare 503) counts as still waiting, not a failure. On approval: exchange, then in one Marten session `ChatGptAccounts.CompleteSignInAsync` plus `StoredProvider { Kind = chatgpt-account, BaseUrl = null }`, one commit; `CompleteSignInAsync` false → `refused` with *"The org already has a ChatGPT account."*
  - `DELETE /api/admin/providers/{name}/chatgpt-sign-in/{signInId}` → 204, drops the pending sign-in (serialized with checks; a check already exchanging finishes first).
  - `sealed record ChatGptAccountView(string? Email, string? Plan, bool NeedsSignIn)`; `ProviderView` gains `ChatGptAccountView? Account = null` (null for other kinds).
  - TS: `ProviderSetting.account?: { email: string | null; plan: string | null; needsSignIn: boolean } | null`.

- [ ] **Step 1: Write the failing tests:**
  - `Sign_in_stores_the_provider_and_shows_the_account`: start → poll (fake auth answers pending, then approved) → `done`; `/api/admin/provider-settings` shows kind `chatgpt-account`, `account.email`, `account.plan`, `needsSignIn: false`, and its JSON contains no token.
  - `An_org_has_one_chatgpt_account`: second start under another name → 400 with that title.
  - `Expired_sign_in_stores_nothing`: clock past `expiresAt` → `expired`; no provider stored.
  - `Removing_the_provider_drops_its_tokens_and_revokes`: delete → `ChatGptAccountTokens` gone; `ListAsync` no longer returns them; the fake auth saw one revoke carrying the stored refresh token, arriving after the document was gone. A second run where the fake revoke answers 500 with a body quoting the token → still 204, and `CapturedLogs` holds the fixed message and no token.
  - `Re_sign_in_revokes_the_old_session`: sign in, then sign in again on the same provider → after `done`, the fake auth saw one revoke carrying the **first** refresh token, and the stored credential is the second.
  - `Members_cannot_sign_in`: a member's POST → 403.
  - `Put_cannot_change_a_chatgpt_account_kind`: PUT `openai-compatible` over an existing `chatgpt-account` → 400, provider unchanged.
  - `Removed_provider_cannot_be_recreated_by_a_pending_sign_in`: start a re-sign-in, delete the provider, approve → `check` answers `expired` or 404; nothing stored.
- [ ] **Step 2:** Run `ChatGptAccountTests` → new tests FAIL.
- [ ] **Step 3:** Implement per Interfaces.
- [ ] **Step 4:** Run → PASS.
- [ ] **Step 5:** Commit: `git commit -m "feat: ChatGPT-account sign-in by device code"`

### Task 5: The factory uses the kind

**Files:**
- Modify: `src/Meshstead.Agent/Providers/OpenAiCompatibleClientFactory.cs` (`CreateAsync`, `HasProviderAsync`, `ListModelsAsync`, `ContextWindowAsync`)
- Modify: `src/Meshstead.Web/Program.cs:170` (pass `ChatGptAccounts` to the factory)
- Modify: `tests/Meshstead.Web.Tests/MeshsteadFixture.cs:141-143` (the fixture builds its own factory: pass `ChatGptAccounts` and the stub `HttpClient` there too)
- Test: `tests/Meshstead.Web.Tests/Api/ChatGptAccountTests.cs`

**Interfaces:**
- Consumes: Task 2 `ChatGptChatClient`, `StreamingOnlyChatClient`; Task 3 `ChatGptAccounts.CredentialAsync`; Task 1 models-listing facts.
- Produces: `CreateAsync` for `chatgpt-account` returns
  `new ScrubbingChatClient(new StreamingOnlyChatClient(new ChatGptChatClient(agent.Model, (failed, ct) => accounts.CredentialAsync(p.Name, failed, ct), http)), null)`
  (the inner client already scrubs every token it used; `ScrubbingChatClient` keeps its decision mapping and the
  "only `ProviderException`s leave" contract). Every ChatGPT branch requires `Source == FromStore`. `ListModelsAsync`:
  listed slugs where `supported_in_api` and `visibility == "list"`, ordinal order; any failure is a `ProviderModels`
  error with a fixed message, never thrown. `ContextWindowAsync`: `context_window * effective_context_window_percent / 100` (percent absent → 100; it was absent on every model live),
  cached as now; any failure is null, never thrown (`DecideNextHandler` asks for the window outside its error handling, :189). In both, the caller's own cancellation is rethrown as it is today and never cached as a miss.

- [ ] **Step 1: Write the failing tests:**
  - `A_turn_runs_on_the_chatgpt_account`: signed-in account (seeded via `CompleteSignInAsync` and a `StoredProvider` in one commit), an agent on it, `ProviderStub` serving SSE for one tool call then an answer → the reply is posted (follow `ProviderKeyTests`' turn helpers).
  - `Lost_sign_in_fails_the_turn_with_the_plain_reason`: `NeedsSignIn` → the turn's failure reason equals `ChatGptAccounts.SignInLost`.
  - `Models_and_window_come_from_the_listing`: canned listing with one hidden and one listed model → only the listed slug; window = 500000 × 95 / 100; a second listed model with `effective_context_window_percent` omitted → window = its full `context_window`.
  - `Configured_chatgpt_kind_is_unsupported`: a `Meshstead:Providers:x:Kind = chatgpt-account` entry → `HasProviderAsync` false.
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run → PASS.
- [ ] **Step 5:** Commit: `git commit -m "feat: agents can run on the ChatGPT account"`

### Task 6: Encrypted reasoning across a turn's steps

**Files:**
- Create: `src/Meshstead.Core/Rooms/ReasoningItem.cs` (`sealed record ReasoningItem(string? Id, string? Summary, string Encrypted)`)
- Modify: `src/Meshstead.Core/Rooms/TurnStepEvents.cs:43-56` (after `Reasoning`: `List<ReasoningItem>? ReasoningItems = null, string? ReasoningSource = null`; update the doc comment. `ReasoningSource` is `"{provider}:{signIn}"` for a ChatGPT step, null otherwise)
- Modify: `src/Meshstead.Core/Rooms/TurnStepRecord.cs:70,106` (same two fields)
- Modify: `src/Meshstead.Core/Rooms/MartenConversationReader.cs:199` (copy both only when `live`)
- Modify: `src/Meshstead.Agent/Turns/PromptBuilder.cs:527` (see Produces)
- Modify: `src/Meshstead.Agent/Turns/DecideNextHandler.cs:317,343,640,676,800` (capture items alongside the text, same rule: only steps with tool calls. Items are assembled from the streamed updates **grouped by `AdditionalProperties["reasoningItemId"]`**, before `ToChatResponse`, whose coalescing can merge neighbouring fragments of different items. `ReasoningSource` from `ChatGptAccounts.SignInIdAsync`. Scrub each `Summary` like the text; keep `Encrypted` and `Id`. For a ChatGPT step, the plain `Reasoning` text is left null)
- Modify: `src/Meshstead.Agent/Providers/SecretScrubbingChatClient.cs:87-91` (the scrubbed copy keeps `ProtectedData` and `AdditionalProperties`)
- Modify: `src/Meshstead.Agent/Providers/ReasoningReplayChatClient.cs:23-29` (ignore `TextReasoningContent` that carries `ProtectedData`)
- Test: `tests/Meshstead.Core.Tests/PromptBuilderTests.cs`, `SecretScrubbingChatClientTests.cs`, `ReasoningReplayTests.cs`, `ChatGptChatClientTests.cs`

**Interfaces:**
- Consumes: Task 1 Step 5b (whether the item id matters; it is stored either way).
- Produces: `TurnStepDecided.ReasoningItems/ReasoningSource`, `TurnStepRecord.ReasoningItems/ReasoningSource`.
  `PromptBuilder.AddStep` gains the current reasoning source (`"{provider}:{signIn}"` for a ChatGPT agent, else null): on
  a live step whose `ReasoningSource` equals it and that has items, it adds one `TextReasoningContent(item.Summary ?? "") { ProtectedData = item.Encrypted }`
  per item, in order, with `AdditionalProperties["reasoningItemId"] = item.Id` when set, **instead of** the plain
  `Reasoning` text. A step whose `ReasoningSource` is set but differs sends no reasoning at all, so neither another
  account nor DeepSeek gets a ChatGPT summary. Otherwise it behaves as today (Review Focus 2).

- [ ] **Step 1: Write the failing tests:**
  - `PromptBuilderTests.Live_turn_gets_its_encrypted_reasoning_back`: a live step with two items, source `chatgpt:S` → two `TextReasoningContent`s in order with their `ProtectedData` and `reasoningItemId`; no plain-text reasoning content beside them.
  - `PromptBuilderTests.Encrypted_reasoning_is_not_sent_to_another_provider`: same step, current source null (DeepSeek) or `chatgpt:T` (another sign-in) → no reasoning content at all.
  - `ChatGptChatClientTests.Two_reasoning_items_stay_apart`: SSE with two reasoning items (ids A, B) then a call → the handler's item assembly gives two items with their own summaries and blobs (test the assembly helper directly).
  - `SecretScrubbingChatClientTests.Scrubbing_reasoning_keeps_its_encrypted_part`: reasoning text containing a held secret, `ProtectedData = "blob"`, an item id → inner client sees scrubbed text, same `ProtectedData` and id.
  - `ReasoningReplayTests.Encrypted_reasoning_is_not_replayed_to_deepseek`: an assistant message with `TextReasoningContent("s") { ProtectedData = "blob" }` → no `reasoning_content` field.
  - `ChatGptChatClientTests.Second_request_carries_the_reasoning_items`: a prompt built with two items → request JSON has two `reasoning` input items with `encrypted_content` and (if Step 5b needs it) `id`.
- [ ] **Step 2:** `dotnet test tests/Meshstead.Core.Tests --filter "FullyQualifiedName~PromptBuilderTests|FullyQualifiedName~SecretScrubbingChatClientTests|FullyQualifiedName~ReasoningReplayTests|FullyQualifiedName~ChatGptChatClientTests"` → FAIL.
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
  to approve…" + Cancel, calling `check` every 5 s *(builder's call)*; on `refused`, its message; on `expired`, *"The code expired."* with "Start again";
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

- [x] **Step 1:** Run the app locally (the `run` skill / repo's dev script). Jeff signs in on the Providers page with a code.
- [x] **Step 2:** Point a test agent at it with a listed model; in a room, ask something that needs a tool, then a follow-up. Confirm the reply, the tool call, and that a multi-step turn's second request carried an encrypted reasoning item (log the request shape, not its content).
- [x] **Step 2a:** Revoke isolation (Codex round 3): sign in a second time on the same provider. After `done`, the agent still answers (the new session survived the old one's revoke) and `codex exec` in Jeff's CLI still answers. Then remove the provider and check the CLI once more. If either fails, stop and bring it to Jeff; the fallback is to drop the replacement revoke and keep only revoke-on-removal.
- [x] **Step 3:** Run the full .NET and Vue suites, one at a time.
- [ ] **Step 4:** Push the branch, open a PR to `dev` with the facts and results. Merge and deploy are Jeff's.
