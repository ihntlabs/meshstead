# Meshstead: an agent's own mailbox (design)

> **ARCHIVED REFERENCE (2026-11-15).** Superseded by `2026-11-15-connections-simplification.md`, which Jeff adopted: the existing approval card is the v1 permission model and only six floors are non-negotiable. This document is kept for its threat analysis and review history; do not plan from it.

**Status: draft, NOT ready for planning.** Split out of `2026-11-15-connections-and-secrets-design.md` (the
core spec, C0–C4) after design review 3 (`.superpowers/design-review-3.md`). It builds on the core's store,
connections, mail clients, send card, clean rule and resolver, and on the hooks the core exposes (core §7:
`InitiatorKind.External`, the `Grant` shape with a `mailbox` grantee, the refusal of an external root with a
person as speaker). **It needs its own design review after these fixes and before C8 is planned.**

## Readiness checklist (must be resolved before planning)

| Finding | State in this draft | Direction |
|---|---|---|
| **R3-C1** keeper as `ctx.Speaker` borrows the keeper's authority | Applied (§3) | No person as speaker; external principal; `AuthorKind.External`; explicit tool allowlist; no standing rules, workspace, lists or memory from a person. Needs a code-level design of the principal type in C8 |
| R3-I8 forgeable `Authentication-Results` | Applied (§2) | authserv-id from the provider catalog; header above the provider's topmost `Received`; else no tasks |
| R3-I9 DMARC via SPF only, subdomain alignment | Applied (§2) | `dkim=pass` with `header.d` equal to the From domain, plus `dmarc=pass` where a policy exists |
| R3-I10 replayed signed mail | Applied (§2) | Own address in To/Cc, Date within 72 h, after mailbox creation, one From; ARC ignored |
| R3-I11 loose domain rules | Applied (§2) | Exact From domain; refused entries; per-domain limits |
| R3-I12 mailbox grant outside the resolver; calendar to a whole domain | Applied (§3; core §7 fourth branch) | `calendar.freebusy` only; Question M4 |
| R3-I13 one sender reaching another's thread or memory | Applied (§3) | Conversation key includes the sender; no memory retain in v1 |
| R3-I14 WriteTo card-free from outsiders | Applied (§4) | WriteTo only for keeper-started turns; ignore `Reply-To`; per-sender daily cap; never to own agent mailboxes |
| R3-I15 per-record recurring schedules don't exist; lock across I/O | Applied (§5) | Static `SweepMailboxes`, partitioned `PollMailbox`, lease with version, fetch outside the transaction |
| R3-I16 idempotency only per tick | Applied (§5) | Ids derived from (connection, provider message id); active-task state |
| R3-I17 strangers can pause it; unset cost cap | Applied (§5) | Header-only uncapped classification; backlog counts tasks; finite default cap; unset = no tasks |
| R3-I18 keeper leaving, transfer | Applied (§1) | Pause with deadline; new keeper accepts with step-up; blob re-bound; history from acceptance |
| R3-I19 attachment parsing in the core | Applied (§3) | `text/plain` and HTML-to-text only in v1 |
| R3-I20 open mode closed off in four places | Applied (§7) | Four more constraints |
| R3-I21 gates; spike S2 | Applied (§8) | C8 gates; S2 captures real headers |
| R3-I22 seven tests that can't fail | Applied (§9) | Rewritten |
| m-8 to m-13 | Applied | Keeper does the connect; no guest keepers; reverse refusal; Run once has no card-free reply; more loop headers; resync |
| A design review of this spec | **Open** | Before C8 |

## Principles (from the core spec)

**The human is responsible for what their agent does; the framework provides the capability.** Autonomy is a
dial owned by the accountable person (here, the keeper): a conservative default, raised knowingly with a
passkey step-up, a plain-language acknowledgement, an audit row, a visible log and a kill switch. **The line is
whose risk it is:** the keeper may accept risk for the agent's mailbox and its replies; nobody can waive
household members' privacy or third parties' safety. **Fixed floors, not dials:** the model never holds a
secret; no reveal path; per-person isolation (an outside task reaches no person's data); inbound sender
authentication; loop and auto-reply protection; rate limits on sends to third parties.

## 1. Ownership and administration

- An agent mailbox is a `Connection` owned by **one person, its keeper**, bound to one agent (`AgentMailbox`).
  The agent definition still holds no credential.
- **An admin creates the mailbox shell** (Admin → Agents → <agent> → Mailbox, step-up) and names the keeper,
  a member with a login, never a guest. **The keeper performs the connect** (the guided path of core §3g,
  OAuth or app password, for a **dedicated** account; capabilities `mail.read`, `mail.organize`,
  `mail.send`) (m-8).
- An account whose address or `sub` matches any member's own connection is refused, and so is the reverse: a
  member connecting the agent mailbox's account as their own (m-9).
- **Who sees what.** The mailbox's conversations live in a room whose audience is the keeper. The keeper sees
  contents, quarantine, sent log and status. Admins see status and counts only, and may pause or remove it
  ("by <admin> for <keeper>", keeper notified).
- **Keeper leaving (R3-I18).** The mailbox pauses; its credential is kept for 14 days only so that an admin
  can name a new keeper, then deleted (core §2). The new keeper **accepts with step-up**, and in that commit
  the blob is re-encrypted with the new owner bound in its associated data (core §1). Open requests to the old
  keeper close. The new keeper sees history from acceptance onward unless the admin, with step-up, hands it
  over.
- **Erasure.** Removing the mailbox revokes and deletes the credential, stops polling, and deletes its
  `MailboxMessage` rows and (unless the keeper keeps them) its conversations. **One sender's conversations can
  be erased** on their own. Deleting the agent removes its mailbox.

## 2. Inbound trust: a message starts a task only if all hold

1. **The sender is on the inbound allowlist**: an exact address, or a whole domain.
2. **The sender is authenticated** by the provider's own header (R3-I8): the provider's authserv-id is a
   field of the provider catalog, recorded at connect; an `Authentication-Results` header counts only if it
   carries that id **and sits above the provider's topmost `Received` header**. A provider not in the catalog
   (a generic IMAP host) gets no tasks in v1; Meshstead verifying DKIM itself is a later option.
3. **The authentication is for the From domain itself** (R3-I9): `dkim=pass` with `header.d` **equal** to the
   From domain (a subdomain signature only when the entry opts subdomains in), and `dmarc=pass` as well where
   the domain publishes a DMARC policy. SPF, or DMARC passed through SPF alone, never counts.
4. **It is a fresh message to this mailbox** (R3-I10): the mailbox's own address is in To or Cc; Date within
   72 hours; received after the mailbox was created; exactly one From header with one address. ARC is
   ignored in v1.
5. **The sender isn't blocked** and per-sender and per-domain inbound limits hold (§5).

**Domain entries are first-class (owner: a small organisation's whole domain is the normal setup).**
- Adding a domain needs step-up and is shown in those words: "Anyone at example.com whose mail passes
  authentication can give this agent tasks." Exact-address entries remain, for a vendor or one outside
  person.
- **The match is on the exact From domain** (the whole right-hand side, lower-cased and IDNA-normalised), not
  the registrable domain: `example.com` doesn't match `x@sub.example.com` unless the entry's
  `IncludeSubdomains` is set (its own step-up and words) (R3-I11). Lookalikes don't match; a Unicode
  confusable of an allowed domain goes to quarantine with "looks like example.com".
- **Refused as domain entries** (R3-I11): a shipped list of free-mail domains, public suffixes, and the
  mailbox's own domain unless the keeper confirms it with step-up.
- **Only the address counts, never the display name.** The prompt and every notice show the address.
- **New senders on an allowed domain** are a dial (Question M2): by default a first message from an address
  not in `KnownSenders` is **held** until the keeper taps Confirm (no step-up), with Block one tap away; the
  level "new senders run at once" needs step-up and acknowledgement. Per-domain limits on tasks and on new
  senders per day (default 3) bound a compromised or catch-all account rotating addresses.
- **Residual:** a compromised account or a forwarding rule inside an allowed domain authenticates. The
  authority limits (§3), per-sender and per-domain limits, the new-sender hold and one-tap Block bound it.

Everything else goes to the **quarantine** with its reason ("not on the list", "failed DKIM", "auto-reply",
"bounce", "list mail", "too old", "not addressed to this mailbox") and never starts a turn. The keeper may
**Run once** (one task; an unauthenticated message never gets a card-free reply, m-10) or **Allow this
sender** (step-up).

## 3. Authority: no person is the speaker (R3-C1)

Every existing authority check keys on `ctx.Speaker` (standing rules, `WorkspaceKey.ForPerson`, `ListStore`,
the approval target of `web_fetch` and commands), and `UrlProvenance` trusts person-authored messages. So an
outside task must **not** run with the keeper as speaker.

- **The principal.** An external task's context has **no person as speaker**: the speaker is an
  `External(mailbox, authenticated sender)` principal (a principal type, `Person | External`, or a separate
  context type: decided in C8's code design). The keeper is present only as the audience. The core already
  refuses a context with an external root and a person speaker (core §7 hook).
- **The trigger message** is stored with `AuthorKind.External`; it never provides addresses and is never
  clean.
- **An explicit tool allowlist**, not a denylist: read this conversation, read attachment text (below),
  reply under §4, and the mailbox's granted purposes. Any other tool is **refused**, not escalated to a card.
  No standing rule applies. No workspace, list or memory scope is derived from a person.
- **The conversation key** is (mailbox, authenticated sender address, thread) (R3-I13): a message never joins
  another sender's conversation, whatever its `References` say. In v1 external turns **do not retain to
  memory**; recall is per sender or off.
- **Mailbox grants** (the core resolver's fourth branch, R3-I12): an external root for mailbox M may use a
  grant whose grantee is M, while M is not paused and the sender is still allowlisted at resolve time. v1
  purpose: **`calendar.freebusy`** only (start and end, a bounded window), never titles or locations to a
  whole domain (Question M4).
- **Anything else needing the keeper's authority** (a person's mail or calendar, a sandbox run, spending, a
  link fetch, a send outside §4) is a request to the keeper through the Requests page (member grants spec),
  never a card in the room.
- **Injection:** an allowlisted sender can forward attacker text; quoted and forwarded parts are marked inside
  the untrusted wrapping and are never instructions. Links are never fetched without a keeper request.
  **Attachments** are stored files; v1 reads only `text/plain` and HTML reduced to text; other types are
  stored and not parsed until an isolated extractor exists (R3-I19). Nothing is executed or unpacked. The
  quarantine view renders text only and loads nothing remote.

## 4. Sending

**Card-free replies are a dial owned by the keeper (Question M1).**
- *Default level:* every reply is a draft the keeper approves (a send card on the Requests page).
- *Raised level* (step-up, acknowledgement "the agent will answer authenticated senders in their own thread
  without asking you", audit, sent log, kill switch): a reply goes without a card only when **all** hold:
  - it is in the original conversation, addressed **only** to the authenticated sender; `Reply-To` is ignored
    (R3-I14);
  - the triggering message passed §2 in full (not a "Run once" from quarantine);
  - it isn't an auto-reply or list mail: not `Auto-Submitted` (other than `no`), no `X-Auto-Response-Suppress`,
    not `Precedence: bulk/list/junk/auto_reply`, no `List-Id` or `List-Unsubscribe`, not a bounce (null return
    path, `MAILER-DAEMON`, a delivery-status report), not from `noreply`, `postmaster` or `mailer-daemon`
    (m-11); its Message-ID hasn't been answered;
  - limits: per sender 10 an hour and 30 a day, per mailbox 30 an hour and 200 a day, at most 5 agent replies
    per conversation per day (then the conversation goes to quarantine); never to an agent mailbox of this
    install;
  - sending is not paused.
- **Floors at every level:** replies set `Auto-Submitted: auto-replied` (RFC 3834); the reply's Message-ID is
  derived from the task (§5); the loop checks and limits above; Pause sending and Pause mailbox (keeper and
  admins, effective before the next send); the sent log.
- **WriteTo** (a keeper-set list of addresses the agent may write to unprompted) applies **only to turns the
  keeper starts**; an external task's send to a WriteTo address is a keeper request (R3-I14).
- Cc'd people, a new thread, a forward, or an attachment from elsewhere: a keeper request. **No reply-all**
  (ruling: Cc'd addresses aren't authenticated, so the alternative has no safe form in v1).

**Person-owned versus agent-owned mailboxes (owner ruling, core spec ruling 19).** From a person's mailbox,
a third party's reply never triggers an automatic reply (core §5b, task send authorizations). From an agent's
own mailbox the agent **may** hold a conversation with an outside party; the keeper's reply dial and this
spec's floors govern it (authenticated sender, rate limits, loop and auto-reply protection, sent log, kill
switch). Loop protection and rate limits are floors in both. A core task send authorization is never made on
an agent mailbox; its follow-ups are the reply dial's business.

**Ruling: the dial exists for agent mailboxes; a person's mailbox has its own send dial in the core spec.** An
agent mailbox speaks as the agent and an outside task reaches only its own conversation and mailbox grants, so
an injected reply leaks at most what that sender's own conversation holds, back to that authenticated sender.
Cost if wrong: an allowlisted (or compromised) sender gets bot replies with that conversation's content and
free/busy times, until the limits or a pause stop them.

## 5. The poll

- **One static recurring Wolverine schedule**, `SweepMailboxes`, every minute (`opts.Schedules`, registered at
  startup), publishes `PollMailbox(connectionId)` for each mailbox that is due (`PollMinutes`, default 10, 5 to
  60) and not paused (R3-I15). A lost message only delays one tick.
- **Serialised per mailbox** by partitioning on the connection id (as `IThreadMessage` is) plus a lease on
  `AgentMailbox` with a version check. **The provider fetch runs outside any transaction**, so a stalled IMAP
  server pins no database connection.
- **Idempotent by provider message id:** the provider's cursor (Gmail history id, JMAP `Email/changes` state,
  IMAP UIDVALIDITY plus UID), never the unread flag. An expired history id or a changed UIDVALIDITY triggers
  a bounded resync of the last 7 days, deduplicated by provider id and Message-ID (m-12).
- **Classification reads headers only and is not capped** (R3-I17); the `MailboxMessage` row and the cursor
  commit together with the outgoing `HandleMailboxMessage`.
- **Thread, message and turn ids are derived from (connection id, provider message id)**, as
  `TurnIds.ForTrigger` does (R3-I16), so a retry after `TurnWriter`'s commit finds the turn already there and
  sends no second reply. **One task at a time** is state on `AgentMailbox` (an active task, released when the
  turn ends or parks), not a queue property.
- **The backlog pause counts waiting tasks only** (over 100, the mailbox pauses and the keeper is told);
  quarantine is capped (1,000, oldest dropped) and shown aggregated by reason and sender, so strangers' spam
  can't pause it (R3-I17).
- **A shipped finite daily token cap** per mailbox (default 200,000 tokens; an unset cap means no tasks). At
  the cap, tasks wait until the next day and the keeper is told once.
- Provider errors back off exponentially to an hour. Status: last checked, last error class, backlog, sends
  and tokens today.

## 6. Records

| Document | Holds | Never holds |
|---|---|---|
| `AgentMailbox` | ConnectionId, AgentId, Keeper, InboundAllowlist (kind `domain`/`address`, value, IncludeSubdomains, AddedBy, StepUpAt), KnownSenders (address, first seen, confirmed, blocked), WriteTo, limits, PollMinutes, DailyTokenCap, ReplyDial, NewSenderDial, SendingPaused, Paused, cursor, lease and version, ActiveTask, LastCheckedAt, LastErrorClass | Mail content |
| `MailboxMessage` | ConnectionId, ProviderMessageId (unique per mailbox), Message-ID, conversation key, authenticated sender, verdict, State, TurnId | Bodies |

## 7. Open (customer-facing) mode: out of scope for v1

Later an agent may handle a mailbox that accepts mail from **anyone** (customer service). It is its own spec.
v1 must not close it off, so these constraints hold now:
- Nothing keys on "the allowlist passed": authority, memory and visibility follow from the external principal
  and the conversation.
- **External turns have a non-person principal** (§3) and **an allowlist of tools** (R3-I20).
- **The conversation and memory key includes the correspondent**; nothing an external turn learns reaches
  another correspondent's turn or a household member's.
- **Visibility of mailbox conversations follows the room's members**, not a single keeper field, so a support
  team can share it.
- The send rule is a policy object, not inline checks; erasure is per correspondent; usage is counted per
  mailbox.

What the open-mode spec will need: (a) an external-correspondent principal with no account, one conversation
per (mailbox, sender, thread); (b) a support-only toolset: a knowledge base and read-only lookups through
grants that return fixed fields, with the correspondent proven against the record, never by claim; no shell,
no person's connections; (c) progressive autonomy: shadow mode, then drafts a human approves, then auto-send
for approved categories, with escalation and a handoff view; (d) abuse controls: backscatter and forged-sender
mail-bomb protection, per-sender and global caps, loop protection, spam and phishing triage, attachment and
link policy, a daily model-cost cap; (e) PII retention and erasure per customer, an audit trail of every reply,
disclosure that replies come from an AI agent where required; (f) every message entirely untrusted.

**What generalises:** the external principal, the never-clean rule, authentication (for replies), the reply
floors. **What changes:** the allowlist stops being the gate; memory becomes per correspondent; the toolset is
support-only; card-free sending becomes per-category auto-send after shadow and draft stages.

## 8. Milestones and gates

| Step | Contents | Gated on |
|---|---|---|
| S2 Spike | Capture real `Authentication-Results` and `Received` from Gmail, Fastmail and Microsoft 365, including whether each strips a forged header; record authserv-ids for the catalog | Can start any time |
| C8 Agent mailbox | `AgentMailbox`, `MailboxMessage`, the external principal and `AuthorKind.External`, the tool allowlist, inbound trust, quarantine, the reply dial, the sweep and poll | M2 scheduling; a real `InitiatedBy` (core C2b); core C2b mail clients and C4 send card; member grants C5a (Requests page); the memory adapter (for the recall rule); S2; **a design review of this spec** |

## 9. Tests (each with the mutation that turns it red)

Authority (R3-C1), each through `ExecuteTool` with a scripted model:
- `an_external_turn_is_not_covered_by_the_keepers_standing_rules` — build the context with the keeper as speaker.
- `an_external_turn_cannot_read_the_keepers_lists_or_workspace` — same mutation.
- `a_tool_not_on_the_external_allowlist_is_refused` — same mutation; also: escalate to a card instead.
- `an_injected_request_to_read_the_keepers_inbox_reads_nothing` — drive `ExecuteTool` with the mail-read call
  directly; mutation: resolve with the keeper as root (R3-I22).
- `an_external_trigger_provides_no_addresses_and_is_never_clean` — store it as `AuthorKind.Person`.
- `a_sender_naming_another_senders_message_id_does_not_join_that_conversation` — key on `References` (R3-I13).

Inbound trust:
- `a_spoofed_from_without_a_dkim_signature_for_its_domain_does_not_start_a_task` — trust From on the allowlist.
- `a_forged_authentication_results_header_is_ignored` — read any header with `dmarc=pass`; plus a case where
  the provider added none (R3-I8, R3-I22).
- `dmarc_pass_through_spf_alone_does_not_start_a_task` — fixture `spf=pass; dkim=none; dmarc=pass`; mutation:
  accept `dmarc=pass` (R3-I9).
- `a_subdomain_dkim_signature_does_not_authenticate_the_parent_from` — relaxed alignment (R3-I9).
- `a_replayed_signed_message_not_addressed_to_the_mailbox_or_too_old_is_quarantined` — skip the To/Cc and Date
  checks (R3-I10).
- `a_lookalike_domain_does_not_match` — match by `Contains`; `a_confusable_domain_is_flagged` — drop the
  confusable check (R3-I22).
- `a_subdomain_sender_does_not_match_a_domain_entry_by_default` — match on suffix.
- `a_display_name_naming_the_domain_does_not_match` — parse the display name.
- `a_free_mail_domain_cannot_be_an_entry` — no refused list (R3-I11).
- `a_new_sender_on_an_allowed_domain_is_held_until_confirmed` — run at once at the default level.
- `adding_a_domain_needs_step_up` — no step-up for domain entries.

Sending and loops:
- `at_the_default_level_every_reply_waits_for_the_keeper` — send card-free by default.
- `raising_the_reply_dial_needs_step_up_and_acknowledgement` — no step-up.
- `a_reply_loop_with_a_peer_that_ignores_auto_submitted_stops_at_the_conversation_cap` — remove the cap
  (R3-I22).
- `a_reply_loop_between_two_agent_mailboxes_never_starts` — omit `Auto-Submitted` on replies.
- `no_reply_to_bounces_lists_or_auto_replies` — drop the header checks.
- `reply_to_is_ignored` — honour `Reply-To` (R3-I14).
- `an_external_task_cannot_send_to_writeto_without_a_keeper_request` — apply WriteTo to external turns (R3-I14).
- `the_per_sender_daily_cap_holds` — count per mailbox only.
- `pause_sending_stops_the_next_send_not_the_next_tick` — check the switch at tick start.

The poll:
- `a_restart_after_the_tick_commit_or_inside_the_handler_yields_one_turn_and_one_reply` — kill after the
  tick's commit and again inside `HandleMailboxMessage`; mutation: random turn ids (R3-I16, R3-I22).
- `two_polls_never_overlap` — the fake provider blocks the first fetch and fails on a second; mutation: drop
  the partition and lease (R3-I22).
- `strangers_spam_does_not_pause_the_mailbox` — count quarantined messages in the backlog (R3-I17).
- `an_unset_token_cap_means_no_tasks` — treat unset as unlimited (R3-I17).
- `an_expired_cursor_resyncs_without_duplicates` — resync without dedupe (m-12).

Ownership:
- `a_members_own_mailbox_cannot_become_an_agent_mailbox_or_the_reverse` — skip either account match (m-9).
- `a_new_keeper_must_accept_with_step_up_and_the_blob_is_rebound` — transfer the owner field only (R3-I18).

(`an_external_turn_recalls_only_its_senders_memory` waits for the memory adapter.)

## 10. Questions parked with this spec (for Jeff before C8 planning)

- **M1. The agent-mailbox reply dial: default level.** Recommendation: default "every reply is a draft the
  keeper approves"; the keeper raises it to card-free in-thread replies to authenticated senders with step-up
  and acknowledgement. The alternative is shipping the raised level as default. Cost if wrong: a keeper tap
  per reply until raised, or bot replies before the keeper chose them.
- **M2. New senders on an allowed domain: default.** Recommendation (reviewer's, adopted): held until the
  keeper taps Confirm; "run at once" is the raised level with step-up. Cost if wrong: a new colleague's first
  task waits for a tap, or a compromised new address gets tasks run.
- **M3. Shipped default for the daily token cap.** Recommendation: 200,000 tokens per mailbox per day,
  admin-adjustable. Cost if wrong: tasks wait a day, or a flood costs that much.
- **M4. Calendar data to a whole allowed domain.** Recommendation: free/busy only (start and end, next 14
  days); titles and locations never to a domain. Cost if wrong: colleagues can't see what a block is, or
  anyone at the domain reads the keeper's appointments.
- **For acknowledgement:** no reply-all in v1 (Cc'd addresses aren't authenticated).
