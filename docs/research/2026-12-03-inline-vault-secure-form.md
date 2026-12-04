# Inline Vault / Secure Form Credential UX (Captured for Later)

> Captured from user feedback on 2026-12-03 (Grokbot DirectAdmin login flow).

## Observed UX Flow

1. **Clear trust framing before prompting:** The agent explains in plain language what is about to happen: *"Your password gets stored encrypted and is only filled into the page when it's needed, so I never see it."*
2. **Inline chat card (`Vault · Secure form`):** Instead of sending the user to a separate Settings/Secrets page or asking them to paste a password into chat, an inline card (`Sign in to <Service>`) renders directly inside the conversation stream and updates in place to `✓ Submitted` upon completion.
3. **LLM-blind continuation & live status:** Once submitted, the agent receives only a confirmation and an opaque vault handle (*"Thanks, your login is saved in your vault. I'm signing in now and taking a look around the panel before I change anything."*) and surfaces live execution progress (*"Filling the login form"*).

## Meshstead Architecture Mapping (Future Phase 5 / UX Enhancement)

- **Wall 3 (Credential Custody Wall) & Sealed Secrets:**
  - The inline form submits directly from the browser UI to a dedicated Wolverine HTTP endpoint in `core`, encrypted with `SecretKey` and scoped under the submitting person's `ApprovalAuthority`.
  - Plaintext usernames/passwords never enter the LLM prompt, tool arguments, chat transcript, or Marten event stream.
- **Origin-Bound Blind Fill (Playwright / Browser & Tools):**
  - The agent passes an opaque `vault_ref` (never the secret value) to a blind-fill browser/tool action.
  - `core` or the browser runner verifies the active page origin matches the credential's allowed origin(s), injects the credentials directly into the target inputs, and redacts/masks secret values from DOM snapshots and tool outputs.
- **Consistent In-Flow Chat UI:**
  - Follows the same inline-card pattern as Meshstead's passkey re-auth and `network_allow_endpoints` approval cards so users never have to leave chat for **Settings → Secrets**.
