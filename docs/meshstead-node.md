# `meshstead-node` — Local Device Bridge

`meshstead-node` is an optional, single-binary companion app you run on your own laptop or workstation. It connects *outbound* over WebSocket to your Meshstead server (`/hubs/node`), letting your agents work with local files, run local commands, or capture screenshots **strictly inside your private 1-on-1 chats**.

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
   - Defaults are conservative: **`files: Ask`**, **`shell: Off`**, **`screen: Off`**.
   - Filesystem roots (`/`, `C:\`), `$HOME`, credential stores (`~/.ssh`, `~/.gnupg`, `~/.aws`, `~/.kube`, OS keychains, `~/.config/meshstead-node`), dotfiles (`.env*`, `.netrc`, `.npmrc`), and persistence hooks (`.git/hooks/**`, `.git/config`, shell rc files, `systemd`/`LaunchAgents`) are protected against silent reads/writes and symlink TOCTOU swaps.
3. **Wall 3 — Clean environment & secret scrubbing:**
   - `device_exec` runs with a minimal environment allowlist (plus optional `allowedEnv` entries you explicitly permit) and never accepts server Vault/UserSecret `secrets` parameters.
   - Tool outputs and errors are scrubbed before leaving your device.

---

## 1. Install

### Prebuilt NativeAOT Binaries

Download the archive for your platform from **GitHub Releases** (`linux-x64`, `linux-arm64`, `osx-arm64`, `win-x64`, `win-arm64`), verify its checksum against `SHA256SUMS.txt`, and place `meshstead-node` (or `meshstead-node.exe`) on your `PATH`.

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

Use the **Device pill** in your private chat header (or **Settings → Devices**) to **Pause**, **Resume**, **Rename**, or **Revoke** a device immediately.
