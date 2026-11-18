# Meshstead connections: a step back

Status: proposal, 2026-11-15, for Jeff. Docs only. It answers his question: "I set out to create a multi-user
Hermes in .NET with some added niceties. We've exploded into a whole new realm of granular permissions. Is
there a step back we need to take?" **Yes.** This proposal replaces the permission parts of
`2026-11-15-connections-and-secrets-design.md`, `…-member-grants-design.md` and `…-agent-mailbox-design.md`.
Owner rulings stand: one person owns a connection; the model never holds a secret; the human is accountable.


## Decisions (Jeff, 2026-11-15)

- **Adopted.** This document is the direction; the three earlier specs are archived reference.
- **Fastmail first.** Release 1 is mail on Fastmail with an app password (IMAP/SMTP, or JMAP if simpler to build and test; decide in the release-1 plan). Gmail with OAuth (using the owner's own Google project) and Calendar follow in release 2 or later.
- **Home Assistant first (Jeff, 2026-11-17)**, then Fastmail, on the same core: `docs/superpowers/plans/2026-11-18-connections-ha-first.md`.
  A connection is bound to recorded origins; a LAN address is reachable only as an internal destination an admin allowed on
  the connect card.
- **Six floors agreed** (section 4). A card tap approves a follow-up (`schedule_followup`); no passkey step-up in v1.
- The Google spike S1 is not urgent while Fastmail comes first; start it when release 2 is planned.

## 1. The answer: the approval card we already have is the permission model

Checked against `origin/dev` a22fd57. Meshstead already ships the mechanism.
- **A tool says when a call needs approval.** `ITool.ApprovalNeededAsync` returns an `ApprovalNeed`. Its fields
  are a `Reason` the tool writes from the real arguments, a `Target` scope (whose things it acts on), an
  optional `TurnKey` ("allow for this turn") and an optional `StandingKey` + `StandingLabel` ("always
  allow").
- **The card parks the turn** for 24 hours (`Meshstead:Approvals:ExpireHours`). It shows the agent, the tool,
  the arguments and the reason, with the buttons **Approve / Deny / Allow for this turn / Always allow**.
- **Who may answer is decided in one place:** `ApprovalAuthority`. For a `Person` target, only that person
  approves. "Always" is offered only to the person who asked.
- **"Always allow" is a standing rule** (`StandingApprovalRule`: owner + tool + target + key). It is listed in
  the person's settings, can be revoked by the owner or an admin, and is checked under a lock on every use.
- **A shared room already keeps one person's results from the others.** `VisibilityPolicy.UsableFor` withholds
  a `Person(owner)` result from the model when anyone else is in the audience.

So a mail tool does what `web_fetch` and sandbox commands already do. Before sending it says *"Send from
jeff@… to vendor@…, subject …, this body. OK?"* Jeff taps Approve, or "Always allow sends to vendor@…"
(`StandingKey` = the recipient address). That is the whole model: **the agent says what it will do on whose
account, the person taps, and "Always allow" covers what they choose.** No dials, levels, grant modes,
authorization records or clean-turn rule. This needs fewer concepts than the unified `Authorization` record
I first drafted, so I'm withdrawing that record. If a rule ever needs an expiry, it becomes one optional field
on `StandingApprovalRule`, not a new record.

## 2. What must be added, and nothing more

**First release (v1): "connect my mail in chat; read it; send with a tap".**
1. **Encrypted store.** `SecretBlob`: AES-GCM with a fresh data key per secret, wrapped by a key-encryption
   key in a file outside the database, the data volume and the backup. `keys.sh init` creates it and prints a
   recovery key once (core §1, cut to: init, recovery key, backup exclusion).
2. **The secret card.** A tool `ask_for_secret(service, why)` parks the turn like an approval. The card is
   visible to the speaker only, has a masked field, and its hosts come from a shipped catalog (2026-11-18: or, for an address kind such
   as Home Assistant, the address the person types; the connection records origins). The value goes
   by a JSON POST straight into the store, never into the turn. The agent gets fixed text: "Jeff connected
   Gmail". This is the only new card. It replaces Vaultwarden and ssh file drops.
3. **`Connection`.** Owner, kind, ~~catalog hosts~~ recorded origins (2026-11-18), status, blob id. A My connections page with a list and Remove.
4. **Mail tools for catalog providers** (IMAP/SMTP with an app password: Gmail, Fastmail, iCloud, Outlook;
   TLS required). A tool always uses **the speaker's own** connection, never one named in its arguments.
   - *Read:* no card in the owner's own private chat. In a shared room the tool answers "ask me in our private
     chat"; the existing visibility rule enforces this anyway.
   - *Send:* an `ApprovalNeed` whose Reason is the full message (From, To, Cc, Bcc, subject, body) and whose
     Target is `Person(owner)`. `StandingKey` = the recipient address, so "Always allow sends to X" works.
     No `TurnKey`.
5. **Scrubbing.** Results and prompts are scrubbed with the stored secrets, as arguments already are
   (`SecretForms.Scrub`). The paste check is extended to app-password and token shapes.

That's five additions, three of them new concepts (store, secret card, connection). Everything else is the
existing card.

**Second release: another member, and jobs.**
6. **A card for someone other than the asker.** When a call's Target is `Person(Jeff)` but Amanda asked, the
   card goes to Jeff: a notice plus his pending-approvals list. He may Approve once and nothing wider. Today
   `ApprovalAuthority` lets nobody approve that case. This is a small change there plus delivery.
7. **Job turns use the same card.** A job's card lands in its owner's private chat, and the owner's standing
   rules apply to the owner's jobs. This arrives with M2 scheduling. `InitiatedBy` becomes real then, not
   before; today's constant is correct while only people start turns. **2026-11-18:** `InitiatedBy` is real on `dev` (job
   initiators), and the HA-first plan lets an owner's own job turn use their connections for calls that ask nothing or are
   covered; the card for someone other than the asker (item 6) stays in the second release.
8. **Google OAuth** (the wizard and refresh from core §3g/§4) as another way to fill the same `Connection`. Spike
   S1 needs more than 7 days of wall-clock time, so start it now.

**Later: the agent's own inbox.**
9. **Inbound authentication** (provider-verified DKIM/DMARC aligned to the From domain, mailbox spec §2 items
   1–4). A keeper-set allowlist of addresses or domains is one settings list. **A turn an outsider started
   can't use any personal connection or the keeper's standing rules.** Its replies are cards to the keeper,
   or "Always allow replies to this sender" (`StandingKey` = mailbox + sender).

## 3. The five scenarios

1. **Secret card for an API key.** "I need your GitHub token" → a secret card for Jeff only, with the GitHub
   hosts from the catalog → stored → the agent is told "provided". The core uses it for those hosts (2026-11-18: recorded as
   origins).
   Sandbox scripts get it later.
2. **Gmail connect.** A secret card asking for a Gmail app password → a `Connection`. "What's in my inbox?"
   needs no card. "Reply to Bob" shows a card with the full message: Approve, or Always allow for Bob.
   Google OAuth comes in the second release, on the same card.
3. **Amanda's ham.** Amanda's agent calls `lookup_orders(member: Jeff, words: "ham")`. The card goes to Jeff:
   *"Amanda's agent wants to search your mail for 'ham' and tell her the merchant, status and delivery date.
   OK?"* He approves once, and Amanda's turn gets those fields only (second release, addition 6).
4. **Vendor follow-up from a cron job.** Jeff says "follow up in 3 days if no reply". The agent calls
   `schedule_followup(thread, text, days)`, and its card shows the recipient, thread, exact text and
   condition. Approving it **is** the permission. The job later checks "no reply" in code and sends exactly
   that text. No `TaskSendAuthorization`, no terms MAC.
5. **Jules' domain inbox.** The keeper allowlists `company.com`. Authenticated mail starts a task, and each
   reply is a card to the keeper until the keeper picks "Always allow replies to this sender". Customer
   service later drops the allowlist and keeps the cards.

## 4. Floors (non-negotiable, with the finding each came from)

1. **The model never holds a secret.** Tools use secrets inside the core, and the agent gets fixed text
   (owner ruling; I1).
2. **Secrets never reach the transcript, events, messages, logs, traces or prompts.** Tool results and
   prompts are scrubbed (goal 2; C0, I-9, I2, I6, I7).
3. **A connection is used only in its owner's turns** unless the owner approves that specific use on a card.
   The tool picks the account, never the model (owner ruling; C-2, S1).
4. **The card shows exactly what will happen.** The tool builds it from the real arguments (all recipients,
   the full body), not from model prose (I-4, I-7, E1).
5. **Tokens are encrypted at rest** under a key kept outside the database and the backup (§1; I3).
6. **A mailbox that takes tasks authenticates its senders** (provider-verified, aligned DKIM/DMARC), and a
   turn an outsider starts never uses a person's connections (R3-C1, R3-I8, R3-I9).

"The human is accountable" means: a card, "Always allow" for what they choose, Revoke in settings. One admin
switch, if wanted: **"Members may 'Always allow' sends"** (default on).

## 5. Before and after

| | Today's three specs | This proposal |
|---|---|---|
| Dials / levels | 7 / ~17 | 0 / 0 |
| Permission record kinds | ~10 (grants × 3 modes × 4 purposes, task sends, allowlists, WriteTo, RunGrant…) | 1, the existing standing rule |
| Principals | 7 | Person (+ outside sender later) |
| Ways to approve | 14 | 1, the existing card |
| Card types | ~12 | existing card + secret card |
| Floors | ~35 | 6 |
| Milestones | 14 + 2 spikes | 3 releases + spike S1 |
| New tables in v1 | (17 overall) | 2 (`SecretBlob`, `Connection`) |
| Named tests | ~142 | ~15: one per floor, plus each tool's card/Target/StandingKey tests, each with the mutation that turns it red |
| Rule matrix | ~80 cells | none; `ApprovalAuthority` as it is, plus addition 6 |

## 6. Cut or turned into intent notes

- **Cut:** dials D1–D5 and the mailbox reply and new-sender dials; core §5's class table; §5a; §5b as a
  mechanism; `TaskSendAuthorization` and its MAC; the clean-turn derivation (C-1, N-1 to N-3); passkey step-up
  and the step-up window (a stolen 30-day cookie already owns the chat; revisit with sessions); the CSRF
  middleware for all routes (`SameSite=Lax` holds until previews exist); `ConnectLink`/bound pages until
  OAuth; the member-grant modes, `MemberRequest`, `GrantSnapshot`, room grants; `HeldSecret` lifetimes (a
  secret is a connection; Remove deletes it); fingerprints; KEK rotation re-wrap and the exposure bulk action;
  §12a's gates; most of the 142 tests.
- **Intent notes (one line each, not designed):** secrets in sandbox runs (placeholders at an egress proxy,
  core §7). Calendar tools (the same card, with `StandingKey` = calendar). Customer-service inbox
  (mailbox §7). A person's own model key. Password-manager import. Microsoft. Hosted Google client. Telegram
  paste handling. LAN mail servers (~~needs `GuardedConnector` and an admin allowlist~~ through internal destinations, 2026-11-18).
- **Kept as reference, not plan:** core §1 (encryption), §3g (Google wizard), §4 (OAuth), §8 (leak table),
  mailbox §2 (inbound authentication), for when their release comes.

## 7. Risks of stepping back

- **Prompt injection gets a card, not a rule.** Injected mail can make the agent propose a send. The card
  shows the full message and Jeff decides; "Always allow" is per recipient, so injection can't add a new
  address silently. Approval fatigue is the real cost. Accepted: the human is accountable.
- **No passkey on adding a credential.** Someone holding a stolen session could swap a member's mail
  password ("mailbox substitution", I-2). Same exposure as everything else that session can do today. Revisit
  when sessions get server-side ids.
- **"Always allow sends to X" has no expiry or count.** It is revocable and listed. Add an optional
  expiry field to the standing rule only if people ask.
- **Hermes-style scripts that need secrets wait** for sandbox credentials. Core-side tools cover mail and
  simple APIs first.
- **Three rounds of review get set aside.** The six floors keep their finding ids, and the cut material
  stays in git if a real incident asks for it.

**Recommendation.** Build v1 as section 2 items 1–5 on the existing approval card. Archive the three specs as
reference and mark their permission sections superseded by this note. Start S1 now. Design nothing beyond the
next release until v1 is in use.
