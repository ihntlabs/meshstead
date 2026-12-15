# Meshstead LAN Bridge (Home Assistant Add-on)

Connects your Home Assistant instance to a hosted Meshstead server over an outbound-only WebSocket—no port forwarding, reverse proxy, or public exposure of your Home Assistant instance required.

## Setup

1. In your Meshstead web app, open **Settings → Integrations → LAN Bridges** and click **Generate Pairing Code**.
2. Copy `server_url` and `pair_code` into this Add-on's **Configuration** tab.
3. Start the Add-on. It automatically uses Home Assistant's internal Supervisor API (`http://supervisor/core`) and `$SUPERVISOR_TOKEN`.
4. After pairing completes, you can clear `pair_code` from the Add-on configuration—device credentials are persisted in `/data/meshstead-node/`.

## Security

- Desktop tools (`Files`, `Shell`, `Screen`, `CUA`) are permanently disabled in `lan-bridge` profile.
- Sensitive Home Assistant domains (`lock`, `alarm_control_panel`, `cover`, `valve`, `siren`, `hassio`, `shell_command`, `rest_command`, etc.) always require explicit per-call human approval in Meshstead, or can be blocked locally via `read_only: true`.
