# `meshstead-node` — Local Device Bridge

`meshstead-node` is an optional, single-binary companion app you run on your own laptop or workstation. It connects *outbound* over WebSocket to your Meshstead server (`/hubs/node`), letting your agents work with local files, run local commands, capture screenshots, or control opt-in desktop windows (`device_cua`) **strictly inside your private 1-on-1 chats**.

If you never pair a device, nothing changes on your server: zero extra containers, zero extra environment variables, zero reverse-proxy rules, and all `device_*` tools stay hidden from agent prompts.

---

## Security Model (Three Walls)

1. **Wall 1 — Private 1-on-1 rooms only (server-enforced):**
   - `device_*` tools are offered and executable **only** in your own active `RoomKind.Private` room with you as the sole member and direct initiator.
   - Shared rooms, unattended jobs, board cards, webhooks, and `delegate_task` subagents are hard-blocked at three layers (`DecideNextHandler`, tool gate, and `NodeHub` dispatch).
   - Device tokens (`msn_...`) use an isolated `NodeDevice` auth scheme (`Authorization: Bearer msn_...` header only) that cannot access `/api/*` or `/hubs/chat`.
   - Org administrators can disable personal devices org-wide at any time in **Settings → Organization**.
2. **Wall 2 — Unbypassable local `policy.json` (device-enforced):**
   - Your machine owns `~/.config/meshstead-node/policy.json` (`0600` in a `0700` directory; `%APPDATA%\meshstead-node\policy.json` on Windows). If permissions are loosened on Unix, the daemon fails closed to `Off`.
   - Defaults are conservative: **`files: Ask`**, **`shell: Off`**, **`screen: Off`**, **`cua: Off`**.
   - Filesystem roots (`/`, `C:\`), `$HOME`, credential stores (`~/.ssh`, `~/.gnupg`, `~/.aws`, `~/.kube`, OS keychains, `~/.config/meshstead-node`), dotfiles (`.env*`, `.netrc`, `.npmrc`), and persistence hooks (`.git/hooks/**`, `.git/config`, shell rc files, `systemd`/`LaunchAgents`) are protected against silent reads/writes and symlink TOCTOU swaps.
3. **Wall 3 — Clean environment & secret scrubbing:**
   - `device_exec` runs with a minimal environment allowlist (plus optional `allowedEnv` entries you explicitly permit) and never accepts server Vault/UserSecret `secrets` parameters.
   - Tool outputs and errors are scrubbed before leaving your device.

---

## 1. Install

### Quick Install One-Liners (Recommended)

Downloads the NativeAOT binary for your platform from **GitHub Releases** (`https://github.com/jeffcj/meshstead-releases/releases`), verifies its SHA-256 checksum against `SHA256SUMS.txt`, and installs `meshstead-node` onto your `PATH`:

```bash
# macOS / Linux (installs to ~/.local/bin)
curl -fsSL https://raw.githubusercontent.com/jeffcj/meshstead-releases/main/scripts/install-node.sh | sh
```

```powershell
# Windows PowerShell (installs to %LOCALAPPDATA%\meshstead-node\bin)
irm https://raw.githubusercontent.com/jeffcj/meshstead-releases/main/scripts/install-node.ps1 | iex
```

Pin a specific release tag with `MESHSTEAD_NODE_VERSION=node-v0.4.0` (or `--version node-v0.4.0` / `-Version node-v0.4.0`).

### Manual Prebuilt NativeAOT Binaries

Download the archive for your platform directly from **GitHub Releases** (`https://github.com/jeffcj/meshstead-releases/releases` — `linux-x64`, `linux-arm64`, `osx-arm64`, `win-x64`, `win-arm64`), verify its checksum against `SHA256SUMS.txt`, and place `meshstead-node` (or `meshstead-node.exe`) on your `PATH`.

```bash
# Example (Linux x64)
tar -xzf meshstead-node-<version>-linux-x64.tar.gz
install -m 0755 meshstead-node ~/.local/bin/meshstead-node
```

### Build From Source

Requires the .NET 10 SDK (and `clang` + `zlib1g-dev` on Linux for NativeAOT):

```bash
./scripts/build-node.sh
```

---

## 2. Pair Your Device

1. Open Meshstead in your browser and go to **Settings → Devices**.
2. Click **Generate pairing command** (creates a single-use 5-minute code).
3. Run the command in your terminal:

```bash
meshstead-node pair https://your-meshstead.example.com --code MSN-XXXX-YYYY --name "Work Laptop"
```

### Token Custody (OS Keychain + `0600` Fallback)

`meshstead-node` automatically stores the `msn_...` token using your OS secret store when available:

| Platform | Default Custody | Automatic Fallback |
|---|---|---|
| **Linux** | `secret-tool` (libsecret / Freedesktop Secret Service) | `credentials.json` (`0600`) when headless or no D-Bus session |
| **macOS** | macOS Keychain (`security`) | `credentials.json` (`0600`) |
| **Windows** | Windows DPAPI (`CryptProtectData`, current-user scope) | `credentials.json` |

Set `MESHSTEAD_NODE_DISABLE_KEYCHAIN=1` to force `0600` file storage on headless servers. Run `meshstead-node unpair` to clear local credentials (and click **Revoke** in **Settings → Devices** to invalidate the token server-side).

---

## 3. Configure Local Policy (`policy.json`)

```bash
# View current policy
meshstead-node policy show

# File access: off | ask | allow-in-roots
meshstead-node policy set-files allow-in-roots
meshstead-node policy add-root ~/src/my-project

# Local shell commands (device_exec): off | ask | allow
meshstead-node policy set-shell ask
meshstead-node policy allow-env GOPATH

# Opt-in screen capture (device_screenshot): off | ask | allow (default: off)
meshstead-node policy set-screen ask

# Opt-in desktop CUA control (device_cua): off | ask | lease (default: off)
meshstead-node policy set-cua lease
meshstead-node policy set-cua-lease-minutes 10
meshstead-node policy allow-cua-app "Notes"
meshstead-node policy deny-cua-app "Slack"

# Toggle native OS approval dialogs (macOS osascript, Windows/WSL2 MessageBox, Linux zenity)
meshstead-node policy set-prompts on
```

Restart the daemon after changing `policy.json` (the running daemon loads an immutable snapshot at startup).

---

## 4. Run Interactively or as a Background Service

### Foreground

```bash
meshstead-node run
```

In another terminal, check status or respond to pending `Ask` approvals:

```bash
meshstead-node status
meshstead-node approve list
meshstead-node approve <approval-id>
meshstead-node approve <approval-id> --deny
```

### Background Service (`systemd --user`, `launchd`, Windows Task Scheduler)

```bash
# Install and start on login
meshstead-node service install

# Inspect the generated unit/plist/XML without modifying the OS
meshstead-node service install --print-only

# Check service status
meshstead-node service status

# Stop and remove the service
meshstead-node service uninstall
```

| Platform | Service Target |
|---|---|
| **Linux** | `~/.config/systemd/user/meshstead-node.service` (`systemctl --user`) |
| **macOS** | `~/Library/LaunchAgents/dev.meshstead.node.plist` (`launchctl`) |
| **Windows** | Scheduled Task `MeshsteadNode` (`schtasks.exe`, current user logon) |

---

## 5. Available Device Tools

Once your device is online and unpaused in a private 1-on-1 chat, agents can use only the tools allowed by your local posture:

| Tool | Required Local Posture | Description |
|---|---|---|
| `device_status` | Any non-`Off` posture | Reports OS, arch, coarse posture, and allowed roots |
| `device_list_files` | `files: Ask` or `AllowInRoots` | Lists files/subdirectories (omitting hard-denied secrets) |
| `device_read_file` | `files: Ask` or `AllowInRoots` | Reads paged UTF-8 text files (256 KB cap, scrubbed) |
| `device_edit_file` | `files: Ask` or `AllowInRoots` | Exact search-and-replace edit with TOCTOU/`O_NOFOLLOW` protection |
| `device_write_file` | `files: Ask` or `AllowInRoots` | Writes UTF-8 text files (256 KB cap) |
| `device_exec` | `shell: Ask` or `Allow` | Runs local shell commands with process-group teardown and clean env |
| `device_screenshot` | `screen: Ask` or `Allow` *(opt-in)* | Captures a PNG (`screencapture`, `grim`/`scrot`/`gnome-screenshot`, or PowerShell `CopyFromScreen`), strictly validates PNG magic bytes, and attaches it privately (`Scope.Person`) |
| `device_cua` | `cua: Ask` or `Lease` *(opt-in)* | Window-level desktop automation via local `cua-driver` MCP (`list_windows`, `capture`, `click`, `double_click`, `right_click`, `type`, `press_key`, `hotkey`, `scroll`, `wait`, `revoke_lease`) with Set-of-Marks vision feedback |

Use the **Device pill** in your private chat header (or **Settings → Devices**) to **Pause**, **Resume**, **Rename**, or **Revoke** a device immediately.

---

## 6. Opt-In Desktop CUA (`device_cua` + `cua-driver`)

`device_cua` bridges your private 1-on-1 agent to a local [`cua-driver`](https://cua.ai) MCP process on your machine so the agent can inspect windows, see Set-of-Marks screenshots, and interact with desktop applications without stealing your mouse or keyboard focus.

### Prerequisites & Setup

1. **Install `cua-driver`** on your workstation:

   ```bash
   # macOS / Linux
   curl -fsSL https://cua.ai/driver/install.sh | sh
   ```

   ```powershell
   # Windows PowerShell
   irm https://cua.ai/driver/install.ps1 | iex
   ```

2. **Verify driver health** (locates `cua-driver`, checks Accessibility / Screen Recording permissions, and performs an MCP handshake):

   ```bash
   meshstead-node cua doctor
   ```

3. **Opt in via local `policy.json`** (`cua` defaults to `Off`) and restart `meshstead-node`:

   ```bash
   # Lease mode: prompts once locally per time-boxed lease window (default 10 min, max 15 min)
   meshstead-node policy set-cua lease
   meshstead-node policy set-cua-lease-minutes 10

   # Or Ask mode: prompts locally before every desktop action
   meshstead-node policy set-cua ask

   # Optional app scoping (empty allowlist allows non-blocked apps; denylist always wins)
   meshstead-node policy allow-cua-app "Firefox"
   meshstead-node policy deny-cua-app "Slack"
   ```

### Lease Model & Instant Revocation

- **Single-prompt UX (no double prompts):** `device_cua` never pops a duplicate server approval card — your local `meshstead-node` owns the `Lease` or `Ask` confirmation dialog.
- **Time-boxed leases:** Under `cua: Lease`, approving once grants a 1–15 minute lease (default 10 minutes). Every subsequent `device_cua` call in that window executes smoothly without nagging until the lease expires.
- **Instant kill-switches:** Active leases are revoked immediately when you:
  - Run `meshstead-node cua revoke` on your computer
  - Click **Pause** on the device pill in chat or **Settings → Devices** (cancels in-flight calls and sends `CancelTool`)
  - Ask the agent to call `device_cua(action: "revoke_lease")`
  - Disconnect or stop `meshstead-node`

### Hard-Blocked Applications

Regardless of `CuaAllowedApps`, `meshstead-node` **always** hides from `list_windows` and hard-blocks (`AppBlocked`) password managers, credential stores, OS privilege/auth prompts, and `meshstead-node` itself (e.g., 1Password, Bitwarden, KeePass/KeePassXC, LastPass, Dashlane, Enpass, Proton Pass, Keychain Access, Passwords, Credential Manager, Seahorse, `polkit`, `sudo`/`gksudo`, UAC/`consent.exe`, `SecurityAgent`, `AuthHost`).

### Vision & Chat Ergonomics

- By default (`share: false`), PNG screenshots captured during CUA loops are validated for strict PNG magic bytes and attached as model-only `PromptImageOutput` vision inputs — the agent sees the annotated Set-of-Marks window on its next step without flooding your chat bubble or consuming `MaxFilesPerTurn`.
- Pass `share: true` when you explicitly want the captured PNG rendered inline in your private chat.
- Actions default to `delivery_mode: "background"` so automation avoids stealing your active window focus unless `"foreground"` is explicitly requested.

---

## Local App MCP Bridge (Desktop Co-Creation, Blender, Godot, Unity)

`meshstead-node` can host local **stdio** or **loopback HTTP** MCP servers (such as `blender-mcp`, `godot-mcp`, `freecad-mcp`, `ableton-mcp`, or custom local apps) and project their tools as `device_mcp_<serverSlug>_<tool>` inside **strictly private 1-on-1 chats** (Wall-1 enforced; large toolsets automatically fold behind `tool_search`).

### Quick Start: Blender Co-Creation

1. Install `uv` (providing `uvx`) and enable the `blender-mcp` addon inside Blender (`Edit → Preferences → Add-ons → Blender MCP`, then click **Connect to Claude/MCP** in the 3D Viewport sidebar `N`).
2. Add the Blender preset (or use the **Local Apps** tab in the desktop companion):
   ```bash
   meshstead-node mcp add blender
   meshstead-node mcp doctor blender
   ```
   `meshstead-node mcp doctor blender` verifies `uvx`, detects the Blender binary, checks the `127.0.0.1:9876` TCP listener, and performs a live MCP `initialize` + `tools/list`.

### CLI Commands

```bash
meshstead-node mcp presets                 # List built-in presets (Blender, Godot, Unity, FreeCAD, Ableton, Custom)
meshstead-node mcp list                    # Show configured local MCP servers
meshstead-node mcp add <preset-id>         # Add a preset (or --slug <slug> --command <cmd> / --url <loopback-url>)
meshstead-node mcp set-posture <slug> <off|ask|lease|allow>
meshstead-node mcp doctor [slug]           # Run health & MCP handshake diagnostics
meshstead-node mcp revoke [slug]           # Immediately revoke active local MCP lease(s)
meshstead-node mcp remove <slug>           # Remove a local MCP server
```

### Posture & Multimodal Image Handling

- **Postures (`Off` / `Ask` / `Lease` / `Allow`):** `Ask` prompts locally on every call; `Lease` prompts once per configurable `1–15` minute window (and revokes immediately on disconnect, `CancelTool`, or `mcp revoke`); `Allow` runs without local prompts (server-side destructive approval cards still apply when `DestructiveHint == true`).
- **Multimodal images (`PNG`, `JPEG`, `WebP`):** Returned images are validated by strict magic bytes (`ImageMagicBytes` + `ChatAttachmentPolicy`), persisted as `FileOutput` inline in chat while `!visionOnly && sharedThisTurn < MaxFilesPerTurn`, and automatically fall back to model-only `PromptImageOutput` when `MaxFilesPerTurn` is reached or `visionOnly: true` is enabled.

---

## LAN Bridge Mode (`--profile lan-bridge`)

Use **LAN Bridge Mode** when your Meshstead server is hosted remotely (e.g. a VPS or cloud VM) and you want agents in shared household/team rooms or scheduled jobs to reach your **Home Assistant** instance or **local-network MCP servers** over an outbound-only WebSocket—without opening inbound firewall ports or exposing Home Assistant to the internet.

### Security Model

- **Org-scoped, admin-managed:** Paired from **Settings → Integrations → LAN Bridges** by an org admin. Bridge tokens survive individual admin deactivation and are governed by the org-wide `AllowLanBridges` kill-switch.
- **No desktop tools:** In `lan-bridge` profile, `Files`, `Shell`, `Screen`, `CUA`, and personal `LocalMcpServers` are permanently locked to `Off` on both client and server.
- **Wall-1 `LanBridgeScope`:** Each bridge can be scoped to `AllOrgRooms` or `SelectedRooms`, plus independent toggles for `AllowScheduledJobs`, `AllowExternalChannels`, and `AllowSubagents`.
- **Sensitive Home Assistant guardrails:** `lock`, `alarm_control_panel`, `cover`, `valve`, `siren`, `homeassistant`, `hassio`, `update`, `script`, `automation`, `shell_command`, `rest_command`, `notify`, and `camera` always require explicit per-call human approval (never silent `TurnKey`/`StandingKey`, even in YOLO jobs). Locally, `meshstead-node` also enforces `ReadOnly`, `AllowedDomains`, and `DeniedDomains`.

### Setup Options

1. **Docker Compose (`deploy/bridge/`):**
   Set `MESHSTEAD_NODE_SERVER_URL`, `MESHSTEAD_NODE_PAIR_CODE`, `MESHSTEAD_BRIDGE_HA_URL`, and `MESHSTEAD_BRIDGE_HA_TOKEN` in `.env` and run `docker compose -f deploy/bridge/compose.yaml up -d`.
2. **Home Assistant Add-on (`deploy/ha-addon/`):**
   Install the add-on, configure `server_url` and `pair_code`, and start it. `homeassistant_api: true` automatically wires `http://supervisor/core` and `$SUPERVISOR_TOKEN`.
3. **Raspberry Pi / Linux CLI:**
   ```bash
   meshstead-node pair https://your-meshstead.example.com --code MSN-XXXX-YYYY --profile lan-bridge
   meshstead-node bridge set-ha http://homeassistant.local:8123 --token "<long-lived-ha-token>"
   meshstead-node bridge add-mcp zigbee --http http://192.168.1.50:8080/mcp --name "Zigbee2MQTT"
   meshstead-node bridge doctor
   meshstead-node service install --profile lan-bridge
   ```
