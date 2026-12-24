# `meshstead-node` (Local Device & `--clone` Isolation)

`meshstead-node` is an optional, single-binary NativeAOT companion (with a Tauri 2 desktop tray app in `node-app/`) that connects **outbound** over WebSocket to your Meshstead server (`/hubs/node`).

Use it to let private 1-on-1 agents work on local Git repos, run approved local commands, capture screenshots, drive opt-in desktop apps, or bridge a remote Meshstead server to your home LAN.

If you never pair a device, zero extra containers, env vars, or proxy rules are needed, and all `device_*` tools stay hidden.

## Security model (three walls)

1. **Wall 1 — Private 1-on-1 rooms only (server-enforced):** `device_*` tools are offered and executable strictly inside your own `RoomKind.Private` room. Shared rooms, unattended jobs, board cards, webhooks, and `delegate_task` subagents are hard-blocked. Device tokens (`msn_...`) use an isolated `NodeDevice` auth scheme that cannot access `/api/*` or `/hubs/chat`.
2. **Wall 2 — Local `policy.json` (device-enforced):** Your machine owns `~/.config/meshstead-node/policy.json` (`0600` in a `0700` dir; `%APPDATA%\meshstead-node\policy.json` on Windows). Loosened Unix permissions fail closed to `Off`. Defaults: **`files: Ask`**, **`shell: Off`**, **`screen: Off`**, **`cua: Off`**.
3. **Wall 3 — Clean env & secret scrubbing:** `device_exec` uses a minimal env allowlist (plus explicit `allowedEnv` entries), never accepts server Vault `secrets` parameters, and scrubs outputs before leaving your device.

## Install

### Prebuilt NativeAOT binaries (recommended)

```bash
# macOS / Linux (installs to ~/.local/bin)
curl -fsSL https://raw.githubusercontent.com/jeffcj/meshstead-releases/main/scripts/install-node.sh | sh
```

```powershell
# Windows PowerShell (installs to %LOCALAPPDATA%\meshstead-node\bin)
irm https://raw.githubusercontent.com/jeffcj/meshstead-releases/main/scripts/install-node.ps1 | iex
```

Downloads verify SHA-256 checksums against `SHA256SUMS.txt`. Platform archives (`linux-x64`, `linux-arm64`, `osx-arm64`, `win-x64`, `win-arm64`) are also available directly from GitHub Releases.

### Build from source

```bash
./scripts/build-node.sh   # requires .NET 10 SDK (+ clang & zlib1g-dev on Linux)
```

## Pair your device

1. Open **Settings → Devices** in Meshstead and click **Generate pairing command** (single-use 5-minute code).
2. Run the command in your terminal:

```bash
meshstead-node pair https://your-meshstead.example.com --code MSN-XXXX-YYYY --name "Work Laptop"
```

Tokens are stored in your OS keychain (`secret-tool` on Linux, macOS Keychain, Windows DPAPI) with automatic `0600` `credentials.json` fallback on headless machines (`MESHSTEAD_NODE_DISABLE_KEYCHAIN=1`).

## Isolated Git clone mode (`--clone`)

To let agents work on a local repository **without ever touching your live working tree or uncommitted edits**, launch the daemon with `--clone` (or `MESHSTEAD_NODE_CLONE_ONLY=1`):

```bash
meshstead-node run --clone
```

What `--clone` guarantees:

- Creates isolated clones (`git clone --no-hardlinks --local`) strictly under `~/.local/share/meshstead-node/clones/<slug>`.
- Hard-refuses direct folder access and Git worktree access (`CloneOnly=true`), and blocks symlink escapes out of the clones directory.
- Surfaces a **Local Git Clone · Untouched working tree** option in the chat workspace switcher with a 1-click copyable `git fetch` command so you can review and merge agent branches on your own terms.

## Configure local policy

```bash
meshstead-node policy show
meshstead-node policy set-files allow-in-roots
meshstead-node policy add-root my-project ~/src/my-project
meshstead-node policy set-shell ask
meshstead-node policy set-screen ask      # opt-in device_screenshot
meshstead-node policy set-cua lease       # opt-in device_cua (1-15m window)
meshstead-node policy set-prompts on      # native OS approval dialogs
```

Restart `meshstead-node` after editing `policy.json` (the daemon loads an immutable snapshot at startup).

## Run as a background service

```bash
meshstead-node service install            # systemd --user, launchd, or Task Scheduler
meshstead-node service install --print-only
meshstead-node service status
meshstead-node service uninstall
```

Manage pending `Ask` approvals from any terminal:

```bash
meshstead-node approve list
meshstead-node approve <approval-id>
meshstead-node approve <approval-id> --deny
```

## Desktop CUA & Local App MCP Co-Creation

- **`device_cua` (`cua-driver` MCP):** Opt-in window-level desktop control with Set-of-Marks vision feedback, `delivery_mode: "background"` default (avoids stealing focus), time-boxed leases (1–15 min, instant `meshstead-node cua revoke` or chat **Pause** kill-switch), and hard-blocked password managers / OS auth prompts.
- **Local App MCP presets:** Host local `stdio` or loopback HTTP MCP servers (`blender`, `godot`, `unity`, `freecad`, `ableton`, or custom) projected as `device_mcp_<slug>_<tool>` inside private 1-on-1 chats:

```bash
meshstead-node mcp presets
meshstead-node mcp add blender
meshstead-node mcp doctor blender
meshstead-node mcp set-posture blender lease
```

## Headless profiles: `lan-bridge` & `workspace-host`

- **`--profile lan-bridge`** (Pi, NAS, `deploy/bridge/` Compose, or `deploy/ha-addon/` Home Assistant Add-on): reaches Home Assistant and local-network MCP servers over outbound `/hubs/node` with zero inbound firewall ports. Desktop capabilities (`files`/`shell`/`screen`/`cua`) are permanently locked `Off`, and sensitive Home Assistant domains always require per-call human approval.
- **`--profile workspace-host`**: org-scoped headless runner hosting shared-room `r-*` workspaces and org-shared `wh-*` ACP agents, with desktop capabilities permanently locked `Off`.

See [External Agents (ACP & A2A)](/guide/external-agents) for connecting CLI coding agents and remote peers.
