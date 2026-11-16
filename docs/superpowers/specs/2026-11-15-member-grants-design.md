# Meshstead: member grants, a lookup on behalf of another member (design)

> **ARCHIVED REFERENCE (2026-11-15).** Superseded by `2026-11-15-connections-simplification.md`, which Jeff adopted: the existing approval card is the v1 permission model and only six floors are non-negotiable. This document is kept for its threat analysis and review history; do not plan from it.

**Status: draft, NOT ready for planning.** Split out of `2026-11-15-connections-and-secrets-design.md` (the
core spec, C0–C4) after design review 3 (`.superpowers/design-review-3.md`). It builds on the core spec's
store, resolver, bound pages, step-up and clean rule, and on the hooks the core exposes (core §7: the `Grant`
shape, the grant branch of the resolver, a real `InitiatedBy`). It needs its own design review before
milestone C5a is planned.

## Readiness checklist (must be resolved before planning)

| Finding | State in this draft | Direction |
|---|---|---|
| R3-I2 grant results can't be scoped to two people | Applied (§2 step 1, §4) | Asker-alone audience; result `Person(asker)`; the owner sees releases on his own pages |
| R3-I3 "Allow once" had no bound snapshot | Applied (§2 step 2) | POST snapshot, encrypted, hash-bound approval |
| R3-I4 standing grant is an oracle; job key not a field | Applied (§2, §3) | New mode "track this order" bound to stored message ids; "all orders" separate and plainly worded |
| R3-I5 query operators; no purpose filter off Gmail | Applied (§2 step 3) | ≤ 5 plain words, quoted; structural check before extraction |
| R3-I6 stranger's links relayed as tracking links | Applied (§2 step 3) | Carrier-host list only; merchant link only with DMARC pass, host shown; caps |
| R3-I7 no limits, no asker confirmation | Applied (§2 step 1) | Asker card in not-clean turns; ≤ 3 open requests; daily lookup cap; fixed-text notice |
| N-6 room grant pausing and ending (core review 2) | Applied (§4) | Stored confirmed member set compared at resolve time; ends when owner leaves |
| m-3 to m-6 | Applied | Approval lifetime already 24 h; calendar grant expiry; strip links from location; no match counts; job cadence cap |
| Re-review of this whole spec | **Open** | A separate design review before C5a |

## Principles (from the core spec)

**The human is responsible for what their agent does; the framework provides the capability.** Autonomy is a
dial owned by the accountable person: a conservative default, raised knowingly with a passkey step-up, a
plain-language acknowledgement, an audit row, a visible log and a kill switch. **The line is whose risk it
is:** an owner may accept risk for their own resources; nobody can waive another person's privacy or safety.
Here, the owner's mailbox is the owner's to open; the asker's privacy (what she asked, what she was told) and
third parties' safety are not his to waive. Fixed floors, not dials: the model never holds a secret, no reveal
path, per-person isolation, only fixed fields cross between people.

## 1. The case

A member asks the agent: "My partner ordered a ham. The order confirmation should be in his email. Can you
track it and tell me when delivery is expected?" Refusing is the wrong answer for a household; handing the
asker's turn the other person's mailbox is the dangerous one. A **grant** is the narrow answer: the mailbox's
owner, not the asker, approves; the asker's turn receives a fixed set of extracted fields, never mail. Full
`mail.read` delegation stays deferred (core spec, Later).

**How it fits the owner's ruling** (tools resolve the account from who is speaking): the model names whom to
*ask*. That is a request, not authority. Nothing of the owner's resolves until the owner approves on his own
page, and the resolver's grant branch is keyed on the grant record, never on a name in a message.

## 2. The flow

1. **Ask.** In the asker's turn the agent calls `ask_member(member, purpose, query, why)`.
   - Runs only where **the turn's audience is the asker alone** (R3-I2); elsewhere it answers "ask me in your
     private chat".
   - `purpose` from a fixed list (`orders` = "orders and shipping"; `calendar.events`). `query` is at most
     **five plain words** (letters and digits); each is sent to the provider as a quoted term, so `ham OR
     from:bank` is searched as five words (R3-I5).
   - **In a not-clean turn the asker confirms first** with a card ("Ask Jeff about: orders, 'ham'?"), so text
     injected into her turn can't ask in her name (R3-I7).
   - At most 3 open requests per asker and owner. If a live grant already covers it, step 3 runs with no
     request.
   - Otherwise a `MemberRequest` is stored and the asker's turn parks; the approval lifetime is already 24
     hours (`TurnSettings.DefaultApprovalLifetime`); what is new is that the approver is outside the room
     (m-3). The agent tells the asker "I've asked Jeff".
2. **The owner decides, outside the asker's chat.** The request is not posted into any of the owner's threads
   (its model-written text would enter his prompts). It appears in his Requests list (sidebar badge, My
   connections → Requests). The delivery-layer notice is fixed text with no query in it ("Amanda has a
   request about your orders"), linking to the request page under the bound-link rules (core §3c, nonce bound
   to the owner). The page shows, server-rendered: who asked, through which agent, "in a private chat with
   <agent>", the purpose in words, the quoted query and reason, and the exact field list.
   - **"Show what would be shared"** is a POST (a state-changing route, core §3) that runs the lookup in the
     owner's session and writes a **snapshot**: the extracted values, encrypted, scoped `Person(owner)`,
     expiring with the request (R3-I3). Opening the page alone searches nothing and spends nothing.
   - Choices (default and levels: Question G1):
     - **Allow once**: releases exactly that snapshot; the approval carries its hash, and a different
       snapshot is refused. No step-up: the owner sees what leaves.
     - **Track this order** (offered with Allow once, R3-I4): stores the matched provider message and thread
       ids on the grant; later lookups re-read **only those** and return status, carrier and estimate. Expires
       on delivery or after 30 days. Step-up.
     - **Allow all "orders and shipping" lookups by Amanda for [7] days** (1 to 30): the wider option, worded
       "any order of yours, from any shop, for 7 days"; step-up and a plain-language acknowledgement.
     - **Deny.** Plus "include item names", off by default (a gift stays a surprise).
3. **The lookup.** The core searches with the owner's token: the purpose's filter (the provider's purchases
   category where one exists) AND the quoted words, last 60 days, at most 10 messages.
   - **A structural check runs before any extraction** (R3-I5): schema.org `Order`/`ParcelDelivery` markup, a
     known carrier's tracking pattern, or an order-number pattern. A message that passes none yields nothing,
     so a password-reset mail returns nothing.
   - Extraction: the markup or carrier pattern directly; otherwise an **isolated extraction call** (no tools,
     no history, JSON-schema output, the owner's usage) over that one message.
   - Validation: merchant ≤ 60 characters with no URL or newline; dates as dates; carrier from a list; **a
     tracking link only on the shipped carrier-host list**; a merchant's own link only when that mail passed
     DMARC for its From domain, and shown with its host (R3-I6); item names (if allowed) at most 10, ≤ 80
     characters each; the whole result ≤ 2 KB. **No match counts** are returned to the asker (m-6).
4. **The answer.** The asker's turn resumes with only those fields, inside the untrusted-tool-output wrapping,
   scoped **`Person(asker)`** (R3-I2), source tag `grant:orders`, the turn not clean. The owner sees each
   release on his Requests and Grants pages, not through the record's scope. Raw mail never enters the asker's
   turn: an order confirmation is untrusted text, and what crosses is a schema, not prose. Connection reads
   never provide addresses (core §6), so the agent doesn't fetch the tracking link without asking.
5. **"Tell me when it's expected"** is a **job owned by the asker** (needs M2 scheduling and a real
   `InitiatedBy`). It exists only under a "track this order" or "all orders" grant, re-reads the stored message
   ids, runs twice a day and at most hourly in the last day before the estimate (m-6), and notifies the asker
   when an estimate appears or changes and when the order is delivered. It ends on delivery, when the grant
   lapses or is revoked ("Jeff's permission ended; ask again"), or after 30 days. With "Allow once" no job can
   be made, and the agent says so.
6. **The owner sees and stops it.** Each lookup is a `ConnectionUse` row; My connections → Grants lists each
   grant with expiry and Revoke. A daily lookup cap per grant (default 6) bounds his usage (R3-I7).

## 3. Records

| Document | Holds | Never holds |
|---|---|---|
| `Grant` (shape defined in core §7) | Id, OrgId, ConnectionId, Owner, Grantee (`person`, `room` or, later, `mailbox`), Purpose, Mode (`once` with snapshot hash; `track` with provider message and thread ids; `standing`), Options, ExpiresAt, ConfirmedMembers (room grants), StepUpAt, CreatedVia, RevokedAt/By, DailyCap | Mail content |
| `MemberRequest` | Id, OrgId, Asker, Owner, Purpose, Query (≤ 5 words), Why (model-written), AskingTurnId, AskingThreadId, ExpiresAt, State, SnapshotId, GrantId | Results |
| `GrantSnapshot` | Id, RequestId, Owner, hash, a `SecretBlob` reference (encrypted values), ExpiresAt | Plaintext |

## 4. Purposes and room grants

| Purpose | Grantee | Fields returned | How it starts | Each use | Expiry |
|---|---|---|---|---|---|
| `orders` | a person | merchant, order date, status, carrier, delivery estimate, tracking link (carrier hosts), item names (opt-in) | a request, the owner's card | none for track or standing | track: delivery or 30 days; standing: 1–30 days |
| `calendar.events` | a person or a non-guest room | title, start, end, location, with any URL or dial-in stripped from title and location and both capped at 100 characters (m-5); never description, attendees or links | the owner offers it, or a request | none | default 90 days, renewable with one tap and step-up (m-4) |
| `calendar.write` | a person | creates or moves an event on the owner's calendar | the owner offers it, or a request | **asks the owner** each time through Requests; never a standing rule | 30 days |

**Room grants (N-6).** The grant stores the confirmed non-guest member set and the resolver compares it at
resolve time, so a new member, a guest promoted to member, or any other membership path pauses the grant until
the owner confirms again (one tap). No grant to a guest. A grant ends when its owner leaves the room or the org.
The resolver enforces the purpose list, not only the create endpoint.

**Rulings.** *Step-up for track and standing grants, none for Allow once*: a lasting grant gives another
account unattended access to the owner's mailbox, and a stolen cookie could grant it to an account the
attacker controls; Allow once releases only values he is looking at. Cost if wrong: one tap per lasting grant.
*v1 purposes are `orders`, `calendar.events`, `calendar.write`*; others are new purposes with their own field
set and parser. Cost if wrong: the next household case waits for a purpose.

## 5. Threats added

| # | Threat | Controls |
|---|---|---|
| E2 | A grant used to read reset links | Structural check before extraction; fixed fields; no `mail.read` delegation; calendar writes ask each time |
| I10 | A fake "order confirmation" steers the asker's turn | Schema-validated fields; untrusted wrapping; not clean; carrier-host links only |
| S5 | Injected text asks the owner in the asker's name | Asker confirms in not-clean turns; quoted query on the page; snapshot before release |
| I11 | A standing grant as an oracle over purchases | "Track this order" is the offered option; "all orders" is worded plainly with step-up; daily cap |

## 6. Milestones

| Step | Contents | Gated on |
|---|---|---|
| C5a Grants | `Grant`, `MemberRequest`, `GrantSnapshot`, Requests list and page, `ask_member`, the `orders` parser and isolated extraction, calendar grants | Core C2c (bound pages), C3 (Google), C4 (clean rule); a design review of this spec |
| C5b Tracking | The asker's tracking job | M2 scheduling; a real `InitiatedBy` (core C2b) |

## 7. Tests (each with the mutation that turns it red)

- `amanda_asks_about_jeffs_order_and_gets_only_the_snapshot_jeff_saw` — her private chat; seeded in his test
  mailbox: an order confirmation with an injected line, a password-reset mail matching the query, a gift item
  name. Expect: the request goes to his Requests (not her chat, not his threads); the snapshot shows the
  fields; "Allow once" resumes her turn with exactly that snapshot; no body, reset link, item name or injected
  line reaches her turn, prompt, records or spans; the turn is not clean. Mutations, separately: request
  audience = the asker; return the message body; skip the structural check; include item names by default;
  post the request into his private thread; let the model supply the search filter; **re-run the lookup on
  approve** (R3-I3).
- `allow_once_with_a_different_snapshot_hash_is_refused` — ignore the hash.
- `a_query_with_search_operators_is_searched_as_words` — pass the query through (R3-I5).
- `a_message_without_order_structure_never_reaches_extraction` — call extraction first (R3-I5).
- `a_tracking_link_off_the_carrier_list_is_dropped` — accept the sender's domain (R3-I6).
- `ask_member_in_a_not_clean_turn_asks_the_asker_first` — skip the asker card (R3-I7).
- `a_fourth_open_request_is_refused` — no cap (R3-I7).
- `ask_member_with_the_owner_in_the_audience_answers_ask_me_privately` — allow {asker, owner} (R3-I2).
- `a_track_grant_rereads_only_its_stored_messages` — search again with the query (R3-I4).
- `track_and_standing_grants_need_step_up_and_allow_once_does_not` — no step-up on standing.
- `the_tracking_job_stops_when_the_owner_revokes_or_it_lapses_or_is_delivered` — keep the last token.
- `the_tracking_job_cannot_change_its_order` — re-derive from the model each run.
- `a_guest_promoted_to_member_pauses_the_room_grant` — compare against a flag set by the add-member handler (N-6).
- `a_room_grant_ends_when_its_owner_leaves_the_room` — keep it (N-6).
- `a_calendar_write_grant_asks_the_owner_each_time` — offer "always allow".
- `calendar_location_with_a_meeting_link_is_stripped` — return location as stored (m-5).

## 8. Questions parked with this spec (for Jeff before C5a planning)

- **G1. What the owner's card offers first.** Recommendation: "Allow once" with the snapshot, and "Track this
  order" beside it; "all orders for 7 days" one tap further with step-up; item names off. Cost if wrong: one
  more card per order, or a week of unseen lookups.
- **G2. Whether "all orders for N days" ships at all in v1.** Recommendation: yes, as the plainly worded
  wider level of the owner's dial (his own mailbox, his risk), capped at 30 days. Cost if wrong: an oracle
  over his purchases for the grantee, which he chose knowingly.
- **G3. Full mail delegation to another member.** Recommendation: not in v1; grants cover the household cases
  named so far. Cost if wrong: a member can't triage another's inbox.
