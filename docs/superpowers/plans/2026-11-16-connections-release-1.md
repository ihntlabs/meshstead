# Connections Release 1 Implementation Plan ("connect my mail in chat; read it; send with a tap")

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A person connects their Fastmail account from a chat card, the agent reads their mail in their private chat, and
sends mail only after the person approves a card that shows the whole message, without the model, the transcript, the
logs, the traces or the backups ever holding the secret.

**Architecture:** The core gains three things: an encrypted store (`SecretBlob`, AES-GCM under a key file outside the
data volume and the backup), one new card (`ask_for_secret`, which *is* an approval card with a masked field in place
of Approve), and a `Connection` record with a My connections page. Everything about mail lives in a plugin,
`Meshstead.Plugins.Mail`, referenced statically and shipped in the box, that sees only `Meshstead.Abstractions`: it
declares a connection kind (Fastmail) and three ordinary `ITool`s, and reaches the speaker's own connection through one
narrow interface whose HTTP client the core has already bound to the recorded hosts and signed with the secret. Sends
use the existing approval card and standing rules; the one change there is that an approved call must still match the
card's standing key in every mode (Ruling 12).

**Revision 2 (2026-11-18): Home Assistant first (Jeff, 2026-11-17).** Tasks 1, 2a, 2b's seam, 3, 4, 5 and 6 are executed by
`docs/superpowers/plans/2026-11-18-connections-ha-first.md` with its deltas, which win where they differ (origins in place of
hosts, an address field on the secret card, internal destinations, the owner's own job runs). 2b's Fastmail half, Task 7 and
Task 8 follow as that plan's Milestone F. Rulings 3, 5 and 6, the contract table, the idiom line and the "Verified" row on
`InitiatedBy` are amended below; the rest of this plan stands.

**Tech Stack:** .NET 10, WolverineFx 6.64 + Marten 9.59, Wolverine.HTTP, `System.Security.Cryptography.AesGcm`,
`HttpClient` + `System.Text.Json` (JMAP needs no mail library), xunit.v3 + Shouldly + Alba + Testcontainers, Vue 3 +
Vitest. **No new NuGet or npm package.**

**Spec:** `docs/superpowers/specs/2026-11-15-connections-simplification.md` (binding: Decisions, §1–§7). The three older
specs (`2026-11-15-connections-and-secrets-design.md`, `…-member-grants-design.md`, `…-agent-mailbox-design.md`) are
archived reference; this plan takes from them only the mechanisms named in Rulings (envelope and associated data §1,
the card's two-part layout §3b, scrubbing §8, TLS and host rules §3g), never their scope.

## Review response: Fable's plan review 1 (approve after named fixes; 0 Critical, 12 Important, 16 Minor)

Review: `.superpowers/plan-review-1.md` in this worktree. Owner rulings on the five questions are recorded as Rulings 3,
9, 10 and 7.

| # | Change | Finding |
|---|---|---|
| R1 | Every approved `ExecuteTool` carries the card's `StandingKey`; the call is refused when the tool's need now names another key, whatever the mode, so "Approve once" binds the account (Ruling 12, Task 4). | I1 |
| R2 | The model call is scrubbed by a delegating chat client applied at both places a client is made (`DecideNextHandler.cs:139`, `CompactThreadHandler.cs:133`), so the summarizer is covered; the `DecideNextHandler` surgery is gone. Test `the_summarizer_never_sees_it`. | I2 |
| R3 | `keys.sh init` gives the key **directory** the container uid too, prints `restart core`, and Milestone A checks the key is readable inside the container. | I3 |
| R4 | Associated data binds the payload only (the wrap takes none); freshness compares unwrapped data keys; `a_wrapped_key_moved_…` deleted. `Account` joins the binding. | I4, M3 |
| R5 | The four tests that could not fail are fixed (the card's asker; the request object; the repoint mutation; both members as speaker). | I5 |
| R6 | `mail_send` validates its own arguments in code: no control, newline, bidi or zero-width characters in subject and addresses; an address only as a bare addr-spec; the quoted original flattened and cut; undeclared properties and over-limit values refused. | I6 |
| R7 | Order is 1, 2a, 2b, 3, 4, **6**, 5 → A, so the paste check and result scrub exist before a real token is connected; the Fastmail token shape ships in Task 6. | I7 |
| R8 | The "ids, kinds and counts" constraint covers logs, spans, ProblemDetails and new message types; cards, standing rules and tool results hold mail content under `Person(owner)`. | I8 |
| R9 | Results and prompts are scrubbed of held secrets of **20 characters or more** (arguments keep today's 8); a pre-step checks APPSVR2's provider keys for placeholders; test `ordinary_mail_text_around_a_token_survives`. | I9 |
| R10 | Task 2 split into 2a (store) and 2b (plugin and kind); the kind check is tested in 2b. Nine tasks. | I10 |
| R11 | `ask_for_secret` is always offered (`ToolRegistry.AlwaysOffered`), as a `Read` tool; the empty state says who gives the mail tools. | I11 |
| R12 | Cut: `deploy/secret-scan.sh` and its tests (four lines in the live check instead), `SecretSubmitLimiter` and the 429, `KekId` and `show-id`, the wrap's associated data. | I12 |
| R13 | Stale citations fixed: `WebFetchTool.CreateHandler` (`WebFetchTool.cs:142`); the personal page is **Always allowed** (`settingsNav.ts:9`); the prompt is not the only model input (`CompactThreadHandler.cs:135`). | M1, M2, review §2 |
| R14 | Minors taken: M4 arguments behind Details on a long card; M5 Always-allow wording; M6 exact recipient set said; M7 `folder: "all"`; M8 response caps; M9 no plugin-made HTTP clients; M10 pre-set `Authorization` or user-info refused; M11 `keys.sh` reads `deploy/.env`; M12 README separates the two key sets; M13 card sentences for 403 and 503; M14 where the pending card comes from, and the hub's anonymous object; M15 stub-tar row and plugin-startup test cut; M16 prompt-injection note and a help link. `BringsOutsideContent` is in Task 7's text. `approving_once_sends_exactly_what_the_card_showed` names its mutation. | M1–M16 |

---

## Owner decisions this plan carries (2026-11-15/16)

- ~~Fastmail first~~ **Home Assistant first, then Fastmail (Jeff, 2026-11-17; revision 2)**; keep `Connection` provider-agnostic. **Email is a plugin by design**: the core does not know what
  IMAP, SMTP or JMAP is. The plugin is referenced statically; no loader, manifest, versioning or plugin settings page
  (roadmap 0.3, built when a second plugin needs it).
- Six floors (spec §4). The permission model is the existing approval card. Few concepts, no dials.
- Answers to the plan's questions (2026-11-16): private chat only (Ruling 3); the paste check refuses (Ruling 9); Remove
  keeps "Always allow" rules, and the dialog says so (Ruling 10); no forced upgrade step and a recovery key printed once
  are enough, after the key-directory fix (Ruling 7).

## Rulings

1. **Fastmail via JMAP with an API token, not IMAP/SMTP with an app password.** *Why:* (a) Fastmail's developer page
   says JMAP takes `Authorization: Bearer <API token>` at `https://api.fastmail.com/jmap/session`, and app passwords are
   for the other protocols (fastmail.com/dev, read 2026-11-15); (b) JMAP is HTTPS, so the core attaches the credential
   itself and pushes every request through the guard `web_fetch` already uses (`GuardedConnector`, `GuardedConnector.cs:39`;
   `WebFetchTool.CreateHandler`, `WebFetchTool.cs:142-160`): **the plugin never holds the secret**; (c) no new package
   (IMAP needs MailKit); (d) the owner's Hermes assistant already found JMAP better for Fastmail organisation, which is
   where release 1.x goes; (e) one protocol covers read and send. *Cost:* no testable local Fastmail; tests use an
   in-process fake JMAP server and the live check is the reality check. *Later providers:* Gmail comes with OAuth on its
   HTTPS API (same shape); iCloud and Outlook app passwords need IMAP/SMTP, which adds one thing to the contract (below).
2. **The secret card is an approval card.** `ask_for_secret`'s `ApprovalNeededAsync` returns an `ApprovalNeed` (Target
   `Person(speaker)`, no keys), so it parks the turn, expires (24 h, `TurnConfiguration.cs:32`), is answered by Deny and
   reaches the person by the hub through code that exists. The web draws it with a masked field. The value goes by a
   JSON POST to one new route, which checks it with the provider, stores it, then grants the card through the same
   `ApprovalDecisions.DecideAsync` the Approve button uses (`ApprovalDecisions.cs:22`). The re-run tool reads the store
   and answers fixed text; a plain grant (no value) truthfully answers "No Fastmail connection was saved".
3. **Owner ruling: every mail tool and the secret card work only in the speaker's private chat** (turn audience exactly
   `{speaker}`), sends included, so the send card and the secret card are never shown to anyone else (card audience is
   the turn's audience, `ApprovalHandlers.cs:476`). Enforced in `IConnectionAccess` (Task 3) and in `ask_for_secret`
   before any card (Task 4). **Revision 2:** a turn initiated by the speaker's own job (built only in their private room, with
   them as its whole audience, `TurnContextBuilder.cs:43-49`) counts as their private chat for the connection tools;
   `ask_for_secret` still needs a person's turn.
4. **The tool never chooses the account.** `IConnectionAccess.ForSpeakerAsync(kind)` takes no person, id or context:
   the core binds it to the call's own `TurnContext` (rebuilt from the authenticated `ExecuteTool`,
   `ExecuteToolHandler.cs:81`), so a plugin cannot ask for someone else's connection. One connection per (person, kind).
5. **Associated data binds the sealed payload to its connection** (archived core §1, N-8): org, owner, connection id,
   kind, account and the ~~hosts~~ **origins (scheme, host, port; revision 2)** recorded at connect time, fixed-width binary, supplied from the `Connection` the caller
   resolved, never from the blob. The wrapped data key carries no associated data: moving it alone gives the wrong data
   key, moving the whole blob hits the payload's binding. A repointed `SecretBlobId`, an edited host list or account
   reads as "can't be read".
6. ~~**The credential reaches only the hosts recorded at connect time**, over `https` on 443, through `GuardedConnector`
   (public addresses only, rebinding-safe), no redirects, no cookies, default certificate validation, at most 5 MB per
   response. No TLS or port field in the contract: release 1 has one transport.~~ **Revision 2: the credential reaches only a
   recorded origin**: a public host over `https`, or an internal destination (an admin-listed exact host and port, with the
   addresses pinned when it was allowed) over `http` or `https`; through `GuardedConnector` and its floor; no redirects, no
   cookies, no connection reuse, default certificate validation, at most 5 MB per response. One transport still.
7. **The key file (owner: accepted).** 32 random bytes in `/etc/meshstead/keys/kek` on the host; the directory (0700)
   and the file (0400) both owned by the core container's uid; bind-mounted read-only at `/run/meshstead-keys`. Never in
   `/data`, `deploy/.env` or the backup directory. `deploy/keys.sh init` makes them, prints the recovery key once (the key
   itself, base32 in groups) and says to restart core; `keys.sh restore` writes it back. A start without a readable key
   runs with connections off (the card says why). Cut from archived core §1: confirm marker, key ids, rotation, re-wrap,
   TPM/KMS, provider-key migration.
8. **Scrubbing reuses `IKnownSecrets`.** A `ConnectionSecrets : IKnownSecrets` lists every readable connection's
   secret, so the argument scrub (`DecideNextHandler.cs:486-499`), `web_fetch`'s key check (`WebFetchTool.cs:201`), and
   the new result and model-input scrubs (Task 6) all cover it. Install-wide: an API token is random, so "is this
   someone's token?" is an oracle only for someone who already holds it. **Results and model inputs** are scrubbed of
   held secrets of `SecretForms.ContentMinLength = 20` characters or more, so a short placeholder provider key can't
   cut ordinary words out of mail and prompts; arguments keep today's 8 (`SecretForms.cs:15`). The secret card refuses a
   value under 20 characters, so every connection secret is in the content set.
9. **Owner ruling: the paste check refuses.** There is no paste check today (`PostMessage.Validate`,
   `PostMessage.cs:27-30`, checks length and archive only). Release 1 adds the first, server-side: a message holding a
   known key shape (`KeyShapes.LooksLikeAKey`, gaining the Fastmail shape) or **any** held secret of 20+ characters in any
   `SecretForms` spelling is refused (400), with no "send anyway"; the sentence points to the secure card. Any held
   secret, not only the poster's, by Ruling 8's reasoning, and so that another member's paste is never stored either.
10. **Owner ruling: Remove deletes the connection and its blob at once and keeps "Always allow" rules.** Rules made from
    send cards stay listed under **Always allowed** and are keyed to the account (`mail-to:{from}|…`), so they cover
    nothing unless the same person reconnects the same account; the Remove dialog says so. No revoke at the provider
    (the dialog says to delete the token in Fastmail too).
11. **The plugin seam is one interface and two lists.** `IMeshsteadPlugin { Id, Tools, ConnectionKinds }` (types), and
    the core's `AddMeshsteadPlugin(plugin)` registers each as a singleton `ITool` / `IConnectionKind`. This keeps
    `Meshstead.Abstractions` package-free (`LayoutTests.abstractions_stays_framework_free`, `LayoutTests.cs:70-75`) and
    is what a later loader calls after it finds the type.
12. **An approved call must still match the card's standing key, in every mode.** Today the key is compared only for
    "turn" and "always" (`ExecuteToolHandler.cs:139-140`; `ApprovedKey` is null for "once", `ApprovalHandlers.cs:242-243`),
    so after "Approve once" a send would go from whatever account is connected when it runs. `ExecuteTool` gains a
    trailing `string? CardStandingKey = null` (same `[MessageIdentity]`), set by `SendGrantedAsync` from
    `PendingApproval.StandingKey` on every grant, and `ExecuteToolHandler` refuses with today's sentence when it is set and
    differs from the re-asked need's `StandingKey`. A message from before it reads as null: no extra check.
13. **`ask_for_secret` is offered to every agent** (`ToolRegistry.AlwaysOffered`, `ToolRegistry.cs:60`), so a member can
    connect without an admin. It is `ToolEffect.Read` (its change happens on the secret route, not in the tool, and the
    re-run only reads the store), so offering it adds no "change nothing" sentence to listening turns
    (`DecideNextHandler.cs:190`). The mail tools are still ticked by an admin.

## The plugin contract (Abstractions) and why each field exists

`src/Meshstead.Abstractions/Connections/ConnectionContracts.cs`, namespace `Meshstead.Connections`:

| Member | Why mail needs it |
|---|---|
| `interface IConnectionKind` | One per provider the plugin can connect. |
| `string Id` (`"fastmail"`) | Stored on `Connection.Kind`; the values of `ask_for_secret`'s `service` enum; the key tools ask for. |
| `string DisplayName` (`"Fastmail"`) | The card, My connections, every sentence the agent gets. |
| `string SecretLabel` (`"API token"`) | The masked field's label (server-rendered part of the card). |
| `string SecretHelp` | One line saying where to make it; server-rendered, so the agent can't rewrite it. |
| `string? HelpUrl` | The provider's own help page, shown as a link beside `SecretHelp` (menu paths change; the page is the authority). |
| `IReadOnlyList<string> Hosts` (`["api.fastmail.com"]`) | The only hosts the credential may reach. Copied onto the `Connection` at connect time and bound into its associated data. **Revision 2:** recorded as origins (`https://api.fastmail.com:443`); empty for an address kind. |
| `string? AddressLabel`, `string? AddressHelp` (**revision 2**) | Null on both: a catalog kind (`Hosts`). Set on both: the card asks the person for the address (Home Assistant), recorded as the connection's one origin. |
| `IReadOnlyList<ConnectionSetting> Settings` (**revision 2**) | Plain lists the owner edits on My connections (Home Assistant's entity allow and deny lists); empty for Fastmail. Stored on the `Connection`, not bound into its associated data (no secret; a setting only narrows). `ConnectionUse` carries them to the plugin. |
| `ConnectionAuth Auth` (`enum { Bearer }`) | The core, not the plugin, attaches the secret, so it must know how. |
| `Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct)` | The validate step, run against the *candidate* before anything is stored; returns the account to show or the `Problem` sentence. |
| `sealed record ConnectionCheck(string? Account, string? Problem)` | Exactly one is set. |
| `interface IConnectionAccess { Task<ConnectionUse> ForSpeakerAsync(string kind, CancellationToken ct); }` | The only way a tool reaches a connection: the call's own speaker, this kind. Resolved from the call's `services`. |
| `sealed class ConnectionUse : IDisposable { HttpClient? Http; string? Account; string? Refusal; }` | `Http` is bound to the recorded ~~hosts~~ origins (revision 2; with `BaseAddress` for an address kind) and signs each request; `Account` is for the From line and the card; `Refusal` is the fixed sentence for the model. Disposing drops the secret. |
| `src/Meshstead.Abstractions/Plugins/IMeshsteadPlugin.cs`: `string Id; IReadOnlyList<Type> Tools; IReadOnlyList<Type> ConnectionKinds` | Ruling 11. |

Tools are the existing `ITool` (`ToolContracts.cs:104-115`): no tool-provider interface is added. **The core does not
enforce a tool's JSON schema** (`ExecuteToolHandler.cs:109` checks only that the arguments are an object), so every
plugin tool validates its own arguments in code.

**What the contract must carry later (not designed now).**
1. *IMAP/SMTP providers (iCloud, Outlook app passwords):* the core can't sign an IMAP `LOGIN`, so `ConnectionUse` gains
   a guarded socket opener (host and port from the record, implicit TLS) plus the credential for that one connection, or
   a SASL callback; `IConnectionKind` gains ports.
2. *Out-of-process or MCP plugins:* a wire for tool definitions, calls and results (already plain records), the
   approval need asked over that wire, and connection use as a **core-proxied request** ("send this HTTP request through
   my connection of kind X"), which the `HttpClient` handle already models. Plus a manifest (id, version, hash), an
   admin's install approval and a process boundary.
3. *Why in-process plugins are trusted code:* they share the core's memory, can resolve any registered service from the
   `services` a tool is given, and could reflect into the signing handler. The boundary here is compile-time
   (`LayoutTests`, ArchUnit) plus review: fine for first-party code in the box; a third-party plugin needs item 2.

## Prompt injection: what holds and what doesn't

- **Holds:** a send always shows its card with every recipient and the whole body, and "Always allow" is per exact
  recipient set and account; a link in mail is not a "seen" address, so `web_fetch` asks before fetching it; mail
  results are `Person(owner)`-scoped, so the turn's later outputs narrow to the owner; the sandbox has no route out.
- **Does not hold:** injected mail can drive any number of reads in the owner's private chat, and can make the agent
  write anything to a recipient set the owner already chose to "Always allow". Accepted (spec §7: the human is accountable).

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
  Constraints and Template notes), **as superseded by the idiom gate** (`.superpowers/briefs/idiom-gate.md`, revision 2):
  refusals as `ProblemDetails` from `LoadAsync`/`Validate`, no `IResult` (~~`LoadAsync` first, returning `IResult` first, never null~~); `[NotBody]` on loaded
  parameters; no read before the gate decides; writes returned as `IMartenOp`; one endpoint per file (`LayoutTests`);
  every new route gets a row in `Api/WireSurfaceTests` and `Architecture/EndpointAuthorizationTests`. Exception: the
  secret route reads its body raw (Task 4) and takes `HttpRequest`.
- **Wire compatibility.** `ExecuteTool` gains only the trailing `CardStandingKey` (Ruling 12); no new message type; no new
  stored enum. `MessageNameTests` unchanged.
- **Read the Critter Stack skills first:** `wolverine-http-fundamentals`, `wolverine-handlers-declarative-persistence`,
  `marten-advanced-indexes-and-query-optimization` (unique index), `wolverine-testing-integration-marten`.
- **Module rules.** `Meshstead.Plugins.Mail` references only `Meshstead.Abstractions` and has no `PackageReference`;
  no plugin type constructs an `HttpClient`, `HttpClientHandler`, `SocketsHttpHandler` or `Socket`. No assembly outside
  the plugin references it except `Meshstead.Web` (composition root). No file under `src/` outside
  `src/Meshstead.Plugins.Mail/` contains `jmap`, `imap` or `smtp` (case-insensitive). Only `ConnectionStore` reads
  `SecretBlob` or `Connection` (`ReadPathTests` rows; `ToolsModuleTests.OwnDocuments`, `ToolsModuleTests.cs:13`).
- **Logs, spans, ProblemDetails and any new message type hold ids, kinds and counts**, never a secret, an account
  address, a subject or a body. No `[Audit]` member on anything new. The approval card's reason, the standing rule's key
  and label, and mail tool results do hold addresses, subjects and bodies: they are the owner's, under `Person(owner)`,
  shown only in their private chat and their Always allowed page.
- **Exact copy** (verbatim; `{…}` filled in):
  - `ask_for_secret` refusals: `I can only take a secret in your private chat with me. Ask me there.` ·
    `"{service}" isn't something Meshstead can connect. It can connect: {DisplayNames, joined with ", "}.` ·
    `This Meshstead has no key for secrets yet, so it can't store one. An admin runs deploy/keys.sh init on the server first.`
  - `ask_for_secret` results: `{DisplayName} is connected. Its tools can use it now.` · `No {DisplayName} connection was saved.`
  - Card, server-rendered part: `{DisplayName} {SecretLabel}` (field label) · `{SecretHelp}` with `{HelpUrl}` as a link
    `How to make one` · `Meshstead stores it encrypted. {agent} never sees it. It is only ever sent to {hosts joined with ", "}.` ·
    quoted part heading `{agent} says:` · buttons `Connect`, `Don't allow` · after a 403:
    `This page couldn't send it safely. Reload the page and try again.` · after a 503: the server's title.
  - `ConnectionUse.Refusal`: `You haven't connected {DisplayName}. Call ask_for_secret with service "{kind}" to ask for it.` ·
    `I can only use your {DisplayName} in your private chat with me.` · `Your {DisplayName} connection can't be read any
    more. Call ask_for_secret with service "{kind}" to connect it again.`
  - Secret route answers: 403 empty (origin or header) · 404 empty · 409 empty (card lapsed) · 400 `That's too short or
    too long to be a {SecretLabel}.` · 400 `{ConnectionCheck.Problem}` (scrubbed of the candidate) · 503 `This Meshstead
    has no key for secrets yet.`
  - Paste check (400 title): `That looks like a password or key. Don't paste it into a chat: when an agent needs one, it asks with a secure card.`
  - My connections: page title `Connections` · empty `Nothing connected yet. In your private chat, ask an agent to
    connect Fastmail. To read and send mail with it, an admin gives that agent the mail tools.` · row status `Ready` /
    `Can't be read: ask an agent to connect it again` · Remove dialog `Remove {DisplayName} ({account})?` with
    `Agents will no longer be able to use it. To stop the token working at {DisplayName} too, delete it in {DisplayName}'s settings.`
    and `Mail you chose to always allow from this account is allowed again if you connect the same account later.`
  - Mail tool copy: Tasks 7 and 8.
- **Implementer routing** (revision 2: the HA-first plan's routing table governs Tasks 1-6). Tasks 1, 3 and 4 **[Opus]** (crypto, the guard, the card route and Ruling 12); 2a, 2b, 6, 7,
  8 **[Sonnet, thinking high]**; 5 **[Sonnet]**. **Every task gets an Opus review that re-runs its named mutations**;
  Tasks 1, 3, 4, 6 and 8 the deepest (Task 8 holds floor 4). Every brief says: "If this brief disagrees with the code, or
  a test it asks for could not fail on its bug, stop and report; don't work around it."
- No personal names in code, tests or copy (tests say member, other member, admin). Commit style `feat(connections): …`,
  `feat(mail): …`, `test(connections): …`, body of `-` bullets, ending with the session trailer the controller gives.

## Verified against `origin/dev` 2046073 (each assumption the plan rests on)

| Assumption | Where |
|---|---|
| A tool asks for approval with `ApprovalNeed(Reason, Target)` + `TurnKey`/`StandingKey`/`StandingLabel`; `Fails(message)` declines before any card. | `ToolContracts.cs:70-102` |
| `ExecuteToolHandler` re-asks the need on an approved send and refuses a changed target, and a changed key **only** for "turn"/"always". | `ExecuteToolHandler.cs:39-44,121-144`, `ApprovalHandlers.cs:238-243` |
| The arguments are checked only for being a JSON object; the schema is advice to the model. | `ExecuteToolHandler.cs:109-110` |
| A non-`Read` tool is claimed once per call (`ToolRun`), so a redelivered send runs once; its reply is stored on the run. | `ExecuteToolHandler.cs:113-119,149-158,393-410` |
| The call's scope (`ToolCallScope`) is filled before the approval question. | `ExecuteToolHandler.cs:81-104`, `ToolCallScope.cs:8-23` |
| A tool exception's message goes back to the model and is logged with the exception. | `ExecuteToolHandler.cs:257-261` |
| The card's audience is the turn's audience; target and keys come from the tool. | `ApprovalHandlers.cs:469-477` |
| A standing rule or turn allowance runs a covered call with no card, re-checking authority now. | `ApprovalHandlers.cs:412-430`, `StandingRules.cs:19-28` |
| For a `Person` target only that person approves, and only their own request; "always" only to the asker. | `ApprovalAuthority.cs:51-54,87-88` |
| Grant and deny are one function the routes share; pending cards are `thread.PendingApprovals`. | `GrantApproval.cs:18-34`, `ApprovalDecisions.cs:22-72`, `ListApprovals.cs:27-29` |
| `StandingApprovalRule` = owner + tool + target + key + label, inline snapshot, listed by owner, revocable. | `StandingApproval.cs:33-80`, `Program.cs:205-212`, `ListStandingApprovals.cs:16-40` |
| The card is drawn by `ApprovalCard.vue` from `ApprovalView`, built in the list and in the hub (an anonymous object there). | `ApprovalCard.vue:40-71`, `ApprovalView.cs:17-32`, `ListApprovals.cs:31`, `HubTurnNotifier.cs:156-175` |
| A person's own page is `/settings/approvals`, labelled **Always allowed**. | `router.ts:23-24`, `settingsNav.ts:8-10`, `features/settings/api.ts:16-17` |
| The web client sends JSON with no custom header today. | `shared/api/client.ts:14-20` |
| Tools are every `ITool` in the container, validated at startup; `artifact_read` is the only always-offered tool. | `ToolsServices.cs:27`, `ToolRegistry.cs:30-52,60` |
| An optional turn offered a non-`Read` tool is told to change nothing unless the message is its own. | `DecideNextHandler.cs:190` |
| `IKnownSecrets` sources are asked by the argument scrub and `web_fetch`; provider keys and the sandbox token are sources. | `IKnownSecrets.cs:8-12`, `DecideNextHandler.cs:69,486-499,601-617`, `ToolsServices.cs:36-37`, `Program.cs:145` |
| `SecretForms.Scrub`/`ScrubText` take a held list (8-character floor), null = could not check; a part-encoded remnant replaces the whole string. | `SecretForms.cs:15-27,67-106,150-151` |
| A model client is made in two places: the step and the summarizer (which builds its own input from history). | `DecideNextHandler.cs:139,221,693`, `CompactThreadHandler.cs:133-137` |
| Test hosts replace the provider factory with one that wraps the fake model for provider `fake`. | `MeshsteadFixture.cs:119-121`, `FakeChatClient.cs:295-307` |
| A `Person`-scoped result is withheld from the model when anyone else is in the audience. | `VisibilityPolicy.cs:54-55`, `MartenConversationReader.cs:64` |
| Marten documents: `opts.Schema.For<T>()` in `Program.cs`, unique indexes as on `SharedList`; lightweight sessions; `AutoApplyTransactions`. | `Program.cs:147-226,200-203,305` |
| Provider keys use Data Protection with the ring in `/data/keys`, which `backup.sh` tars beside the dump as `meshstead-keys-*.tar.gz`. | `Program.cs:65-70`, `backup.sh:51,77-79` |
| `backup.sh` reads settings from `deploy/.env` without sourcing it. | `backup.sh:22-36` |
| The core container is read-only, runs as `app`, mounts only `core-data:/data`, reads `deploy/.env`. | `compose.yaml:22-27`, `Dockerfile:30-31` |
| The guarded connector and the guarded handler (no redirects, no proxy, no cookies) exist. | `GuardedConnector.cs:39`, `WebFetchTool.cs:142-160` |
| Telemetry: Wolverine, Marten and ASP.NET spans; request path/query/user agent dropped; exceptions as type only; outgoing HTTP not traced. | `Telemetry.cs:36-60,91-96`, `Program.cs:265-271` |
| Test hooks: a span recorder in the host's tracer provider, captured logs, a whole-table scan helper. | `TelemetryRecorders.cs:14`, `MeshsteadFixture.cs:48,56,126`, `LifecycleLeakTests.cs:101-124` |
| Module reference rules are a theory over csproj files; Abstractions must stay package-free "so plugins reference only it". | `LayoutTests.cs:35-51,70-75` |
| ~~`TurnContext.InitiatedBy` is hard-coded `[Person, speaker]`; only people start turns.~~ **Stale (revision 2):** `InitiatedBy` is `[Person]` or `[Job]` on 2d1d174. | `TurnContext.cs:3`, `TurnContextBuilder.cs:43-46` |
| No paste check exists. | `PostMessage.cs:27-30`; `KeyShapes` used only in `WebFetchTool.cs` and `HtmlText.cs` |

---

## What is NOT in release 1 (one line each)

- A card for someone other than the asker (Amanda's ham) — spec §2 item 6, release 2.
- ~~Job turns and `schedule_followup`; a real `InitiatedBy` — §2 item 7, M2.~~ **Revision 2:** an owner's own job turn may use
  connections for tools that ask nothing or are covered (HA-first plan); `schedule_followup` stays later.
- Google OAuth, Gmail, Calendar — §2 item 8; Decisions (spike S1 when release 2 is planned).
- IMAP/SMTP providers (iCloud, Outlook, Gmail app password) — §2.4 lists them; they need contract item 1 above.
- The agent's own inbox and inbound sender authentication (floor 6) — §2 item 9, "Later".
- Secrets in sandbox runs, scripts that read a token — §6 intent note; §7 "Hermes-style scripts … wait".
- Passkey step-up when adding a credential — §6 "Cut", §7.
- CSRF middleware for every route (only the secret route gets an Origin/header check) — §6 "Cut".
- `ConnectLink`/bound pages, `HeldSecret` lifetimes, fingerprints, key ids, rotation and re-wrap, the exposure bulk action — §6 "Cut".
- A rate limit on the secret route — not in the spec; a signed-in member with their own pending card, and a token that can't be guessed.
- Moving provider keys off Data Protection (they stay in `/data/keys` and its backup) — not in §2; archived core §1 migration.
- An expiry or count on "Always allow" — §7.
- The admin switch "Members may 'Always allow' sends" — §4 says "if wanted"; default on is today's behaviour, so no code.
- Admin → Connections (an admin removing someone's connection) — not in §2.
- Adding a connection from My connections (only the chat card) — §2.2 "the only new card".
- Mail organisation (move, flags, folders, filters), forward, attachments, unsubscribe, identity choice, default Cc, the
  inbox check job — "Hermes operations" below.
- Customer-service inbox, a person's own model key, password-manager import, Microsoft, Telegram paste handling — §6
  intent notes. LAN mail servers: possible through internal destinations (revision 2), no separate design.

## The owner's Hermes mail operations: release 1 or later

Sized against her live assistant (skills and cron scripts, read-only look, 2026-11-16).

| Operation | Release 1 | Later (what it needs) |
|---|---|---|
| List folders | Yes: `mail_search` with an unknown `folder` answers with the folder list | — |
| List / search / read messages, whole threads | Yes: `mail_search` (one folder, or `"all"`), `mail_read` (`thread: true`) | — |
| Threaded reply (In-Reply-To / References) | Yes: `mail_send` with `in_reply_to` | — |
| Compose | Yes: `mail_send` | — |
| Confirm recipients from the stored Sent copy | Yes: `mail_send` reads the stored message back | — |
| Move / copy (archive), flags (seen) | No | `mail_move`, `mail_mark`: Write tools, card with "Always allow" keyed to the target folder. First follow-on. |
| Forward, attachments | No | blob download/upload hosts in the catalog, size limits, card shows attachments |
| Create a folder; import filter rules (JSON); sweep the Inbox | No | `mail_folder_create`; rules import is a Fastmail-specific JSON path with its own card |
| Unsubscribe (RFC 8058 one-click) | No | a POST to an address from mail: its own card (outside content, outbound request) |
| Identities / aliases | Default identity only (the one whose address is the account's) | `from` argument choosing among the account's identities, shown on the card |
| CC the principal on anything written in their name | No | optional default Cc on the `Connection`, off by default, shown on the card |
| 10-minute inbox job with a digest that skips the model when unchanged | No | **`mail_check` primitive** (below), with M2 jobs |

**Later note: `mail_check`.** A plugin operation (a tool, later a job step) that files mail the owner's standing rules
already cover, then returns a **stable digest** of the human mail still in the Inbox (sorted ids, senders, subjects; no
bodies) and its hash. The job runner compares the hash with the last run's and starts no turn when it is unchanged
(zero tokens on a quiet inbox); transient failures retry with backoff (Wolverine's policies) and error detail goes to the
job's own log, scrubbed. Designed with M2 scheduling, not now.

**Policy lessons, as skill or instruction text, not core rules:** act silently inside existing authority, then archive;
speak only for decisions, money, dates, commitments, unknown senders, stuck work; trust is not authority; don't re-ask
owner-confirmed routine mail (that is "Always allow" on the card); CC the principal (the later default-Cc option);
confirm recipients from the stored Sent message (built into `mail_send`).

**Skills import compatibility note (for skills plan Task 9):** a Hermes mail skill that describes search, read and reply
works on release 1's tools by name; one whose steps archive, flag, forward, unsubscribe or create folders will hit "there
is no tool named …" until the follow-on tools exist; one that runs a script holding a token cannot work until sandbox
secrets (spec §6), and the importer's "Needs a connection" line should say so.

---

## File Structure

```
src/Meshstead.Abstractions/Connections/ConnectionContracts.cs   IConnectionKind, ConnectionAuth, ConnectionCheck, IConnectionAccess, ConnectionUse
src/Meshstead.Abstractions/Plugins/IMeshsteadPlugin.cs          IMeshsteadPlugin
src/Meshstead.Abstractions/Secrets/SecretForms.cs               + ContentMinLength = 20
src/Meshstead.Tools/Connections/SecretKey.cs        the key file: load, checks, "off" state
src/Meshstead.Tools/Connections/SecretBox.cs        Seal/Open (AES-256-GCM, a data key per secret wrapped by the key), SecretBinding
src/Meshstead.Tools/Connections/SecretBlob.cs       document
src/Meshstead.Tools/Connections/Connection.cs       document
src/Meshstead.Tools/Connections/ConnectionStore.cs  the only reader/writer of SecretBlob and Connection
src/Meshstead.Tools/Connections/ConnectionSecrets.cs IKnownSecrets over readable connections
src/Meshstead.Tools/Connections/ConnectionAccess.cs  IConnectionAccess; SigningHandler; SignedClient
src/Meshstead.Tools/Connections/ConnectionTransport.cs IConnectionTransport + GuardedConnectionTransport
src/Meshstead.Tools/Connections/AskForSecretTool.cs  ask_for_secret
src/Meshstead.Tools/{ToolsServices,ToolRegistry,ToolCallScope,ExecuteToolHandler}.cs   registrations, AddMeshsteadPlugin; AlwaysOffered; + Context; Context, CardStandingKey check, result scrub
src/Meshstead.Tools/BuiltIn/KeyShapes.cs             + the Fastmail token shape
src/Meshstead.Messages/ToolMessages.cs               ExecuteTool + trailing CardStandingKey
src/Meshstead.Agent/Turns/ApprovalHandlers.cs        SendGrantedAsync sets CardStandingKey
src/Meshstead.Agent/Providers/SecretScrubbingChatClient.cs (new) scrubs every model input
src/Meshstead.Agent/Turns/{DecideNextHandler,CompactThreadHandler}.cs   wrap the client where it is made (:139, :133)
src/Meshstead.Web/Connections/{SubmitSecret,SecretAsk,ListMyConnections,RemoveConnection}.cs
src/Meshstead.Web/Chat/{ApprovalView,ListApprovals,HubTurnNotifier,PostMessage}.cs   secret block; paste check
src/Meshstead.Web/Program.cs, Meshstead.Web.csproj   schema, key, AddMeshsteadPlugin(new MailPlugin()), the plugin reference
src/Meshstead.Plugins.Mail/                          Meshstead.Plugins.Mail.csproj  MailPlugin.cs  FastmailKind.cs  Jmap.cs
                                                     MailSearchTool.cs  MailReadTool.cs  MailSendTool.cs  SendCard.cs (pure)  MailArgs.cs  PlainText.cs
Meshstead.slnx                                       + the plugin project
deploy/keys.sh  deploy/compose.yaml (key dir mount)  README.md ("Connections and the secrets key")
tests/deploy/keys_test.sh
tests/Meshstead.Web.Tests/Connections/   SecretBoxTests.cs  SecretKeyTests.cs  ConnectionStoreTests.cs  FastmailKindTests.cs  ConnectionAccessTests.cs
                                         SecretCardTests.cs  CardKeyTests.cs  MyConnectionsTests.cs  ScrubTests.cs  PasteCheckTests.cs
tests/Meshstead.Web.Tests/Mail/          FakeJmap.cs  MailReadToolTests.cs  MailSendToolTests.cs  SendCardTests.cs
tests/Meshstead.Web.Tests/Leak/          SecretLeakTests.cs  SecretScan.cs (the whole-database, logs and spans scan)
tests/Meshstead.Web.Tests/Architecture/  PluginBoundaryTests.cs; rows in LayoutTests, ToolsModuleTests, ReadPathTests, EndpointAuthorizationTests
tests/Meshstead.Web.Tests/Api/WireSurfaceTests.cs  rows for the three routes
web/src/features/connections/            types.ts  api.ts  pages/ConnectionsPage.vue  components/SecretCard.vue
web/src/{app/router.ts, app/settingsNav.ts, features/chat/components/{Conversation,ApprovalCard}.vue, features/chat/types.ts, shared/api/client.ts}
web/tests/                               SecretCard.spec.ts  ConnectionsPage.spec.ts  ApprovalCard.spec.ts (+ Details row)
```

---

## Milestones and execution order

Order: **1, 2a, 2b, 3, 4, 6, 5 → [Milestone A] → 7 → [Milestone B] → 8 → [Milestone C]**. Task 6 runs before Task 5 so
the paste check and the result and model-input scrubs exist before a real token is connected (it needs Task 2a's
`ConnectionSecrets` and a test tool, not Task 5 or 7). Deploys are Jeff's, after the milestone's Opus reviews, with the
backup and rollback routine (`.superpowers/deploy-preview.sh`, then `docker compose ps` for `Restarting`).

**Before the first deploy (APPSVR2):**
1. Check the stored and configured provider keys for placeholders (Ruling 8): in Admin → Model keys, every key that is
   set should be a real key; a configured placeholder in `deploy/.env` under 20 characters is harmless to the new scrubs,
   one of 20 or more is replaced or removed.
2. `sudo deploy/keys.sh init`; store the printed recovery key in the password manager, never beside the backups; then
   `docker compose restart core` (the key is read once at start).
3. `docker compose exec core test -r /run/meshstead-keys/kek && echo readable` prints `readable`.

- **Milestone A — first demo (after Tasks 1–6): "connect Fastmail in chat".** In a private chat with any agent
  (`ask_for_secret` is always offered): first paste the token as a chat message. **See:** refused with the paste
  sentence. Then: "Connect my Fastmail." **See:** a card with the server-rendered part (Fastmail, API token, the help
  line and link, "only ever sent to api.fastmail.com") and, quoted, what the agent said; paste the token; Connect. The
  agent says Fastmail is connected and never repeats it. **Always allowed** is unchanged; Settings → **Connections**
  lists Fastmail with the account address, `Ready`, Remove. A wrong token: the card stays and says Fastmail refused it.
  A shared room: "I can only take a secret in your private chat with me." Confirm the token starts `fmu1-` (Task 6's
  shape); if not, correct the shape before Milestone B. Run the four-line check (Task 8 Step 6, item 8) with this
  throwaway token.
- **Milestone B (after Task 7): "what's in my inbox?"** Tick `mail_search` and `mail_read`. "What's unread in my inbox?",
  "Read the one from <sender>", "Show me that whole thread", "Find the mail from <sender> anywhere." No card. In a shared
  room: "I can only use your Fastmail in your private chat with me." Remove on My connections → the next ask says it
  isn't connected.
- **Milestone C (after Task 8): "send with a tap".** The full live check (Task 8 Step 6).

---

### Task 1 [Opus]: The secrets key and the box

**Files:**
- Create: `src/Meshstead.Tools/Connections/SecretKey.cs`, `SecretBox.cs`, `deploy/keys.sh`, `tests/deploy/keys_test.sh`
- Modify: `deploy/compose.yaml` (core `volumes`), `README.md` (new section "Connections and the secrets key"; restore
  steps gain `keys.sh restore`; says plainly that `meshstead-keys-*.tar.gz` in the backups is the Data Protection ring
  for sign-ins and model keys, **not** the secrets key, which is never backed up)
- Test: `tests/Meshstead.Web.Tests/Connections/SecretBoxTests.cs`, `SecretKeyTests.cs`

**Interfaces:**
- Produces (namespace `Meshstead.Connections`):
  - `sealed class SecretKey` — `static SecretKey Load(string dir, string dataDir, ILogger log)`; `bool Present`;
    `internal ReadOnlySpan<byte> Bytes`; `string? Problem` (missing, unreadable, wrong size, readable by others, under
    the data dir). Config `Meshstead:Secrets:KeyDir`, default `/run/meshstead-keys`; file `kek`; exactly 32 bytes;
    refused if `(mode & 0o077) != 0` or the resolved path is under `Meshstead:DataDir`. Never throws at startup: a
    problem logs one Warning naming the problem kind only, and connections are off.
  - `readonly record struct SecretBinding(Guid Org, Guid Owner, Guid ConnectionId, string Kind, string Account, IReadOnlyList<string> Hosts)`
    with `byte[] Encode()`: version byte `1`, the three ids as 16 bytes each, then `Kind`, `Account`, the host count and
    each host (sorted ordinal), every string as a 4-byte big-endian length + UTF-8.
  - `sealed record SealedSecret(byte[] WrapNonce, byte[] WrappedDek, byte[] PayloadNonce, byte[] Payload)` (each
    ciphertext with its 16-byte tag appended).
  - `static class SecretBox` — `SealedSecret Seal(string secret, SecretBinding binding, SecretKey key)`: a fresh random
    32-byte data key and 12-byte nonces per call; payload = AES-256-GCM(data key, secret UTF-8, associated data
    `binding.Encode()`); wrap = AES-256-GCM(key, data key, **no associated data**); the data key array is zeroed after.
    `bool TryOpen(SealedSecret sealed, SecretBinding expected, SecretKey key, out string secret)`: false on an absent
    key or any authentication failure; never throws `CryptographicException` out. `internal static byte[] UnwrapForTest(SealedSecret s, SecretKey key)`
    (tests only, `InternalsVisibleTo` the Web test project).
- `deploy/keys.sh`: `init` (refuses if the file exists; `head -c 32 /dev/urandom`; `install -d -m 0700 -o <uid> -g <uid>`
  the dir, applied even when the dir exists (Docker's mount may have made it root-owned); `install -m 0400 -o <uid> -g <uid>`
  the file; uid from `MESHSTEAD_CORE_UID`, default `1654`; prints the recovery key once (base32 of the 32 bytes in groups
  of 4) and then `Now restart core: docker compose restart core`), `restore` (reads the recovery key from stdin, never
  argv; same ownership; refuses if a file exists unless `--replace`; prints the same restart line). `MESHSTEAD_KEY_DIR`
  and `MESHSTEAD_CORE_UID` come from the environment, else from `deploy/.env` read the way `backup.sh` does
  (`from_env_file`, `backup.sh:22-36`, copied), else the defaults (`/etc/meshstead/keys`, `1654`).
- `compose.yaml`, core service: `- ${MESHSTEAD_KEY_DIR:-/etc/meshstead/keys}:/run/meshstead-keys:ro` (short syntax, so a
  missing host dir is created and the app starts with connections off).

- [ ] **Step 1: Write the failing tests.**
  `SecretBoxTests`: `a_sealed_secret_opens_with_its_binding` (control); theory `it_does_not_open_under_another_binding`
  (org, owner, connection id, kind, account, a host added ✗; hosts reordered ✓); `every_seal_uses_a_fresh_data_key_and_nonces`
  (two seals of one value under one binding: `UnwrapForTest` gives different data keys, and no nonce repeats);
  theory `a_flipped_bit_anywhere_does_not_open` (each of the four byte fields); `another_key_does_not_open_it_and_does_not_throw`;
  `the_encoding_cannot_be_confused_by_joining` (`Kind="a", Account="bc"` ≠ `Kind="ab", Account="c"`; the same for hosts).
  `SecretKeyTests`: `a_32_byte_owner_only_file_is_present`; theory `these_files_leave_connections_off` (missing,
  unreadable, 31 bytes, 33 bytes, mode 0440, path under the data dir), each with its `Problem` and one Warning holding no
  path or byte of the key.
  `tests/deploy/keys_test.sh` (pattern of `backup_retention_test.sh`, stubs on PATH, temp dirs; `install` is a stub that
  logs its arguments and then does the copy without ownership): `init` calls `install -d` and `install` with `-o 1654 -g 1654`
  (and with `-o 2000` when `deploy/.env` sets `MESHSTEAD_CORE_UID=2000`), makes a 32-byte 0400 file, prints 16 groups and
  the restart line; a second `init` refuses and leaves the file byte-identical; `restore` from the printed text
  reproduces identical bytes; `restore` with the key on argv is refused; static checks: `backup.sh` names none of
  `/etc/meshstead/keys`, `MESHSTEAD_KEY_DIR` and `/run/meshstead-keys`, and `compose.yaml`'s `core-data`
  volume is not the key mount.
- [ ] **Step 2: Run** → FAIL (`SecretBox` does not exist; `keys.sh` missing).
- [ ] **Step 3: Implement** the signatures above. AES-GCM via `System.Security.Cryptography.AesGcm` with a 16-byte tag.
- [ ] **Step 4: Run** → PASS. **Mutations:** seal the payload without associated data → `it_does_not_open_under_another_binding`
  red; a static data key → `every_seal_uses_a_fresh_data_key_and_nonces` red; a static nonce → same test red; strings
  joined with `,` instead of length-prefixed → `…cannot_be_confused_by_joining` red; drop the mode check → the 0440 row
  red; drop the data-dir check → its row red; `install -d` without `-o` → the keys_test owner row red; `MESHSTEAD_CORE_UID`
  read from the environment only → the `.env` row red.
- [ ] **Step 5: Commit** `feat(connections): a secrets key outside the data and the backup, and the box that uses it`

---

### Task 2a [Sonnet, thinking high]: The contract, the documents and the store

**Files:**
- Create: `src/Meshstead.Abstractions/Connections/ConnectionContracts.cs`,
  `src/Meshstead.Tools/Connections/{SecretBlob,Connection,ConnectionStore,ConnectionSecrets}.cs`,
  `tests/Meshstead.Web.Tests/Leak/SecretScan.cs`
- Modify: `src/Meshstead.Tools/ToolsServices.cs` (store, `ConnectionSecrets` as an `IKnownSecrets`, `SecretKey`),
  `src/Meshstead.Web/Program.cs` (schema)
- Test: `tests/Meshstead.Web.Tests/Connections/ConnectionStoreTests.cs`; rows in `ToolsModuleTests.OwnDocuments` and `ReadPathTests`

**Interfaces:**
- Consumes: Task 1's `SecretKey`, `SecretBox`, `SecretBinding`, `SealedSecret`.
- Produces:
  - The contract table above, verbatim (`IMeshsteadPlugin` comes in 2b).
  - `sealed class SecretBlob { Guid Id; Guid OrgId; Guid Owner; byte[] WrapNonce; byte[] WrappedDek; byte[] PayloadNonce; byte[] Payload; DateTimeOffset CreatedAt; }`
  - `sealed class Connection { Guid Id; Guid OrgId; Guid Owner; string Kind; string Account; List<string> Hosts; Guid SecretBlobId; DateTimeOffset ConnectedAt; }`;
    schema `.Index(c => c.Owner)`, `.UniqueIndex(c => c.OrgId, c => c.Owner, c => c.Kind)`; `SecretBlob` plain.
  - `sealed class ConnectionStore(IDocumentStore store, SecretKey key)` (scoped):
    `Task<Connection> SaveAsync(OrgId org, PersonId owner, IConnectionKind kind, string account, string secret, CancellationToken ct)`
    — one commit: deletes the owner's existing connection of that kind and its blob, stores the new blob and connection
    (new ids, hosts copied from `kind.Hosts`) sealed under `SecretBinding(org, owner, connectionId, kind.Id, account, hosts)`;
    a unique-index loss is `ConnectionRaceException` (the route answers 409).
    `Task<Connection?> FindAsync(OrgId org, PersonId owner, string kind, CancellationToken ct)` ·
    `Task<IReadOnlyList<Connection>> ListAsync(OrgId org, PersonId owner, CancellationToken ct)` ·
    `Task<string?> SecretOfAsync(Connection c, CancellationToken ct)` (null = can't be read; binding built from `c`) ·
    `Task<IReadOnlyList<string>> AllSecretsAsync(CancellationToken ct)` (every readable one, all orgs) ·
    `Task<bool> RemoveAsync(OrgId org, PersonId owner, Guid connectionId, CancellationToken ct)` (one commit; false when
    not the owner's) · `static IMartenOp RemoveOp(Connection c)` for the endpoint's returned write.
  - `sealed class ConnectionSecrets(IServiceScopeFactory scopes) : IKnownSecrets` — `AllSecretsAsync`; an unreadable one is skipped.
  - `SecretScan` (test helper): `Task<ScanResult> EverywhereAsync(string secret)` — every table of every schema but
    `pg_catalog` and `information_schema`, every `text`/`varchar`/`json`/`jsonb` column (`::text like`) and `bytea` column
    (`position(… in col) > 0`), for the secret, its `%`-encoding and each `SecretForms.Encodings`; every `f.Logs.Entries`;
    every recorded span's name, tags, events (with their tags) and baggage. Reports counts per place; asserts on its own
    that it saw `mt_events`, a Wolverine incoming and outgoing envelope table, more than 10 tables and, when spans were
    recorded, more than 0 spans. (`LifecycleLeakTests.RowsHoldingAsync`'s approach, widened; that test keeps its own.)

- [ ] **Step 1: Write the failing tests.**
  `a_saved_connection_keeps_its_secret_only_in_its_blob` (`SecretScan` finds the marker secret in 0 rows; the connection
  row holds kind, account, hosts; control: the same scan finds a marker seeded into a chat message);
  `connecting_again_replaces_the_old_one` (one `Connection`, one `SecretBlob` after two saves; the first blob's id gone);
  `a_blob_pointed_at_another_connection_does_not_open` (raw SQL sets A's `SecretBlobId` to B's blob → `SecretOfAsync(A)`
  null, never B's value); theory `an_edited_record_does_not_open` (raw SQL changes A's account, adds a host);
  `remove_takes_the_blob_with_it_in_one_commit` (`f.CommitFailure` armed on the blob's delete → both rows remain;
  control: both gone); `remove_is_the_owners_alone` (another person's id → false, nothing gone);
  `known_secrets_lists_readable_connections` (+ an unreadable one is skipped); `web_fetch_refuses_an_address_carrying_a_connection_secret`
  (`WebFetchKeyTests` pattern). `ToolsModuleTests`: `SecretBlob`, `Connection` in `OwnDocuments`; `ReadPathTests`: both
  read only by `ConnectionStore`.
- [ ] **Step 2: Run** → FAIL (types missing).
- [ ] **Step 3: Implement** the interfaces above.
- [ ] **Step 4: Run** → PASS. **Mutations:** `SecretOfAsync` opens with an empty binding (`Seal` and `Open` both given
  no associated data) → `a_blob_pointed_at_another_connection_does_not_open` and the edited-record theory red;
  `SaveAsync` keeps the old blob → `connecting_again_…` red; two `SaveChangesAsync` in `RemoveAsync` →
  `remove_takes_the_blob_…` red; `ConnectionSecrets` unregistered → the `web_fetch` test red; the secret also written to
  `Connection.Account` → `a_saved_connection_keeps_…` red.
- [ ] **Step 5: Commit** `feat(connections): the connection record and its encrypted store`

---

### Task 2b [Sonnet, thinking high]: The plugin and its Fastmail kind

**Files:**
- Create: `src/Meshstead.Abstractions/Plugins/IMeshsteadPlugin.cs`,
  `src/Meshstead.Plugins.Mail/{Meshstead.Plugins.Mail.csproj,MailPlugin.cs,FastmailKind.cs,Jmap.cs}`
- Modify: `src/Meshstead.Tools/ToolsServices.cs` (`AddMeshsteadPlugin`), `src/Meshstead.Web/Program.cs`
  (`AddMeshsteadPlugin(new MailPlugin())`), `src/Meshstead.Web/Meshstead.Web.csproj`, `Meshstead.slnx`,
  `tests/Meshstead.Web.Tests/Architecture/ArchitectureModel.cs` (load the plugin assembly)
- Test: `tests/Meshstead.Web.Tests/Connections/FastmailKindTests.cs`, `Architecture/PluginBoundaryTests.cs`; `LayoutTests`
  rows (`["Meshstead.Plugins.Mail", "Meshstead.Abstractions"]`; Web gains the plugin)

**Interfaces:**
- Consumes: the contract (2a).
- Produces:
  - `IMeshsteadPlugin` (Ruling 11); `static IServiceCollection AddMeshsteadPlugin(this IServiceCollection services, IMeshsteadPlugin plugin)`
    — each `Tools` type `AddSingleton(typeof(ITool), t)`, each `ConnectionKinds` type `AddSingleton(typeof(IConnectionKind), t)`;
    a kind id registered twice stops startup naming both types.
  - `sealed class MailPlugin : IMeshsteadPlugin` (`Id "mail"`; `Tools` empty until Task 7; `ConnectionKinds [typeof(FastmailKind)]`).
  - `sealed class FastmailKind : IConnectionKind`: `Id "fastmail"`, `DisplayName "Fastmail"`, `SecretLabel "API token"`,
    `SecretHelp "In Fastmail, open Settings → Privacy & Security and make a new API token with access to read and send mail. Copy it straight away: Fastmail shows it once."`,
    `HelpUrl "https://www.fastmail.help/hc/en-us/articles/5254602856719"`, `Hosts ["api.fastmail.com"]`, `Auth Bearer`.
    `CheckAsync`: GET `Jmap.SessionUrl` (`https://api.fastmail.com/jmap/session`); 401/403 → `Problem "Fastmail didn't
    accept that token. Make a new API token and try again."`; the session must list `urn:ietf:params:jmap:mail` and
    `urn:ietf:params:jmap:submission` with a primary mail account, else `Problem "That token can't read and send mail.
    Make one with access to read and send mail."`; any other failure → `Problem "Fastmail couldn't be reached just now. Try again in a moment."`;
    `Account` = the session's `username`.
  - `static class Jmap` (internal): `SessionUrl`, `Task<JmapSession> SessionAsync(HttpClient, ct)`, `Task<JsonElement>
    CallAsync(HttpClient, JmapSession, string methodCallsJson, ct)`; requires `apiUrl` to be `https` (the core gate is the real check).

- [ ] **Step 1: Write the failing tests.**
  `FastmailKindTests` (a stub `HttpMessageHandler` given to an `HttpClient`, since the kind only sees a client):
  `a_good_token_names_the_account`; `a_refused_token_says_so` (401); `a_token_without_sending_is_refused`
  (no submission capability); `an_unreachable_server_says_so` (handler throws). `PluginBoundaryTests`:
  `the_mail_plugin_references_only_abstractions` (assembly references ⊆ {`Meshstead.Abstractions`, `System.*`,
  `netstandard`}; control: the set includes `Meshstead.Abstractions`); `only_the_composition_root_references_the_plugin`;
  `nothing_in_the_core_names_a_mail_protocol` (no `src/**/*.cs` outside `src/Meshstead.Plugins.Mail/` matches
  `(?i)jmap|imap|smtp`; control: the plugin's own files do); `the_plugin_makes_no_http_client_of_its_own` (ArchUnit: no
  plugin type calls a constructor of `HttpClient`, `HttpClientHandler`, `SocketsHttpHandler` or `Socket`; control: the
  rule finds `HttpClient` *usage* in `Jmap`); `fastmail_is_registered_with_exactly_its_catalog` (kinds from the host's
  container: one, `fastmail`, hosts exactly `["api.fastmail.com"]`, `Bearer`).
- [ ] **Step 2: Run** → FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** → PASS. **Mutations:** a `ProjectReference` to `Meshstead.Tools` in the plugin →
  `the_mail_plugin_references_only_abstractions` and the `LayoutTests` row red; a type `JmapSession` in `Meshstead.Tools`
  → `nothing_in_the_core_names_a_mail_protocol` red; `new HttpClient()` in `Jmap` → `the_plugin_makes_no_http_client_of_its_own`
  red; `CheckAsync` answering `Account` without checking capabilities → `a_token_without_sending_is_refused` red; a
  second host in `Hosts` → the exact-catalog test red.
- [ ] **Step 5: Commit** `feat(mail): the mail plugin and its Fastmail kind`

---

### Task 3 [Opus]: The speaker's own connection, through the guard

**Files:**
- Create: `src/Meshstead.Tools/Connections/ConnectionAccess.cs`, `ConnectionTransport.cs`, `tests/Meshstead.Web.Tests/Mail/FakeJmap.cs`
  (an `IConnectionTransport` whose handler records every request, its `Authorization` header included, and serves scripted answers)
- Modify: `src/Meshstead.Tools/ToolCallScope.cs` (+ `public TurnContext? Context;`), `src/Meshstead.Tools/ExecuteToolHandler.cs:94-104`
  (`call.Context = ctx;`), `src/Meshstead.Tools/ToolsServices.cs`
- Test: `tests/Meshstead.Web.Tests/Connections/ConnectionAccessTests.cs`

**Interfaces:**
- Consumes: Task 2a's `ConnectionStore`, `IConnectionKind`, `ConnectionUse`.
- Produces:
  - `interface IConnectionTransport { HttpMessageHandler Handler { get; } }` (singleton). Production
    `GuardedConnectionTransport`: `WebFetchTool.CreateHandler(new GuardedConnector(resolver, allowHosts: empty, GuardedConnector.DialAsync))`
    built once; its `SslOptions.RemoteCertificateValidationCallback` stays null.
  - `sealed class ConnectionAccess(ToolCallScope call, ConnectionStore store, IEnumerable<IConnectionKind> kinds,
    IConnectionTransport transport) : IConnectionAccess` (scoped). `ForSpeakerAsync(kind)`: no `call.Context` → refusal
    (fail closed); `ctx.Audience` not exactly `{ctx.Speaker}`, or `InitiatedBy` not exactly `[Person, speaker]` → the
    private-chat refusal; no connection → the not-connected refusal; `SecretOfAsync` null → the can't-be-read refusal;
    else a `ConnectionUse` with `Http = SignedClient(secret, connection.Hosts, transport)`.
  - `public static HttpClient ConnectionAccess.SignedClient(string secret, IReadOnlyList<string> hosts, IConnectionTransport transport)`:
    `new HttpClient(new SigningHandler(secret, hosts) { InnerHandler = <a non-disposing wrapper of transport.Handler> })`
    with `Timeout` 30 s and `MaxResponseContentBufferSize` 5 MB. Also used by the secret route to check a candidate (Task 4).
  - `SigningHandler : DelegatingHandler` (internal): refuses (throws `ConnectionRefusedException("{host} is not one of
    this connection's hosts.")`, never reaching the transport) unless scheme `https`, port 443, no user-info in the
    address, no `Authorization` already on the request, and host (normalised with `GuardedConnector.NormaliseHost`) ∈
    the recorded hosts; sets `Authorization: Bearer <secret>`; in a `finally`, sets `request.Headers.Authorization = null`;
    any exception from below is rethrown as `ConnectionFailedException("The request to {host} failed ({ExceptionTypeName}).")`
    with no inner exception; `Dispose` drops its secret reference.

- [ ] **Step 1: Write the failing tests.**
  theory `the_tool_gets_the_speakers_own_connection_whatever_it_names` (two members each with Fastmail; **run once with
  each member as speaker**; a test tool calls `ForSpeakerAsync("fastmail")` with arguments naming the other member's id
  and address; FakeJmap saw only the speaker's token and `Account` is the speaker's);
  `nothing_outside_the_owners_private_chat` (audience {member, other member} → the private-chat sentence, FakeJmap saw
  nothing; control: the private chat reaches it); `no_context_no_connection`;
  theory `the_credential_goes_only_to_recorded_hosts_over_https` (`http://api.fastmail.com/…`, `https://api.fastmail.com:8443/…`,
  `https://evil.example/…`, `https://api.fastmail.com.evil.example/…`, `https://user@api.fastmail.com/…`, a request
  already carrying `Authorization`: each refused with FakeJmap count 0; control `https://api.fastmail.com/jmap/session`
  arrives with `Bearer <token>`); `the_hosts_are_the_ones_recorded_at_connect_time` (a test kind whose catalog later
  gains a host: a request to it is refused); `the_credential_is_not_left_on_the_request` (the test tool keeps the
  `HttpRequestMessage` it sent and asserts its `Headers.Authorization` is null after the send; control: FakeJmap recorded
  the header during the send); `a_failure_below_says_nothing_of_the_request` (FakeJmap throws an `HttpRequestException`
  whose message holds the token → the fixed sentence, `InnerException` null); `a_response_over_5_mb_is_refused`;
  `production_sends_through_the_guard` (the production `IConnectionTransport` with a fake `IHostResolver` answering
  `10.0.0.5` for `api.fastmail.com` → refused, nothing dialled); `production_validates_certificates_and_follows_no_redirects`
  (the registered handler is a `SocketsHttpHandler` with `AllowAutoRedirect == false` and no validation callback);
  `an_unreadable_connection_says_so` (key swapped → the can't-be-read sentence).
- [ ] **Step 2: Run** → FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** → PASS. **Mutations:** look the connection up by an `owner` read from the call's arguments →
  `…whatever_it_names` red; the first connection of the kind in the org → one of the two speaker rows red; drop the
  audience check → `nothing_outside_…` red; check host only → the `http` and `:8443` rows red; `EndsWith` host match →
  the suffix row red; drop the user-info or pre-set-header check → its row red; use `kind.Hosts` instead of
  `connection.Hosts` → `…recorded_at_connect_time` red; no `finally` clear → `…not_left_on_the_request` red; rethrow the
  original → `a_failure_below_…` red; production transport as a plain `SocketsHttpHandler` → `production_sends_through_the_guard` red.
- [ ] **Step 5: Commit** `feat(connections): a tool reaches only its speaker's own connection, and only its recorded hosts`

---

### Task 4 [Opus]: The secret card (server), and an approval binds its standing key

**Files:**
- Create: `src/Meshstead.Tools/Connections/AskForSecretTool.cs`, `src/Meshstead.Web/Connections/{SubmitSecret,SecretAsk}.cs`
- Modify: `src/Meshstead.Tools/ToolRegistry.cs:60` (`AlwaysOffered` gains `ask_for_secret`), `src/Meshstead.Web/Chat/ApprovalView.cs`
  (trailing `SecretAsk? Secret = null`), `ListApprovals.cs:31` and `HubTurnNotifier.cs:166-175` (fill it; add `secret` to
  the hub's anonymous object), `src/Meshstead.Messages/ToolMessages.cs` (`ExecuteTool` + trailing `string? CardStandingKey = null`),
  `src/Meshstead.Agent/Turns/ApprovalHandlers.cs:238-243` (`CardStandingKey: approval.StandingKey`),
  `src/Meshstead.Tools/ExecuteToolHandler.cs:139-140` (the extra clause)
- Test: `tests/Meshstead.Web.Tests/Connections/{SecretCardTests,CardKeyTests}.cs`, `Leak/SecretLeakTests.cs`, rows in
  `WireSurfaceTests`, `EndpointAuthorizationTests`; update the tests that pin `AlwaysOffered` to `[artifact_read]`

**Interfaces:**
- Consumes: Tasks 2a, 2b, 3.
- Produces:
  - `ask_for_secret` (`ToolEffect.Read`, 30 s, not `ProvidesAddresses`). Schema
    `{"type":"object","properties":{"service":{"type":"string","enum":[<kind ids>]},"why":{"type":"string","maxLength":300}},"required":["service","why"],"additionalProperties":false}`.
    Description: `Asks the person you're talking to, in your private chat, for a secret Meshstead keeps for them (such as
    a mail token) with a card that only they see. You never see the secret; you're told when it is connected.`
    `ApprovalNeededAsync` (validating in code: `service` a registered id, `why` a string, cut to 300): unknown service,
    no key, or not the private chat → `ApprovalNeed.Fails` with the Global Constraints sentence; else
    `new ApprovalNeed($"Connect {DisplayName}", Scope.Person(ctx.Speaker))`, no keys. `InvokeAsync`: `FindAsync` +
    `SecretOfAsync` → `{DisplayName} is connected. Its tools can use it now.` else `No {DisplayName} connection was saved.`;
    `Visibility.Of(Scope.Person(speaker))`.
  - `sealed record SecretAsk(string Kind, string DisplayName, string SecretLabel, string SecretHelp, string? HelpUrl, IReadOnlyList<string> Hosts, string Why)`
    with `static SecretAsk? For(PendingApproval a, IEnumerable<IConnectionKind> kinds)` (only for `Tool == "ask_for_secret"`
    and a registered kind; `Why` from the stored arguments, cut to 300).
  - `POST /api/threads/{threadId}/approvals/{turnId}/{callId}/secret`, body `{"value":"…"}` as `application/json`, read raw
    from `HttpRequest` (at most 8 KB, `JsonDocument`, exactly one property `value`, a string; anything else 400
    `That's too short or too long to be a {SecretLabel}.`, never a parser message). Order: (1) `Origin` equals
    `PublicUrl`'s origin **and** `X-Meshstead-Request: 1`, else ~~empty 403~~ a 403 `ProblemDetails` with no title (revision 2, the idiom gate), nothing read; (2) caller, member of the thread
    (`MemberThreadAsync`), else 404; (3) no key → 503; (4) the card from `thread.PendingApprovals` (as `ListApprovals.cs:27-29`)
    for (turn, call): absent, its tool not `ask_for_secret`, or `ApprovalAuthority.For(caller, card, room, org).Approve`
    false → 404; expired → 409; (5) length 20..4096 (`SecretForms.ContentMinLength`); (6) `kind.CheckAsync(ConnectionAccess.SignedClient(candidate, kind.Hosts, transport))`,
    15 s → a `Problem` (scrubbed of the candidate) is 400; (7) `ConnectionStore.SaveAsync`; (8) `ApprovalDecisions.DecideAsync(grant: true, …)`
    → 204. A grant that then finds the card lapsed leaves the connection saved (the person did connect) and answers 409.
  - Ruling 12 in `ExecuteToolHandler`: refuse with `What this would change is no longer what was approved. Ask again.`
    when `cmd.CardStandingKey is { } shown && shown != need.StandingKey`.

- [ ] **Step 1: Write the failing tests.**
  `SecretCardTests`: `asking_parks_the_turn_on_a_card_for_the_speaker_alone` (`ApprovalRequested` with `Target ==
  person:<speaker>`, `Audience == [speaker]`, `TurnKey`, `StandingKey` null); theory `asking_is_refused_with_the_next_step`
  (shared room, unknown service, no key: each its exact sentence, no card); `ask_for_secret_is_offered_to_every_agent`
  (an agent with no ticked tools is offered it; an optional turn's prompt gains no "change nothing" sentence);
  `the_card_carries_the_server_block_only_for_ask_for_secret` (`ApprovalView.Secret` set with hosts `["api.fastmail.com"]`
  and the help link, in the list and in the hub event; null for a `web_fetch` card);
  `the_value_goes_to_the_store_and_the_agent_hears_only_that` (POST with FakeJmap accepting → 204; the connection exists
  with the session's username; the turn resumes; the tool result is exactly `Fastmail is connected. Its tools can use it now.`);
  theory `a_post_without_its_origin_or_header_is_refused_before_anything` (no Origin, another Origin, no header → empty
  403; nothing stored; card still pending); theory `only_the_cards_own_asker_may_answer_it_with_a_value` (the asker
  posting a value against a pending **`web_fetch`** card in the same thread → 404, nothing stored, the `web_fetch` card
  still pending; a person added to the room after the card was made → 404); `a_value_the_provider_refuses_stores_nothing_and_keeps_the_card`
  (FakeJmap 401 → 400 with the Fastmail sentence; no rows; card pending); theory `a_refusal_never_echoes_the_value`
  (malformed JSON, an extra property, a 19-character value, a 5,000-character value, a `Problem` that quotes the
  candidate: the response body lacks the marker); `a_plain_grant_connects_nothing` (the grant route → `No Fastmail
  connection was saved.`); `denying_tells_the_agent_it_was_declined`.
  `CardKeyTests` (a test tool whose `StandingKey` comes from a value the test changes): theory
  `an_approved_call_whose_key_changed_since_the_card_is_refused` (modes once, turn, always: the value changes between
  card and grant → `Refused` with today's sentence, the tool did not run; control: unchanged → runs);
  `a_message_from_before_the_card_key_runs_as_before` (an `ExecuteTool` with `CardStandingKey` null and approved once runs).
  `SecretLeakTests`: **`after_the_card_the_secret_is_in_no_table_event_envelope_log_or_span`** — spans and logs recorded
  from the agent's call through the POST to the resumed turn's end; `SecretScan.EverywhereAsync(marker)` is zero in every
  place; **controls** in the same test: the scan's own table and span assertions, and a second marker posted as an
  ordinary chat message (one with no key shape) is found (≥ 2 rows).
- [ ] **Step 2: Run** → FAIL.
- [ ] **Step 3: Implement.** `SubmitSecret` is one endpoint file; its `LoadAsync` does (1)–(4) and returns
  ~~`(IResult, SecretSubmitAsk)`~~ `(ProblemDetails, SecretSubmitAsk)` (revision 2, the idiom gate: refusals are `ProblemDetails` with their status, no `IResult`); the endpoint method writes through `ConnectionStore` (a store write, as tools' are), then
  calls `DecideAsync`.
- [ ] **Step 4: Run** → PASS. **Mutations:** a `StandingKey` on the need → `asking_parks_…` red; drop the audience check
  → the shared-room row red; remove `ask_for_secret` from `AlwaysOffered` → `…offered_to_every_agent` red; make it
  `ToolEffect.Write` → that test's optional-turn row red; drop the Origin comparison → the "another Origin" row red; drop
  the tool check in (4) → the `web_fetch`-card row red; replace `ApprovalAuthority.For` with `card.Owner == caller` alone
  → the added-later row red; save before the check → `a_value_the_provider_refuses_…` red; return the parser's message →
  the malformed-JSON row red; log the request body at Debug, or put the value into `ExecuteTool` arguments →
  `after_the_card_…` red; `InvokeAsync` answering "connected" without reading the store → `a_plain_grant_connects_nothing`
  red; drop Ruling 12's clause → the "once" row of `CardKeyTests` red; set `CardStandingKey` only for "always" → the
  "once" and "turn" rows red.
- [ ] **Step 5: Commit** `feat(connections): the secret card, and an approval binds the key its card showed`

---

### Task 6 [Sonnet, thinking high]: Results, model inputs and pasted text are scrubbed

**Runs before Task 5.** Needs Task 2a (`ConnectionSecrets`) and a test tool; not Task 5 or 7.

**Pre-step (controller, before implementing):** on APPSVR2, check the provider keys for placeholders (Milestones,
"Before the first deploy", item 1) and record the answer in the task report.

**Files:**
- Create: `src/Meshstead.Agent/Providers/SecretScrubbingChatClient.cs`
- Modify: `src/Meshstead.Abstractions/Secrets/SecretForms.cs` (+ `public const int ContentMinLength = 20;`),
  `src/Meshstead.Tools/ExecuteToolHandler.cs` (handler takes `IEnumerable<IKnownSecrets>`, as `DecideNextHandler.Handle`
  does at `:69`; list once after the thread check, `:88-93`; scrub `text` at `:294`, before the length check and the
  spill, and the exception message at `:260`), `src/Meshstead.Agent/Turns/DecideNextHandler.cs:139` and
  `CompactThreadHandler.cs:133` (wrap the client: `client = SecretScrubbingChatClient.Wrap(client, secrets)`; the
  compaction handler gains the `IEnumerable<IKnownSecrets>` parameter), `src/Meshstead.Web/Chat/PostMessage.cs:20-30`
  (paste check), `src/Meshstead.Tools/BuiltIn/KeyShapes.cs:86-98` (Fastmail shape)
- Test: `tests/Meshstead.Web.Tests/Connections/{ScrubTests,PasteCheckTests}.cs`, `Leak/SecretLeakTests.cs` (one more test)

**Interfaces:**
- Consumes: `IKnownSecrets` (with `ConnectionSecrets`), `SecretForms.ScrubText`.
- Produces:
  - `SecretForms.ContentMinLength = 20`; a helper `static IReadOnlyList<string> SecretForms.ForContent(IReadOnlyList<string> held)`
    (only those of 20+ characters).
  - `sealed class SecretScrubbingChatClient(IChatClient inner, IEnumerable<IKnownSecrets> secrets) : DelegatingChatClient`
    with `static IChatClient Wrap(IChatClient inner, IEnumerable<IKnownSecrets> secrets)`: before every
    `GetResponseAsync` and `GetStreamingResponseAsync`, lists the held secrets once, then hands the inner client a copy of
    the messages with every `TextContent` and every string `FunctionResultContent.Result` scrubbed by `ScrubText` with
    `ForContent(held)`; logs the replacement count only. A listing failure throws `ProviderException("The conversation
    couldn't be checked for keys, so it wasn't sent; ask again.", ErrorDecision.Fail, null)` before any call (behaviour
    change: today only the step's calls were refused).
  - In `ExecuteToolHandler`: result text and a failure's message scrubbed with `ForContent(held)`; a null list replaces
    the whole content with `The result couldn't be checked for keys, so it isn't shown.` and keeps the outcome.
  - Paste check (Ruling 9): `PostMessage`'s `LoadAsync` reads the held secrets after the gate continues and passes them in
    its record; `Validate` refuses (400, the Global Constraints title) text where `KeyShapes.LooksLikeAKey` is true or that
    holds any `ForContent` secret in any `SecretForms` spelling.
  - `KeyShapes`: `| fmu1-[A-Za-z0-9-]{16,}` (believed shape, from Fastmail community tooling; confirmed or corrected at Milestone A).

- [ ] **Step 1: Write the failing tests.**
  `ScrubTests`: `a_result_holding_a_stored_secret_is_scrubbed_before_it_is_stored_or_sent` (a test Write tool echoes the
  speaker's secret: `ToolRun.Reply`, the `ToolCallCompleted` event, the Wolverine envelope and the next prompt seen by
  `FakeChatClient` hold `[removed: a key]`, never the value); `a_long_result_is_scrubbed_before_it_is_kept` (over
  `MaxResultChars`: the spilled artifact holds no value); `a_failing_tool_whose_message_holds_it_is_scrubbed`;
  `a_result_that_cant_be_checked_is_not_shown` (a throwing `IKnownSecrets`); `the_prompt_is_scrubbed_before_the_model_sees_it`
  (a message seeded straight into the store holding the secret → `FakeChatClient`'s prompt holds the marker; the log has
  a count, no value); **`the_summarizer_never_sees_it`** (the same seeded message, compaction forced: the summarizer's
  input holds the marker, never the value); `a_step_whose_secrets_cant_be_listed_calls_no_model` (FakeChatClient call
  count 0); **`ordinary_mail_text_around_a_token_survives`** (a 20,000-character result holding the token once: the
  token goes, the other 19,990-odd characters are byte-identical); `a_short_held_secret_cuts_nothing_from_results`
  (a 10-character provider key appears in a result word: the result is unchanged; arguments are still scrubbed of it).
  `PasteCheckTests`: theory `a_message_holding_a_key_shape_or_a_held_secret_is_refused` (each `KeyShapes` shape, an
  `fmu1-` token, the poster's own secret raw, as base64 and `%`-encoded, **another member's** secret: each 400 with the
  title, nothing stored, no turn); control `an_ordinary_message_is_posted` (prose with `sk-` inside a word, a 10-character
  word that equals a short provider key → 201).
  `SecretLeakTests`: `a_tool_result_echoing_the_secret_leaves_it_nowhere` (`SecretScan` zero everywhere after the echo
  tool's turn; controls as in Task 4).
- [ ] **Step 2: Run** → FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** → PASS. **Mutations:** drop the result scrub → `…before_it_is_stored_or_sent` red; scrub after the
  spill → `a_long_result_…` red; drop the wrap at `DecideNextHandler.cs:139` → `the_prompt_is_scrubbed…` red; drop it at
  `CompactThreadHandler.cs:133` → `the_summarizer_never_sees_it` red; scrub content with the 8-character list →
  `a_short_held_secret_cuts_nothing_from_results` red; compare pasted text with the poster's own secrets only →
  the other-member row red; remove the `fmu1-` pattern → its row red.
- [ ] **Step 5: Commit** `feat(connections): results, model inputs and pasted messages are scrubbed of held secrets`

---

### Task 5 [Sonnet]: My connections and the secret card on the web

**Files:**
- Create: `src/Meshstead.Web/Connections/{ListMyConnections,RemoveConnection}.cs`,
  `web/src/features/connections/{types.ts,api.ts,pages/ConnectionsPage.vue,components/SecretCard.vue}`,
  `web/tests/{SecretCard,ConnectionsPage}.spec.ts`
- Modify: `web/src/shared/api/client.ts` (optional `headers`), `web/src/features/chat/types.ts` (`Approval.secret`),
  `web/src/features/chat/components/Conversation.vue:133` (a card with `secret` renders `SecretCard`),
  `web/src/features/chat/components/ApprovalCard.vue:55` (the arguments block behind a `Details` toggle when the reason
  is over 300 characters), `web/src/app/router.ts` (`/settings/connections`), `web/src/app/settingsNav.ts` (personal
  link `Connections`, after `Always allowed`)
- Test: `tests/Meshstead.Web.Tests/Connections/MyConnectionsTests.cs`, rows in `WireSurfaceTests`, `EndpointAuthorizationTests`;
  `web/tests/ApprovalCard.spec.ts` (+ the Details row)
- **Pattern to copy:** `ListStandingApprovals.cs` / `RevokeStandingApproval.cs` and `ApprovalsPage.vue`.

**Interfaces:**
- Consumes: Task 2a's `ConnectionStore`; Task 4's route and `ApprovalView.Secret`.
- Produces: `GET /api/me/connections` → `[{ id, kind, name, account, hosts, connectedAt, readable }]`, the caller's own,
  by `connectedAt` descending; `DELETE /api/me/connections/{connectionId}` → 204, or empty 404 when it isn't the
  caller's (returned `IMartenOp`, `[EmptyResponse]`). Web: `submitSecret(threadId, turnId, callId, value)` sends
  `X-Meshstead-Request: 1`. `SecretCard.vue`: the server block (name, label, help, link, hosts sentence) visibly apart
  from the quoted `why`; `<input type="password" autocomplete="off" spellcheck="false">` with a show toggle; Connect /
  Don't allow; the value lives only in the component's ref, is cleared on submit and on any answer, never put in a store,
  query cache or storage; a 400 shows the server's title under the field, a 403 and a 503 their Global Constraints sentence.

- [ ] **Step 1: Write the failing tests.** Server: `my_connections_lists_only_mine_and_no_secret` (exact JSON property
  names; another member's connection absent; the marker absent from the body); `an_unreadable_one_is_listed_as_such`;
  `remove_is_mine_alone` (another's id → 404, nothing deleted; control → 204 and gone). Web: `SecretCard.spec.ts` —
  field is `type=password` with `autocomplete=off`; submit sends the header and the value, then the field is empty; a
  400 shows its title and empties the field; a 403 shows the reload sentence; storage and the query cache never hold the
  value; the server block and the quote are separate elements. `ConnectionsPage.spec.ts` — rows, status copy, empty
  copy, the Remove dialog's three sentences, the row goes after 204. `ApprovalCard.spec.ts` — a 301-character reason
  hides the arguments behind Details; a short one shows them.
- [ ] **Step 2: Run** → FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** → PASS. **Mutations:** drop the owner filter in the list → `…only_mine…` red; field `type=text` →
  the field test red; keep the value after submit → the clear test red; drop the header → the header assertion red.
- [ ] **Step 5: Commit** `feat(connections): My connections, and the secret card in the chat`

**→ Milestone A.**

---

### Task 7 [Sonnet, thinking high]: Reading mail

**Files:**
- Create: `src/Meshstead.Plugins.Mail/{MailSearchTool,MailReadTool,MailArgs,PlainText}.cs`
- Modify: `src/Meshstead.Plugins.Mail/{MailPlugin,Jmap}.cs`, `tests/Meshstead.Web.Tests/Mail/FakeJmap.cs` (a scripted
  mailbox: session, `Mailbox/get`, `Email/query`, `Email/get`, `Thread/get`)
- Test: `tests/Meshstead.Web.Tests/Mail/MailReadToolTests.cs`

**Interfaces:**
- Consumes: `IConnectionAccess` (from the call's `services`), `ConnectionUse`, `Jmap`.
- Produces (both `ToolEffect.Read`, 30 s, `ProvidesAddresses: false`, `additionalProperties: false`, no account, owner or
  connection property; `MailArgs` parses and validates in code: declared properties only, types, ranges, otherwise
  `ToolResult.Fail("{name} takes {the declared properties}.")`):
  - `mail_search` — `{folder?: string (default "Inbox"; "all" for every folder), text?: string, from?: string, unread?: boolean, since?: string (date), limit?: integer 1..50 (default 20)}`.
    Description: `Searches your Fastmail in one folder, or every folder with "all". Gives each message's id, date,
    sender, subject and a short preview. A folder name that doesn't exist lists the folders.` Answer: one line per
    message `{id} · {date} · {folder} · {from} · {subject} · {preview}`; unknown folder → `There is no folder "{folder}". The folders are: {names}.`
    JMAP: `Mailbox/get` (names → ids), `Email/query` (`inMailbox` unless `"all"`, `text`, `from`, `after`, `notKeyword:
    "$seen"` when unread), `Email/get` (`id, threadId, mailboxIds, from, subject, receivedAt, preview`).
  - `mail_read` — `{id: string, thread?: boolean}`. Description: `Reads one message (or its whole thread) from your
    Fastmail: headers and text.` Answer per message: `From`, `To`, `Cc`, `Date`, `Subject`, then the text body
    (`fetchTextBodyValues`, `maxBodyValueBytes` 200,000; an HTML-only body through `PlainText.FromHtml`: tags dropped,
    entities decoded, links kept as text), each body cut at 20,000 characters with a note.
  - Both: `Visibility.Of(Scope.Person(ctx.Speaker))`; no connection → `ToolResult.Fail(use.Refusal)`; JMAP 401 →
    `Fastmail refused the saved token. Call ask_for_secret with service "fastmail" to connect it again.`; any other
    failure → `Fastmail couldn't be reached just now. Try again in a moment.` (never the response body).
  - **`BringsOutsideContent`:** if the skills plan's `ToolDefinition.BringsOutsideContent` exists on `origin/dev` when
    this task starts, set it on both tools and add them to `the_tools_that_bring_outside_content_are_exactly_these`; if it
    doesn't, add a line to the skills plan's Task 5 text saying `mail_search` and `mail_read` must set it (one commit,
    docs only).

- [ ] **Step 1: Write the failing tests.** `search_finds_messages_in_a_folder` (FakeJmap asserts the `Email/query`
  filter; exact lines); `all_searches_every_folder` (no `inMailbox` in the filter); `an_unknown_folder_lists_the_folders`;
  `unread_and_since_become_filters`; `read_gives_headers_and_text`; `an_html_only_message_reads_as_text`;
  `a_thread_reads_in_order`; `the_tools_take_no_account_argument` (schemas have no property matching
  `(?i)account|owner|person|connection|user`, and `additionalProperties` is false); `an_undeclared_argument_fails`
  (`{"account":"x"}` → the takes-sentence, FakeJmap saw nothing); `a_mail_result_is_the_owners_alone` (scope
  `person:<speaker>`; in a two-person audience the reader withholds it); `mail_links_are_not_seen_addresses`
  (`ProvidesAddresses` false; a link from a read message makes `web_fetch` ask); `without_a_connection_it_says_how_to_connect`;
  `a_session_pointing_off_the_catalog_is_refused` (FakeJmap's session `apiUrl` on `https://evil.example` → the
  reach-failure sentence, FakeJmap saw no request to that host); `a_revoked_token_says_reconnect` (401).
- [ ] **Step 2: Run** → FAIL.
- [ ] **Step 3: Implement** and add both tools to `MailPlugin.Tools`.
- [ ] **Step 4: Run** → PASS. **Mutations:** scope the result `Room` → `a_mail_result_is_the_owners_alone` red; set
  `ProvidesAddresses: true` → `mail_links_…` red; add an `account` property → `the_tools_take_no_account_argument` red;
  ignore undeclared properties → `an_undeclared_argument_fails` red; keep `inMailbox` for `"all"` → `all_searches_every_folder`
  red; echo the response body on failure → the 401 row red.
- [ ] **Step 5: Commit** `feat(mail): search and read your own Fastmail, in your private chat`

**→ Milestone B.**

---

### Task 8 [Sonnet, thinking high]: Sending mail with a tap, and the live check

**Files:**
- Create: `src/Meshstead.Plugins.Mail/{MailSendTool,SendCard}.cs`
- Modify: `src/Meshstead.Plugins.Mail/{MailPlugin,MailArgs}.cs`, `FakeJmap.cs` (`Identity/get`, `Email/set`, `EmailSubmission/set`)
- Test: `tests/Meshstead.Web.Tests/Mail/{MailSendToolTests,SendCardTests}.cs`, `Leak/SecretLeakTests.cs` (one more test)

**Interfaces:**
- Consumes: `IConnectionAccess`, `Jmap`, the approval card, standing rules and Ruling 12 (Task 4).
- Produces:
  - `mail_send` (`ToolEffect.Write`, 30 s) — `{to: string[] (1..50), cc?: string[], bcc?: string[], subject: string (≤ 300),
    body: string (plain text, ≤ 100,000), in_reply_to?: string}`, `additionalProperties: false`. Description: `Sends an
    email from your Fastmail. The person sees the whole message on a card and approves it first.`
  - Validation in code (`MailArgs`, before any card; each failure `ApprovalNeed.Fails` with its sentence):
    undeclared property or wrong type → `mail_send takes to, cc, bcc, subject, body and in_reply_to.` · over a limit →
    `{field} is too long (at most {n}).` · an address whose input is not exactly its parsed addr-spec
    (`MailAddress.TryCreate(input, out var a) && a.Address == input.Trim()`: no display name, comment or angle brackets)
    → `'{text}' isn't a plain email address. Give it as name@example.com.` · a control character (category `Cc`),
    newline, bidi control (U+202A–U+202E, U+2066–U+2069, U+200E, U+200F, U+061C) or zero-width character (U+200B–U+200D,
    U+2060, U+FEFF) in an address or the subject → `The {field} holds a hidden or control character.`; in the body only
    the bidi controls are refused (newlines are its own). No connection → `Fails(use.Refusal)`; `in_reply_to` not found →
    `There is no message with id {id} to reply to.`
  - `static class SendCard` (pure): `string Reason(string from, Draft d, Original? replyTo)` →
    ```
    Send this email from {from}:
    To: {to, ", "}
    Cc: {cc or "(none)"}
    Bcc: {bcc or "(none)"}
    Subject: {subject}
    In reply to: "{original subject}" from {original sender}     ← only when replying
    ----- message -----
    {body, whole}
    ```
    The original's subject and sender are written by someone outside: flattened (every control, newline, bidi and
    zero-width character removed or turned into a space) and cut to 200 characters.
    `string StandingKey(string from, Draft d)` → `mail-to:{from}|{every To/Cc/Bcc address, lower-cased, distinct, sorted ordinal, joined ","}`
    (the **exact** recipient set: "Always allow to A and B" does not cover a send to A alone);
    `string StandingLabel(string from, Draft d)` → `Send mail from {from} to {the same addresses, ", "} without showing you first`.
  - `ApprovalNeededAsync` → `ApprovalNeed(Reason, Scope.Person(ctx.Speaker)) { StandingKey, StandingLabel }`, **no
    `TurnKey`**. Because Ruling 12 carries the card's key on every grant, a send after reconnecting another account is
    refused in every mode.
  - `InvokeAsync`: identity = the one whose email equals the account (else fail `Fastmail has no sending identity for {account}.`);
    `Email/set` create in the Drafts mailbox with `$draft`, `from` the identity, `to`/`cc`/`bcc`, `subject`, one
    `text/plain` body part, and for a reply `inReplyTo` = the original's `messageId` and `references` = its `references` +
    `messageId`; `EmailSubmission/set` with `onSuccessUpdateEmail` (drop `$draft`, Drafts → Sent); then `Email/get` of the
    created id. Answer: `Sent. Fastmail's copy in Sent lists To: {…}; Cc: {…}; Bcc: {…}.` from the stored copy.

- [ ] **Step 1: Write the failing tests.**
  `SendCardTests` (pure): `the_card_shows_every_recipient_and_the_whole_body` (a 3,000-character body, Bcc set: all in
  the reason, the body whole after the separator); `the_card_marks_a_reply_with_the_original`;
  `an_outside_subject_cannot_draw_lines_on_the_card` (an original subject `"x\nBcc: (none)‮"` appears as one flat
  line); theory `always_allow_covers_exactly_that_account_and_those_recipients` (order and case → same key; one more Cc →
  different key; another account → different key; A alone vs A and B → different keys).
  `MailSendToolTests`: theory `a_field_that_could_forge_the_card_fails_before_a_card` (a subject with `\n`, with U+202E,
  with U+200B; an address `"Bob <bob@x.org>"`, `bob@x.org (boss)`, `"a\"b"@x.org` with a bidi control; each fails with
  its sentence, no card); `an_undeclared_property_fails_before_a_card` (`reply_to`, `headers`, `html`);
  `a_send_asks_first_and_offers_always_but_never_the_turn`; `approving_once_sends_exactly_what_the_card_showed`
  (FakeJmap's `Email/set` request is rebuilt into a `Draft` and `SendCard.Reason` of it equals the stored card's reason;
  the request has no HTML part and no header beyond from/to/cc/bcc/subject/inReplyTo/references);
  `always_allow_sends_the_next_one_to_the_same_people_without_a_card` and `…but_asks_again_when_someone_is_added`;
  `a_send_delivered_twice_is_sent_once` (redeliver the approved `ExecuteTool` → one `EmailSubmission/set`);
  `a_reply_threads_with_the_original`; `the_answer_reports_the_recipients_fastmail_stored` (FakeJmap stores one fewer
  recipient than asked → the answer says what was stored); theory `a_send_after_reconnecting_another_account_is_refused`
  (once and always: the card made under account A, the connection replaced by account B before the grant → refused with
  `What this would change is no longer what was approved. Ask again.`, FakeJmap saw no `EmailSubmission`);
  `no_send_outside_the_owners_private_chat`.
  `SecretLeakTests`: `after_reading_and_sending_the_token_is_nowhere` (a FakeJmap message whose body contains the token:
  the read result shows `[removed: a key]`; after a read and an approved send, `SecretScan` is zero everywhere; controls
  as before).
- [ ] **Step 2: Run** → FAIL.
- [ ] **Step 3: Implement** and add `mail_send` to `MailPlugin.Tools`.
- [ ] **Step 4: Run** → PASS. **Mutations:** leave Bcc off the reason → `…every_recipient…` red; cut the body at 2,000 →
  same test red; copy the original's subject unflattened → `an_outside_subject_cannot_draw_lines_on_the_card` red;
  accept `MailAddress.TryCreate` alone → the display-name rows red; drop the subject character check → the `\n` row red;
  ignore undeclared properties → `an_undeclared_property_…` red; key on the first recipient only → the "one more Cc" row
  red; drop the account from the key → the "another account" row red (and, through Ruling 12, the reconnect theory);
  set a `TurnKey` → `…never_the_turn` red; `ToolEffect.Read` (unclaimed) → `…delivered_twice…` red; the tool sends a
  field the card does not show (a `replyTo`) → `approving_once_sends_exactly_what_the_card_showed` red; answer from the
  arguments → `…recipients_fastmail_stored` red.
- [ ] **Step 5: Commit** `feat(mail): send from your Fastmail after a card that shows the whole message`
- [ ] **Step 6: Live check on APPSVR2 (Jeff, after the deploy; a throwaway Fastmail account on a plan with API tokens and
  a second throwaway address to send to).**
  1. "Before the first deploy" items 1–3 (Milestones) done; `readable` printed.
  2. In Fastmail: make an API token with access to read and send mail; check it starts `fmu1-`.
  3. Private chat, agent with `mail_search`, `mail_read`, `mail_send` ticked: paste the token as a message → refused.
     "Connect my Fastmail." → card → paste → Connect. **See:** `Fastmail is connected…`; Settings → Connections shows
     the account, `Ready`.
  4. "What's in my inbox?" / "Read the newest one." / "Find mail from <sender> anywhere." **See:** no card; results. The
     same ask in a shared room: the private-chat sentence.
  5. "Send <second address> a short hello." **See:** the card with From, To, Cc, Bcc, Subject, the separator and the
     body; the arguments behind Details. Approve once. **See:** the answer lists recipients from the Sent copy; the mail
     arrives; Fastmail's Sent shows it. Repeat with **Always allow**; send again to the same address → no card; add a Cc
     → a card. **Always allowed** lists the rule, worded "… without showing you first".
  6. Reply to the hello from the second address; "Reply to that." **See:** "In reply to" on the card; the reply threads
     in both mailboxes.
  7. Reconnect with a second token before approving a pending send card → the send is refused ("no longer what was approved").
  8. The four-line check, with this throwaway token only (it appears on the local command line):
     `read -rs T`;
     `docker compose exec -T postgres sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB"' | grep -cF "$T"` → `0`;
     `docker compose logs --no-color core | grep -cF "$T"` → `0`;
     `for f in backups/meshstead-*.dump; do docker compose exec -T postgres pg_restore -f - < "$f"; done | grep -cF "$T"` → `0`,
     and `tar -tzf` of each `backups/*.tar.gz` lists no `kek`.
  9. Settings → Connections → Remove (the dialog's three sentences). **See:** the next mail ask says Fastmail isn't
     connected. Delete the token in Fastmail.

**→ Milestone C.**

---

## Review Focus

1. **A secret posted from somewhere other than its card** (another site's form, a script with a stolen cookie and no
   header, a value aimed at another card, a replay after the card lapsed). Expected: 403/404/409 and nothing stored. →
   Task 4 `a_post_without_its_origin_or_header_is_refused_before_anything`, `only_the_cards_own_asker_may_answer_it_with_a_value`.
2. **A tool, or the model, naming another person's account**, or the account changing under a pending card. Expected:
   the speaker's own, always; a changed account is refused. → Task 3 `…whatever_it_names` (both speakers); Task 7
   `the_tools_take_no_account_argument`, `an_undeclared_argument_fails`; Task 4 `CardKeyTests`; Task 8 reconnect theory.
3. **The credential pulled somewhere else** (an off-catalog `apiUrl`, a redirect, `http`, an odd port, a lookalike host,
   user-info, a LAN address). Expected: refused before the transport. → Task 3 host theory, `production_sends_through_the_guard`;
   Task 7 `a_session_pointing_off_the_catalog_is_refused`.
4. **Injected mail that shapes the send card** (a new address, a Bcc, a long body, a subject or original that draws fake
   lines, hidden characters, a display name). Expected: a card that shows exactly what goes, or no card at all. → Task 8
   `the_card_shows_every_recipient_and_the_whole_body`, `an_outside_subject_cannot_draw_lines_on_the_card`,
   `a_field_that_could_forge_the_card_fails_before_a_card`, the standing-key theory.
5. **The secret showing up later** (a result, a long result's artifact, an exception, a log, a span, an envelope, a
   summary, a pasted message, a backup). Expected: nowhere, and ordinary text untouched. → Task 4 and Task 8
   `SecretLeakTests`; Task 6 `ScrubTests` (`the_summarizer_never_sees_it`, `ordinary_mail_text_around_a_token_survives`),
   `PasteCheckTests`; Task 1 keys_test; Task 8 Step 6 item 8.

## Design tests → tasks

| Floor / requirement (spec) | Test | Task |
|---|---|---|
| F1 the model never holds a secret | `the_value_goes_to_the_store_and_the_agent_hears_only_that`; the plugin never sees it: `the_credential_is_not_left_on_the_request`, `the_plugin_makes_no_http_client_of_its_own` | 4, 3, 2b |
| F2 no secret in transcript, events, messages, logs, traces, prompts | `after_the_card_the_secret_is_in_no_table_event_envelope_log_or_span`; `a_tool_result_echoing_the_secret_leaves_it_nowhere`; `the_prompt_is_scrubbed_before_the_model_sees_it`; `the_summarizer_never_sees_it`; `a_message_holding_a_key_shape_or_a_held_secret_is_refused`; `after_reading_and_sending_the_token_is_nowhere` | 4, 6, 8 |
| F3 used only in its owner's turns | `the_tool_gets_the_speakers_own_connection_whatever_it_names`; `nothing_outside_the_owners_private_chat`; `no_send_outside_the_owners_private_chat` | 3, 8 |
| F4 the card shows exactly what will happen | `the_card_shows_every_recipient_and_the_whole_body`; `approving_once_sends_exactly_what_the_card_showed`; `a_field_that_could_forge_the_card_fails_before_a_card`; `an_approved_call_whose_key_changed_since_the_card_is_refused` | 8, 4 |
| F5 encrypted under a key outside the database and backup | `it_does_not_open_under_another_binding`; `a_blob_pointed_at_another_connection_does_not_open`; keys_test static backup checks; Milestones item 3; Step 6 item 8 | 1, 2a, 8 |
| F6 inbound sender authentication | not in release 1 (no mailbox takes tasks) | — |
| Secret card (§2.2): speaker only, masked, catalog hosts, JSON POST, fixed text | `asking_parks_the_turn_on_a_card_for_the_speaker_alone`; `the_card_carries_the_server_block_only_for_ask_for_secret`; `SecretCard.spec.ts` | 4, 5 |
| Origin/header check on that one route | the origin theory | 4 |
| `Connection` + My connections (§2.3) | `my_connections_lists_only_mine_and_no_secret`; `remove_is_mine_alone`; `remove_takes_the_blob_with_it_in_one_commit` | 2a, 5 |
| Send: Target `Person(owner)`, `StandingKey` = recipients, no `TurnKey` (§2.4) | `a_send_asks_first_and_offers_always_but_never_the_turn`; standing-key theory | 8 |
| TLS required, catalog hosts (§2.4) | host theory; `production_validates_certificates_and_follows_no_redirects` | 3 |
| Paste check (§2.5) | `a_message_holding_a_key_shape_or_a_held_secret_is_refused`; `an_ordinary_message_is_posted` | 6 |
| Email is a plugin; the core knows no mail protocol | `the_mail_plugin_references_only_abstractions`; `nothing_in_the_core_names_a_mail_protocol`; `only_the_composition_root_references_the_plugin` | 2b |

## Things I could not verify

- **Fastmail API tokens:** which plans have them (the archived spec says not Basic; Fastmail's developer page doesn't
  say), the `fmu1-` shape (from community tooling; Milestone A confirms), and the help page's menu wording.
- **Fastmail JMAP behaviour** the fake server stands in for: that `apiUrl` is on `api.fastmail.com` (if not, every call
  is refused by the core gate and `Hosts` must gain the host: the live check shows this at once), how `EmailSubmission`
  derives the envelope from Bcc, `onSuccessUpdateEmail` moving to Sent, and identity matching.
- **A local JMAP server for tests** (Stalwart in Testcontainers): not tried; the plan uses an in-process fake.
- **The container's `app` uid** (`keys.sh` defaults to 1654, the .NET image's `APP_UID`): check with
  `docker compose run --rm --no-deps --entrypoint id core` before `keys.sh init`; Milestones item 3 catches a wrong one.
- **Docker's short-syntax bind creating a missing host directory**, which lets an install that hasn't run `keys.sh`
  still start (connections off). Believed true; not run here.
- **What Marten's spans carry** with `AddSource("Marten")` and no `TrackConnections` setting: the scan covers whatever is
  emitted; I did not inspect a Marten span.
- **Browsers sending `Origin` on a same-origin `fetch` POST:** documented for current browsers; Milestone A proves it.
- **Wolverine.HTTP with a raw `HttpRequest` body on a POST route** (no inferred body): expected from the 6.50 binding
  rules; the implementer reads the generated chain.
- **Whether any test pins `AlwaysOffered`** beyond `UrlProvenanceTests`' stub: Task 4 updates whatever does.

## What can we delete? (challenging this plan, after review 1)

- **Deleted in review 1:** `deploy/secret-scan.sh` and its tests (four shell lines in the live check, with a throwaway
  token, do the operator's part; the test helper does the rest); the secret route's rate limit (a signed-in member, their
  own pending card, an unguessable token); `KekId`, `show-id` and the wrap's associated data (one key, no rotation; a
  wrong key already reads as "can't be read"); the stub-tar backup row and the bad-plugin startup test; the
  `DecideNextHandler` prompt surgery (a wrapping client at the two places a client is made).
- **`SecretBlob` as its own table.** The ciphertext could sit on `Connection`: one table, one write, no repoint case.
  *Kept* because the spec lists two tables and the split lets `ReadPathTests` confine ciphertext reads to one class.
  Cheap to fold later.
- **`keys.sh restore`.** `base32 -d > kek` restores it. *Kept*: a restore is done under stress, and the script gets owner
  and mode right (the I3 bug shows how easy they are to get wrong).
- **The paste check.** The model-input scrub keeps a pasted secret from the model, not from the stored message, its event
  or the backups. Kept.
- **Install-wide `ConnectionSecrets`.** Decrypting every connection at every model call is wasteful at scale and fine at
  household scale. A per-turn set (archived §8) stays deleted unless a profile says otherwise.
- **The `InitiatedBy` check in `ConnectionAccess`.** Always `[Person, speaker]` today; one line so M2 can't silently give a
  job a person's mail. Kept.
- **Origin *and* header.** Either alone stops a cross-site form; both cost a line each. Kept; it is the only route with them.
- **`mail_read`'s `thread` flag and `mail_search`'s `"all"`.** Both are used daily by the owner's assistant. Kept.
- **`SecretAsk` on `ApprovalView`.** The web could parse the reason text instead; that would let the agent shape what the
  card says Meshstead knows. Kept.
- **`IMeshsteadPlugin`.** Program.cs could register four types. Kept: it keeps mail names out of the core's composition
  and is what a loader will call.
- **`HelpUrl`.** One field; the help line alone would do while menus don't move. Kept because the menu path is unverified.
- **Ruling 12's `CardStandingKey`.** Could instead put the account in the card's `Target`. Rejected: `Target` decides who
  approves (`ApprovalAuthority`); overloading it would change authority. Five lines in the approval path instead.
- **Task 5's web card as its own task.** Kept apart so the server route (risky) and the UI (not) get reviews sized to each.
- **Not deleted, and not added:** a status field on `Connection` (readability is computed), a revoke-at-provider step, an
  admin view, an Add button on My connections, a body-collapse rule on the send card. Each is a line in "NOT in release 1".

## Questions for the owner

All five of the first round are answered (Owner decisions; Rulings 3, 7, 9, 10). One new:

1. **The paste check refuses any held secret, not only the poster's own** (Ruling 9, reading "an exact held secret"
   that way: simpler, and it keeps another member's pasted token out of the database). The cost is a theoretical oracle
   ("is this string someone's token?") that only helps someone who already holds the token. If you meant the poster's own
   only, it is one filter.
