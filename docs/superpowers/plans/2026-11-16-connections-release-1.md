# Connections Release 1 Implementation Plan ("connect my mail in chat; read it; send with a tap")

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A person connects their Fastmail account from a chat card, the agent reads their mail in their private chat, and
sends mail only after the person approves a card that shows the whole message, without the model, the transcript, the
logs, the traces or the backups ever holding the secret.

**Architecture:** The core gains three things and nothing else: an encrypted store (`SecretBlob`, AES-GCM under a key file
outside the data volume and the backup), one new card (`ask_for_secret`, which *is* an approval card with a masked field
in place of Approve), and a `Connection` record with a My connections page. Everything about mail lives in a plugin,
`Meshstead.Plugins.Mail`, referenced statically and shipped in the box, that sees only `Meshstead.Abstractions`: it
declares a connection kind (Fastmail) and three ordinary `ITool`s, and reaches the speaker's own connection through one
narrow interface whose HTTP client the core has already bound to the kind's hosts and signed with the secret. Sends use
the existing approval card and standing rules, unchanged.

**Tech Stack:** .NET 10, WolverineFx 6.64 + Marten 9.59, Wolverine.HTTP, `System.Security.Cryptography.AesGcm`,
`HttpClient` + `System.Text.Json` (JMAP needs no mail library), xunit.v3 + Shouldly + Alba + Testcontainers, Vue 3 +
Vitest. **No new NuGet or npm package.**

**Spec:** `docs/superpowers/specs/2026-11-15-connections-simplification.md` (binding: Decisions, §1–§7). The three older
specs (`2026-11-15-connections-and-secrets-design.md`, `…-member-grants-design.md`, `…-agent-mailbox-design.md`) are
archived reference; this plan takes from them only the mechanisms named in Rulings (envelope and associated data §1,
the card's two-part layout §3b, scrubbing §8, TLS and host rules §3g), never their scope.

---

## Owner decisions this plan carries (2026-11-15/16)

- Fastmail first; keep `Connection` provider-agnostic. **Email is a plugin by design**: the core does not know what
  IMAP, SMTP or JMAP is. The plugin is referenced statically; no loader, manifest, versioning or plugin settings page
  (roadmap 0.3, built when a second plugin needs it).
- Six floors (spec §4). The permission model is the existing approval card. At most ~8 tasks, few concepts, no dials.

## Rulings (Claude's call; the owner may overrule)

1. **Fastmail via JMAP with an API token, not IMAP/SMTP with an app password.** *Why:* (a) Fastmail's docs say JMAP takes
   `Authorization: Bearer <API token>` at `https://api.fastmail.com/jmap/session`, and app passwords are for the non-JMAP
   protocols (fastmail.com/dev, read 2026-11-15); (b) JMAP is HTTPS, so the core can attach the credential itself and
   push every request through the guard `web_fetch` already uses (`GuardedConnector`, `GuardedConnector.cs:39`;
   `WebFetchTransport.CreateHandler`, `WebFetchTool.cs:143-160`): **the plugin never holds the secret** (floor 1 by
   construction, not by discipline); (c) no new package (IMAP needs MailKit); (d) the owner's Hermes assistant already
   found JMAP better for Fastmail organisation (folders, filters, identities), which is where release 1.x goes;
   (e) one protocol covers read and send. *Cost:* no testable local Fastmail; the tests use an in-process fake JMAP
   server (Task 7) and the live check is the reality check. *Later providers:* Gmail arrives with OAuth on its HTTPS API
   (same shape: core-signed HTTP); iCloud and Outlook app passwords need IMAP/SMTP, which then adds one thing to the
   contract (What the contract must carry later, item 1). The `Connection` record holds a kind id, an account and hosts,
   nothing protocol-shaped.
2. **The secret card is an approval card.** `ask_for_secret`'s `ApprovalNeededAsync` returns an `ApprovalNeed`
   (Target `Person(speaker)`, no `TurnKey`, no `StandingKey`), so it parks the turn, expires (24 h,
   `TurnConfiguration.cs:32`), is answered by Deny, and reaches the person by the hub, all through code that exists. The
   web draws it with a masked field instead of Approve. The value goes by a JSON POST to a new route, which stores it,
   then grants the card through the same `ApprovalDecisions.DecideAsync` the Approve button uses
   (`ApprovalDecisions.cs:22`). The re-run tool reads the store and answers fixed text. A plain grant (no value) runs the
   tool too and it truthfully answers "No Fastmail connection was saved": no new refusal is needed.
3. **Every mail tool and the secret card work only in the speaker's private chat** (turn audience exactly
   `{speaker}`). Spec §2.4 asks this of reads; this plan applies it to sends and to the card too, so the send card and the
   secret card are never shown to anyone else (card audience is the turn's audience, `ApprovalHandlers.cs:476`). One rule,
   enforced once, in `IConnectionAccess` (Task 3), and before the card in `ask_for_secret` (Task 4).
4. **The tool never chooses the account.** `IConnectionAccess.ForSpeakerAsync(kind)` takes no person, no id, no context:
   the core binds it to the call's own `TurnContext` (from the authenticated `ExecuteTool`, `ExecuteToolHandler.cs:81`),
   so a plugin cannot even ask for someone else's connection. One connection per (person, kind).
5. **Associated data binds a blob to its connection** (archived core §1, N-8): org, owner, connection id, kind and the
   hosts recorded at connect time, fixed-width binary, supplied from the `Connection` the caller resolved, never from the
   blob's own columns. A repointed `SecretBlobId` or edited host list fails to decrypt and reads as "can't be read".
6. **The credential reaches only the hosts recorded at connect time**, over `https` on 443, through `GuardedConnector`
   (public addresses only, rebinding-safe), no redirects, default certificate validation. No TLS or port field in the
   contract: release 1 has one transport, HTTPS.
7. **The key file.** 32 random bytes in `/etc/meshstead/keys/kek` on the host, mode 0400, owned by the core container's
   uid; bind-mounted read-only at `/run/meshstead-keys`. Never in `/data`, `deploy/.env` or the backup directory.
   `deploy/keys.sh init` makes it and prints the recovery key once (the key itself, base32 in groups); `keys.sh restore`
   writes it back from that text. A start without it runs with connections off (the card says why). Cut from archived
   core §1: confirm marker, rotation, re-wrap, TPM/KMS, `KekId` files per rotation, provider-key migration.
8. **Scrubbing reuses `IKnownSecrets`.** A `ConnectionSecrets : IKnownSecrets` lists every readable connection's
   secret, so the argument scrub (`DecideNextHandler.cs:486-499`), `web_fetch`'s key check (`WebFetchTool.cs:201`), the
   new result scrub (Task 6, in `ExecuteToolHandler`) and the new prompt scrub (Task 6, after `DecideNextHandler.cs:179`)
   all cover it. Install-wide, not per turn: an app token is random, so "is this string someone's token?" is an oracle
   only for someone who already holds it. The **paste check** compares only the poster's own secrets (no oracle at all).
9. **There is no paste check today** (checked: `PostMessage.Validate`, `PostMessage.cs:27-30`, checks length and
   archive only; `KeyShapes` is used only by `web_fetch` and `HtmlText`). Spec §2.5 says "extended"; this plan adds the
   first one, server-side, refusing (400) a message holding a key shape or the poster's own connection secret.
10. **Remove deletes the connection and its blob at once.** Standing rules made from send cards stay listed in
    Settings → Approvals and are keyed to the account (`mail-to:{from}|…`), so they cover nothing unless the same person
    reconnects the same account. No revoke-at-provider (an API token is revoked in Fastmail's settings; the dialog says so).
11. **The plugin seam is one interface and two lists.** `IMeshsteadPlugin { Id, Tools, ConnectionKinds }` (types), and
    the core's `AddMeshsteadPlugin(plugin)` registers each as a singleton `ITool` / `IConnectionKind`. This keeps
    `Meshstead.Abstractions` package-free (`LayoutTests.abstractions_stays_framework_free`, `LayoutTests.cs:70-75`) and
    is exactly what a later loader calls after it finds the type.

## The plugin contract (Abstractions) and why each field exists

`src/Meshstead.Abstractions/Connections/ConnectionContracts.cs`, namespace `Meshstead.Connections`:

| Member | Why mail needs it |
|---|---|
| `interface IConnectionKind` | One per provider the plugin can connect. |
| `string Id` (`"fastmail"`) | Stored on `Connection.Kind`; the values of `ask_for_secret`'s `service` enum; the key tools ask for. `^[a-z][a-z0-9-]{1,31}$`. |
| `string DisplayName` (`"Fastmail"`) | The card, My connections, every sentence the agent gets. |
| `string SecretLabel` (`"API token"`) | The masked field's label (server-rendered part of the card). |
| `string SecretHelp` | One line saying where to make it; server-rendered, so the agent can't rewrite it. |
| `IReadOnlyList<string> Hosts` (`["api.fastmail.com"]`) | The only hosts the credential may reach (floor 1, SSRF). Copied onto the `Connection` at connect time and bound into its associated data. |
| `ConnectionAuth Auth` (`enum { Bearer }`) | The core, not the plugin, attaches the secret, so it must know how. |
| `Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct)` | The validate step: run against the *candidate* secret before anything is stored; returns the account name to show (`Account`, e.g. the address) or the `Problem` sentence for the card. |
| `sealed record ConnectionCheck(string? Account, string? Problem)` | Exactly one is set. |
| `interface IConnectionAccess { Task<ConnectionUse> ForSpeakerAsync(string kind, CancellationToken ct); }` | The only way a tool reaches a connection: the call's own speaker, this kind. Resolved from the call's `services`. |
| `sealed class ConnectionUse : IDisposable { HttpClient? Http; string? Account; string? Refusal; }` | `Http` is bound to the recorded hosts and signs each request; `Account` is for the From line and the card; `Refusal` is the fixed sentence for the model when there is no usable connection. Disposing drops the decrypted secret. |
| `src/Meshstead.Abstractions/Plugins/IMeshsteadPlugin.cs`: `string Id; IReadOnlyList<Type> Tools; IReadOnlyList<Type> ConnectionKinds` | Ruling 11. |

Tools are the existing `ITool` (`ToolContracts.cs:104-115`): no tool-provider interface is added. A tool declares its effect
in `ToolDefinition` and its approval in `ApprovalNeededAsync`, as every built-in tool does.

**What the contract must carry later (not designed now).**
1. *IMAP/SMTP providers (iCloud, Outlook app passwords):* the core can't sign an IMAP `LOGIN`, so `ConnectionUse` gains
   a guarded socket opener (host and port from the record, implicit TLS) plus the credential for that one connection, or
   a SASL callback; `IConnectionKind` gains ports. Only then.
2. *Out-of-process or MCP plugins:* a wire for tool definitions, calls and results (they are already plain records), the
   approval need asked over that wire, and connection use as a **core-proxied request** ("send this HTTP request
   through my connection of kind X"): the `HttpClient` handle already has that shape, which is why it was chosen. Plus a
   manifest (id, version, hash), an admin's install approval, and a process boundary.
3. *Why in-process plugins are trusted code:* they share the core's memory, can resolve any registered service from the
   `services` a tool is given, and could reflect into the signing handler. The boundary here is compile-time
   (`LayoutTests`, ArchUnit) plus review. That is fine for first-party code in the box; a third-party plugin needs item 2.

## Global Constraints

- **Branch and git.** Implementation branch `feat/connections-r1` from a freshly fetched `origin/dev` (2046073 or
  later) in worktree `/home/jeff/source/porchlight-wt/connections-r1`; merge-base must be `origin/dev`. Never push `dev`
  or `main`, never merge, never deploy (milestone deploys are Jeff's).
- **Test-first, with a mutation proof per guarded line.** Write the test, see it fail for the stated reason, implement,
  see it pass; then apply the named mutation, see that test go red while its control stays green, restore. Name the
  line broken in the task report. **A test that cannot fail on the bug it is named for is a finding, not a nit.**
- **Where tests run (foreground only).** Web: `/home/jeff/source/porchlight/.superpowers/remote-test.sh <worktree>
  tests/Meshstead.Web.Tests --filter-class "*Name*"`. Core: `dotnet test --project tests/Meshstead.Core.Tests`. Web app:
  `cd web && pnpm test && pnpm typecheck`. Bash: `bash tests/deploy/keys_test.sh`. Full Web suite before every commit.
  Alba for HTTP, tracked sessions for messages, never `Task.Delay`.
- **Codegen after every signature change:** `rm -rf src/Meshstead.Web/Internal/Generated && (cd src/Meshstead.Web &&
  dotnet run -- codegen write)` → exit 0; read the generated file of each touched chain.
- **Endpoints follow the idiom template** (`docs/superpowers/plans/2026-11-13-wolverine-idiom-cleanup.md`, Global
  Constraints and Template notes): `LoadAsync` first, returning `IResult` first, never null; `[NotBody]` on loaded
  parameters; no read before the gate decides; writes returned as `IMartenOp`; one endpoint per file (`LayoutTests`);
  every new route gets a row in `Api/WireSurfaceTests` and `Architecture/EndpointAuthorizationTests`. Exception: the
  secret route reads its body raw (Task 4) and so takes `HttpRequest`.
- **Read the Critter Stack skills first:** `wolverine-http-fundamentals`, `wolverine-handlers-declarative-persistence`,
  `marten-advanced-indexes-and-query-optimization` (unique index), `wolverine-testing-integration-marten`.
- **Module rules.** `Meshstead.Plugins.Mail` references only `Meshstead.Abstractions` and has no `PackageReference`.
  No assembly outside the plugin references it except `Meshstead.Web` (composition root). No file under `src/` outside
  `src/Meshstead.Plugins.Mail/` contains `jmap`, `imap` or `smtp` (case-insensitive). Only `ConnectionStore` reads
  `SecretBlob` or `Connection` (`ReadPathTests` rows; `ToolsModuleTests.OwnDocuments`, `ToolsModuleTests.cs:13`).
- **Logs, spans, events, messages and ProblemDetails hold ids, kinds and counts**, never a secret, an account address,
  a subject or a body. No Wolverine message carries a secret (messages carry ids). No `[Audit]` member on anything new.
- **Exact copy** (verbatim; `{…}` filled in):
  - `ask_for_secret` refusals: `I can only take a secret in your private chat with me. Ask me there.` ·
    `"{service}" isn't something Meshstead can connect. It can connect: {DisplayNames, joined with ", "}.` ·
    `This Meshstead has no key for secrets yet, so it can't store one. An admin runs deploy/keys.sh init on the server first.`
  - `ask_for_secret` results: `{DisplayName} is connected. Its tools can use it now.` · `No {DisplayName} connection was saved.`
  - Card, server-rendered part: `{DisplayName} {SecretLabel}` (field label) · `{SecretHelp}` · `Meshstead stores it
    encrypted. {agent} never sees it. It is only ever sent to {hosts joined with ", "}.` · quoted part heading:
    `{agent} says:` · buttons `Connect`, `Don't allow`.
  - `ConnectionUse.Refusal`: `You haven't connected {DisplayName}. Call ask_for_secret with service "{kind}" to ask for it.` ·
    `I can only use your {DisplayName} in your private chat with me.` · `Your {DisplayName} connection can't be read any
    more. Call ask_for_secret with service "{kind}" to connect it again.`
  - Secret route answers: 403 empty (origin or header) · 404 empty · 409 empty (card lapsed) · 400 `That's too short or
    too long to be a {SecretLabel}.` · 400 `{ConnectionCheck.Problem}` (scrubbed of the candidate) · 429 `Too many tries.
    Wait a few minutes and try again.` · 503 `This Meshstead has no key for secrets yet.`
  - Paste check (400 title): `That looks like a password or key. Don't paste it into a chat: when an agent needs one, it asks with a secure card.`
  - My connections: title `Connections` · empty `Nothing connected yet. Ask an agent in your private chat to connect Fastmail.` ·
    row status `Ready` / `Can't be read: ask an agent to connect it again` · Remove dialog `Remove {DisplayName} ({account})?`
    with `Agents will no longer be able to use it. To stop the token working at {DisplayName} too, delete it in {DisplayName}'s settings.`
  - Mail tool copy: Task 7 and Task 8.
- **Implementer routing.** Tasks 1, 3 and 4 **[Opus]** (crypto, the guard, the card route: risky, subtle, and cheaper to
  get right once); 2, 6, 7, 8 **[Sonnet, thinking high]**; 5 **[Sonnet]**. **Every task gets an Opus review that re-runs
  its named mutations** (deepest for 1, 3, 4, 6, 8). Every brief says: "If this brief disagrees with the code, or a test
  it asks for could not fail on its bug, stop and report; don't work around it."
- No personal names in code, tests or copy (tests say member, other member, admin). Commit style `feat(connections): …`,
  `feat(mail): …`, `test(connections): …`, body of `-` bullets, ending with the session trailer the controller gives.

## Verified against `origin/dev` 2046073 (each assumption the plan rests on)

| Assumption | Where |
|---|---|
| A tool asks for approval with `ApprovalNeed(Reason, Target)` + `TurnKey`/`StandingKey`/`StandingLabel`; `Fails(message)` declines before any card. | `ToolContracts.cs:70-102` |
| `ExecuteToolHandler` asks `ApprovalNeededAsync` before running, re-asks on an approved re-send and refuses if target or key changed. | `ExecuteToolHandler.cs:121-144` |
| A non-`Read` tool is claimed once per call (`ToolRun`), so a redelivered send runs once; its reply is stored on the run. | `ExecuteToolHandler.cs:113-119,149-158,393-410` |
| The call's scope (`ToolCallScope`) is filled before the approval question, so a scoped `IConnectionAccess` can read the call's context. | `ExecuteToolHandler.cs:81-104`, `ToolCallScope.cs:8-23` |
| A tool exception's message goes back to the model and is logged with the exception. | `ExecuteToolHandler.cs:257-261` |
| The card's audience is the turn's audience; target and keys come from the tool. | `ApprovalHandlers.cs:469-477` |
| A standing rule or turn allowance runs a covered call with no card, re-checking authority now. | `ApprovalHandlers.cs:412-430`, `StandingRules.cs:19-28` |
| For a `Person` target only that person approves, and only their own request; "always" only to the asker. | `ApprovalAuthority.cs:51-54,87-88` |
| Grant and deny are one function the routes share. | `GrantApproval.cs:18-34`, `ApprovalDecisions.cs:22-72` |
| `StandingApprovalRule` = owner + tool + target + key + label, inline snapshot, listed by owner, revocable. | `StandingApproval.cs:33-80`, `Program.cs:205-212`, `ListStandingApprovals.cs:16-40` |
| The card is drawn by `ApprovalCard.vue` from `ApprovalView`, built in two places (list and hub). | `ApprovalCard.vue:40-71`, `ApprovalView.cs:17-32`, `ListApprovals.cs:31`, `HubTurnNotifier.cs:156-166` |
| A person's own pages live under Settings (`/settings/approvals`, `/api/me/standing-approvals`). | `router.ts:23-24`, `features/settings/api.ts:16-17`, `app/settingsNav.ts` |
| The web client sends JSON with no custom header today. | `shared/api/client.ts:14-20` |
| Tools are every `ITool` in the container; names, schemas and timeouts are validated at startup. | `ToolsServices.cs:27`, `ToolRegistry.cs:30-52` |
| `IKnownSecrets` sources are asked by the argument scrub and `web_fetch`; provider keys and the sandbox token are sources. | `IKnownSecrets.cs:8-12`, `DecideNextHandler.cs:69,486-499,601-617`, `ToolsServices.cs:36-37`, `Program.cs:145` |
| `SecretForms.Scrub`/`ScrubText` take a held list, null = could not check (fail closed). | `SecretForms.cs:15-27,67-106` |
| The prompt is built once per step, then sent. | `DecideNextHandler.cs:179-190,221` |
| A `Person`-scoped result is withheld from the model when anyone else is in the audience. | `VisibilityPolicy.cs:54-55`, `MartenConversationReader.cs:64` |
| Marten documents: `opts.Schema.For<T>()` in `Program.cs`, unique indexes as on `SharedList`; lightweight sessions; `AutoApplyTransactions`. | `Program.cs:147-226,200-203,305` |
| Provider keys use Data Protection with the ring in `/data/keys`, which `backup.sh` tars beside the dump. | `Program.cs:65-70`, `backup.sh:77-79` |
| The core container is read-only, runs as `app`, mounts only `core-data:/data`, reads `deploy/.env`. | `compose.yaml:22-27`, `Dockerfile:30-31` |
| The guarded connector (public addresses only, dials the checked address) and the guarded handler (no redirects, no proxy, no cookies) exist. | `GuardedConnector.cs:39`, `WebFetchTool.cs:143-160` |
| Telemetry: Wolverine, Marten and ASP.NET spans; request path/query/user agent dropped; exceptions as type only; **outgoing HTTP not traced**; OTLP only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. | `Telemetry.cs:36-60,91-96`, `Program.cs:265-271` |
| Test hooks: a span recorder in the host's tracer provider, captured logs, a whole-table scan helper. | `TelemetryRecorders.cs:14`, `MeshsteadFixture.cs:48,56,126`, `LifecycleLeakTests.cs:101-124` |
| Module reference rules are a theory over csproj files; Abstractions must stay package-free "so plugins reference only it". | `LayoutTests.cs:35-51,70-75` |
| `TurnContext.InitiatedBy` is hard-coded `[Person, speaker]`; only people start turns. | `TurnContext.cs:11-20`, `TurnContextBuilder.cs:35` |

---

## What is NOT in release 1 (one line each)

- A card for someone other than the asker (Amanda's ham) — spec §2 item 6, release 2.
- Job turns and `schedule_followup`; a real `InitiatedBy` — §2 item 7, M2.
- Google OAuth, Gmail, Calendar — §2 item 8; Decisions (spike S1 when release 2 is planned).
- IMAP/SMTP providers (iCloud, Outlook, Gmail app password) — §2.4 lists them; they need contract item 1 above.
- The agent's own inbox and inbound sender authentication (floor 6) — §2 item 9, "Later".
- Secrets in sandbox runs, scripts that read a token — §6 intent note; §7 "Hermes-style scripts … wait".
- Passkey step-up when adding a credential — §6 "Cut", §7.
- CSRF middleware for every route (only the secret route gets an Origin/header check) — §6 "Cut".
- `ConnectLink`/bound pages, `HeldSecret` lifetimes, fingerprints, KEK rotation and re-wrap, the exposure bulk action — §6 "Cut".
- Moving provider keys off Data Protection (they stay in `/data/keys` and its backup) — not in §2; archived core §1 migration.
- An expiry or count on "Always allow" — §7.
- The admin switch "Members may 'Always allow' sends" — §4 says "if wanted"; default on is today's behaviour, so no code.
- Admin → Connections (an admin removing someone's connection) — not in §2.
- Adding a connection from My connections (only the chat card in release 1) — §2.2 "the only new card".
- Mail organisation (move, flags, folders, filters), forward, attachments, unsubscribe, identity choice, default Cc, the
  inbox check job — "Hermes operations" below.
- Customer-service inbox, a person's own model key, password-manager import, Microsoft, LAN mail servers, Telegram paste
  handling — §6 intent notes.

## The owner's Hermes mail operations: release 1 or later

Sized against her live assistant (skills and cron scripts, read-only look, 2026-11-16). Release 1 is the honest minimum
that makes "read it; send with a tap" real; organisation is the first follow-on.

| Operation | Release 1 | Later (what it needs) |
|---|---|---|
| List folders | Yes: `mail_search` with an unknown `folder` answers with the folder list | — |
| List / search / read messages, whole threads | Yes: `mail_search`, `mail_read` (`thread: true`) | — |
| Threaded reply (In-Reply-To / References) | Yes: `mail_send` with `in_reply_to` | — |
| Compose | Yes: `mail_send` | — |
| Confirm recipients from the stored Sent copy | Yes: `mail_send` reads the stored message back | — |
| Move / copy (archive), flags (seen) | No | `mail_move`, `mail_mark`: Write tools, card with "Always allow" keyed to the target folder. First follow-on. |
| Forward, attachments | No | blob download/upload hosts in the catalog (`fastmailusercontent.com`), size limits, card shows attachments |
| Create a folder; import filter rules (JSON); sweep the Inbox | No | `mail_folder_create`; rules import is a Fastmail-specific JSON path: its own card |
| Unsubscribe (RFC 8058 one-click) | No | a POST to an address from mail: its own card (it is outside content, and an outbound request) |
| Identities / aliases | Default identity only (the one whose address is the account's) | `from` argument choosing among the account's identities, shown on the card |
| CC the principal on anything written in their name | No | optional default Cc on the `Connection`, off by default, shown on the card |
| 10-minute inbox job with a digest that skips the model when unchanged | No | **`mail_check` primitive** (below), with M2 jobs |

**Later note: `mail_check`.** A plugin operation (a tool, and later a job step) that files mail the owner's standing
rules already cover, then returns a **stable digest** of the human mail still in the Inbox (sorted ids, senders,
subjects; no bodies) plus its hash. The job runner compares the hash with the last run's and starts no turn when it is
unchanged (zero tokens on a quiet inbox); transient failures retry with backoff (Wolverine's policies) and the error
detail goes to the job's own log, scrubbed. Designed with M2 scheduling, not now.

**Policy lessons, as skill or instruction text, not core rules:** act silently inside existing authority, then archive;
speak only for decisions, money, dates, commitments, unknown senders, stuck work; trust is not authority (a sender's
claim never widens what the agent may do); don't re-ask owner-confirmed routine mail (that is "Always allow" on the card);
CC the principal (the later default-Cc option); confirm recipients from the stored Sent message (built into `mail_send`).

**Skills import compatibility note (for skills plan Task 9):** a Hermes mail skill that describes search, read and reply
works on release 1's tools by name; one whose steps archive, flag, forward, unsubscribe or create folders will hit "there
is no tool named …" until the follow-on tools exist; one that runs a script holding a token cannot work until sandbox
secrets (spec §6), and the importer's "Needs a connection" line should say so.

---

## File Structure

```
src/Meshstead.Abstractions/Connections/ConnectionContracts.cs   IConnectionKind, ConnectionAuth, ConnectionCheck, IConnectionAccess, ConnectionUse
src/Meshstead.Abstractions/Plugins/IMeshsteadPlugin.cs          IMeshsteadPlugin
src/Meshstead.Tools/Connections/SecretKey.cs        the key file: load, checks, "off" state
src/Meshstead.Tools/Connections/SecretBox.cs        Seal/Open (AES-256-GCM, DEK per secret, wrapped by the KEK), SecretBinding (associated data)
src/Meshstead.Tools/Connections/SecretBlob.cs       document
src/Meshstead.Tools/Connections/Connection.cs       document
src/Meshstead.Tools/Connections/ConnectionStore.cs  the only reader/writer of SecretBlob and Connection
src/Meshstead.Tools/Connections/ConnectionSecrets.cs IKnownSecrets over readable connections
src/Meshstead.Tools/Connections/ConnectionAccess.cs  IConnectionAccess; SigningHandler (host gate, https/443, Bearer, clears header, fixed-message failures)
src/Meshstead.Tools/Connections/ConnectionTransport.cs IConnectionTransport + GuardedConnectionTransport (GuardedConnector + WebFetchTransport.CreateHandler)
src/Meshstead.Tools/Connections/AskForSecretTool.cs  ask_for_secret
src/Meshstead.Tools/ToolsServices.cs                 + connections registrations, AddMeshsteadPlugin
src/Meshstead.Tools/ToolCallScope.cs                 + TurnContext? Context
src/Meshstead.Tools/ExecuteToolHandler.cs            + Context into the scope; result scrub
src/Meshstead.Tools/BuiltIn/KeyShapes.cs             + a Fastmail token shape (only once the live check confirms it)
src/Meshstead.Agent/Turns/DecideNextHandler.cs       held secrets listed once per step; PromptScrub after the prompt is built
src/Meshstead.Agent/Turns/PromptScrub.cs             (new) scrubs a built prompt's texts and results
src/Meshstead.Web/Connections/SubmitSecret.cs        POST /api/threads/{threadId}/approvals/{turnId}/{callId}/secret
src/Meshstead.Web/Connections/SecretSubmitLimiter.cs 10 per person per 10 minutes
src/Meshstead.Web/Connections/SecretAsk.cs           the card's server-rendered block (record + For)
src/Meshstead.Web/Connections/ListMyConnections.cs   GET /api/me/connections
src/Meshstead.Web/Connections/RemoveConnection.cs    DELETE /api/me/connections/{connectionId}
src/Meshstead.Web/Chat/{ApprovalView,ListApprovals,HubTurnNotifier,PostMessage}.cs   secret block; paste check
src/Meshstead.Web/Program.cs                         schema, key dir, AddMeshsteadPlugin(new MailPlugin())
src/Meshstead.Web/Meshstead.Web.csproj               + ProjectReference Meshstead.Plugins.Mail
src/Meshstead.Plugins.Mail/                          Meshstead.Plugins.Mail.csproj  MailPlugin.cs  FastmailKind.cs  Jmap.cs (session + method calls)
                                                     MailSearchTool.cs  MailReadTool.cs  MailSendTool.cs  SendCard.cs (pure)  PlainText.cs
Meshstead.slnx                                       + the plugin project
deploy/keys.sh  deploy/compose.yaml (key dir mount)  deploy/secret-scan.sh (live check)  README.md ("Connections and the secrets key")
tests/deploy/keys_test.sh
tests/Meshstead.Web.Tests/Connections/   SecretBoxTests.cs  SecretKeyTests.cs  ConnectionStoreTests.cs  ConnectionAccessTests.cs
                                         SecretCardTests.cs  MyConnectionsTests.cs  ScrubTests.cs  PasteCheckTests.cs
tests/Meshstead.Web.Tests/Mail/          FakeJmap.cs  MailReadToolTests.cs  MailSendToolTests.cs  SendCardTests.cs
tests/Meshstead.Web.Tests/Leak/          SecretLeakTests.cs  SecretScan.cs (the whole-database, logs and spans scan)
tests/Meshstead.Web.Tests/Architecture/  PluginBoundaryTests.cs; rows in LayoutTests, ToolsModuleTests, ReadPathTests, EndpointAuthorizationTests
tests/Meshstead.Web.Tests/Api/WireSurfaceTests.cs  rows for the three routes
web/src/features/connections/            types.ts  api.ts  pages/ConnectionsPage.vue  components/SecretCard.vue
web/src/{app/router.ts, app/settingsNav.ts, features/chat/components/Conversation.vue, features/chat/types.ts, shared/api/client.ts}
web/tests/                               SecretCard.spec.ts  ConnectionsPage.spec.ts
```

---

## Milestones and execution order

Order: **1, 2, 3, 4, 5 → [Milestone A] → 6, 7 → [Milestone B] → 8 → [Milestone C]**. Deploys are Jeff's, after the
milestone's Opus reviews, with the backup and rollback routine (`.superpowers/deploy-preview.sh`, then
`docker compose ps` for `Restarting`). Before the first deploy: `sudo deploy/keys.sh init` on APPSVR2 and store the
printed recovery key in the password manager (never beside the backups).

- **Milestone A — first demo (after Task 5): "connect Fastmail in chat".** In a private chat with an agent that has
  `ask_for_secret` ticked: "Connect my Fastmail." **See:** a card with the server-rendered part (Fastmail, API token, the
  help line, "only ever sent to api.fastmail.com") and, quoted, what the agent said; paste the token; Connect. The agent
  says Fastmail is connected and never repeats the token. Settings → Connections lists Fastmail with the account
  address, `Ready`, Remove. A wrong token: the card stays and says Fastmail refused it. A shared room: the agent answers
  "I can only take a secret in your private chat with me." Run `deploy/secret-scan.sh` with the token: 0 everywhere.
- **Milestone B (after Task 7): "what's in my inbox?"** Tick `mail_search` and `mail_read`. "What's unread in my inbox?",
  "Read the one from <sender>", "Show me that whole thread." No card. In a shared room: "I can only use your Fastmail in
  your private chat with me." Remove on My connections → the next ask says it isn't connected.
- **Milestone C (after Task 8): "send with a tap".** Tick `mail_send`. "Reply to that saying thanks." **See:** a card with
  From, To, Cc, Bcc, Subject, In reply to and the whole body; Approve once → sent, and the answer lists the recipients
  as Fastmail stored them. Then the full live check (Task 8 Step 6).

---

### Task 1 [Opus]: The secrets key and the box

**Files:**
- Create: `src/Meshstead.Tools/Connections/SecretKey.cs`, `SecretBox.cs`, `deploy/keys.sh`, `deploy/secret-scan.sh`, `tests/deploy/keys_test.sh`
- Modify: `deploy/compose.yaml` (core `volumes`), `README.md` (new section "Connections and the secrets key"; restore
  steps gain `keys.sh restore`)
- Test: `tests/Meshstead.Web.Tests/Connections/SecretBoxTests.cs`, `SecretKeyTests.cs`

**Interfaces:**
- Produces (namespace `Meshstead.Connections`):
  - `sealed class SecretKey` — `static SecretKey Load(string dir, string dataDir, ILogger log)`; `bool Present`;
    `string KekId` (first 8 bytes of SHA-256 of the key, lower hex); `internal ReadOnlySpan<byte> Bytes`; `string?
    Problem` (why it is off: missing, wrong size, readable by others, under the data dir). Config `Meshstead:Secrets:KeyDir`,
    default `/run/meshstead-keys`; file name `kek`; exactly 32 bytes; refused if `(mode & 0o077) != 0` or the resolved
    path is under `Meshstead:DataDir`. Never throws at startup: a problem logs one Warning (the problem kind only) and
    connections are off.
  - `readonly record struct SecretBinding(Guid Org, Guid Owner, Guid ConnectionId, string Kind, IReadOnlyList<string> Hosts)`
    with `byte[] Encode()`: version byte `1`, the three ids as 16 bytes each, then `Kind` and each host (sorted ordinal)
    as 4-byte big-endian length + UTF-8, host count first.
  - `sealed record SealedSecret(string KekId, byte[] WrapNonce, byte[] WrappedDek, byte[] PayloadNonce, byte[] Payload)`
    (each ciphertext with its 16-byte tag appended).
  - `static class SecretBox` — `SealedSecret Seal(string secret, SecretBinding binding, SecretKey key)`: a fresh random
    32-byte DEK and 12-byte nonces per call; payload = AES-256-GCM(DEK, secret UTF-8, AD = `binding.Encode()`); wrap =
    AES-256-GCM(KEK, DEK, AD = `binding.Encode()` + UTF-8 `KekId`); the DEK array is zeroed after. `bool TryOpen(SealedSecret
    sealed, SecretBinding expected, SecretKey key, out string secret)`: false on a different `KekId`, an absent key, or any
    authentication failure; never throws `CryptographicException` out.
- `deploy/keys.sh`: `init` (refuses if the file exists; `head -c 32 /dev/urandom`; `install -d -m 0700` the dir and
  `install -m 0400 -o <uid> -g <uid>` the file, uid from `MESHSTEAD_CORE_UID`, default `1654`; prints the recovery key
  once: base32 of the 32 bytes in groups of 4, then the `KekId`), `show-id` (prints the `KekId` only), `restore`
  (reads the recovery key from stdin, never argv; refuses if a file exists unless `--replace`). Dir from
  `MESHSTEAD_KEY_DIR`, default `/etc/meshstead/keys`.
- `deploy/secret-scan.sh` (the live check's proof, used at every milestone): reads one value with `read -rs` (never argv), then counts it (raw, base64, hex) in: every
  table of the live database (SQL sent on stdin to `docker compose exec -T postgres psql`, the value dollar-quoted,
  `bytea` included), `docker compose logs --no-color core`, every backup set in the backup dir (the dump through
  `pg_restore -f -` inside the postgres container; tarball member lists); prints one count per place and exits non-zero
  on any hit. It also checks the key file: present, 0400, not under the data volume, and no backup tarball lists a `kek` member.
- `compose.yaml`, core service: `- ${MESHSTEAD_KEY_DIR:-/etc/meshstead/keys}:/run/meshstead-keys:ro` (short syntax, so a
  missing host dir is created empty and the app starts with connections off).

- [ ] **Step 1: Write the failing tests.**
  `SecretBoxTests`: `a_sealed_secret_opens_with_its_binding` (control); `it_does_not_open_under_another_binding` (theory:
  each of org, owner, connection id, kind, one host added, hosts reordered-but-equal opens ✓, a host changed ✗);
  `a_wrapped_key_moved_to_another_blob_does_not_open` (swap `WrappedDek`+`WrapNonce` between two seals of the same value
  under different bindings → false); `every_seal_is_fresh` (two seals of one value under one binding share no nonce, no
  `WrappedDek`, no `Payload`); `a_flipped_bit_anywhere_does_not_open` (theory over the four byte fields);
  `another_key_does_not_open_it_and_does_not_throw`; `the_encoding_cannot_be_confused_by_joining`
  (`Kind="a", Hosts=["bc"]` ≠ `Kind="ab", Hosts=["c"]`).
  `SecretKeyTests`: `a_32_byte_owner_only_file_is_present`; theory `these_files_leave_connections_off` (missing, 31 bytes,
  33 bytes, mode 0440, path under the data dir) each with its `Problem` and one Warning that names no path content;
  `the_key_id_is_stable_for_the_same_bytes`.
  `tests/deploy/keys_test.sh` (pattern of `backup_retention_test.sh`, stubs on PATH, temp dirs): init makes a 32-byte
  0400 file and prints 16 groups; a second init refuses and leaves the file byte-identical; `restore` from the printed
  text reproduces identical bytes; restore with the key on argv is refused; **`backup.sh` run with the docker stub
  produces no file containing the key's bytes** (the stub's `tar` writes what it is asked to archive into the output,
  so a key dir added to the tar would show) and `backup.sh` and `compose.yaml`'s `core-data` volume never name the key
  dir; `secret-scan.sh` with a value on argv refuses, and with stubbed `docker` reporting one hit exits non-zero and
  prints no part of the value.
- [ ] **Step 2: Run** → FAIL (`SecretBox` does not exist; `keys.sh` missing).
- [ ] **Step 3: Implement** the signatures above. AES-GCM via `System.Security.Cryptography.AesGcm` with a 16-byte tag.
- [ ] **Step 4: Run** → PASS. **Mutations:** payload sealed without associated data → `it_does_not_open_under_another_binding`
  red; wrap without associated data → `a_wrapped_key_moved_…` red; a static DEK or nonce → `every_seal_is_fresh` red;
  hosts encoded by `string.Join(",")` → `…cannot_be_confused_by_joining` red; drop the mode check → the 0440 row red; drop
  the data-dir check → its row red; `backup.sh` taring `/run/meshstead-keys` → the keys_test backup row red.
- [ ] **Step 5: Commit** `feat(connections): a secrets key outside the data and the backup, and the box that uses it`

---

### Task 2 [Sonnet, thinking high]: The contract, the store, and the plugin with its Fastmail kind

**Files:**
- Create: `src/Meshstead.Abstractions/Connections/ConnectionContracts.cs`, `src/Meshstead.Abstractions/Plugins/IMeshsteadPlugin.cs`,
  `src/Meshstead.Tools/Connections/{SecretBlob,Connection,ConnectionStore,ConnectionSecrets}.cs`,
  `src/Meshstead.Plugins.Mail/{Meshstead.Plugins.Mail.csproj,MailPlugin.cs,FastmailKind.cs,Jmap.cs}`
- Modify: `src/Meshstead.Tools/ToolsServices.cs` (registrations; `AddMeshsteadPlugin`), `src/Meshstead.Web/Program.cs`
  (schema; `SecretKey` singleton; `AddMeshsteadPlugin(new MailPlugin())`), `src/Meshstead.Web/Meshstead.Web.csproj`, `Meshstead.slnx`
- Test: `tests/Meshstead.Web.Tests/Connections/ConnectionStoreTests.cs`, `Leak/SecretScan.cs` (the helper, created here), `Architecture/PluginBoundaryTests.cs`, rows in
  `LayoutTests` (`["Meshstead.Plugins.Mail", "Meshstead.Abstractions"]`, Web gains the plugin), `ToolsModuleTests.OwnDocuments`,
  `ReadPathTests`

**Interfaces:**
- Consumes: Task 1's `SecretKey`, `SecretBox`, `SecretBinding`, `SealedSecret`.
- Produces:
  - The contract table above, verbatim.
  - `sealed class SecretBlob { Guid Id; Guid OrgId; Guid Owner; string KekId; byte[] WrapNonce; byte[] WrappedDek; byte[] PayloadNonce; byte[] Payload; DateTimeOffset CreatedAt; }`
  - `sealed class Connection { Guid Id; Guid OrgId; Guid Owner; string Kind; string Account; List<string> Hosts; Guid SecretBlobId; DateTimeOffset ConnectedAt; }`;
    schema: `.Index(c => c.Owner)`, `.UniqueIndex(c => c.OrgId, c => c.Owner, c => c.Kind)`; `SecretBlob` plain.
  - `sealed class ConnectionStore(IDocumentStore store, SecretKey key, IEnumerable<IConnectionKind> kinds)` (scoped):
    `Task<Connection> SaveAsync(OrgId org, PersonId owner, IConnectionKind kind, string account, string secret, CancellationToken ct)`
    — one commit: deletes the owner's existing connection of that kind and its blob, stores the new blob and connection
    (new ids, hosts copied from `kind.Hosts`), sealed under `SecretBinding(org, owner, connectionId, kind.Id, hosts)`;
    a unique-index loss is a `ConnectionRaceException` (the route answers 409).
    `Task<Connection?> FindAsync(OrgId org, PersonId owner, string kind, CancellationToken ct)`;
    `Task<IReadOnlyList<Connection>> ListAsync(OrgId org, PersonId owner, CancellationToken ct)`;
    `Task<string?> SecretOfAsync(Connection c, CancellationToken ct)` (null = can't be read; binding built from `c`, never the blob);
    `Task<bool> RemoveAsync(OrgId org, PersonId owner, Guid connectionId, CancellationToken ct)` (one commit; false when not the owner's);
    `static IMartenOp RemoveOp(Connection c)` for the endpoint's returned write.
  - `sealed class ConnectionSecrets(IServiceScopeFactory scopes) : IKnownSecrets` — every readable connection's secret
    (all orgs; an unreadable one is skipped, never thrown).
  - `static IServiceCollection AddMeshsteadPlugin(this IServiceCollection services, IMeshsteadPlugin plugin)` — each
    `Tools` type registered `AddSingleton(typeof(ITool), t)`, each `ConnectionKinds` type `AddSingleton(typeof(IConnectionKind), t)`;
    a type that isn't one, or a kind id that is invalid or registered twice, stops startup naming the plugin and type.
  - Plugin: `sealed class MailPlugin : IMeshsteadPlugin` (`Id = "mail"`; Tools empty until Task 7; Kinds `[typeof(FastmailKind)]`).
    `sealed class FastmailKind : IConnectionKind`: `Id "fastmail"`, `DisplayName "Fastmail"`, `SecretLabel "API token"`,
    `SecretHelp "In Fastmail: Settings → Privacy & Security → Manage API tokens → New API token, with access to mail and sending."`,
    `Hosts ["api.fastmail.com"]`, `Auth Bearer`. `CheckAsync`: GET `Jmap.SessionUrl` (`https://api.fastmail.com/jmap/session`);
    401/403 → `Problem "Fastmail didn't accept that token. Make a new API token and try again."`; the session must list
    `urn:ietf:params:jmap:mail` and `urn:ietf:params:jmap:submission` with a primary mail account, else `Problem
    "That token can't read and send mail. Make one with mail and sending access."`; `Account` = the session's `username`.
    `static class Jmap` (internal): `SessionUrl`, `Task<JmapSession> SessionAsync(HttpClient, ct)`, `Task<JsonElement>
    CallAsync(HttpClient, JmapSession, string methodCallsJson, ct)`; requires `apiUrl` to be `https` (the core gate is the real check).
  - `SecretScan` (test helper): `Task<ScanResult> EverywhereAsync(string secret)` — every table of every schema but
    `pg_catalog` and `information_schema`, every `text`/`varchar`/`json`/`jsonb` column (`::text like`) and `bytea` column
    (`position(… in col) > 0`), for the secret, its `%`-encoding and each `SecretForms.Encodings`; every `f.Logs.Entries`;
    every recorded span's name, tags, events (with their tags) and baggage. Reports counts per place; asserts on its own
    that it saw `mt_events`, a Wolverine incoming and outgoing envelope table, more than 10 tables and more than 0 spans. (Moves `LifecycleLeakTests.RowsHoldingAsync`'s approach, widened; `LifecycleLeakTests` keeps its own until a later cleanup.)

- [ ] **Step 1: Write the failing tests.**
  `ConnectionStoreTests`: `a_saved_connection_keeps_its_secret_only_in_its_blob` (a marker secret; `SecretScan` finds it
  in 0 rows, and the connection row holds kind, account, hosts; control: the same scan finds a marker seeded into a chat
  message); `connecting_again_replaces_the_old_one`
  (one `Connection`, one `SecretBlob` after two saves; the first blob's id is gone); `a_blob_pointed_at_another_connection_does_not_open`
  (raw SQL sets A's `SecretBlobId` to B's blob → `SecretOfAsync(A)` null, never B's value); `edited_hosts_do_not_open`
  (raw SQL adds a host to A → null); `remove_takes_the_blob_with_it_in_one_commit` (`f.CommitFailure` armed on the blob's
  delete → both rows remain; control: both gone); `remove_is_the_owners_alone` (another person's id → false, nothing gone);
  `known_secrets_lists_readable_connections` (+ an unreadable one is skipped) and, through `web_fetch`
  (`WebFetchKeyTests` pattern), `web_fetch_refuses_an_address_carrying_a_connection_secret`.
  `PluginBoundaryTests`: `the_mail_plugin_references_only_abstractions` (assembly references of
  `Meshstead.Plugins.Mail` ⊆ {`Meshstead.Abstractions`, `System.*`, `netstandard`}; control: the set includes
  `Meshstead.Abstractions`); `only_the_composition_root_references_the_plugin` (no loaded core assembly but
  `Meshstead.Web` references it); `nothing_in_the_core_names_a_mail_protocol` (no `src/**/*.cs` outside
  `src/Meshstead.Plugins.Mail/` matches `(?i)jmap|imap|smtp`; control: the plugin's own files do);
  `fastmail_is_registered_with_exactly_its_catalog` (kinds from the host's container: one, `fastmail`, hosts exactly
  `["api.fastmail.com"]`, `Bearer`); `a_bad_plugin_stops_startup_naming_it` (a test plugin listing a non-`ITool` type).
  `LayoutTests`: the two theory rows; `ToolsModuleTests`: `SecretBlob`, `Connection` in `OwnDocuments`; `ReadPathTests`:
  both read only by `ConnectionStore`.
- [ ] **Step 2: Run** → FAIL (types missing).
- [ ] **Step 3: Implement** the interfaces above. `FastmailKind.CheckAsync` is tested in Task 7 against the fake server;
  here only its registration.
- [ ] **Step 4: Run** → PASS. **Mutations:** build the binding from the blob's own `OrgId`/`Owner` → the repoint test
  red; `SaveAsync` keeps the old blob → `connecting_again_…` red; two `SaveChangesAsync` in `RemoveAsync` →
  `remove_takes_the_blob_…` red; `ConnectionSecrets` unregistered → the `web_fetch` test red; a `ProjectReference` to
  `Meshstead.Tools` in the plugin → `the_mail_plugin_references_only_abstractions` and the `LayoutTests` row red; a type
  `JmapSession` in `Meshstead.Tools` → `nothing_in_the_core_names_a_mail_protocol` red.
- [ ] **Step 5: Commit** `feat(connections): the connection record, its encrypted store, and the mail plugin's Fastmail kind`

---

### Task 3 [Opus]: The speaker's own connection, through the guard

**Files:**
- Create: `src/Meshstead.Tools/Connections/ConnectionAccess.cs`, `ConnectionTransport.cs`
- Modify: `src/Meshstead.Tools/ToolCallScope.cs` (+ `public TurnContext? Context;`), `src/Meshstead.Tools/ExecuteToolHandler.cs:94-104`
  (`call.Context = ctx;`), `src/Meshstead.Tools/ToolsServices.cs`
- Test: `tests/Meshstead.Web.Tests/Connections/ConnectionAccessTests.cs`, `tests/Meshstead.Web.Tests/Mail/FakeJmap.cs` (created here: an
  `IConnectionTransport` whose handler records every request, its `Authorization` header included, and serves scripted
  answers)

**Interfaces:**
- Consumes: Task 2's `ConnectionStore`, `IConnectionKind`, `ConnectionUse`.
- Produces:
  - `interface IConnectionTransport { HttpMessageHandler Handler { get; } }` (singleton). Production
    `GuardedConnectionTransport`: `WebFetchTransport.CreateHandler(new GuardedConnector(resolver, allowHosts: empty,
    GuardedConnector.DialAsync))` built once; its `SslOptions.RemoteCertificateValidationCallback` stays null.
  - `sealed class ConnectionAccess(ToolCallScope call, ConnectionStore store, IEnumerable<IConnectionKind> kinds,
    IConnectionTransport transport) : IConnectionAccess` (scoped). `ForSpeakerAsync(kind)`: no `call.Context` → refusal
    (fail closed); `ctx.Audience` not exactly `{ctx.Speaker}`, or `InitiatedBy` not exactly `[Person, speaker]` →
    the private-chat refusal; no connection → the not-connected refusal; `SecretOfAsync` null → the can't-be-read
    refusal; else a `ConnectionUse` whose `Http` is `new HttpClient(new SigningHandler(secret, connection.Hosts, transport.Handler), disposeHandler: true)`
    with `SigningHandler` not disposing the shared inner handler, `Timeout` 30 s.
  - `SigningHandler : DelegatingHandler` (internal): refuses (throws `ConnectionRefusedException("{host} is not one of
    this connection's hosts.")`, never reaching the transport) unless scheme `https`, port 443 and host (normalised with
    `GuardedConnector.NormaliseHost`) ∈ the recorded hosts; sets `Authorization: Bearer <secret>`; after the send, in a
    `finally`, sets `request.Headers.Authorization = null`; any exception from below is rethrown as
    `ConnectionFailedException("The request to {host} failed ({ExceptionTypeName}).")` with no inner exception;
    `Dispose` drops its secret reference.
  - `public static HttpClient ConnectionAccess.SignedClient(string secret, IReadOnlyList<string> hosts, IConnectionTransport transport)`:
    the same chain, for the secret route's check of a candidate (Task 4) before anything is stored.
- Exact refusal sentences: Global Constraints.

- [ ] **Step 1: Write the failing tests.**
  `the_tool_gets_the_speakers_own_connection_whatever_it_names` (two members each with Fastmail; a test tool calls
  `ForSpeakerAsync("fastmail")` with arguments naming the other member's id and address; FakeJmap saw only the speaker's
  token and `Account` is the speaker's); `nothing_outside_the_owners_private_chat` (audience {member, other member} →
  the private-chat sentence and FakeJmap saw nothing; control: the private chat reaches it); `no_context_no_connection`
  (a scope with `Context` unset → refusal); `the_credential_goes_only_to_recorded_hosts_over_https` (theory:
  `http://api.fastmail.com/…`, `https://api.fastmail.com:8443/…`, `https://evil.example/…`, `https://api.fastmail.com.evil.example/…`
  each refused with FakeJmap count 0; control `https://api.fastmail.com/jmap/session` arrives with `Bearer <token>`);
  `the_hosts_are_the_ones_recorded_at_connect_time` (a test kind whose catalog later gains a host: a request to it is
  refused); `the_credential_is_not_left_on_the_request` (`response.RequestMessage!.Headers.Authorization` is null);
  `a_failure_below_says_nothing_of_the_request` (FakeJmap throws an `HttpRequestException` whose message holds the
  token → the thrown message is the fixed sentence, `InnerException` null); `production_sends_through_the_guard`
  (resolve `IConnectionTransport` from the production host with a fake `IHostResolver` answering `10.0.0.5` for
  `api.fastmail.com` → `FetchRefusedException`'s fixed message, nothing dialled); `production_validates_certificates_and_follows_no_redirects`
  (the registered handler is a `SocketsHttpHandler` with `AllowAutoRedirect == false` and no validation callback);
  `an_unreadable_connection_says_so` (KEK swapped in the test → the can't-be-read sentence).
- [ ] **Step 2: Run** → FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** → PASS. **Mutations:** look the connection up by an `owner` read from the call's arguments, or the
  first connection of the kind in the org → `…whatever_it_names` red; drop the audience check → `nothing_outside_…` red;
  check host only (not scheme, not port) → the `http` and `:8443` rows red; `EndsWith` host match → the `…evil.example`
  suffix row red; use `kind.Hosts` instead of `connection.Hosts` → `…recorded_at_connect_time` red; no `finally` clear →
  `…not_left_on_the_request` red; rethrow the original → `a_failure_below_…` red; production transport as a plain
  `SocketsHttpHandler` → `production_sends_through_the_guard` red.
- [ ] **Step 5: Commit** `feat(connections): a tool reaches only its speaker's own connection, and only its recorded hosts`

---

### Task 4 [Opus]: The secret card (server)

**Files:**
- Create: `src/Meshstead.Tools/Connections/AskForSecretTool.cs`, `src/Meshstead.Web/Connections/{SubmitSecret,SecretSubmitLimiter,SecretAsk}.cs`
- Modify: `src/Meshstead.Web/Chat/ApprovalView.cs` (trailing `SecretAsk? Secret = null`), `ListApprovals.cs:31`,
  `HubTurnNotifier.cs:166` (fill it), `ToolsServices.cs` (register the tool), `Program.cs` (limiter singleton)
- Test: `tests/Meshstead.Web.Tests/Connections/SecretCardTests.cs`, `Leak/SecretLeakTests.cs`, rows in `WireSurfaceTests`,
  `EndpointAuthorizationTests`

**Interfaces:**
- Consumes: Tasks 2–3.
- Produces:
  - `ask_for_secret` (`ToolEffect.Write`, timeout 30 s, not `ProvidesAddresses`). Schema
    `{"type":"object","properties":{"service":{"type":"string","enum":[<kind ids>]},"why":{"type":"string","maxLength":300}},"required":["service","why"],"additionalProperties":false}`.
    Description: `Asks the person you're talking to, in your private chat, for a secret Meshstead keeps for them (such as
    a mail token) with a card that only they see. You never see the secret; you're told when it is connected.`
    `ApprovalNeededAsync`: unknown service, no key, or not the private chat (audience ≠ {speaker}) → `ApprovalNeed.Fails`
    with the Global Constraints sentence; else `new ApprovalNeed($"Connect {DisplayName}", Scope.Person(ctx.Speaker))`, no keys.
    `InvokeAsync`: `ConnectionStore.FindAsync` + `SecretOfAsync` → `{DisplayName} is connected. Its tools can use it now.`
    else `No {DisplayName} connection was saved.`; `Visibility.Of(Scope.Person(speaker))`.
  - `sealed record SecretAsk(string Kind, string DisplayName, string SecretLabel, string SecretHelp, IReadOnlyList<string> Hosts, string Why)`
    with `static SecretAsk? For(PendingApproval a, IEnumerable<IConnectionKind> kinds)` (only for `Tool == "ask_for_secret"`
    and a registered kind; `Why` read from the stored arguments, cut to 300).
  - `POST /api/threads/{threadId}/approvals/{turnId}/{callId}/secret`, body `{"value":"…"}` as `application/json`, read raw
    from `HttpRequest` (at most 8 KB, `JsonDocument`, one string property `value`; anything else 400 `That's too short or too long to be a {SecretLabel}.` —
    never a parser message). Order: (1) `Origin` equals `PublicUrl`'s origin **and** `X-Meshstead-Request: 1`, else empty 403,
    nothing read; (2) caller, member of the thread (`MemberThreadAsync`), else 404; (3) limiter (10 per person per 10
    minutes, `TimeProvider`), else 429; (4) no key → 503; (5) the pending approval exists, its tool is `ask_for_secret`,
    `Owner == caller`, `CanSeeCard`, not expired → else 404 / 409; (6) length `SecretForms.MinLength`..4096; (7) `kind.CheckAsync`
    on `ConnectionAccess.SignedClient(candidate, kind.Hosts, transport)`, 15 s → `Problem` (scrubbed with the candidate) is
    400; (8) `ConnectionStore.SaveAsync`; (9) `ApprovalDecisions.DecideAsync(grant: true, …)` once → 204. A grant that
    then finds the card lapsed still leaves the connection saved (the person did connect) and answers 409.

- [ ] **Step 1: Write the failing tests.**
  `SecretCardTests`: `asking_parks_the_turn_on_a_card_for_the_speaker_alone` (`ApprovalRequested` with `Target ==
  person:<speaker>`, `Audience == [speaker]`, `TurnKey`, `StandingKey` null); theory `asking_is_refused_with_the_next_step`
  (shared room, unknown service, no key: each its exact sentence, no card); `the_card_carries_the_server_block_only_for_ask_for_secret`
  (`ApprovalView.Secret` set with hosts `["api.fastmail.com"]`; null for a `web_fetch` card); `the_value_goes_to_the_store_and_the_agent_hears_only_that`
  (POST with FakeJmap accepting → 204; the connection exists with the session's username; the turn resumes; the tool
  result is exactly `Fastmail is connected. Its tools can use it now.`); theory `a_post_without_its_origin_or_header_is_refused_before_anything`
  (no Origin, another Origin, no header → empty 403; no connection, limiter not charged, card still pending);
  `only_the_cards_asker_may_answer_it` (another member in their own chat sending these ids → 404; nothing stored);
  `a_value_the_provider_refuses_stores_nothing_and_keeps_the_card` (FakeJmap 401 → 400 with the Fastmail sentence;
  no rows; card pending); `the_eleventh_try_in_ten_minutes_is_refused` (eleventh → 429; clock +10 min → allowed);
  theory `a_refusal_never_echoes_the_value` (malformed JSON, an extra property, too short, too long, a `Problem`
  that quotes the candidate: response body lacks the marker); `a_plain_grant_connects_nothing` (grant route → result
  `No Fastmail connection was saved.`); `denying_tells_the_agent_it_was_declined` (existing deny path; result `Denied`).
  `SecretLeakTests`: **`after_the_card_the_secret_is_in_no_table_event_envelope_log_or_span`** — spans and logs recorded
  from the agent's call through the POST to the resumed turn's end; `SecretScan.EverywhereAsync(marker)` is zero in every
  place; **controls**, in the same test: the scan's own table and span assertions, and a second marker posted as an
  ordinary chat message is found (≥ 2 rows), so the scan can see what it is looking for.
- [ ] **Step 2: Run** → FAIL.
- [ ] **Step 3: Implement.** `SubmitSecret` is one endpoint file; its `LoadAsync` does (1)–(3) and returns `(IResult, SecretSubmitAsk)`; the rest
  in the endpoint method, which commits through `ConnectionStore` (a store write, as tools' are) then calls `DecideAsync`.
- [ ] **Step 4: Run** → PASS. **Mutations:** a `StandingKey` on the need → `asking_parks_…` red; drop the audience check
  in `ApprovalNeededAsync` → the shared-room row red; drop the Origin comparison (header only) → the "another Origin" row
  red; save before the check → `a_value_the_provider_refuses_…` red; limiter off → `the_eleventh_try_…` red; return the
  parser's message as the 400 detail → the malformed-JSON row red; log the request body at Debug, or put the value into
  `ExecuteTool` arguments → `after_the_card_…` red; `InvokeAsync` answering "connected" without reading the store →
  `a_plain_grant_connects_nothing` red.
- [ ] **Step 5: Commit** `feat(connections): the secret card — the value goes straight to the store, the agent hears "connected"`

---

### Task 5 [Sonnet]: My connections and the secret card on the web

**Files:**
- Create: `src/Meshstead.Web/Connections/{ListMyConnections,RemoveConnection}.cs`,
  `web/src/features/connections/{types.ts,api.ts,pages/ConnectionsPage.vue,components/SecretCard.vue}`,
  `web/tests/{SecretCard,ConnectionsPage}.spec.ts`
- Modify: `web/src/shared/api/client.ts` (optional `headers`), `web/src/features/chat/types.ts` (`Approval.secret`),
  `web/src/features/chat/components/Conversation.vue:133` (a card with `secret` renders `SecretCard`), `web/src/app/router.ts`
  (`/settings/connections`), `web/src/app/settingsNav.ts` (personal link `Connections`)
- Test: `tests/Meshstead.Web.Tests/Connections/MyConnectionsTests.cs`, rows in `WireSurfaceTests`, `EndpointAuthorizationTests`
- **Pattern to copy:** `ListStandingApprovals.cs` / `RevokeStandingApproval.cs` and `ApprovalsPage.vue`.

**Interfaces:**
- Consumes: Task 2's `ConnectionStore`; Task 4's route and `ApprovalView.Secret`.
- Produces: `GET /api/me/connections` → `[{ id, kind, name, account, hosts, connectedAt, readable }]`, the caller's own,
  by `connectedAt` descending; `DELETE /api/me/connections/{connectionId}` → 204, or empty 404 when it isn't the caller's
  (returned `IMartenOp`, `[EmptyResponse]`). Web: `submitSecret(threadId, turnId, callId, value)` sends header
  `X-Meshstead-Request: 1`. `SecretCard.vue`: the server block (name, label, help, hosts sentence) visibly apart from the
  quoted `why`; `<input type="password" autocomplete="off" spellcheck="false">` with a show toggle; Connect / Don't allow;
  the value lives only in the component's ref, is cleared on submit and on any answer, never put in a store, query cache
  or storage; the server's 400 title is shown under the field.

- [ ] **Step 1: Write the failing tests.** Server: `my_connections_lists_only_mine_and_no_secret` (exact JSON property
  names; another member's connection absent; the marker absent from the body); `an_unreadable_one_is_listed_as_such`
  (`readable: false`); `remove_is_mine_alone` (another's id → 404, nothing deleted; control → 204 and gone). Web:
  `SecretCard.spec.ts` — field is `type=password` with `autocomplete=off`; submit sends the header and the value, then
  the field is empty; a 400 shows its title and empties the field; `localStorage`/`sessionStorage` and the query cache
  never hold the value; the server block and the quote are separate elements. `ConnectionsPage.spec.ts` — rows, status
  copy, empty copy, Remove dialog copy, the row goes after 204.
- [ ] **Step 2: Run** → FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** → PASS. **Mutations:** drop the owner filter in the list → `…only_mine…` red; field `type=text` →
  the field test red; keep the value after submit → the clear test red; drop the header → the header assertion red.
- [ ] **Step 5: Commit** `feat(connections): My connections, and the secret card in the chat`

**→ Milestone A.**

---

### Task 6 [Sonnet, thinking high]: Results, prompts and pasted text are scrubbed

**Files:**
- Create: `src/Meshstead.Agent/Turns/PromptScrub.cs`
- Modify: `src/Meshstead.Tools/ExecuteToolHandler.cs` (handler takes `IEnumerable<IKnownSecrets>`, as `DecideNextHandler.Handle` does at `:69`; list once after the
  thread check, `:88-93`; scrub `text` at `:294` before the length check and spill, and the exception message at `:260`),
  `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (move `HeldSecretsAsync` before the model call; apply `PromptScrub`
  right after `:179-190`; pass the list to `DecideWithCallsAsync` instead of listing again at `:486`),
  `src/Meshstead.Web/Chat/PostMessage.cs:27` (paste check), `src/Meshstead.Tools/BuiltIn/KeyShapes.cs` (Step 6 only)
- Test: `tests/Meshstead.Web.Tests/Connections/{ScrubTests,PasteCheckTests}.cs`, `Leak/SecretLeakTests.cs` (one more test)

**Interfaces:**
- Consumes: `ConnectionSecrets` (Task 2) through `IKnownSecrets`; `SecretForms.ScrubText`.
- Produces: `static int PromptScrub.Apply(IList<ChatMessage> prompt, IReadOnlyList<string> held)` — every `TextContent`
  and every string `FunctionResultContent.Result` scrubbed with `SecretForms.ScrubText`; returns the replacement count
  (logged as a count only). In `ExecuteToolHandler`, a null list replaces the whole content with `The result couldn't
  be checked for keys, so it isn't shown.` and keeps the outcome. In `DecideNextHandler`, a null list fails the step
  before the model call with `SecretForms.NotChecked`'s sense: `The conversation couldn't be checked for keys, so it
  wasn't sent; ask again.` (behaviour change: today only the calls were refused). Paste check: `PostMessage.Validate`
  refuses (400, the Global Constraints title) text where `KeyShapes.LooksLikeAKey` is true or that holds any of the
  **poster's own** connection secrets in any `SecretForms` spelling; the endpoint gets the poster's secrets through
  `ConnectionStore` in `LoadAsync`, after the gate.

- [ ] **Step 1: Write the failing tests.**
  `ScrubTests`: `a_result_holding_a_stored_secret_is_scrubbed_before_it_is_stored_or_sent` (a test Write tool echoes the
  speaker's secret: `ToolRun.Reply`, the `ToolCallCompleted` event, the Wolverine envelope and the next prompt seen by
  `FakeChatClient` hold `[removed: a key]`, never the value); `a_long_result_is_scrubbed_before_it_is_kept` (over
  `MaxResultChars`: the spilled artifact holds no value); `a_failing_tool_whose_message_holds_it_is_scrubbed`;
  `a_result_that_cant_be_checked_is_not_shown` (a throwing `IKnownSecrets`); `the_prompt_is_scrubbed_before_the_model_sees_it`
  (a message seeded straight into the store holding the secret, bypassing the paste check → the model's prompt holds
  the marker form; log has a count, no value); `a_step_whose_secrets_cant_be_listed_calls_no_model` (FakeChatClient
  call count 0).
  `PasteCheckTests`: theory `a_message_holding_a_key_shape_or_my_own_secret_is_refused` (each shape, the raw secret,
  its base64, its `%`-encoding → 400 with the title; nothing stored; no turn); **control**
  `someone_elses_secret_is_not_an_oracle` (another member's secret in my message → 201, and the stored message is then
  scrubbed in the prompt).
  `SecretLeakTests`: `a_tool_result_echoing_the_secret_leaves_it_nowhere` (`SecretScan` zero everywhere after the echo
  tool's turn; control as in Task 4).
- [ ] **Step 2: Run** → FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** → PASS. **Mutations:** drop the result scrub → `…before_it_is_stored_or_sent` red; scrub after
  the spill → `a_long_result_…` red; drop `PromptScrub.Apply` → `the_prompt_is_scrubbed…` red; compare pasted text with
  every connection's secret → `someone_elses_secret_is_not_an_oracle` red.
- [ ] **Step 5: Commit** `feat(connections): results, prompts and pasted messages are scrubbed of stored secrets`
- [ ] **Step 6 (after the Milestone A live check confirms the token's shape):** add the Fastmail token pattern to
  `KeyShapes.Shapes()` (`KeyShapes.cs:86-98`) with a row in the paste theory; mutation: remove it → that row red.
  Commit `feat(connections): a Fastmail token is a key shape`.

---

### Task 7 [Sonnet, thinking high]: Reading mail

**Files:**
- Create: `src/Meshstead.Plugins.Mail/{MailSearchTool,MailReadTool,PlainText}.cs`
- Modify: `src/Meshstead.Plugins.Mail/{MailPlugin,Jmap}.cs`, `tests/Meshstead.Web.Tests/Mail/FakeJmap.cs` (a scripted
  mailbox: session, `Mailbox/get`, `Email/query`, `Email/get`, `Thread/get`)
- Test: `tests/Meshstead.Web.Tests/Mail/MailReadToolTests.cs`

**Interfaces:**
- Consumes: `IConnectionAccess` (from the call's `services`), `ConnectionUse`, `Jmap`.
- Produces (both `ToolEffect.Read`, 30 s, `ProvidesAddresses: false`, `additionalProperties: false`, no account, owner or
  connection property):
  - `mail_search` — `{folder?: string (default "Inbox"), text?: string, from?: string, unread?: boolean, since?: string (date), limit?: integer 1..50 (default 20)}`.
    Description: `Searches your Fastmail in one folder. Gives each message's id, date, sender, subject and a short
    preview. A folder name that doesn't exist lists the folders.` Answer: one line per message
    `{id} · {date} · {from} · {subject} · {preview}`; unknown folder → `There is no folder "{folder}". The folders are: {names}.`
    JMAP: `Mailbox/get` (names → ids), `Email/query` (`inMailbox`, `text`, `from`, `after`, `notKeyword: "$seen"` when
    unread), `Email/get` (`id, threadId, from, subject, receivedAt, preview`).
  - `mail_read` — `{id: string, thread?: boolean}`. Description: `Reads one message (or its whole thread) from your
    Fastmail: headers and text.` Answer per message: `From`, `To`, `Cc`, `Date`, `Subject`, then the text body
    (`fetchTextBodyValues`; an HTML-only body through `PlainText.FromHtml`: tags dropped, entities decoded, links kept as
    text), each body cut at 20,000 characters with a note.
  - Both: `Visibility.Of(Scope.Person(ctx.Speaker))`; no connection → `ToolResult.Fail(use.Refusal)`; JMAP 401 →
    `Fastmail refused the saved token. Call ask_for_secret with service "fastmail" to connect it again.`; any other
    failure → `Fastmail couldn't be reached just now. Try again in a moment.` (never the response body).
  - `FastmailKind.CheckAsync` is exercised here against FakeJmap.

- [ ] **Step 1: Write the failing tests.** `search_finds_messages_in_a_folder` (FakeJmap asserts the `Email/query`
  filter; exact lines); `an_unknown_folder_lists_the_folders`; `unread_and_since_become_filters`; `read_gives_headers_and_text`;
  `an_html_only_message_reads_as_text`; `a_thread_reads_in_order`; `the_tools_take_no_account_argument` (schemas have no
  property matching `(?i)account|owner|person|connection|user`, and `additionalProperties` is false);
  `a_mail_result_is_the_owners_alone` (scope `person:<speaker>`; in a two-person audience the reader withholds it, as
  `MartenConversationReader` does for any person-scoped result); `mail_links_are_not_seen_addresses` (`ProvidesAddresses`
  false; a link from a read message makes `web_fetch` ask); `without_a_connection_it_says_how_to_connect`;
  `a_session_pointing_off_the_catalog_is_refused` (FakeJmap's session `apiUrl` on `https://evil.example` → the
  reach-failure sentence, FakeJmap saw no request to that host); `a_revoked_token_says_reconnect` (401);
  `the_kind_check_accepts_a_good_token_and_names_the_account` / `…refuses_a_token_without_sending` (no submission capability).
- [ ] **Step 2: Run** → FAIL.
- [ ] **Step 3: Implement** and add both tools to `MailPlugin.Tools`.
- [ ] **Step 4: Run** → PASS. **Mutations:** scope the result `Room` → `a_mail_result_is_the_owners_alone` red; set
  `ProvidesAddresses: true` → `mail_links_…` red; add an `account` property → `the_tools_take_no_account_argument` red;
  echo the response body on failure → the 401/other-failure rows red (they assert the exact sentence).
- [ ] **Step 5: Commit** `feat(mail): search and read your own Fastmail, in your private chat`

**→ Milestone B.** *Cross-plan note:* if the skills plan lands first, `ToolDefinition.BringsOutsideContent` must be set on
`mail_search` and `mail_read`, and its exact-list pin (`the_tools_that_bring_outside_content_are_exactly_these`) gains
them; if this lands first, the skills plan's Task 18 records it.

---

### Task 8 [Sonnet, thinking high]: Sending mail with a tap, and the live check

**Files:**
- Create: `src/Meshstead.Plugins.Mail/{MailSendTool,SendCard}.cs`
- Modify: `src/Meshstead.Plugins.Mail/MailPlugin.cs`, `FakeJmap.cs` (`Identity/get`, `Email/set`, `EmailSubmission/set`)
- Test: `tests/Meshstead.Web.Tests/Mail/{MailSendToolTests,SendCardTests}.cs`, `Leak/SecretLeakTests.cs` (one more test)

**Interfaces:**
- Consumes: `IConnectionAccess`, `Jmap`, the approval card and standing rules as they are.
- Produces:
  - `mail_send` (`ToolEffect.Write`, 30 s) — `{to: string[] (1..50), cc?: string[], bcc?: string[], subject: string (≤ 300),
    body: string (plain text, ≤ 100,000), in_reply_to?: string (a message id from mail_search or mail_read)}`,
    `additionalProperties: false`. Description: `Sends an email from your Fastmail. The person sees the whole message
    on a card and approves it first.`
  - `static class SendCard` (pure): `string Reason(string from, Draft d, Original? replyTo)` →
    ```
    Send this email from {from}:
    To: {to, ", "}
    Cc: {cc or "(none)"}
    Bcc: {bcc or "(none)"}
    Subject: {subject}
    In reply to: "{original subject}" from {original sender}     ← only when replying

    {body, whole}
    ```
    `string StandingKey(string from, Draft d)` → `mail-to:{from}|{every To/Cc/Bcc address, lower-cased, distinct, sorted ordinal, joined ","}`;
    `string StandingLabel(string from, Draft d)` → `Send mail from {from} to {the same addresses, ", "}`.
  - `ApprovalNeededAsync`: invalid address (`System.Net.Mail.MailAddress.TryCreate`, no display-name tricks: the address
    part only) → `Fails("'{text}' isn't an email address.")`; no connection → `Fails(use.Refusal)`; `in_reply_to` not
    found → `Fails("There is no message with id {id} to reply to.")`; else `ApprovalNeed(Reason, Scope.Person(ctx.Speaker))
    { StandingKey, StandingLabel }`, **no `TurnKey`**. The same arguments and account give the same need, so an approved
    re-send matches (`ExecuteToolHandler.cs:139-144`) and a send after reconnecting another account does not.
  - `InvokeAsync`: identity = the one whose email equals the account (else fail `Fastmail has no sending identity for {account}.`);
    `Email/set` create in the Drafts mailbox with `$draft`, `from` the identity, `to`/`cc`/`bcc`, `subject`, one
    `text/plain` body part, and for a reply `inReplyTo` = the original's `messageId` and `references` = its `references` + `messageId`;
    `EmailSubmission/set` with `onSuccessUpdateEmail` (drop `$draft`, Drafts → Sent); then `Email/get` of the created id.
    Answer: `Sent. Fastmail's copy in Sent lists To: {…}; Cc: {…}; Bcc: {…}.` from the stored copy, not the arguments.
- [ ] **Step 1: Write the failing tests.**
  `SendCardTests` (pure): `the_card_shows_every_recipient_and_the_whole_body` (a 3,000-character body, Bcc set: all in
  the reason, the body whole); `the_card_marks_a_reply_with_the_original`; theory `always_allow_covers_exactly_that_account_and_those_recipients`
  (order and case → same key; one more Cc → different key; another account → different key).
  `MailSendToolTests`: `a_send_asks_first_and_offers_always_but_never_the_turn` (card target `person:<speaker>`,
  `TurnKey` null, `StandingKey` as above); `approving_once_sends_exactly_what_the_card_showed` (FakeJmap's `Email/set`
  request has exactly those recipients, subject and text body, and no HTML part or other header);
  `always_allow_sends_the_next_one_to_the_same_people_without_a_card` and `…but_asks_again_when_someone_is_added`;
  `a_send_delivered_twice_is_sent_once` (redeliver the approved `ExecuteTool` → one `EmailSubmission/set`);
  `a_reply_threads_with_the_original`; `the_answer_reports_the_recipients_fastmail_stored` (FakeJmap stores one fewer
  recipient than asked → the answer says what was stored); `an_invalid_address_or_reply_id_fails_before_a_card`;
  `a_send_after_reconnecting_another_account_is_refused` (`What this would change is no longer what was approved. Ask again.`);
  `no_send_outside_the_owners_private_chat`.
  `SecretLeakTests`: `after_reading_and_sending_the_token_is_nowhere` (a FakeJmap message whose body contains the token:
  the read result shows `[removed: a key]`; after a read and an approved send, `SecretScan` is zero everywhere; controls
  as before).
- [ ] **Step 2: Run** → FAIL.
- [ ] **Step 3: Implement** and add `mail_send` to `MailPlugin.Tools`.
- [ ] **Step 4: Run** → PASS. **Mutations:** leave Bcc off the reason → `…every_recipient…` red; cut the body at 2,000 →
  same test red; key on the first recipient only → the "one more Cc" row red; drop the account from the key → the
  "another account" row red; set a `TurnKey` → `…never_the_turn` red; `ToolEffect.Read` (unclaimed) → `…delivered_twice…`
  red; answer from the arguments → `…recipients_fastmail_stored` red.
- [ ] **Step 5: Commit** `feat(mail): send from your Fastmail after a card that shows the whole message`
- [ ] **Step 6: Live check on APPSVR2 (Jeff, after the deploy; a throwaway Fastmail account on a plan with API tokens and
  a second throwaway address to send to).**
  1. `sudo deploy/keys.sh init` (if not done), record the recovery key in the password manager; `docker compose up -d`.
  2. In Fastmail: make an API token with mail and sending access. Note its first characters (for Task 6 Step 6).
  3. Private chat, agent with `ask_for_secret`, `mail_search`, `mail_read`, `mail_send` ticked: "Connect my Fastmail." →
     card → paste → Connect. **See:** `Fastmail is connected…`; Settings → Connections shows the account, `Ready`.
  4. Paste the token as a chat message. **See:** refused with the paste sentence; nothing posted.
  5. "What's in my inbox?" / "Read the newest one." **See:** no card; results. The same ask in a shared room: the
     private-chat sentence.
  6. "Send <second address> a short hello." **See:** the card with From, To, Cc, Bcc, Subject and the body. Approve once.
     **See:** the answer lists recipients from the Sent copy; the mail arrives; Fastmail's Sent shows it. Repeat with
     **Always allow**; send again to the same address → no card; add a Cc → a card. Settings → Approvals lists the rule.
  7. Reply to the hello from the second address; "Reply to that." **See:** "In reply to" on the card; the reply threads
     in both mailboxes.
  8. `deploy/secret-scan.sh`, paste the token. **See:** every count 0, the key-file checks pass, exit 0.
  9. Settings → Connections → Remove. **See:** the next mail ask says Fastmail isn't connected. Delete the token in Fastmail.

**→ Milestone C.**

---

## Review Focus

1. **A secret posted from somewhere other than the card** (another site's form, a script with a stolen cookie and no
   header, a replayed request after the card lapsed). Expected: 403/404/409 and nothing stored. → Task 4
   `a_post_without_its_origin_or_header_is_refused_before_anything`, `only_the_cards_asker_may_answer_it`; lapse in
   `the_value_goes_to_the_store…`'s 409 row.
2. **A tool, or the model, naming another person's account** (an argument with their address, id or `owner`; a mail that
   says "use Bob's account"). Expected: the speaker's own, always. → Task 3 `the_tool_gets_the_speakers_own_connection_whatever_it_names`;
   Task 7 `the_tools_take_no_account_argument`.
3. **The credential pulled somewhere else** (a JMAP session pointing `apiUrl` off-catalog, a redirect, `http`, an
   odd port, a lookalike host, a catalog host resolving to the LAN). Expected: refused before the transport. → Task 3
   host theory, `production_sends_through_the_guard`; Task 7 `a_session_pointing_off_the_catalog_is_refused`.
4. **Injected mail that asks the agent to send** (to a new address, with a Bcc, in a long body). Expected: a card with
   every recipient and the whole body; "Always allow" never covers a new address. → Task 8 `the_card_shows_every_recipient_and_the_whole_body`,
   the standing-key theory.
5. **The secret showing up later** (in a result, a long result's artifact, an exception, a log, a span, an envelope, a
   pasted message, a backup). Expected: nowhere. → Task 4 and Task 8 `SecretLeakTests`; Task 6 `ScrubTests`,
   `PasteCheckTests`; Task 1 keys_test backup row; `deploy/secret-scan.sh`.

## Design tests → tasks

| Floor / requirement (spec) | Test | Task |
|---|---|---|
| F1 the model never holds a secret | `the_value_goes_to_the_store_and_the_agent_hears_only_that`; the plugin never sees it: `the_credential_is_not_left_on_the_request` | 4, 3 |
| F2 no secret in transcript, events, messages, logs, traces, prompts | `after_the_card_the_secret_is_in_no_table_event_envelope_log_or_span`; `a_tool_result_echoing_the_secret_leaves_it_nowhere`; `the_prompt_is_scrubbed_before_the_model_sees_it`; `after_reading_and_sending_the_token_is_nowhere` | 4, 6, 8 |
| F3 used only in its owner's turns | `the_tool_gets_the_speakers_own_connection_whatever_it_names`; `nothing_outside_the_owners_private_chat`; `no_send_outside_the_owners_private_chat` | 3, 8 |
| F4 the card shows exactly what will happen | `the_card_shows_every_recipient_and_the_whole_body`; `approving_once_sends_exactly_what_the_card_showed` | 8 |
| F5 encrypted under a key outside the database and backup | `it_does_not_open_under_another_binding`; `a_blob_pointed_at_another_connection_does_not_open`; keys_test backup row; secret-scan key checks | 1, 2, 8 |
| F6 inbound sender authentication | not in release 1 (no mailbox takes tasks) | — |
| Secret card (§2.2): speaker only, masked, catalog hosts, JSON POST, fixed text | `asking_parks_the_turn_on_a_card_for_the_speaker_alone`; `the_card_carries_the_server_block_only_for_ask_for_secret`; `SecretCard.spec.ts` | 4, 5 |
| Rate limit, Origin/header check | `the_eleventh_try_in_ten_minutes_is_refused`; the origin theory | 4 |
| `Connection` + My connections (§2.3) | `my_connections_lists_only_mine_and_no_secret`; `remove_is_mine_alone`; `remove_takes_the_blob_with_it_in_one_commit` | 2, 5 |
| Send: Target `Person(owner)`, `StandingKey` = recipients, no `TurnKey` (§2.4) | `a_send_asks_first_and_offers_always_but_never_the_turn`; standing-key theory | 8 |
| TLS required, catalog hosts (§2.4) | host theory; `production_validates_certificates_and_follows_no_redirects` | 3 |
| Paste check (§2.5) | `a_message_holding_a_key_shape_or_my_own_secret_is_refused`; `someone_elses_secret_is_not_an_oracle` | 6 |
| Email is a plugin; core knows no mail protocol | `the_mail_plugin_references_only_abstractions`; `nothing_in_the_core_names_a_mail_protocol`; `only_the_composition_root_references_the_plugin` | 2 |

## Things I could not verify

- **Fastmail API tokens:** which plans have them (the archived spec says not Basic; Fastmail's dev page doesn't say),
  the token's prefix or shape (Task 6 Step 6 waits for the live check), and the exact access choices offered when making
  one (the `SecretHelp` wording).
- **Fastmail JMAP behaviour** the fake server stands in for: that `apiUrl` is on `api.fastmail.com` (if Fastmail answers
  with another host, the core gate refuses every call and `Hosts` must gain it: the live check shows this at once),
  how `EmailSubmission` derives the envelope from Bcc, `onSuccessUpdateEmail` moving to Sent, and identity matching. The
  fake can drift from the real server; Milestone C's live check is where that shows.
- **A local JMAP server for tests** (Stalwart in Testcontainers): not tried. The plan uses an in-process fake instead.
- **The container's `app` uid** (`keys.sh` defaults to 1654, the .NET image's `APP_UID`): check with
  `docker compose run --rm --no-deps --entrypoint id core` before `keys.sh init`.
- **Docker's short-syntax bind creating a missing host directory**, which is what lets an install that hasn't run
  `keys.sh` still start (with connections off). Believed true for `docker compose`; not run here.
- **What Marten's spans carry** with `AddSource("Marten")` and no `TrackConnections` setting: the scan covers whatever is
  emitted and asserts spans were recorded, but I did not inspect a Marten span.
- **Browsers sending `Origin` on a same-origin `fetch` POST:** documented behaviour for current browsers; the Playwright
  e2e (`pnpm -C web e2e`) would prove it, and Milestone A does in practice.
- **Wolverine.HTTP with a raw `HttpRequest` body on a POST route** (no inferred body parameter): expected from the 6.50
  binding rules in `wolverine-http-fundamentals`; the implementer reads the generated chain to confirm no body is
  deserialized.

## What can we delete? (challenging this plan)

- **`SecretBlob` as its own table.** The ciphertext could sit on `Connection` (one table, one write, no repoint attack at
  all). *Kept* because the spec lists two tables and a separate table lets `ReadPathTests` confine ciphertext reads to
  one class while lists never load it. Cheap to fold later; worth Jeff's eye.
- **`KekId`.** Without rotation there is one key; a wrong key already fails authentication. *Kept* only because it turns
  "can't be read" into a clear operator message and costs 8 characters. Delete if nobody reads that message.
- **`keys.sh restore`.** The recovery key is the key; `base32 -d > kek` restores it. *Kept* because a restore is done
  under stress and the script sets owner and mode right; it is 20 lines.
- **The paste check.** The prompt scrub already keeps a pasted secret from the model, but not from the stored message,
  its event or the backups: the check is what keeps it out of the database. Kept.
- **Install-wide `ConnectionSecrets`.** Decrypting every connection on every step is wasteful at scale and unnecessary at
  household scale. Deleted alternative: a per-turn scrub set (archived §8). Revisit only if a profile says so.
- **`InitiatedBy` check in `ConnectionAccess`.** Today it is always `[Person, speaker]`; the check guards jobs that don't
  exist yet. Kept as one line so that M2 can't silently give a job a person's mail.
- **Origin *and* header.** Either alone stops a cross-site form; both cost one line each and the header also forces a
  CORS preflight. Kept; it is the only route that has them.
- **`mail_read`'s `thread` flag.** `mail_search` could take a thread id instead. Kept: Hermes reads whole threads daily.
- **`SecretAsk` on `ApprovalView`.** The web could parse the reason text instead. Deleted that idea: the server-rendered
  part exists so the agent can't shape what the card says Meshstead knows.
- **The `IMeshsteadPlugin` interface.** Program.cs could register four types directly. Kept: it is what keeps the core's
  composition free of mail names, and what a loader will call.
- **Task 5's web card as its own task.** It could fold into Task 4; kept apart so the server route (risky) and the UI
  (not) get reviews sized to each.
- **Not deleted, and not added:** a status field on `Connection` (readability is computed), a revoke-at-provider step, an
  admin view, an Add button on My connections, a body-collapse rule on the send card. Each is a line in "NOT in release 1".

## Questions for the owner

1. **JMAP with a Fastmail API token instead of an app password** (Ruling 1)? It lets the core sign every request so the
   plugin never holds the secret, needs no new package, and matches Hermes's own notes; the cost is a fake JMAP server
   in tests. And: does the throwaway Fastmail account's plan allow API tokens?
2. **Mail tools, sends included, only in the owner's private chat** (Ruling 3)? It keeps send cards and the secret card
   in front of the owner alone; a room-visible send comes with release 2's other-member card.
3. **The paste check refuses** (400) a message holding a key shape or the poster's own secret (Ruling 9); there is no
   "send anyway" in release 1. Refuse, or warn?
4. **Removing a connection keeps its "Always allow" rules** (keyed to that account; listed and revocable in Settings →
   Approvals), rather than revoking them (Ruling 10). Keep or revoke?
5. **An install without the key file starts with connections off** (no upgrade step forced), and the recovery key is
   the key itself printed once, with no typed-back confirmation (Ruling 7). Enough for release 1?
