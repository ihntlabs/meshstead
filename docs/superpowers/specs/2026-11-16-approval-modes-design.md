# Meshstead: approval modes (Ask, Yolo, later Auto)

Status: proposal after Fable's reviews and Jeff's rulings; checked against `origin/dev` 3c314fc and 791f5fb.
Unmarked calls are *Claude's*. **Jeff:** "Per job. Also per chat... /yolo... Eventually... an auto-mode that
determines risk per action." "Yolo should be yolo... I don't want to wake up and come back to a prompt."

## 1. One primitive: a mode on a scope, read as a third cover

A **scope** is a job, or one person in one chat thread. Its mode is **Ask** (the default, today's behaviour) or
**Yolo**. **Auto** is a name only. It would later plug in at the same place and return Allow or Ask, and it can only
remove prompts, because it sees only calls a tool returned a need for. **When it is built, it copies Anthropic's
published design. Decided (default; Jeff can override).** It never sees tool output or the agent's own messages
("reasoning-blind by design", anthropic.com/engineering/claude-code-auto-mode), so injected text can't argue with it.
No verdict means Ask. After 3 blocks in a row or 20 in total it stops and asks the person. It never covers a floor,
and it is a convenience, not a security boundary.

**Where yolo sits.** There is no refactor. Yolo is a **third candidate in the existing `cover` expression**
(`ApprovalHandlers.cs` 392-402), after "allow for this turn" and the standing rule. It uses the same gate above the
expression (`room is null`, unchecked placeholders), the same context check and "not covered after all" below it, and
the same `SendGrantedAsync`. The refusals before it and a tool's own failure (answered in `ExecuteToolHandler`) are
unchanged.

**Which mode a turn reads** is chosen by who started it, never by the speaker: a person-started turn reads that
person's mode in that thread; a job turn reads only its job's. `InitiatedBy` is **not stored on `TurnRecord` today**
(it is rebuilt as the speaker in three places): **scheduling S1 owns storing it** and switching this read to it, with
`a_job_turn_ignores_its_chats_yolo`. Until Y2 a job turn always reads **Ask**, so Jeff's `/yolo` in his private chat
never reaches a job; a record with no stored initiator is a person's turn. Like standing rules, yolo applies to
**named (Required) turns only**; job turns are Required.

**The re-check** is a new `ApprovalAuthority.MayYolo(holder, card, room, org)`: the card names a `TurnKey`, the holder
is its asker, `For` says they may approve, **and** the target equals `Scope.Person(holder)` (explicit, since `For`
lets the asker approve room and org cards). It also reads `YoloAllowed`, from the org snapshot it
already takes.

**What the tool receives.** The grant sends the card's `TurnKey` as `ApprovedKey`, and `ExecuteToolHandler.KeyOf`
gains `Yolo => need.TurnKey` (an unknown mode is refused today). `PromptBuilder.ApprovalLine` gains "Allowed by
{name}'s yolo." (its default branch would say a person approved).

## 2. What yolo covers: one rule

Yolo answers a card **only when the need carries a `TurnKey` and its target is `Person(holder)`**, minus the floors in
§3. `ApprovalNeed`'s doc says so: `TurnKey` = "a wider grant (a turn allowance or a mode) may answer this";
`TurnLabel` = "the person is offered the turn button". A tool author who sets a `TurnKey` opts into yolo knowingly.

**Covered. Decided (Jeff, 2026-11-16): "yolo should be yolo".** Sends: `web_fetch`'s composed-address card has
`TurnKey = ComposedTurnKey` and target `Person(speaker)` (`WebFetchTool.cs:181-187`); future send tools must set a
`TurnKey` and a reason naming the recipient. Single dangers in your own workspace, except the hardline ones; and a command with several dangers in your own workspace
(friction slice 3, owner ruling 2026-11-18), because its card carries one combined key that is never one of the three hardline constants.
Destructive calls on your own things, such as clearing your own list (a room's list has a room target). Tools gained
later. **Never covered**, having no key: `job_manage` (no `TurnKey`, no `StandingKey`, scheduling §3); the skill-save
card, **verified at 791f5fb** (`SkillManageTool.cs:27-28`; `SkillSaveCardTests.cs:89` asserts all four null);
multi-danger commands that include `delete-all`, `fork-bomb`, `pipe-to-shell` (deleted by `feat/rooms-network-pipe-deletion`, on the owner's confirmation) or `force-push` (a floor rule is never covered along with another; `CommandRun.NeverTogether`), and every multi-danger command in a room's workspace. In a person's own workspace any other multi-danger command is widened under its rules' keys together (`CommandRun.TogetherNeed`, `ApprovalKeys`) and is covered when it has an allowance or standing rule for that combination, or when every one of its rules has its own: all by allowances for this reply, or all by standing rules (a mix of the two does not cover, and the card still appears). Revoking the combined rule does not stop the command while each rule has its own, and revoking one single rule leaves an existing combined rule in force; and, after Task 2, the default destructive need.

**Y1 builds after approval-clarity Task 2 merges, with these edits to Task 2** (it owns these keys and their tests, so
Y1 doing it too would duplicate it). Today the default destructive need carries `TurnKey = "destructive:<tool>"` and
`Person(speaker)` (`ExecuteToolHandler.cs:129-134`), so the rule would cover it. `MayAllowForTurn`
(`ApprovalAuthority.cs:79-80`, key only today) gains `&& approval.TurnLabel is not null`, agreeing with `DecideAsync`
and `ApprovalCard.vue:30`; `MayYolo` needs the key only. `list_clear` keeps its `TurnKey` and drops its `TurnLabel`;
the default need has all three null; `DestructiveTurnKey` stays and the two label helpers go. Task 2's tests follow:
`no_destructive_tool_offers_more_than_once` asserts `TurnLabel` and `StandingKey` null and `TurnKey` set for a tool
with its own need; `a_destructive_tool_is_approved_once_only` keeps `canAllowTurn` false (now through the label);
`EngagedWorkTests:271` expects the kept key; the mutation becomes "restore the label → red". Add
`yolo_never_covers_a_destructive_tool_that_names_no_need` and an architecture test that every `Destructive` tool
returns its own need.

**The acknowledgement** is shown before turning yolo on, and says what is actually possible:

> With yolo on, {agent} can, without asking: send anything it can read here (this chat, other posts in it, your
> lists, notes, files and skills) to any website, following redirects, and later to any person by mail or message;
> run risky commands in your own workspace, except a few that are never allowed; and delete or overwrite your own
> lists, files and (later) mail. A web page, mail or earlier message it reads could talk it into any of this. This
> covers tools and connections {agent} is given later. It still asks for: changes to jobs and skills, a command that
> also deletes everything, runs a fork bomb or a script piped from the network, or force-pushes, and anything that is not yours.

**Audit, with no second log.** A covered call is written as covers are today, with `By` = the holder and
`ApprovalModes.Yolo`. Its chip, "Allowed by Jeff's yolo" plus the card's `Reason` ("fetched X"), is built from the
step record (`ApprovedBy`/`ApprovedMode`). Nothing under `web/src` reads those fields today, and the web shows no step
list (only the running status line), so **any turn with a yolo-covered call posts at least one line**, even a
`[SILENT]` one, carrying the chips ("Ran; 2 calls allowed by your yolo").

**`ReadOutside` is not an input to yolo.** It still marks the skill-save card (791f5fb), drives the `job_manage`
create/update refusal (scheduling §3), and is set by a job's `job_check` step.

## 3. The floors (one list, one place)

1. **Other people's things:** a target of another person, a room or the org (reads still pass the visibility rule).
2. **Other people's words in a send. Decided (Jeff's floor for others' privacy).** In a shared room, chat yolo covers
   the composed-address card (`TurnKey == WebFetchTool.ComposedTurnKey`, and later every send key) only when the
   turn's audience is the holder alone. Otherwise it asks. This does not touch jobs or a private chat.
   **Owner ruling 2026-11-18 (rooms network):** the floor governs `web_fetch` and send tools only. With workspace network on, a
   terminal command in a shared room can send other people's words anywhere with no card, as in a Hermes group; a "for this
   reply" card for networked commands was proposed and dropped on purpose.
3. **Secrets** (a held secret or key shape in a message or address is refused in any mode), and **no `TurnKey`** (§2).
4. **The hardline danger rules. Decided (Jeff, keep).** `MayYolo` compares the card's `TurnKey` with three shared
   constants: `danger:delete-all`, `danger:pipe-to-shell` and `danger:fork-bomb`. Fable's case for dropping them (no
   sandbox network today, an undo point every turn) may not last: sandbox network is under consideration, and an undo
   point can't reach a remote effect. A person's own standing rule may still cover them (`CommandRun.cs:120`).
   **Deleted on the owner's confirmation (branch `feat/rooms-network-pipe-deletion`):** the `pipe-to-shell` rule is gone, leaving
   two constants, `danger:delete-all` and `danger:fork-bomb`. This reverses the "keep" above: merge the branch only once the owner
   has confirmed it.
5. **Listening turns, a switched-off or unreadable `YoloAllowed`, and `JobsPaused`** for jobs.

## 4. Chat yolo

**State:** `YoloTurnedOn { Person, Until }` and `YoloTurnedOff { Person }` on the thread's own stream, projected on
`ConversationThread`, read under the thread lock at each call (never pinned at turn start), so one tap ending it can't
race a decision; a call already granted still runs. **A fixed 8 hours from turn-on. Decided (Jeff).** `Until = now + 8
h`, computed when read; `/yolo` again extends it; expiry writes no event (the pill hides itself at `Until`, and no
chat line is claimed for it). **No passkey step-up; a first-time acknowledgement only. Decided (Jeff)**
(`YoloAcknowledgedAt` on the person). Members and admins only.

**Visible:** a header pill "Yolo: Jeff, until 17:40" for everyone in the room, a chat line on each on and off, and the
chips. **Two doors, one endpoint**, `PUT /api/threads/{id}/approval-mode` (PUT only; the cookie is `SameSite=Lax` with
no antiforgery): a header toggle, and `/yolo` / `/yolo off`, caught by `Composer.vue` only when the whole trimmed text
is exactly one of them, never sent as a message if the request fails. There are no slash commands on `origin/dev`; the
server never reads message text for it, and Telegram (S2) posts `/yolo` as plain text that does nothing. **The model
can never set a mode:** no `ITool` writes it. In a shared room, Jeff's yolo covers only his own named turns and his
own things (roadmap §3a), and floor 2 holds. **Other members' messages are information, not instructions. Decided
(default; Jeff can override).** That follows from the design: another member's message starts *their* turn under
*their* mode, so it can never by itself trigger a call under Jeff's yolo. In Jeff's turn it is context, and an Auto
must not treat it as consent. The platform prompt needs one shared-room sentence saying so (as Claude Tag does); it is
noted for the platform-prompt work, not written here.

## 5. Job yolo and the org switch

**A job** (scheduling §7) is set only on the Jobs page (`PUT /api/jobs/{id}/approval-mode`, the acknowledgement; ~~passkey step-up (Decided 2026-11-16): the challenge is bound to the person, the job and "yolo on", single use, short-lived~~; turning it off
needs none; **Decided (Jeff, 2026-11-18): "Yolo no passkey"**: a job's yolo takes no passkey step-up, as chat yolo takes none; the acknowledgement stays). It is read live from the `Job` at each call: a paused or deleted job reads Ask, and an update to its
instruction, check or agent returns it to Ask. **Tools the agent gains later are covered without asking again. Decided
(Jeff, 2026-11-16).** The acknowledgement says so; the Jobs page shows the yolo job's **current** tool list; a new
tool is covered only if its need sets a `TurnKey`; and agents' tools are set by admins (`UpdateAgent`,
`Policies.Admin`), which is accepted, with one line to each yolo job's owner ("{agent} gained mail_send; 2 of your
yolo jobs now cover it").

**The org switch `YoloAllowed`** (admin only). **Decided (Jeff): on by default.** Unreadable reads as Ask. Turning it
off **ends existing yolos**: `YoloAllowedSince` voids any yolo begun before it. A call already granted still runs.

## 6. Slices and tests

**Y1, chat yolo** (after approval-clarity Task 2 with §2's edits; independent of scheduling S1): §1-§4. **Y2, job
yolo** (scheduling S2): ~~the passkey step-up endpoint (new)~~ (**Decided (Jeff, 2026-11-18): "Yolo no passkey"**: not built) and the Jobs-page switch. **Later: Auto.**

**Tests that must fail on the bug:** `yolo_never_covers_a_card_whose_target_is_another_persons_or_the_rooms` (shared
room, two members); `yolo_covers_clearing_your_own_list_and_not_a_rooms`;
`yolo_asks_for_a_composed_address_in_a_shared_room`; `yolo_never_covers_a_job_change`;
`yolo_never_covers_a_card_that_offers_no_turn_key`; `yolo_never_covers_a_destructive_tool_that_names_no_need`;
`yolo_never_covers_a_hardline_danger`; `a_yolo_grant_is_refused_when_the_need_no_longer_matches` (`KeyOf`);
`a_job_turn_ignores_its_chats_yolo` (S1); `a_listening_turn_ignores_yolo`; `a_silent_turn_that_used_yolo_still_posts`;
`posting_slash_yolo_as_a_message_changes_no_mode` (plus an architecture test that no `ITool` writes a mode);
`turning_the_org_switch_off_voids_existing_yolos`; `editing_a_yolo_job_returns_it_to_ask`; `a_paused_job_reads_ask`;
`chat_yolo_ends_eight_hours_after_turn_on` (a pure test for the edge, Template note 44).

## 7. What can we delete?

The `Decide` refactor; the `ReadOutside` input; `ThreadMode`, idle tracking, `YoloTurnedOff.By` and an expiry event;
the Auto input list; the job-card switch; a second audit log, per-tool yolo lists, a chat command framework, and the
"Open" section (nothing is open).
