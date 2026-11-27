# ChatGPT-account provider — design

Owner: Jeff. Status: draft for approval, 2026-11-27. Follows `2026-11-09-porchlight-design.md` §9, which planned
this ("the ChatGPT-subscription (`openai-codex`) login … comes later").

## 1. Intent

A household runs its agents on one person's ChatGPT subscription instead of paying per token for an API key.
An admin links that ChatGPT account once, on the Providers page; from then on it is a provider like any other,
and any agent can be set to use it with one of the account's models.

This is a feature, not a test shortcut (Jeff). Organisations that pay for API keys keep using the existing
`openai-compatible` provider. Jeff has accepted the ChatGPT terms question: running agents on a personal
subscription is the account holder's decision.

## 2. Goals, non-goals, anti-goals

**Goals**
- An admin links one ChatGPT account for the org by signing in with a device code: the page shows a short
  code and a link, the admin approves it on any device, and the page notices on its own.
- Agents choose the account like any provider, and pick from the models the account offers.
- Turns, compaction, the memory learner and the skill reviewer all work on it, with tool calls.
- The model's encrypted reasoning is kept between the steps of a turn and sent back, so a multi-step turn keeps
  its chain of thought.
- Tokens are stored encrypted, refreshed without anyone noticing, and never shown, logged or sent to a model.
- When the subscription's usage limit is hit, the turn fails with a plain sentence that says so and, when the
  provider says, when it resets. When the sign-in can no longer be refreshed, the message says an admin needs to
  sign in again, and the Providers page shows "Sign in again".

**Non-goals**
- A sign-in per member (decided: not built).
- More than one linked ChatGPT account per org.
- Running the Codex CLI, or using its tools, sandbox or prompts. Only its model endpoint is used.
- Reusing a sign-in from `~/.codex/auth.json` in the product. (It is used only by hand, while building; see §8.)
- Codex extras: speed tiers ("Fast"), web search, image input.
- A per-agent reasoning-effort setting. (A later change, if wanted.)

**Anti-goals** (a failure even if it works)
- A token appears in a log, an error, a turn's failure reason, an API response, a prompt or an answer.
- Two turns refresh at once and one burns the refresh token for the other, so the account logs itself out.
- Signing in here logs Jeff out of his own Codex CLI (or the other way round). The product's sign-in is its own;
  it never shares a refresh token with another client.
- Existing providers (DeepSeek, OpenCode Go, llama-swap) behave differently in any way.

## 3. How things work today

- `ProviderDirectory` merges providers from configuration and from `StoredProvider` documents an admin saved;
  `PutProviderEndpoint` accepts only kind `openai-compatible` with a base URL and an API key, encrypted with
  `ISecretProtector` into `ProtectedKey`.
- `OpenAiCompatibleClientFactory.CreateAsync` builds the chat client for a kind: `echo` or `openai-compatible`
  (`OpenAI.Chat.ChatClient(...).AsIChatClient()`, inside `ReasoningReplayChatClient`, inside
  `ScrubbingChatClient`, which turns every error into a scrubbed `ProviderException`). `ListModelsAsync`,
  `ContextWindowAsync` and `HasProviderAsync` also switch on the kind.
- Every caller wraps the client in `SecretScrubbingChatClient`, which strips held secrets (`IKnownSecrets`) from
  each prompt. `ProviderDirectory` is the `IKnownSecrets` for provider keys.
- `DecideNextHandler` streams the main step (:326). Four callers use the non-streaming `GetResponseAsync`: the
  optional-reply step (`DecideNextHandler` :849), `CompactThreadHandler`, `MemoryLearner`, `SkillReviewer`.
- Reasoning: `DecideNextHandler` keeps the reasoning text only of a step that asked for tool calls (:317, :343),
  scrubs it (:640) and records it on `TurnStepDecided.Reasoning` → `TurnStepRecord.Reasoning`.
  `MartenConversationReader.ForAudience` copies it only for the live turn (:199), and `PromptBuilder` (:527) puts
  it back as a `TextReasoningContent`. `SecretScrubbingChatClient` rebuilds a scrubbed `TextReasoningContent`
  from its text alone (:91), which would drop any encrypted part.
- `ErrorDecisions` retries 429s. For a usage limit hours away, that is three wasted retries and a vague reason.

## 4. Approaches (decided: A)

- **A. MEAI's Responses client pointed at the Codex endpoint.** `OpenAI.Responses.ResponsesClient(...)
  .AsIChatClient(model)`, with the endpoint, headers and options below. Small, uses the SDK the project already
  has, and the spike passed. **Chosen (Jeff).**
- B. A hand-written HTTP client for the Responses stream. Full control, but we would own SSE parsing, tool-call
  assembly and reasoning items that the SDK already does.
- C. Run the Codex CLI as a subprocess. Brings its own prompts, tools and sandbox, which fight ours, and puts a
  CLI on the server.

## 5. Facts from the spike (2026-11-27, Jeff's own sign-in, by hand)

- Endpoint `https://chatgpt.com/backend-api/codex`; the SDK appends `/responses`.
- Headers: `Authorization: Bearer <access token>`, `chatgpt-account-id: <account id>`,
  `OpenAI-Beta: responses=experimental`, `originator: codex_cli_rs`.
- `ResponsesClientOptions { RetryPolicy = new ClientRetryPolicy(0) }`, as for the other providers.
- **Streaming is required.** A non-streaming request gets 400 "Stream must be set to true".
- Per call, `ChatOptions.RawRepresentationFactory` returns `CreateResponseOptions { StoredOutputEnabled = false,
  IncludedProperties = { ReasoningEncryptedContent }, ReasoningOptions = { ReasoningSummaryVerbosity.Auto } }`.
- Our own `Instructions` (system prompt) are accepted.
- A tool call, its result, the answer and a follow-up all worked.
- Encrypted reasoning comes back as `TextReasoningContent.ProtectedData` (about 2.9 KB, with a short summary as
  its text). Sent back as an input reasoning item, it was accepted. Many steps carry no reasoning at all.
- A `response.metadata` moderation event arrives as an unknown stream event and is harmless.
- The account's models, as the Codex CLI caches them (`~/.codex/models_cache.json`), each have a `slug`,
  `context_window`, `effective_context_window_percent`, `visibility` and `supported_in_api`.
- **Not tested:** the device-code flow, token refresh, the models listing call and the usage-limit error shape.

## 6. Design

### 6.1 The provider kind

A new kind, `chatgpt-account`, beside `openai-compatible` and `echo`. It is a stored provider only (not
configurable in `appsettings`), and an org has at most one. The admin names it like any other provider
(suggested name `chatgpt`). Its address is fixed (the endpoint above) and not shown or editable.

### 6.2 Signing in (device code)

The flow is the one the Codex CLI uses for `codex login --device-auth`: ask OpenAI's auth server for a user code,
show it with the verification link, poll until the person approves, then exchange the result for an access
token, a refresh token and an id token. The builder takes the exact URLs, client id and request shapes from the
Codex CLI's source (open source), and proves them against the real server before building on them (§8).

On the Providers page:

```
 Providers
 [deepseek] [opencode-go] [+ New]

 New provider
   Kind   ( ) OpenAI-compatible   (•) ChatGPT account
   Name   [chatgpt        ]
          [ Sign in with ChatGPT ]

 → after the click:
   Go to  auth.openai.com/codex/device   and enter   ABCD-1234
   Waiting for you to approve…            [Cancel]

 → once approved:
   chatgpt — ChatGPT account
   Signed in as j…@gmail.com · Plus              [Sign in again] [Remove]
```

- The server starts the flow and holds the pending sign-in; the page polls the server, never OpenAI. The
  pending sign-in expires when OpenAI's code does, and the page then offers to start again.
- The "ChatGPT account" choice is disabled, with a short note, when the org already has one.
- "Signed in as" shows the account's email and plan, read from the id token's claims. Nothing else of the token
  is shown.
- "Sign in again" runs the same flow and replaces the tokens. "Remove" deletes the provider like any other.
- Admin only, like the rest of the Providers page.

### 6.3 Storing and refreshing tokens

- The tokens (access, refresh, id), the account id and the access token's expiry are kept encrypted with
  `ISecretProtector`, like provider keys. Plain values exist only in memory, on their way to a request.
- Before a call, if the access token is expired or about to be, it is refreshed with the refresh token, and both
  new tokens are saved. A refresh token is treated as single-use: **only one refresh may run at a time for the
  account, across every turn and every core process**; anyone who waited re-reads the saved tokens and uses the
  fresh ones instead of refreshing again.
- A 401 from the endpoint triggers one refresh and one retry of that call.
- If a refresh is refused (the sign-in was revoked or expired), the provider is marked as needing a new sign-in.
  Turns fail at once with: *"The ChatGPT account needs to be signed in again. An admin can do that on the
  Providers page."* The Providers page shows that state with "Sign in again".
- The access and refresh tokens are held secrets (`IKnownSecrets`), so they are stripped from prompts and
  tool output like provider keys (answers aren't scrubbed for keys either: the model never sees them), and every
  token a call used is scrubbed from its errors.

### 6.4 The chat client

- `CreateAsync` builds, for this kind: the Responses chat client (§5), inside a small client that makes every
  call stream (`GetResponseAsync` streams and assembles the reply, so the four non-streaming callers work
  unchanged), inside a client that supplies the per-call options (§5) and a current token, inside
  `ScrubbingChatClient`. `ReasoningReplayChatClient` is not used: it is for Chat Completions.
- `HasProviderAsync` accepts the kind.
- `ListModelsAsync` asks the account's models listing (the call the Codex CLI makes to fill its cache) and returns
  the slugs that are listed and usable through the API. On failure it reports a scrubbed error, like now.
- `ContextWindowAsync` takes the window from that listing (`context_window` scaled by
  `effective_context_window_percent`), cached as now.

### 6.5 Encrypted reasoning

- `TurnStepDecided` and `TurnStepRecord` gain the encrypted reasoning beside `Reasoning`
  (e.g. `ReasoningProtected`), kept on the same rule as now: only for a step that asked for tool calls, and only
  replayed within the live turn (`MartenConversationReader`, `PromptBuilder`). `PromptBuilder` puts it back as
  `TextReasoningContent { ProtectedData = … }` with the summary as its text.
- `SecretScrubbingChatClient` keeps `ProtectedData` when it scrubs a reasoning item's text. It cannot be scrubbed
  (OpenAI encrypted it), and it only ever goes back to the provider that produced it.
- Compaction's token estimate counts the summary text, not the encrypted blob (the blob is not prompt text the
  model reads as tokens in the same way; the builder may refine this if the reported counts disagree).
- Existing events without the field read as null; no migration.
- Other providers never produce `ProtectedData`, so nothing changes for them.

### 6.6 Errors

- The usage-limit error (its exact shape is found while building, §8) fails the turn at once, without retries,
  with: *"The ChatGPT account has reached its usage limit. It resets at 14:30."* (or "… resets in about 2 hours";
  or no time if none is given).
- Other errors go through `ErrorDecisions` as now, scrubbed.

## 7. Constraints

- Tokens follow the provider-key rules: never stored in the clear, serialized, logged or printed; `ToString()`
  of any record holding them leaves them out.
- The endpoint is not a public API: it can change without notice. Everything specific to it (URL, headers,
  options, error shapes) lives in one place so a change is a small fix.
- Same HTTP and retry stance as other providers: no SDK retries, the turn's own retry schedule.

## 8. Build-time checks (by hand, against the real service)

Before the code that depends on them:
1. The device-code flow end to end, with a fresh sign-in (not Jeff's Codex CLI tokens).
2. A refresh, and what a refused refresh returns.
3. The models listing call and its fields.
4. The usage-limit error, from the Codex CLI's source if it can't be triggered.

These checks come first in the plan, and nothing is built on them until they pass. If one finds a blocker (for
example, a second sign-in revokes the Codex CLI's session, or device-code sign-in has to be switched on in the
account first), work stops and the finding goes back to Jeff; no fallback sign-in is planned in advance
*(Claude's call)*. A check that needs someone at the ChatGPT account (approving a code, revoking a session) is a
stop-and-wait point for Jeff. Only the session this product created is ever revoked.

The checks run on Jeff's own ChatGPT account (Jeff, 2026-11-27). Check 1 also finds out whether a second sign-in
logs his Codex CLI out; if it does, he signs the CLI back in and work stops for his decision.

Jeff's `~/.codex/auth.json` may be read by hand for calls to the endpoint, never printed, and **never refreshed**:
refreshing it would rotate the token his CLI holds.

## 9. Tests (proportionate)

Credentials, persistence and concurrency are touched, so these are tested properly:
- Two calls that both find the token expired cause exactly one refresh, and both use the new token.
- A refused refresh marks the provider and gives the "sign in again" failure; no token text reaches a reason,
  log line, or API response.
- Encrypted reasoning survives event → record → prompt and is kept by `SecretScrubbingChatClient`.
- The usage-limit error gives the plain message and no retries.
- The always-streaming client returns the same reply `GetResponseAsync` would.

The device-code endpoints and the live endpoint are faked in tests; the real ones are checked by hand (§8).

## 10. Left to the builder

- Where the tokens live (on `StoredProvider` or a document of their own) and how the one-refresh-at-a-time rule
  is enforced, as long as it holds across processes.
- How the pending device-code sign-in is held, and the polling intervals.
- How soon before expiry a token is refreshed.
- The exact component split for 6.4.
