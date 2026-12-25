# What is Meshstead?

Meshstead is a self-hosted, multi-user server for AI agents. It gives households and small teams private 1-on-1 agent chats alongside shared rooms, while keeping user permissions, command execution, and API credentials in separate boundaries.

![Meshstead chat room with live workspace preview](/screenshots/hero-chat-preview-garden-light.png)

## Who runs it

- **Households and families:** One server with separate logins, private 1-on-1 chats, shared lists, calendars, and optional Home Assistant control.
- **Small engineering and creative teams:** Shared rooms, Kanban work boards, isolated Git workspaces, and live web previews.
- **Self-hosters:** API keys, OAuth tokens, and Vault secrets stay inside the core server, out of reach of agent sandboxes and prompt instructions.

## Three security walls

Prompt instructions break. Meshstead enforces user boundaries, command isolation, and secret custody in code and separate processes:

1. **Identity and scope (`core`):** Per-person WebAuthn passkeys, passwords, or OIDC/SSO; private 1-on-1 rooms separate from shared rooms; audience-scoped memory and search; and per-person approval authority for sensitive actions.
2. **Execution isolation (`sandbox` and `meshstead-node`):** Agents never run commands on the host OS or inside `core`. Use Cloud Hypervisor KVM microVMs on Linux `x86_64`, container workspaces everywhere else, or isolated local Git clones with `meshstead-node run --clone`.
3. **Credential custody (`core`):** Provider keys, Vault secrets, Git credentials, and OAuth refresh tokens stay inside `core`. Sandboxed commands receive placeholder tokens that get swapped in only on approved outbound HTTPS hosts.

See [Security Model](/deploy/security) and [Architecture](/reference/architecture) for implementation details.

## Quickstart locally, harden for the internet

Meshstead starts with one Docker Compose command and no `.env` file (`deploy/compose.quickstart.yaml`), using container workspaces on any host where Docker runs.

When you are ready to expose Meshstead on the public internet, [`deploy/setup.sh`](/deploy/hardened) configures Caddy HTTPS, external host key custody (`/etc/meshstead/keys/kek`), nightly backups, and optional Cloud Hypervisor KVM microVMs.

## Bring any model

Mix cloud providers (such as Anthropic, OpenAI, and Google Gemini) with local servers (Ollama, LM Studio, or any OpenAI-compatible endpoint). You can run routine turns on a fast local model first and escalate to a larger model only when checks fail. See [Models & Routing](/guide/models-and-routing).

## Persistent Meshstead Apps

Open the **Apps** dashboard (`/apps`) to build and share focused mini-apps with an agent, such as household trackers, planners, calculators, and status dashboards. Agents can develop multi-file HTML, CSS, and JavaScript projects in a workspace and bundle them (`<= 5 MiB`) into an offline sandboxed `srcdoc` iframe (`connect-src 'none'`), so they work out of the box on `localhost`, raw LAN IPs, Tailscale, and custom domains with no extra DNS or certificate setup. Each app gets an isolated SQLite database (`256 MiB` by default), photo and file storage (`500 MiB`, `250` files, `<= 15 MiB`/file by default; configurable via `Meshstead:Apps:*` / `Meshstead__Apps__*`), a JSON key-value store, and read/add access to your Shared Lists, with sharing scoped to just yourself, a group, or everyone on the server. Apps are built for local-first trackers and dashboards rather than custom server backends, public unauthenticated websites, or enterprise CRMs.

## Next steps

- [Quickstart](/guide/quickstart): launch Meshstead locally and open your setup link.
- [Spaces & Privacy](/guide/spaces-and-privacy): how private chats, shared rooms, boards, and memories are scoped.
- [Workspaces & Sandbox](/guide/workspaces): container, microVM, local `--clone`, and SSH execution targets.
- [Messaging Channels](/guide/channels) and [Channel Bridges (`bridge-v1`)](/guide/channel-bridges): connect Telegram, Discord, Slack, or custom HTTP bridges.
- [Harness Design & Research](/reference/harness-design): how context budgets, caching, loop guards, verification hooks, and routing work under the hood.
