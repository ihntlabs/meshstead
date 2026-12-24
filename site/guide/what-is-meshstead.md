# What is Meshstead?

Meshstead is an open-source, self-hosted, multi-user home for AI agents. It is built for **households, families, and small teams** who want everyone to have their own account, private 1-on-1 agent chats, and shared rooms — without giving up privacy boundaries, credential custody, or workspace isolation.

![Meshstead chat room with live workspace preview](/screenshots/hero-chat-preview-garden-light.png)

## Who Meshstead is for

- **Households & families** running one server for multiple people with private personal chats, shared lists, calendars, and optional Home Assistant control.
- **Small engineering & creative teams** coordinating people and specialist agents across Kanban work boards, isolated Git workspaces, and live previews.
- **Self-hosters who care about real boundaries** — keeping LLM keys, OAuth tokens, and Vault secrets out of agent sandboxes and enforcing access rules in code instead of prompts.

## Core ideas

### Three structural security walls

Rather than relying on system prompts to keep data safe, Meshstead separates concerns across three structural walls:

1. **Identity & Scope (`core`)** — Per-person WebAuthn passkeys, passwords, or OIDC/SSO; private 1-on-1 rooms vs. shared rooms; audience-scoped memory and `session_search`; and per-person `ApprovalAuthority`.
2. **Execution Isolation (`sandbox` & `meshstead-node`)** — Agents never execute commands on the host OS or inside `core`. Use Cloud Hypervisor KVM microVMs on Linux `x86_64`, isolated container workspaces everywhere else, or isolated local Git clones with `meshstead-node run --clone`.
3. **Credential Custody (`core`)** — Provider keys, Vault secrets, Git Smart-HTTP/SSH credentials, and lazy-refreshing OAuth tokens stay inside `core`. Commands receive opaque `meshstead_sec_*` placeholders injected strictly on pinned outbound hosts.

Learn more in the [Security Model](/deploy/security) and [Architecture](/reference/architecture) guides.

### Zero-config start, hardened ceiling

Meshstead starts in 60 seconds with one Docker Compose command and no `.env` file (`deploy/compose.quickstart.yaml`), using container workspaces and sensible defaults on Linux, macOS (Apple Silicon & Intel), Windows (WSL2), ARM64, and non-KVM VPSes.

When you are ready to put Meshstead on the public internet, [`deploy/setup.sh`](/deploy/hardened) layers on automatic Caddy HTTPS, external host key custody (`/etc/meshstead/keys/kek`), nightly backups, and optional Cloud Hypervisor KVM microVMs.

### Slim harness, bring-any-model

The `v0.1.0` agent harness trims the platform prompt (`PlatformPrompt`) to `<= 1,500` tokens and starter agent baselines to `<= 4,500` tokens, folding large toolsets behind deferred `tool_search`. You can mix cloud models (Anthropic, OpenAI, Google Gemini, OpenRouter, DeepSeek, Groq, Mistral, xAI) with local models (Ollama, LM Studio) and enable [local-first verification-gated routing](/guide/models-and-routing).

## Next steps

- [Quickstart in 60 seconds](/guide/quickstart) — launch Meshstead locally and open your setup link.
- [Spaces & Privacy](/guide/spaces-and-privacy) — how private chats, shared rooms, boards, and memories are scoped.
- [Workspaces & Sandbox](/guide/workspaces) — container, microVM, local `--clone`, and SSH execution targets.
- [Messaging Channels](/guide/channels) and [Channel Bridges (`bridge-v1`)](/guide/channel-bridges) — chat from anywhere.
