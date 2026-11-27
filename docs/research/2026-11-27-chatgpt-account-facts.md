# ChatGPT-account provider — facts

For `docs/superpowers/plans/2026-11-27-chatgpt-account-provider.md`, Task 1. From the Codex CLI's source
(github.com/openai/codex, `main` at `1a1f005`, 2026-11-27) unless marked **live**. Live checks are filled in as they
run.

## Sign-in by device code (`codex-rs/login/src/device_code_auth.rs`, `server.rs`, `oauth/client.rs`)

- Issuer `https://auth.openai.com`. Client id `app_EMoamEEZ73f0CkXaXp7hrann` (`auth/manager.rs:1897`).
- **Start:** `POST https://auth.openai.com/api/accounts/deviceauth/usercode`, JSON `{"client_id": "<id>"}`.
  Answer: `device_auth_id`, `user_code` (alias `usercode`), `interval` (seconds, **as a string**).
- **Shown to the person:** `https://auth.openai.com/codex/device` and the user code; the CLI says it expires in 15 minutes.
- **Poll:** `POST https://auth.openai.com/api/accounts/deviceauth/token`, JSON `{"device_auth_id", "user_code"}`, every
  `interval` seconds. 403 or 404 = still waiting. 2xx = approved, answer `{authorization_code, code_challenge,
  code_verifier}`. Anything else = failed. The CLI gives up after 15 minutes.
- **Exchange:** `POST https://auth.openai.com/oauth/token`, form-encoded: `grant_type=authorization_code`, `client_id`,
  `code=<authorization_code>`, `redirect_uri=https://auth.openai.com/deviceauth/callback`, `code_verifier`.
  Answer: `id_token`, `access_token`, `refresh_token`.

## Refresh (`auth/manager.rs:1810-1895`)

- `POST https://auth.openai.com/oauth/token`, **JSON**: `{"grant_type": "refresh_token", "client_id", "refresh_token"}`
  (the CLI also sends an optional `refresh_reason`). Answer: `id_token`, `access_token`, `refresh_token`, each optional.
- Refused: error codes `refresh_token_expired`, `refresh_token_reused` (a refresh token is **single-use**: reusing one
  is an error), `refresh_token_invalidated` (revoked); a 400 `invalid_grant` is treated the same.

## Token claims (`token_data.rs`)

- id token: `email` (or `https://api.openai.com/profile`.`email`); `https://api.openai.com/auth`.`chatgpt_plan_type`
  and `.chatgpt_account_id`.
- Access token expiry: the JWT's `exp`.

## Models (`codex-api/src/endpoint/models.rs`)

- `GET {codex base}/models?client_version=<version>`, same auth headers as `/responses`. Answer `{ "models": [...] }`,
  items as in `~/.codex/models_cache.json` (`slug`, `visibility`, `supported_in_api`, `context_window`,
  `effective_context_window_percent`). The local cache was written by client version `0.171.0`.

## Usage limit (`codex-api/src/api_bridge.rs:229-262`, `error.rs:95`)

- HTTP 429, body `{"error": {"type": "usage_limit_reached", "resets_at": <unix seconds>, "plan_type", "limit_window_minutes"}}`.
- In-stream terminal errors (`response.failed` / `error` events) carry `error.code`; recognised codes include
  `insufficient_quota`, `usage_not_included`, `server_is_overloaded`. The CLI does not look for `usage_limit_reached`
  inside a stream, so the plan's in-stream check is a safety net, not a known shape.

## Live checks (2026-11-27, Jeff's account, a throwaway device-code session, since revoked)

- [x] **Device-code sign-in end to end; the Codex CLI stays signed in.** The start answer also has `expires_at`. A
  Cloudflare 503 (`cf_service_unavailable`) can come back while polling: treat any 5xx as still waiting. Exchange
  answer keys: `access_token`, `earliest_refresh_at`, `expires_in`, `id_token`, `refresh_token`, `scope`,
  `token_type`. Access token lifetime about **10 days** (864,000 s). Claims as above; plan seen: `prolite`. After the
  second sign-in, `codex login status` and a prompt in the CLI still worked.
- [x] **Models listing:** 200, 12 models. `visibility` is `list` or `hide`; `effective_context_window_percent` was
  absent on every item (treat absent as 100). Context windows 272,000 or 500,000.
- [x] **One refresh rotates the refresh token** (new value, same answer keys as the exchange).
- [x] **Reusing the previous refresh token right after a refresh was *accepted* (200, a fresh pair).** So there is a
  grace window for reuse, contrary to what `refresh_token_reused` suggests. Don't depend on it: the single-flight
  refresh design stays, and the window just makes a lost race less harmful.
- [x] **Revoke:** `POST https://auth.openai.com/oauth/revoke`, JSON `{token: <refresh>, token_type_hint:
  "refresh_token", client_id}` → 200 `{"message": "success", ...}` (Codex's logout, `auth/revoke.rs`). It ends the whole
  session: afterwards the access token gets 401 `{"error": {"code": "token_revoked", ...}}` from the Codex endpoint, and
  refreshing with either the current or the previous refresh token gets **401** `{"error": {"type":
  "invalid_request_error", "code": "refresh_token_invalidated"}}`. Jeff's Codex CLI still answered after
  this revoke (`codex exec`), so revoking our session leaves his alone. Not yet checked: whether revoking one of our
  sessions leaves a newer session of ours alive (plan Task 8, Step 2a). Removing a ChatGPT provider should call this.
- [x] **System prompt (5a), with the CLI's own access token, model `gpt-6-luna`:** a `role: system` input message is
  refused, **HTTP 400 "System messages are not allowed"**. Top-level `instructions` works, and so does a `role:
  developer` input message with `instructions: ""`. So the client must lift system messages into `instructions` (MEAI
  sends them as input items).
- [x] **Reasoning replay (5b), `store: false`, `include: ["reasoning.encrypted_content"]`:** replaying the reasoning
  item with its `id` and `encrypted_content` is accepted, and so is replaying it without the `id`. Whether the model
  "remembers" across the replay was noisy over three runs (recall seen once with the id and once without), so recall
  can't choose between the two; keep the id, as Codex and MEAI do. A trivial prompt sometimes returns no reasoning item
  at all, so the zero-item case is normal.

The probe that ran these is throwaway and not committed. One slip during the checks: on the reuse call, the probe's
fallback printed the first 1,500 characters of a success body, which included the header and part of the payload of
the throwaway session's access token (cut off before the signature, so not a usable token), with the account's
identity claims. The session was revoked straight away (above), and the probe was changed to print only the shape of
a body (keys and types, never values).

## Hand check of the branch (plan Task 8, 2026-11-27, Jeff's account)

Run through a throwaway harness that calls the branch's own classes (`ChatGptAuth`, `ChatGptAccounts`,
`OpenAiCompatibleClientFactory`, `ChatGptChatClient`) on a throwaway Postgres; the web UI's passkey sign-in can't be driven
over HTTP, and the UI and endpoints are covered by tests.

- [x] Device-code sign-in through `ChatGptAuth` + `CompleteSignInAsync`: stored; plan `prolite`.
- [x] Models listing through the factory: 10 listed models (hidden ones dropped), windows 272,000 / 500,000.
- [x] A turn with a tool call, then the second step with the tool result: accepted, answered (`gpt-6-luna`, `gpt-6.2-sol`).
  System prompt as `instructions` and a later system note as a developer message: accepted.
- [x] Encrypted reasoning: `gpt-6.2-sol` returned one reasoning item (id, summary, blob); replayed on step 2 with the tool
  history: accepted. `gpt-6-luna` returned no reasoning on that prompt (adaptive): nothing to replay, nothing breaks.
- [x] Forced refresh (as after a 401): rotated and saved; the next turn ran on it.
- [x] Re-sign-in on the same provider revoked the first session after the commit; the new session still answered; the
  Codex CLI still answered.
- [x] Removing the provider revoked its session; the Codex CLI still answered.
