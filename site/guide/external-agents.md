# External Agents (ACP & A2A)

Meshstead can act as your unified home for both built-in agents and external agents running on your machine, on a dedicated org runner, or across HTTP via **A2A v1.0**.

## Bridged CLI agents over stdio ACP

Connect local CLI coding agents over the **Agent Client Protocol (ACP)** using `meshstead-node`:

- Supported presets: `claude-code`, `hermes`, `codex`, `gemini-cli`, `opencode`, `copilot`, and `custom`.
- Live streaming plans, inline permission cards, and Wall-1 isolation:
  - Personal `acp-*` agents stay strictly inside your **private 1-on-1 rooms**.
  - Org-shared `wh-*` agents run on headless `meshstead-node --profile workspace-host` nodes with admin-controlled room, board, job, and subagent scoping.

### Per-turn ephemeral Meshstead MCP

When an ACP agent runs a turn, Meshstead can expose a short-lived loopback MCP endpoint (`127.0.0.1:0` Streamable HTTP) with:

- Constant-time bearer authentication
- Strict 18-tool allowlist and 24-call per-turn budget
- `IKnownSecrets` output scrubbing
- Inline structured card rendering (`render_card` → `TurnPartAdded`)

## Remote HTTP A2A v1.0 peers

Connect remote agent services implementing the **Agent2Agent (A2A) v1.0** protocol as `ExternalA2a` agents:

- Automatic **Agent Card** discovery
- SSRF-hardened `GuardedConnector` transport with cross-origin RPC guards
- Streaming SSE (`message/stream`) with automatic `message/send` fallback
- Multi-turn `contextId` continuity and `tasks/cancel` support
- Wall-3 `SecretBox` token custody so bearer tokens never leave `core`

## Agentless `ssh://` workspaces

Alongside `meshstead-node`, Meshstead can run workspace commands on an existing Linux server over SSH (`SshWorkspaceTarget`) without installing any daemon:

- Zero-disk in-memory `draft-miller-ssh-agent` socket auth
- TOFU `ssh-keyscan` host-key pinning
- `GuardFloor` + DNS-pinning SSRF protections
- Personal and org-scoped targets
- Live previews tunneled over `ssh -W`

See [Workspaces & Sandbox](/guide/workspaces) and [`meshstead-node`](/guide/meshstead-node) for how these fit inside Wall 1 and Wall 2.
