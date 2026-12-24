# Channel Bridges (`bridge-v1`)

Custom Channel Bridges let you connect messaging platforms that are not built in — such as **Matrix**, **Signal**, **WhatsApp**, **Microsoft Teams**, or internal chat systems — over a small, HMAC-SHA256 signed HTTP protocol (`bridge-v1`).

![Admin Integrations and Bots showing a configured Matrix Home bridge-v1 bridge](/screenshots/admin-integrations-bridges-garden-dark.png)

Bridges are configured inside **Admin → Integrations & Bots → Messaging bots** (`+ Add bridge`) and appear alongside Telegram, Discord, and Slack under **Settings → Channels** with channel ID `bridge:<slug>`.

Because bridges feed directly into Meshstead's shared channel pipeline, they automatically inherit:

- One-time `/link <code>` account linking
- Per-user room binding and Wall-1 authorization
- Tool approval enforcement (interactive buttons or plain-text fallback)
- Active-channel notification suppression

## 1. Authentication & replay protection

Every request in **both directions** (Meshstead → bridge and bridge → Meshstead) is signed with HMAC-SHA256 using the bridge's shared signing secret.

| Header | Required | Value |
| --- | --- | --- |
| `Content-Type` | Yes | `application/json` |
| `X-Meshstead-Signature` | Yes | `t=<unix-seconds>,v1=<hex-hmac-sha256>` |
| `X-Meshstead-Bridge-Protocol` | Sent on outbound | `bridge-v1` |

Compute the lowercase hex HMAC-SHA256 digest over the UTF-8 bytes of `"{t}.{rawBody}"`:

```text
signedPayload = `${timestamp}.${rawBody}`
v1            = hmacSha256Hex(signingSecret, signedPayload)
header        = `t=${timestamp},v1=${v1}`
```

Verification rules:

1. Reject if `|nowUnixSeconds - t| > 300` (**±300 second** replay window).
2. Compare expected and received digests in constant time (`crypto.timingSafeEqual` in Node.js, `CryptographicOperations.FixedTimeEquals` in .NET).
3. Non-`ping` inbound deliveries are deduplicated over the `±300s` window and rate-limited at **60 requests/minute** per bridge.
4. Secrets are sealed at rest, redacted from logs/`ToString()`, and shown only once after creation or rotation.

## 2. Inbound requests (Bridge → Meshstead)

```text
POST <origin>/api/channels/bridges/<slug>/inbound
```

- **Max body size:** `256 KiB` (`262,144` bytes; larger bodies return `413 Payload Too Large`).
- **Slug format:** `^[a-z0-9][a-z0-9-]{1,31}$`.
- **Uniform auth failure:** Unknown or disabled bridge slugs run a constant-time dummy verification and return `401 Unauthorized` so slugs cannot be enumerated.

### Event: `message`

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

Set `isDirectMessage: false` for group/channel rooms so Meshstead applies shared-room handling cleanly.

### Event: `action`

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

### Inbound status codes

| Status | Meaning |
| --- | --- |
| `200 OK` | Accepted and processed (or deduplicated replay within ±300s) |
| `400 Bad Request` | Malformed JSON or missing required fields |
| `401 Unauthorized` | Missing, invalid, or expired signature, or unknown/disabled slug |
| `413 Payload Too Large` | Body exceeded `256 KiB` |
| `429 Too Many Requests` | Per-bridge or IP rate limit exceeded |

## 3. Outbound requests (Meshstead → Bridge)

Meshstead sends signed `POST` requests to your bridge's configured **Outbound URL**:

- **`send`** — delivers text (with optional `actions` buttons) or a `file` object (`fileName`, `contentType`, `caption`, `contentBase64`). Return `{ "externalMessageId": "<id>" }` so Meshstead can correlate edits.
- **`update`** — replaces the text (and optionally `clearActions: true`) of a previously sent message.
- **`typing`** — best-effort typing indicator.
- **`action_ack`** — promptly acknowledges an inbound `action` interaction (to clear spinners/toasts).
- **`ping`** — sent when an admin clicks **Test bridge**; return any `2xx` response.

Example `send` payload:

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
  "externalThreadId": "$root-event-id",
  "timestamp": "2026-12-23T22:30:02Z"
}
```

## 4. Capability flags & presets

| Preset | Edits | Buttons | Threads | Typing | Files |
| --- | :---: | :---: | :---: | :---: | :---: |
| `matrix` | Yes | No | Yes | Yes | Yes |
| `signal` | No | No | No | Yes | Yes |
| `whatsapp` | No | Yes | No | No | Yes |
| `teams` | Yes | Yes | Yes | Yes | Yes |
| `custom` | Yes | Yes | Yes | Yes | No |

When `supportsButtons` is `false`, interactive approvals automatically fall back to plain-text instructions. When `supportsEdits`, `supportsThreads`, `supportsTyping`, or `supportsFiles` are `false`, Meshstead degrades cleanly without failing delivery.

## 5. SSRF & private/LAN opt-in

By default (`allowPrivateNetwork: false`), outbound URLs must resolve to public `http://` or `https://` addresses — loopback, RFC 1918 private, link-local, and cloud metadata IPs are blocked, and redirects are disabled.

For bridges running on your own Docker/Podman network or LAN (such as `http://matrix-bridge.lan:8088/meshstead`), explicitly enable **Allow private/LAN outbound URL** under **Advanced options**.

## 6. Minimal Node.js / TypeScript reference bridge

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

export async function forwardMessage(externalUserId: string, externalMessageId: string, text: string) {
  const rawBody = JSON.stringify({
    event: 'message',
    externalUserId,
    externalSpaceId: externalUserId,
    externalMessageId,
    text,
    isDirectMessage: true,
    receivedAt: new Date().toISOString(),
  })
  return fetch(MESHSTEAD_INBOUND_URL, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-Meshstead-Signature': signBody(rawBody, SECRET) },
    body: rawBody,
  })
}

createServer(async (req, res) => {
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
  const payload = JSON.parse(rawBody) as { event: string; externalSpaceId?: string; body?: string }
  if (payload.event === 'send') {
    console.log(`[bridge] send -> ${payload.externalSpaceId}: ${payload.body}`)
    res.writeHead(200, { 'Content-Type': 'application/json' })
      .end(JSON.stringify({ externalMessageId: `msg-${Date.now()}` }))
    return
  }
  res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({ ok: true }))
}).listen(PORT)
```
