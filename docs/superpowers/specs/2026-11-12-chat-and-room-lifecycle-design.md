# Chat and room lifecycle: delete a chat, archive or delete a room, room ownership — design

Status: design, approved by Jeff 2026-11-12. Owner decisions are marked **Jeff**; everything else is Claude's call and says so.
Builds on `docs/superpowers/specs/2026-11-12-event-retention-design.md` §6 ("Delete this chat"), which it
amends in §2 below. No code changed.

## Why

People need to tidy up and to make things go away. Today a chat or a shared room lives forever, only an admin
can shape a shared room, and nobody is responsible for one. Hermes can delete a chat; Meshstead can't. Three
moments drive this:

- a chat that should not exist any more (a mistake, something private, clutter);
- a room whose purpose is over (a trip, a finished project) that should get out of the way but stay findable;
- a room nobody looks after, because only admins can touch any room.

Success: a person can delete their own chat and know it is really gone; a finished room can be put away and
brought back exactly as it was; every shared room has one person who answers for it; and nobody loses work
they built by clicking the wrong button.

**Anti-goals.** Deletion that isn't erasure (a hidden "soft delete" that keeps content). A trash bin that keeps
deleted rooms for weeks (**Jeff** agreed: archive is the undo, and a trash window breaks "gone now"). An
archived room that silently changes who can see what. Losing a workspace someone spent days filling because
"delete" sat next to "archive".

## Current state (read 2026-11-12, corrected by the builder check)

- `Room` is a plain Marten document (`src/Meshstead.Core/Rooms/Room.cs`): `Id, OrgId, Kind (Private|Shared),
  Name, People (List<Guid>), Agents`. Not event-sourced, no stream of its own. No owner, no join dates, no
  archived flag. There is no route to rename a room or change its agents.
- A private room is one per (person, agent), id derived from the pair. It holds that pair's chats.
- Shared rooms are created by admins only (`POST /api/rooms`), and the creator is **not** added to `People`.
  Their people are replaced by admins only (`PUT /api/rooms/{id}/people`, which cascades `RoomPeopleChanged`
  to evict caches). There is no "leave".
- Every room and thread endpoint goes through `RoomAccess.MemberRoomAsync`, which 404s anyone not in
  `People`, admins included. A non-member admin can only list shared rooms and replace their people.
- People can't be removed from the org and `Person.Role` never changes after creation: the people endpoints
  are create, list and reissue invite.
- A chat is a thread: an event stream starting with `ThreadStarted(ThreadId, RoomId, OrgId, Title,
  StartedBy)`, projected to `ConversationThread` (which has no `StartedBy`). Turn events still live on the
  conversation stream; per-turn streams are not built.
- **Retention §6 is entirely unbuilt:** `ThreadClosed`, `HiddenThread`, `ThreadDeletion`, `DeleteThread` and
  `DELETE /api/threads/{id}` don't exist. This plan builds them.
- What hangs off a chat: `MessageRecord`, `TurnRecord`, `TurnStepRecord`, `ThreadSummaryRecord`,
  `ChatArtifact` (bytes under `<DataDir>/artifacts/<thread>/`, `IArtifactFileStore.DeleteThreadAsync`),
  `Artifact` (spilled tool-result text, keyed by turn and call), `ToolRun` (keyed `turnId:callId`, not
  projected, no thread id, its `Reply` holds content), `WorkspaceCheckpoint` (carries `ThreadId`, `RoomId`).
  Off a room: its `SharedList`s, its `WorkspaceTaint`, standing approvals targeting its scope.
- Workspaces: a private room's agent works in the person+agent workspace (`WorkspaceKey.ForPerson`); a shared
  room has one workspace (`WorkspaceKey.ForRoom`).
- **The sandbox can't yet do what this needs.** Its routes are status, runs, files, entries, exports (one
  regular file from `outputs/`, at most 100 MiB and 45 s), fingerprint and checkpoint restore. It can't zip a
  workspace, delete a workspace volume, delete a checkpoint, stop a container on demand, or report a
  workspace's size. Those four routes are new work in this plan (§10.2).
- There is no audit-record or room-notice mechanism to reuse.

## 1. Room ownership

**Jeff (confirmed 2026-11-12):**
- The creator owns a shared room.
- The owner can't leave a shared room without handing ownership on or deleting the room.
- If the owner is removed from the room, or loses their place in the org, ownership passes to the
  longest-standing member of the room, or to an admin when no member is left.
- Admins can always transfer ownership or delete a room.

What this needs, and the calls that go with it:

- `Room.Owner` (person id) and `Room.JoinedAt` (person id → when they joined). *Claude's call:* both on the
  document, kept in step by every membership change; `JoinedAt` is what "longest-standing" reads. Ties break
  by person id so the choice is deterministic.
- **Existing rooms** get an owner at upgrade: the first admin in the room by person id, else the first admin
  of the org; `JoinedAt` for existing members is the upgrade time, in current list order (so the first-listed
  person counts as longest-standing). *Claude's call.*
- **What the owner can do** (*Claude's call*, owner or admin unless stated): rename the room; add and remove
  people and agents; transfer ownership to another person in the room; archive and restore; delete. An admin
  keeps every one of these on every room. Members can leave (§3); they can't change the room.
- **Who can create a shared room (Jeff, 2026-11-12: "yes"):** any member, not a guest, can create a shared
  room and owns it. Adding people is the owner's (or an admin's), within the org. `POST /api/rooms` moves from
  the admin policy to members; the people endpoint moves from admin-only to owner-or-admin.
- **"Loses their place in the org"** means: removed from the org, or made a guest. *Claude's call:* a guest
  can't own a room, since guests have no standing to manage others' access.
- **Private rooms have no owner.** They belong to the pair; ownership, archive and room deletion don't apply
  to them. A person tidies a private room by deleting its chats (§2).
- Every hand-over (transfer, leave, removal, demotion) is recorded in an audit record and shown to the room as
  a one-line notice ("Ruth now looks after this room"). *Claude's call.*

## 2. Deleting a chat

The retention design §6 holds, with these changes.

- **Who (Jeff, later the same day; replaces §6's "Who"):** a chat can be deleted by the person who started
  it, by the room's owner, or by an admin. "Hide for me" is for everyone in the room, those three included
  (Jeff, 2026-11-13: the creator could not hide their own chat).
- **Private chats are the person's alone (Jeff, 2026-11-12: "No. good call"):** an admin can delete chats only
  in shared rooms. A chat in a private room can be deleted only by that room's person. An admin deleting a
  shared room's chat needs no membership and reads nothing (the ManagedRoom gate, §10.1).
- **Order of operations, on today's stream shape.** Per-turn streams don't exist yet, so step 4 tombstones the
  one conversation stream with every document projected from it (`MessageRecord`, `TurnRecord`,
  `TurnStepRecord`, `ToolRun`, `ThreadSummaryRecord`, `HiddenThread`, `ConversationThread`, the chat's
  `ChatArtifact` rows and approval cards) in one unit of work, after the files on disk (step 3:
  `IArtifactFileStore.DeleteThreadAsync`, the turns' checkpoints). When per-turn streams land, §6's batched
  order applies unchanged. *Claude's call.*
- **The workspace** is a person+agent's in a private room and the room's in a shared one. Deleting a chat in
  a shared room never touches the room's workspace (**Jeff**: "a room's workspace goes with the room"). In a
  private room the "also clear the workspace" option stays, as in §6.
- **What the dialog shows** (§4 below): the files this chat shared and, if "also clear the workspace" is
  ticked, the workspace's size, with Download everything.

## 3. Leaving a room

There is no "leave" today. It is added because the ownership rule needs it and because a person who wants out
shouldn't have to ask an admin.

- Any member can leave a shared room, archived or not. Leaving removes them from `People`, cascades
  `RoomPeopleChanged` (so they lose its history at once, as removal does today), and stops nothing else.
- **Jeff:** the owner can't leave until they hand ownership on (pick a member) or delete the room. The Leave
  action for an owner opens "Hand this room to…" first.
- The last person can't leave: they delete the room or an admin takes it. *Claude's call.*

## 4. Archiving a room

**Jeff:** archived rooms go read-only and hidden, restorable at any time, and **they stay searchable**.

- **Who:** the owner or an admin archives and restores. *Claude's call.*
- **Read-only means quiet.** Nobody can post (`POST` on its threads answers 409 "This room is archived"). No
  agent takes a turn: turns already running are allowed to finish their current step and then end
  ("room-archived"); waiting turns are skipped; cards still waiting for approval are cancelled. Later
  features honour the same flag: scheduled jobs pause, channel bridges stop delivering. *Claude's call on the
  running-turn rule:* stopping at a step boundary avoids half-done tool calls.
- **Hidden means out of the sidebar, not out of reach.** Archived rooms drop out of the room list and the
  chat list, and appear under an "Archived" filter. Everyone who could read the room can still read all of
  it. Archiving changes no visibility: the visibility rule doesn't look at the flag at all.
- **Searchable (Jeff).** When search and memory exist (M1d), an archived room's content is indexed and
  searchable like any other, by people and by agents, under the same visibility rule. Archiving is not a
  privacy act; deleting is.
- **The workspace is kept as it is.** Its container is stopped; the files stay. Restore brings everything
  back as it was, including the workspace.
- **Membership still changes.** People can leave, and the owner or an admin can remove someone, while the
  room is archived. Adding people waits until it is restored. *Claude's call:* removing is a privacy matter
  and can't wait; adding is a use of the room.
- `Room.ArchivedAt` (nullable) and `Room.ArchivedBy`. Restoring clears both. Each change is audited and
  announced in the room ("Jeff archived this room").

## 5. Deleting a room

Real erasure, for the owner or an admin.

- **What goes:** every chat in the room, by §2's steps, one chat at a time; the room's workspace (container,
  files, checkpoints); the room's standing approvals; the `Room` document last, so a retry can find the
  chats it still has to delete. An archived room can be deleted directly.
- **What stays:** `ProviderCallRecord` (counts and ids only), the audit records, and anything a person saved
  to their own shelf once the shelf exists (shared-files design): a shelf item is that person's own copy.
- **Idempotent and resumable**, like §6: a `RoomDeletion` audit record (ids, counts, who, when; no names, no
  titles, no text), a `DeleteRoom` message that repeats safely, and posting or claiming in the room answers
  404 from the first commit.
- **Agents and people are untouched.** Deleting a room removes nobody from the org and deletes no agent.

## 6. Not losing what was built

**Jeff** raised the risk that deletion destroys work an agent built in a workspace. Agreed guards (Claude's
proposal, Jeff: "It does cover it"):

1. **The confirm dialog says what will be lost**, with counts: "This room's workspace has 214 files
   (38 MB), and 12 files were shared in its 9 chats." It offers **Archive instead** beside Delete.
2. **Download everything first.** A button in the dialog builds a zip: the workspace's files plus every
   shared file, in folders by chat. For a chat, the zip holds that chat's shared files, plus the workspace
   when "also clear the workspace" is ticked. The zip is built by a new sandbox route (§10.2) inside the workspace
   container, following no link, streamed to the person, and never stored.
3. **Type the room's name to confirm** when the room's workspace is not empty. A chat, or a room with an
   empty workspace, takes a plain confirm.
4. **Later:** the shelf keeps a person's saved copies through any deletion.

The dialog's backup sentence is §6's: "It is gone now, and out of backups within 14 days."

## 7. What the person sees (Claude's call; to be drawn in the plan)

- Room header menu: Rename, People, Hand this room to…, Archive / Restore, Leave, Delete (each shown only to
  someone allowed to use it).
- Chat menu: Hide for me (everyone in the room), and Delete this chat as well for the starter, owner and admin
  (Jeff, 2026-11-13: the creator could not hide their own chat).
- Sidebar: an "Archived" filter listing archived rooms; an archived room opens with a banner "Archived by Jeff
  on 12 November. Read-only." and a Restore button for the owner and admins.
- Room notices are plain lines in the conversation, not messages anyone wrote, and are not sent to agents as
  prompt text. *Claude's call:* an agent reading "Ruth now looks after this room" gains nothing.

## 8. Tests that matter

Real Postgres, web-suite style, each with a control.

- `the_creator_owns_a_new_shared_room`; `an_upgraded_room_gets_an_admin_owner`.
- `the_owner_cannot_leave_without_handing_on` (control: after handing on, they can).
- `removing_the_owner_passes_ownership_to_the_longest_standing_member` (control: with no member left, an admin
  owns it); `making_the_owner_a_guest_passes_ownership_on`.
- `only_the_owner_or_an_admin_can_change_a_room` (control: a member gets 403; the owner succeeds).
- `a_chat_can_be_deleted_by_its_starter_the_room_owner_or_an_admin_and_nobody_else`.
- `deleting_a_chat_in_a_shared_room_leaves_the_rooms_workspace`.
- `an_archived_room_accepts_no_post_and_runs_no_turn` (control: restored, it does both).
- `archiving_cancels_waiting_cards_and_lets_a_running_step_finish`.
- `archiving_changes_no_ones_visibility` (control: the same reads, archived and not, answer the same).
- `people_can_leave_an_archived_room_and_cannot_be_added_to_it`.
- `restoring_brings_back_the_workspace_files`.
- `deleting_a_room_leaves_no_event_document_or_file_of_it` (control: the room beside it is untouched).
- `a_room_delete_interrupted_half_way_finishes_when_run_again`.
- `the_room_deletion_record_holds_no_name_title_or_text`.
- `the_download_zip_follows_no_link_and_holds_the_workspace_and_shared_files`.
- `typing_the_name_is_required_only_when_the_workspace_has_files` (web).

## 9. Out of scope

Deleting a person or an agent (each its own erasure, reusing §2's steps). Search and memory themselves (M1d);
this design only says archived content is included. Per-turn streams and payload retention (retention design
§1–5). A trash bin (rejected). Nestable groups (`Group` is reserved).

## 10. Builder-check rulings (Claude's calls unless marked)

### 10.1 Owner, members and admins
- **The owner is always a member.** Creating a room adds the creator to `People`. Transfer is only to a
  person already in the room.
- **Admins manage without reading.** A second gate, `RoomAccess.ManagedRoomAsync`, lets the owner or any admin
  rename, change people and agents, transfer, archive, restore and delete, without being a member and
  without reading any history. Reading stays behind `MemberRoomAsync`, unchanged. An admin who wants to read
  adds themselves to `People`, which is visible to the room as a notice.
- **Nobody left:** when succession finds no member, `Owner` becomes the org's earliest-created admin and that
  admin is **not** added to `People`; the room is empty until someone is added. The upgrade does the same for
  a room with no admin member.
- **Download everything** is for members only (it reads content), and only what they may see (§10.3).

### 10.2 New sandbox surface (in scope)
- Four routes, behind the existing token and protocol version bump: `zip` (the whole workspace, following no
  link, at most **2 GiB and 10 minutes**), `delete workspace` (volume + container + checkpoints), `delete
  checkpoints` (by id), and `usage` (file count and bytes).
- Above the zip ceiling the dialog says so and offers the shared files alone; deleting is still allowed after
  the typed confirm.
- **Archive stops the container at once** (not at the next idle reap); restore lets it start on demand as
  today.
- **A deleted chat's checkpoints go with it**, even in a shared room: the undo cards that use them are in the
  deleted chat, so nothing can reach them. The workspace's files stay.

### 10.3 Visibility in the dialog and the zip
- The zip and the counts cover only what the requester may see under `VisibilityPolicy` (shared files by
  their own visibility; workspace files only when the requester may read the workspace, taint included).
- The dialog **always** carries one fixed line, whatever the room holds: "Files shared only with other
  people aren't counted or included." Always shown, so it says nothing about whether such files exist.

### 10.4 Org-role triggers
- No role-change or remove-person endpoint exists, and building one is the out-of-scope "delete a person".
  This plan builds succession as one function, `RoomOwnership.HandOn(room, leaving)`, called by leave and by
  the people endpoint, and pins it with tests that call it directly for the guest case. The future
  person-management feature must call it on removal and on demotion to guest. Recorded as a requirement.

### 10.5 Notices and audit
- **Room notices** are `RoomNotice` documents (`RoomId, At, Kind, Actor, Subject` as person ids, never text),
  shown in the room header's activity and as a line in the room's newest open chat view. Names are filled in
  at read time. They are not events on any thread and never reach a prompt. They are deleted with the room.
- **Audit** is one admin-listable record type, `RoomAudit` (`RoomId, Kind, Actor, Subject, At`, ids only, no
  names or titles), kept after the room is deleted, beside retention §6's `ThreadDeletion`.

### 10.6 Scope of retention §6 and the room delete
- **All of retention §6 is built here**, amended by §2: close, `DeleteThread`, Hide for me with its filter,
  `ThreadDeletion`, the hub's `ThreadDeleted`, and dead-letter expiry at 14 days. "Forget what was learned"
  waits for M1d (the option isn't shown).
- A chat's delete also removes its `Artifact`s, `ToolRun`s (by the chat's turn ids) and `WorkspaceCheckpoint`s.
- **A room's shared lists are deleted with it and included in the zip** as one Markdown file per list.
- **Standing approvals whose target is the room's scope are deleted with the room:** they can't apply to
  anything afterwards. A person's other rules are left alone, as retention §6 says.

## Open questions

None.
