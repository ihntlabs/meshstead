# Meshstead: approval modes (Ask, Yolo, later Auto)

Status: proposal, revised after Fable's review 1 (`2026-11-16-approval-modes-design-review-1.md`: 2 Critical, 10
Important, 8 Minor) and Jeff's rulings. Docs only. Checked against `origin/dev` 3c314fc. Reads with the scheduling
design §7 and the roadmap's §3a. Every call not marked **Decided (Jeff, 2026-11-16)** is *Claude's call*.

**Jeff:** "Per job. Also per chat. I should be able to /yolo and get fewer approval prompts. Eventually I want an
auto-mode that determines risk per action." And: "Yolo should be yolo... I don't want to wake up and come back to
a prompt when I expected something to be handled overnight."

## 1. One primitive: a mode on a scope, read as a third cover

A **scope** is a job, or one person in one chat thread. Its mode is **Ask** (the default and today's behaviour) or
**Yolo**. **Auto** is a name only: later it would plug in at the same place, return Allow or Ask, and can only
*remove* prompts. It sees only calls for which a tool returned a need, so it can never add one.

**Where yolo sits.** No refactor: yolo is a **third candidate in the existing `cover` expression** in
`ToolApprovalNeededHandler` (`ApprovalHandlers.cs` 392-402). It comes after "allow for this turn" and the standing
rule, with the same giver re-check and `SendGrantedAsync`. Everything above it is unchanged: the refusals (sent
away, archived, gone, speaker left, someone else's target); calls with unchecked secret placeholders (carded, then
declined at grant); the context check (`CannotRunHere`) and "not covered after all", which apply to yolo too; and a
tool's own failure (a key in a URL), answered in `ExecuteToolHandler` before any approval message.

**Which mode a turn reads** is chosen by who started it (`InitiatedBy`), never by the speaker: a job turn reads
only its job's mode, a person-started turn only that person's mode in that thread, so a chat's yolo never reaches a
job turn posting there. Like standing rules, yolo applies to **named (Required) turns only**.

**The re-check and what the tool is sent.** A new `ApprovalAuthority.MayYolo(holder, …)` is `MayAllowForTurn`'s
shape without the button: the card names a `TurnKey`, the holder is its asker, `For` says they may approve, **and**
the target equals `Scope.Person(holder)` (explicit, because `For` lets the asker approve room and org cards). The grant sends the card's `TurnKey` as `ApprovedKey`, and
`ExecuteToolHandler.KeyOf` gains `Yolo => need.TurnKey`; today it returns null for an unknown mode, which would
refuse the call.

`PromptBuilder.ApprovalLine` gains "Allowed by {name}'s yolo." Its default branch says "Approved by {name}.",
which would tell the model a person pressed a button.

## 2. What yolo covers: one rule

Yolo answers a card **only when the need carries a `TurnKey` and its target is the holder's own (`Person(holder)`)**.
A tool already says, per call, whether a look each time is required: it leaves `TurnKey` null. This rule
replaces a list. Under it:
- **Covered (Decided: "yolo should be yolo"):**
  - *Sends.* `web_fetch`'s card for an address the turn composed has a `TurnKey` and target `Person(speaker)`.
    Future mail and message send tools must set a `TurnKey` and a reason that names the recipient, to be covered.
  - *Destructive calls on your own things*, such as clearing your own list.
    **Assumed from Jeff's answer, confirm.**
- **Never covered:**
  - **Confirmations.** `job_manage`, whose need has no `TurnKey` and no `StandingKey` (scheduling §3), and the
    skill-save card if the in-flight change makes it one. It must carry no `TurnKey`; **UNVERIFIED**, because I did
    not find that branch.
  - **Multi-danger commands.** They carry no key at all (`CommandRun.cs:111`).
  - **The handler-made default destructive need**, which claims `Person(speaker)` without knowing the target
    (`ExecuteToolHandler.cs:129-134`).

**A requirement on approval-clarity Task 2, which is not merged.** As planned, Task 2 deletes `list_clear`'s
`TurnKey` along with its "for this reply" button. That would take destructive calls out of yolo, against Jeff's
ruling. Instead `list_clear` keeps its `TurnKey` and drops only its `TurnLabel` (`MayAllowForTurn` also checks the
label before offering the button); the default destructive need loses its keys as planned, so yolo never covers
it; and an architecture test requires every `Destructive` tool to return its own need.

**The cost Jeff accepts knowingly** (feedback: the human is accountable): an agent that read untrusted content, in
this turn or earlier through history, files or a job's shared chat, could be talked into sending (mail, messages,
fetches) or deleting things on his own accounts. The acknowledgement says this in those words. Afterwards, each
covered call shows a chip, "Allowed by Jeff's yolo", with the card's reason ("sent X to Y"). The chip comes from the
step record (`ApprovedBy`/`ApprovedMode`, plus the request's `Reason`), so there is no second log. Nothing under
`web/src` reads those fields today, so the chip is new web work.

**`ReadOutside` is no longer an input to yolo.** It still drives the skill-save refusal (`SkillStore.cs:294`) and
the `job_manage` create/update refusal (scheduling §3), and a job's `job_check` step sets it.

## 3. The floors (one list, one place)

Yolo never covers these:
1. **Other people's things:** a target that is another person's, a room's or the org's. Reads still pass the one
   visibility rule; yolo touches approvals only.
2. **Secrets:** a message or address holding a held secret or a known key shape is refused outright, whatever
   the mode (`WebFetchTool.KeyNeedAsync` today; the connections design for messages). Unchecked placeholders are
   declined at grant.
3. **A need with no `TurnKey`** (§2).
4. **Hardline danger rules: `danger:delete-all`, `danger:pipe-to-shell`, `danger:fork-bomb`. Decided (Jeff, keep).**
   Fable proposed dropping them because today's sandbox has no network and every turn has an undo point. That is
   temporary: dev workspaces give the sandbox network (on the roadmap), and an undo point can't reach a remote
   effect.
5. **Listening turns, a switched-off or unreadable org setting, and `JobsPaused`** for jobs.

## 4. Chat yolo

- **State lives on the thread's own stream:** `YoloTurnedOn { Person, Until }` and `YoloTurnedOff { Person, By }`,
  projected on `ConversationThread` and read under the thread lock the handler already holds, at each call (never
  pinned at turn start), so one tap ending it can't race a decision. A call already granted still runs.
- **Duration: a fixed 8 hours from turn-on. Decided (Jeff).** `Until = now + 8 h`, computed when read, with no
  timer and no idle tracking. `/yolo` again extends it.
- **No passkey step-up; a first-time acknowledgement only. Decided (Jeff).** "First time" is kept on the person
  (`YoloAcknowledgedAt`). Only members and admins may hold yolo, never guests.
- **Visible.** A header pill reads "Yolo: Jeff, until 17:40" for everyone in the room. A chat line records each on
  and off ("Jeff turned yolo on until 17:40"), and covered calls carry their chip.
- **Two doors to one endpoint**, `PUT /api/threads/{id}/approval-mode` (PUT only: the cookie is `SameSite=Lax` with
  no antiforgery, so it must never answer GET):
  - a header toggle;
  - `/yolo` and `/yolo off`, caught by `Composer.vue` when the whole trimmed text is exactly one of them. A failed
    request is never sent as a message instead.

  There are no slash commands on `origin/dev`. The server never reads message text for it; Telegram (S2) posts
  `/yolo` as plain text, which does nothing. **The model can never set a mode:** no `ITool` writes it.
- **Shared rooms** (roadmap §3a): Jeff's yolo covers only his own named turns and cards on his own things; a room's
  or the org's card still goes to the asker or an admin, and one needing someone else's approval goes to them.

## 5. Job yolo and the org switch

- **A job** (scheduling §7) sets its mode only on the Jobs page (`PUT /api/jobs/{id}/approval-mode`, with a passkey
  step-up and the acknowledgement). It is read live from the `Job` at each call, and an update to the job's
  instruction or check returns it to Ask.
- **The org switch `YoloAllowed`** is admin only and **on by default. Decided (Jeff).**
  - If it can't be read, the answer is Ask. It is read from the fresh org snapshot the handler already loads.
  - Turning it off **ends existing yolos**. The org stores `YoloAllowedSince`, and a chat or job yolo begun before
    it is void, so switching it back on revives nothing.
  - A call already granted still runs.

## 6. Slices

- **Y1: chat yolo.** The cover branch, `ApprovalModes.Yolo`, the `KeyOf` and `ApprovalLine` cases, the two events,
  the pill, the chip and line, the composer words, `YoloAllowed`, and the Task 2 requirement above. It needs no
  step-up and no jobs, so it **can ship first**.
- **Y2: job yolo**, in scheduling S2. It adds the passkey step-up endpoint (new on `origin/dev`) and the Jobs-page
  switch.
- **Later: Auto**, at the same place.

**Tests that must fail on the bug:** `yolo_never_covers_a_card_whose_target_is_another_persons_or_the_rooms` (shared
room, two members); `yolo_never_covers_a_job_change`; `yolo_never_covers_a_card_that_offers_no_turn_key`;
`a_job_turn_ignores_its_chats_yolo`; `a_listening_turn_ignores_yolo`;
`yolo_covers_a_composed_address_after_a_page_was_read_and_the_chip_names_it`;
`posting_slash_yolo_as_a_message_changes_no_mode` (plus an architecture test that no `ITool` writes a mode);
`turning_the_org_switch_off_voids_existing_yolos`; `chat_yolo_ends_eight_hours_after_turn_on` (edge pinned by a
pure test, Template note 44).

## 7. Open, for Jeff

1. Confirm that destructive calls on your own things are covered by yolo (§2, assumed from your answer).
2. Tools an agent gains after a job's yolo was raised are covered without asking again; the acknowledgement says
   so. Or should a yolo job return to Ask when its agent's tool list grows?

## 8. What can we delete?

- **The `Decide` refactor (M0).** Yolo is a third cover in the chain that exists.
- **The `ReadOutside` input** and the "sending out after outside content" floor. Jeff covers sends knowingly.
- **`ThreadMode` as a document, idle tracking and `LastActiveAt`.** Two events and one time replace them.
- **The Auto input list.** Auto is a name until it has real requirements.
- **The yolo switch on the job card.** The Jobs page and one endpoint shape for both scopes replace it.
- **A second audit log, per-tool yolo lists, and a chat command framework.**
