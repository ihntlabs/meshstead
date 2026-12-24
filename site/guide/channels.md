# Messaging Channels

Meshstead meets you wherever you already chat, while keeping every message tied to your account's Wall-1 privacy and approval boundaries.

## Built-in channels

| Channel | Architecture | Highlights |
| --- | --- | --- |
| **Web PWA** | Installable Vue 3.5 app + Service Worker | Web Push notifications, offline shell, Web Share Target (`/share`), manual Light/Dark/System theme override |
| **Telegram** | `Meshstead.Channels.Telegram` | Per-agent bots, slash commands, inline approval cards, photos/PDFs/generated files, voice notes, live hot-reload |
| **Discord** | `Meshstead.Channels.Discord` | Per-agent bots, slash commands, approval cards, media attachments, live hot-reload |
| **Slack** | `Meshstead.Channels.Slack` | Per-agent bots, slash commands, approval cards, media attachments, live hot-reload |
| **Custom (`bridge-v1`)** | Out-of-process HTTP + HMAC-SHA256 | Matrix, Signal, WhatsApp, Microsoft Teams, or any internal chat system ([protocol spec](/guide/channel-bridges)) |

All native channel adapters live in isolated `Meshstead.Channels.*` assemblies that reference **only** `Meshstead.Abstractions` (enforced by `ChannelBoundaryTests`).

## Configuring bots (no restart needed)

Admins configure Telegram, Discord, Slack, and custom `bridge-v1` bridges under **Admin → Integrations & Bots → Messaging bots**.

- Saving or updating bot credentials **hot-reloads live** without restarting `core`.
- You can also configure bots conversationally in an admin chat using encrypted **Admin Config Request Cards** (`admin_request_config`).

## Linking your personal account

1. Open **Settings → Channels** in Meshstead.
2. Pick a connected platform (for example, Telegram, Discord, Slack, or a `bridge-v1` bridge) and click **Link**.
3. Send the one-time `/link <code>` command in the messaging app.
4. Meshstead binds the external identity to your personal account with full Wall-1 scoping.

## Shared behaviors across all channels

- **Slash commands:** `/link <code>`, `/agents`, `/rooms`, `/new`, `/status`, `/stop`.
- **Approval cards:** Tool calls that require human approval deliver native interactive buttons (or clean plain-text instructions when a `bridge-v1` bridge has `supportsButtons: false`).
- **Active-channel suppression:** Notifications avoid spamming duplicate pushes when you are already actively reading the room.
- **Inbound media & voice notes:** Send photos, PDFs, or voice notes from Telegram, Discord, or Slack and receive agent-generated files back.
- **Deactivation safety:** Deactivating a user immediately stops inbound and outbound traffic on all linked channels.

To connect Matrix, Signal, WhatsApp, Microsoft Teams, or a custom chat server, see [Channel Bridges (`bridge-v1`)](/guide/channel-bridges).
