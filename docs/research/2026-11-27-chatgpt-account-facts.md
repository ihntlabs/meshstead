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

## Live checks

- [ ] Device-code sign-in end to end; does the Codex CLI stay signed in?
- [ ] Models listing.
- [ ] One refresh; the old refresh token is refused afterwards.
- [ ] Refused refresh after revoking this session.
- [ ] System prompt as a system message vs `instructions`.
- [ ] Reasoning replay with and without the item id.
