# Meshstead Channel Bridge Protocol (`bridge-v1`)

Custom Channel Bridges let you connect messaging platforms that are not built in — such as **Matrix**, **Signal**, **WhatsApp**, **Microsoft Teams**, or internal chat systems — over a small, signed HTTP protocol (`bridge-v1`).

Bridges are configured inside **Admin → Integrations & Bots → Messaging bots** (`+ Add bridge`) and appear alongside Telegram, Discord, and Slack under **Settings → Channels** using channel ID `bridge:<slug>`.

Because bridges feed directly into Meshstead's shared channel pipeline, they automatically inherit:

- One-time `/link <code>` account linking
- Per-user room binding and authorization
- Tool approval enforcement (buttons or plain-text fallback)
- Active-channel notification suppression

## 1. Authentication & Replay Protection

Every request in **both directions** (Meshstead → bridge and bridge → Meshstead) is signed with HMAC-SHA256 using the bridge's shared signing secret.

### Headers

| Header | Required | Value |
| --- | --- | --- |
| `Content-Type` | Yes | `application/json` |
| `X-Meshstead-Signature` | Yes | `t=<unix-seconds>,v1=<hex-hmac-sha256>` |
| `X-Meshstead-Bridge-Protocol` | Sent on outbound | `bridge-v1` |

### Signature Calculation

Compute the HMAC-SHA256 digest (lowercase hexadecimal) over the UTF-8 bytes of `"{t}.{rawBody}"`, where:

- `t` is the Unix timestamp in whole seconds (UTC).
- `rawBody` is the exact, unparsed HTTP request body string.

```text
signedPayload = `${timestamp}.${rawBody}`
v1            = hmacSha256Hex(signingSecret, signedPayload)
header        = `t=${timestamp},v1=${v1}`
```

### Verification Rules

1. Parse `t` (integer Unix seconds) and `v1` (64-character hex string) from `X-Meshstead-Signature`.
2. Reject the request if `|nowUnixSeconds - t| > 300` (**±300 second** replay window).
3. Recompute the expected HMAC-SHA256 digest over `"{t}.{rawBody}"`.
4. Compare the received and expected digests in constant time (`crypto.timingSafeEqual` in Node.js, `CryptographicOperations.FixedTimeEquals` in .NET).
5. Non-`ping` inbound deliveries are also deduplicated over the `±300` second replay window and rate-limited per bridge (`60` requests/minute).
6. Secrets are sealed at rest, redacted from logs/`ToString()`, and shown only once after creation or rotation.

## 2. Inbound Requests (Bridge → Meshstead)

Send signed `POST` requests to:

```text
POST <origin>/api/channels/bridges/<slug>/inbound
```

- **Maximum body size:** `256 KiB` (`262,144` bytes). Larger bodies are rejected with `413 Payload Too Large`.
- **Slug format:** `^[a-z0-9][a-z0-9-]{1,31}$`.
- **Authentication:** Anonymous at the HTTP layer, strictly authenticated by `X-Meshstead-Signature`. Unknown or disabled bridge slugs return a uniform `401 Unauthorized` (after a constant-time dummy verification) so bridge slugs cannot be enumerated.

### Event: `message`

Forwards a user message or slash command (including `/link <code>`, `/agents`, `/rooms`, `/new`, `/status`, `/stop`) into Meshstead.

```json
{
  "event": "message",
  "externalUserId": "user-123",
  "externalUserDisplay": "@alice:example.com",
  "externalSpaceId": "!room:example.com",
  "isDirectMessage": true,
  "externalMessageId": "$event-id-1",
  "replyToExternalMessageId": "$prev-event-id",
  "externalThreadId": "$root-event-id",
  "text": "Summarize the latest CI failure",
  "receivedAt": "2026-12-23T22:30:00Z",
  "attachments": []
}
```

- `isDirectMessage` defaults to `true` when omitted. Set `isDirectMessage: false` for shared group/channel rooms so Meshstead applies shared-room handling cleanly.
- `externalSpaceId` defaults to `externalUserId` when omitted.

### Event: `action`

Forwards an interactive button click (such as **Approve** / **Deny** on a tool approval card).

```json
{
  "event": "action",
  "interactionId": "interaction-456",
  "externalUserId": "user-123",
  "externalSpaceId": "!room:example.com",
  "externalMessageId": "$approval-msg-1",
  "externalThreadId": "$root-event-id",
  "actionData": "ap:g:<opaque-token>",
  "receivedAt": "2026-12-23T22:30:05Z"
}
```

### Inbound Status Codes

| Status | Meaning |
| --- | --- |
| `200 OK` | Accepted and processed (or deduplicated replay within the ±300s window) |
| `400 Bad Request` | Malformed JSON or missing required fields |
| `401 Unauthorized` | Missing, invalid, or expired `X-Meshstead-Signature`, or unknown/disabled bridge slug |
| `413 Payload Too Large` | Request body exceeded `256 KiB` |
| `429 Too Many Requests` | Per-bridge or IP rate limit exceeded |

## 3. Outbound Requests (Meshstead → Bridge)

Meshstead sends signed `POST` requests to the bridge's configured **Outbound URL** with `X-Meshstead-Signature` and `X-Meshstead-Bridge-Protocol: bridge-v1`.

### Event: `send`

Delivers a new message (with optional action buttons when `supportsButtons` is enabled, or plain-text action instructions when `supportsButtons` is `false`).

```json
{
  "protocol": "bridge-v1",
  "event": "send",
  "channelId": "bridge:matrix",
  "deliveryId": "2d8e4b64-0d2d-4f6a-9a14-31a8a440f0f8",
  "externalSpaceId": "!room:example.com",
  "title": "Meshstead",
  "body": "Here is the summary of the latest CI run.",
  "url": "https://meshstead.example.com/rooms/...",
  "actions": [
    { "label": "Approve", "data": "ap:g:<opaque-token>" },
    { "label": "Deny", "data": "ap:d:<opaque-token>" }
  ],
  "replyToExternalMessageId": "$event-id-1",
  "externalThreadId": "$root-event-id",
  "omitHeader": false,
  "omitUrl": false,
  "timestamp": "2026-12-23T22:30:02Z"
}
```

When sending a file (`supportsFiles: true`), Meshstead emits `event: "send"` with a `file` object:

```json
{
  "protocol": "bridge-v1",
  "event": "send",
  "channelId": "bridge:matrix",
  "externalSpaceId": "!room:example.com",
  "replyToExternalMessageId": "$event-id-1",
  "externalThreadId": "$root-event-id",
  "file": {
    "fileName": "report.pdf",
    "contentType": "application/pdf",
    "caption": "CI summary",
    "contentBase64": "<base64-bytes>"
  },
  "timestamp": "2026-12-23T22:30:03Z"
}
```

Return `200 OK` with `{ "externalMessageId": "<platform-message-id>" }` so Meshstead can correlate subsequent `update` events.

### Event: `update`

Replaces the text (and optionally clears buttons) of an earlier message sent by Meshstead.

```json
{
  "protocol": "bridge-v1",
  "event": "update",
  "channelId": "bridge:matrix",
  "externalSpaceId": "!room:example.com",
  "externalMessageId": "$bot-msg-99",
  "text": "Approved by @alice. Running command…",
  "clearActions": true,
  "timestamp": "2026-12-23T22:30:06Z"
}
```

### Event: `typing`

Best-effort typing indicator while an agent is generating a response.

```json
{
  "protocol": "bridge-v1",
  "event": "typing",
  "channelId": "bridge:matrix",
  "externalSpaceId": "!room:example.com",
  "externalThreadId": "$root-event-id",
  "timestamp": "2026-12-23T22:30:01Z"
}
```

### Event: `action_ack`

Acknowledges an inbound `action` interaction so the bridge can dismiss a spinner or show a toast on platforms that require prompt callback acknowledgement.

```json
{
  "protocol": "bridge-v1",
  "event": "action_ack",
  "channelId": "bridge:matrix",
  "interactionId": "interaction-456",
  "text": "Approval recorded.",
  "timestamp": "2026-12-23T22:30:05Z"
}
```

### Event: `ping`

Sent when an admin clicks **Test bridge** (`POST /api/admin/channels/bridges/{slug}/test`). Return any `2xx` response to report success and measured latency.

```json
{
  "protocol": "bridge-v1",
  "event": "ping",
  "channelId": "bridge:matrix",
  "timestamp": "2026-12-23T22:31:00Z"
}
```

## 4. Capability Flags & Degradation

Each bridge declares five optional capability flags (pre-populated per preset, editable under **Advanced options**):

| Flag | When `false` |
| --- | --- |
| `supportsEdits` | Outbound `update` calls degrade cleanly instead of failing on platforms without message editing. |
| `supportsButtons` | Interactive approval/action controls fall back to plain-text instructions. |
| `supportsThreads` | `externalThreadId` is omitted from outbound payloads. |
| `supportsTyping` | Outbound `typing` events are skipped (no-op). |
| `supportsFiles` | File attachment forwarding is disabled for this bridge. |

### Preset Defaults

| Preset | Edits | Buttons | Threads | Typing | Files |
| --- | :---: | :---: | :---: | :---: | :---: |
| `matrix` | Yes | No | Yes | Yes | Yes |
| `signal` | No | No | No | Yes | Yes |
| `whatsapp` | No | Yes | No | No | Yes |
| `teams` | Yes | Yes | Yes | Yes | Yes |
| `custom` | Yes | Yes | Yes | Yes | No |

## 5. SSRF & Private/LAN Opt-In

By default (`allowPrivateNetwork: false`), Meshstead only allows outbound URLs that resolve to public `http://` or `https://` addresses. Loopback, RFC 1918 private, link-local, and cloud metadata IPs are blocked, and HTTP redirects are disabled.

For self-hosted bridges running on the same Docker/Podman network or LAN (for example, `http://signal-bridge:8080/meshstead/outbound`), explicitly enable **Allow private/LAN outbound URL** under **Advanced options** in the bridge editor.

## 6. Linking Accounts (`Settings → Channels`)

1. Enable the bridge under **Admin → Integrations & Bots → Messaging bots**.
2. Users open **Settings → Channels**, select the bridge by its display name, and click **Link <name>**.
3. The user sends `/link <code>` through the bridged messaging platform.
4. The bridge forwards a signed `message` event to `/api/channels/bridges/<slug>/inbound`.
5. Meshstead links `bridge:<slug>` to the user's account and replies in the bridged conversation.

## 7. Minimal Node.js / TypeScript Reference Bridge

Zero-dependency reference server implementing `bridge-v1` signature verification, `ping`/`send`/`update`/`typing`/`action_ack` handling, and signed inbound forwarding:

```ts
import { createHmac, timingSafeEqual } from 'node:crypto'
import { createServer, type IncomingMessage } from 'node:http'

const PORT = Number(process.env.PORT ?? 8088)
const SECRET = process.env.BRIDGE_SIGNING_SECRET ?? ''
const MESHSTEAD_INBOUND_URL = process.env.MESHSTEAD_INBOUND_URL ?? ''
const MAX_SKEW_SECONDS = 300

function signBody(rawBody: string, secret: string): string {
  const t = Math.floor(Date.now() / 1000)
  const v1 = createHmac('sha256', secret).update(`${t}.${rawBody}`).digest('hex')
  return `t=${t},v1=${v1}`
}

function verifySignature(rawBody: string, header: string | undefined, secret: string): boolean {
  if (!header || !secret) return false
  const parts = Object.fromEntries(header.split(',').map((p) => p.trim().split('=')))
  const t = Number(parts.t)
  const sig = parts.v1
  if (!Number.isInteger(t) || !sig) return false
  if (Math.abs(Math.floor(Date.now() / 1000) - t) > MAX_SKEW_SECONDS) return false
  const expected = createHmac('sha256', secret).update(`${t}.${rawBody}`).digest('hex')
  const a = Buffer.from(sig, 'hex')
  const b = Buffer.from(expected, 'hex')
  return a.length === b.length && timingSafeEqual(a, b)
}

async function readBody(req: IncomingMessage): Promise<string> {
  const chunks: Buffer[] = []
  for await (const chunk of req) chunks.push(Buffer.from(chunk))
  return Buffer.concat(chunks).toString('utf8')
}

export async function forwardMessageToMeshstead(
  externalUserId: string,
  externalMessageId: string,
  text: string,
  externalSpaceId = externalUserId,
): Promise<Response> {
  const rawBody = JSON.stringify({
    event: 'message',
    externalUserId,
    externalSpaceId,
    externalMessageId,
    text,
    isDirectMessage: true,
    receivedAt: new Date().toISOString(),
  })
  return fetch(MESHSTEAD_INBOUND_URL, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      'X-Meshstead-Signature': signBody(rawBody, SECRET),
    },
    body: rawBody,
  })
}

const server = createServer(async (req, res) => {
  if (req.method !== 'POST' || req.url !== '/meshstead/outbound') {
    res.writeHead(404).end('Not found')
    return
  }
  const rawBody = await readBody(req)
  const sig = req.headers['x-meshstead-signature']
  if (!verifySignature(rawBody, typeof sig === 'string' ? sig : undefined, SECRET)) {
    res.writeHead(401).end('Invalid signature')
    return
  }
  const payload = JSON.parse(rawBody) as {
    event: string
    externalSpaceId?: string
    title?: string
    body?: string
    file?: { fileName: string }
  }
  switch (payload.event) {
    case 'ping':
      res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({ ok: true }))
      return
    case 'send':
      // Replace with your platform's send-message SDK call
      console.log(`[bridge] send -> ${payload.externalSpaceId}: ${payload.file ? payload.file.fileName : payload.body}`)
      res.writeHead(200, { 'Content-Type': 'application/json' })
        .end(JSON.stringify({ externalMessageId: `msg-${Date.now()}` }))
      return
    case 'update':
    case 'typing':
    case 'action_ack':
      res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({ ok: true }))
      return
    default:
      res.writeHead(400).end('Unsupported event')
  }
})

server.listen(PORT, () => {
  console.log(`bridge-v1 listening on http://0.0.0.0:${PORT}/meshstead/outbound`)
})
```
