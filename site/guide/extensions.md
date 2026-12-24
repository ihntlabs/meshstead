# Plugins, Extension Packs & MCP

Meshstead keeps its core lean by treating integrations, skill packs, and interactive widgets as **opt-in, out-of-process capabilities** rather than untrusted code running inside `core`.

## First-party opt-in modules (`IMeshsteadPlugin`)

Built-in modules ship disabled by default (`DefaultEnabled = false`) and stay hidden from UI menus, agent prompts, OAuth catalogs, and personal connection settings until an admin enables them in **Admin → Integrations & Bots**:

- **Home Assistant (`home_assistant`)** — smart home state and services, with sensitive domains (`lock`, `alarm_control_panel`, `cover`, `valve`, `siren`, `shell_command`, etc.) always requiring per-call human approval.
- **GitHub (`github`)** — OAuth connection, repository tools, and Smart-HTTP/API token custody.
- **Mail & Calendar (`mail_calendar`)** — standards-first JMAP, IMAP, CalDAV, and Google Mail/Calendar with read-only/draft-only mail modes and full email body display on approval cards.

An idempotent startup migration (`PluginOptInUpgradeInitialData`) preserves active pre-opt-in configurations on upgraded installs.

## Portable Extension Packs (`MCP + SKILL.md + mcp-app`)

Install portable `.zip` extension packs under **Admin → Integrations & Bots → Plugins & MCP**:

- Manifest: `plugin.json` (or `.claude-plugin/plugin.json`) + optional `mcp.json` / `.mcp.json` + `skills/` (`agentskills.io` `SKILL.md` files) + optional OAuth 2.1 presets and SEP-1865 `mcp-app` widgets.
- Curated starter catalog includes **`linear`**, **`notion`**, **`playwright`**, and **`context7`**.
- **Pre-install capability disclosure** lists declared env/secret bindings, network endpoints, `stdio` commands, and bundled `scripts/` before you enable a pack.
- **Sandboxed dry-run vetting** lets you inspect untrusted third-party packs inside a disposable sandbox (decoy env, blocked egress) before enabling them.

## MCP servers & live controls

Meshstead supports both **Streamable HTTP** and persistent **`stdio`** MCP servers:

- **MCP OAuth 2.1** — built on the modular `IOAuthConnectionKind` / `IOAuthAppCatalog` seam with lazy single-flight token auto-refresh (`ConnectionTokenRefresher`).
- **Per-tool live enable/disable toggles** — toggle individual MCP tools without restarting `core`.
- **Self-healing reconnect** — exponential backoff for flaky servers.
- **`trust: untrusted` mode** — forces human approval on every tool call (including read-only tools) and applies invisible-Unicode sanitization on outputs.
- **MCP Elicitation** — schema-validated input forms rendered inline in chat.

## Structured UI cards (`ui-card` v1) & SEP-1865 `mcp-app` widgets

- **`ui-card` v1** — declarative inline cards emitted via `render_card` or MCP `application/vnd.meshstead.card+json` (metrics, key-value, tables, status lists, callouts, sanitized markdown, safe follow-up actions, `cardKey` in-place superseding, 16 KiB cap, and `IKnownSecrets` scrubbing).
- **`mcp-app` v1 (SEP-1865)** — interactive `ui://` widgets rendered in an opaque `sandbox="allow-scripts"` iframe with char-0 CSP injection, dual-origin sanitization, click-to-load shields on untrusted servers, theme-synced JSON-RPC `postMessage` bridge, and Wall-1 host-confirmed `tools/call`.

## Inbound webhooks

Trigger Arrival Jobs from external tools (GitHub, Linear, CI, custom scripts) via org-scoped HMAC-signed webhooks:

```text
POST /api/webhooks/{slug}
```

Inbound webhooks verify timestamped signatures with replay protection and respect the unattended code-ship guard floor by default.
