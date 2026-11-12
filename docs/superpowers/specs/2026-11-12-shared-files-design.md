# Meshstead: a chat's files and saved artifacts (design)

Date: 2026-11-12. Owner: Jeff Johnson. Targets release 0.2, next to "Images agents make are shared through
Meshstead" (`docs/release-0.1.0.md`, "Later"). Builds on the rich agent output note
(`2026-11-12-rich-agent-output-design.md`, "rich output" below), section 2, which this design needs first.
Decisions marked *Jeff* were his in the brainstorm. Everything else is *Claude's call* and says so.

## Why

The moment this is for (*Jeff*): Sam asks an agent for a PDF flyer. Weeks later Alex, in a different chat,
needs a new set in the same style. On a single-user agent with one filesystem and one memory, that just
works. In Meshstead today it doesn't, for three reasons:

1. **Nobody can find it.** A new chat's agent doesn't know the file exists. Nothing indexes "Sam's flyer,
   made on the 21st".
2. **The PDF isn't enough.** "Same style" needs how it was made: the script, the styles, the fonts, the
   inputs. Today those are loose files in some workspace, if they were kept at all.
3. **The walls are real.** If Sam asked in her private chat, nobody else can reach any of it. That's the
   privacy model working, but there's no way for Sam to hand it over.

Two things answer it: a **files panel** for each chat, and a **shelf** for the circle.

## Names: artifacts in code, "Shelf" on screen (*Jeff*)

Under the hood all of this is **artifacts**. "Shelf" is only what the default skin calls the circle's saved
artifacts, so an install can re-skin Meshstead to sound less homey without touching the code.

- **Chat artifact:** a file part in one thread (rich output §2). The files panel lists these.
- **Saved artifact:** one that a person kept for the circle, with versions, a recipe and its own visibility.
  The "shelf" is the list of these.
- **No identifier says "shelf":** not events, documents, routes, storage paths, tool names or test
  names. Those use `SavedArtifact…`, `/api/artifacts/saved`, `artifacts/saved/`, `artifacts_search`, and
  so on.
- **The words people see come from one place in the web app:** a nouns table ("Shelf", "Put on the
  shelf", "Files") beside the theme tokens. A skin overrides it there. The agent's prompt and tool
  descriptions say "saved artifacts", and the persona file may give them a friendlier name.

The rest of this document says "the shelf" when it means the screen, and "saved artifact" when it means
the thing.

## Goals

- In any chat, see every file in it, then download it, send it, put it on the shelf, or drag it back into
  the message box to ask for a revision (*Jeff*).
- Weeks later, find past work two ways: by opening the shelf yourself, or by telling the agent "same as
  Sam's flyer" (*Jeff*: "Both").
- A saved artifact carries how it was made, so "another like this" means adapting a recipe instead of
  reverse-engineering a PDF.
- Every view and every agent search obeys the visibility rule that's already there: a record is usable
  only if everyone in the audience may see it.

## Non-goals (for this design)

- Folders and tags. Search and filters come first. Tags can come later as one more filter (*Claude's
  call*, accepted by Jeff with layout A).
- Sending outside Meshstead (email, a text, a public link). "Send" means to a person or room inside it
  (*Jeff*, accepting the guess).
- Editing files in the browser, syncing with a drive, searching inside a PDF's text.
- Saving anything to the shelf automatically.

## Anti-goals (a failure even if it works)

- The shelf or the panel shows an item, a name or a room to someone the visibility rule wouldn't allow.
- The agent puts something on the shelf, or widens who can see it, without a person's act.
- Saved artifacts reach the agent as a mount or a listing that ignores who's in the room. See §3, "Why copy,
  not mount".

## What exists, and what rich output adds first

- **Today:** `Artifact` (`src/Meshstead.Tools/Artifacts/Artifact.cs`) holds text only: a long tool result
  kept whole, read with `artifact_read`. Its visibility fields are `Scope`, `Tags`, `SharedWith` and
  `GuestVisible`, and `ArtifactStore.ReadForAsync` checks them against the turn. There are no file bytes,
  no uploads, and no `outputs/` folder.
- **Rich output §2 brings (a prerequisite, not repeated here):**
  - `share_file(path, title?)` from `outputs/`;
  - an artifact store for file bytes (`artifacts/<thread>/<id>`), with provenance and the workspace's
    visibility;
  - the checked fetch route `GET /api/threads/{thread}/artifacts/{id}`;
  - the image viewer with Download;
  - the limits.

  This design treats that as built. If its names change, follow them.

## 1. The chat's files panel

Layout A from the brainstorm (*Jeff*).

- **How you open it:** a "Files" button in the conversation header, showing a count. On a wide screen the
  panel opens beside the conversation, so both are visible. On a phone it's a sheet over the chat, and
  closing it leaves you where you were.
- **What it lists:** every file part in this thread that the viewer may see now, newest first. The server
  answers `GET /api/threads/{thread}/files` with each one's id, title, media type, size, when, provenance
  label and version, all filtered with `VisibilityPolicy.CanSee`. Uploads from people go in the same list
  with their "Uploaded by …" label once uploads exist (*Jeff*, accepting the guess).
- **Versions in a chat** (*Claude's call*): a file shared again under the same title in the same thread is
  shown as v2 above v1. This is display only, grouped by title. Saved-artifact versions (§2) are real versions.
- **Each row's menu:**
  - **Download:** the existing checked route.
  - **Send:** pick a room you're in (a person's private chat counts as a room). A new message there
    carries the file. See §4 for who may send what where.
  - **Put on the shelf:** opens the save sheet (§2).
  - **Show in chat:** scrolls to the message and highlights it.
- **Drag into the message box:** attaches the file to your next message, shown as a chip you can remove.
  On a phone, a long press offers "Attach" (*Claude's call*). When the message is sent, the turn gets the
  file as a typed input part. The server re-checks visibility against this turn's audience. Then it copies
  the bytes into the workspace at `inputs/<title>` and tells the model the path. The agent never gets a URL.
- **Live updates:** a file shared during a turn appears in an open panel through the hub's per-connection
  events. Nothing is pushed to anyone who can't see it.

## 2. The shelf

Layout A from the brainstorm: one list, search and quick filters (*Jeff*).

### What a saved artifact is

A saved artifact belongs to the circle, not to any room. It lives until someone removes it, and deleting the
chat it came from doesn't remove it (*Claude's call*, because the bytes are copied, see below).

| Part | Contents |
|---|---|
| Title and note | What it is, in a person's words. The agent drafts both, and the saver can edit them. |
| Versions | Each holds the file, the recipe, who added it, when, and the artifact and thread it came from. |
| Recipe | Files from the workspace chosen when saving: the script, styles, fonts, inputs. It may be empty. |
| Visibility | Who can see it. See below. |
| Came from | The thread and room of version 1. It's shown only to viewers who are in that room now. |

**It's event-sourced** (*Claude's call*, matching the rest of the core), one stream per item. The events
are `ArtifactSaved`, `SavedArtifactVersionAdded`, `SavedArtifactEdited` (title or note), `SavedArtifactVisibilityChanged`
and `SavedArtifactRemoved`. An inline `SavedArtifactRecord` projection serves the list and search.

**The bytes are copied** into `artifacts/saved/<id>/<version>/`, next to the chat artifacts and
covered by the same nightly backup. So a chat deleted under the retention design never breaks an item.
Limits are settings (*Claude's call*): 25 MB a version, including its recipe; 200 recipe files; 2 GB for
the shelf. Over a limit, the save fails and says which limit.

### Who sees an item

Visibility uses the existing model, with no new rule:
- **"Everyone in the circle":** scope `circle:<id>`.
- **"Only these people":** scope `person:<saver>` with `SharedWith`.
- **Guests** see an item only if it's marked guest-visible, and that's off by default.
- **Tags** on the source (`employer`, `health` and so on) carry over and can't be dropped when saving.
  Circle tag policy still applies.

**Widening is a person's act** (the main design: "Promoting an item to a wider scope is an explicit act,
or one the agent offers"). The save sheet starts at the source file's own visibility, and the saver may
widen it:
- **A file from `person:X`** (a private chat or private workspace): only X may save it wider than X.
- **A file from `room:Y`:** any current member of Y may save it to people who are all members of Y. Saving
  it wider than Y (to the circle, or to someone outside Y) is allowed for a member of Y. The sheet says
  plainly "People outside this room will see it." (*Jeff*: any member, not admins only.)
- **A file whose turn read something private** carries that narrower visibility already (the M1c-1 rule).
  Only the person it's private to can widen it.

`SavedArtifactVisibilityChanged` follows the same rules. Narrowing is always allowed for the saver and admins.

### Versions and removal (*Jeff*, accepting the guess)

- **Add a version:** anyone who can see the item. "Save as a new version of…" is a choice on the save
  sheet. The new version can't widen the item. If its source is narrower than the item, the save is
  refused with that reason (*Claude's call*).
- **Remove:** the saver or an admin. `SavedArtifactRemoved` deletes the bytes and tombstones the record, so it
  disappears from lists and from search (*Claude's call*, matching the retention design's tombstones).
  Removing a single version is not in this design.

### How things get onto the shelf

Only a person puts things on the shelf (*Jeff*, the anti-goal above):
- **The agent offers.** A new tool, `artifact_offer_save(file, title, note, recipe[])`, posts an offer card under
  the turn. It names the file and the recipe files and drafts a title and note. It changes nothing.
  - The card shows the file, the recipe list (each can be unticked), and the title and note (editable).
  - "Who can see it" starts at the source's visibility and can be widened per the rules above.
  - Buttons: **Put on the shelf** / **Not now**.
  - A person who isn't allowed to save it sees the card read-only (*Claude's call*, like approval cards).
- **A person does it directly** from the files panel's "Put on the shelf". This opens the same sheet with
  no recipe. A person can't browse the workspace to add one (*Claude's call*; the agent's offer is the
  recipe path).
- **Recipe files** are read at save time from the workspace the file came from, using the sandbox's export
  operation (rich output §2: no symlinks, regular files only), but any path under the workspace is
  allowed, not only `outputs/`. The save sheet lists each path and size before anything is copied.

### The shelf page

- **Where:** a "Shelf" entry in the sidebar, for everyone with a login.
- **List:** newest first. Each row shows a type icon, title, saver, date, version count and a visibility
  chip ("Everyone", or the names).
- **Search box:** searches title, note, saver and file names, using Marten full-text on the projection
  (*Claude's call*).
- **Quick filters:** All, Documents, Images, Saved by me.
- **Detail panel**, beside the list on wide screens and a page on a phone:
  - a preview, using the same rules as rich output: images inline, text previewed, everything else as a
    row;
  - the version list;
  - the recipe's file list;
  - who can see it;
  - "Came from" (when allowed);
  - the buttons: **Make another like this**, **Download**, **Send**, and the saver's or admin's **Edit**,
    **Who can see it** and **Remove**.
- **Make another like this:** pick a room (your private chat first), then a new conversation opens with
  the item attached. The composer is prefilled with "Make another like this: " and a cursor (*Claude's
  call*). When it's sent, the turn copies the item in, as in §3.

## 3. The agent's side

Two tools join the default set:

- **`artifacts_search(query, kind?)`:** returns up to 10 items as id, title, note, saver, date, versions,
  recipe file names. It only returns items that **everyone in the turn's audience** may see, through the
  conversation reader's audience check. In a group room with a guest, the guest-hidden items don't exist
  for the agent. This is read-only and needs no approval.
- **`artifact_open(id, version?)`:** copies the version's file and recipe into the workspace at
  `saved/<slug>/`, and answers with the paths. It re-checks visibility for this turn. It's a workspace
  change, so the existing workspace guard applies (guests can't), and undo removes it.

Anything attached to a message (from the panel or from "Make another like this") arrives the same way, as
an input part copied into the workspace.

**Why copy, not mount** (*Claude's call*; this reverses the "read-only mount" floated in chat): a mount
would show the agent every item at once, whoever is in the room. A copy happens per item, per turn, after
the audience check, so the existing rule covers it with no new enforcement point. It also makes undo and
reset behave as they already do.

## 4. Send

**Send** puts a chat artifact or saved artifact into another room you're in, as a message from you carrying the file
part.
- It's allowed when everyone in the target room may see the item.
- If they may not, a person who may widen it (per §2) is asked once, naming who will newly see it. Anyone
  else is told why it can't be sent.
- Each send creates a new artifact in the target thread, as rich output requires ("an artifact belongs to
  one thread").

## 5. Tests that matter

These are the tests that can fail on the bug they're named for:

- **The panel's list:** a file part whose visibility excludes the viewer isn't in the list or the count.
  Mutation: drop the `CanSee` filter, and the test goes red.
- **`artifacts_search` with a guest present:** an item not marked guest-visible isn't returned. Mutation:
  check the speaker instead of the audience, and it goes red.
- **"Came from":** when the viewer isn't in the source room, there is no room or thread name anywhere in
  the response (the admin-page lesson from M1c-1).
- **Widening:** saving a `person:X` file to the circle fails for anyone but X, with the existing
  visibility error; it succeeds for X.
- **A turn that read something private:** a file it made can't be saved wider than the person it's
  private to, by anyone else.
- **Removal:** the bytes are gone from disk, the item is gone from the list and from search, and
  `artifact_open` on its id answers "not found", not "forbidden".
- **Deleting the source chat** (retention design): the saved artifact still downloads.
- **Drag a file into a group chat:** if the dragged file's visibility is narrower than the room's
  audience, the message is refused before the turn starts.
- **Recipe export:** a symlink in a recipe path is refused, using the sandbox's no-follow test.
- **E2E:** share a file, put it on the shelf with a recipe, search for it from another room, use "Make
  another like this", and see the agent's `artifact_open` copy land in `saved/<slug>/`.

## 6. Order of work

1. Rich output §2 (`share_file`, the artifact store, the checked fetch). This is a prerequisite.
2. The files panel and drag-to-attach, with input parts copied into `inputs/`.
3. The shelf model, storage, events and projection, plus the save sheet from the panel.
4. `artifact_offer_save`, `artifacts_search` and `artifact_open`.
5. The shelf page, Make another like this, and Send.

## 7. Settled after the builder check (*Claude's call* unless marked)

1. **Visibility of a save is the narrower of two:** the shared file's own visibility, and the visibility of
   the workspace now (it accumulates, `Workspaces.cs`). Tags are the union. A later turn may have read
   something private into the workspace after the file was shared, so the recipe is judged as it is now.
   - The save sheet starts at that combined visibility, and the widening rules (§2) apply to it.
   - If a recipe file is the only thing narrowing it, the sheet says so and offers to leave the recipe out.
   - The same rule covers `SavedArtifactVersionAdded`.
2. **Scope of this plan:** rich output §2 is a separate plan that lands first. This design's plan starts at
   step 2 of §6 and uses §2's names as built.
3. **This plan builds the attach input part, not uploads.**
   - A message may carry `AttachedArtifacts` (artifact ids). The server checks each against the turn's
     audience before the turn starts.
   - The turn copies them into `inputs/`.
   - Channel adapters ignore the field for now.
   - Uploads are later work. They'll appear in the panel when they exist.
4. **"Only these people" is a frozen list.** "Everyone in room Y" means the members of Y at save time,
   written into `SharedWith`. People who join Y later don't gain access. The save sheet lists the names.
   - **When a saver leaves the circle or becomes a guest,** their items stay. Admins see each one on an
     admin list, using the M1c-1 pattern: a random handle, and "Hidden" when the admin can't see it. Admins
     can remove it without seeing it. Nobody can widen it.
5. **Widening a room's file** (*Jeff*): any current member of the room may, with the warning. See §2.
6. **Remove stops the shelf serving it,** and that's all. Copies already sent to other chats or copied
   into workspaces are separate artifacts and stay. The confirm dialog says: "Copies already sent to chats
   stay there."
7. **Guests** may see the panel and download what they can see. Attach, "Make another like this" and
   `artifact_open` need the workspace, so guests don't get them, and the buttons are hidden. Guests can't
   save or send.
8. **Offer cards in a group:** whoever clicks Save becomes the saver, and the saver is checked against the
   widening rules. The first save closes the card for everyone, idempotently on the offer id. A second
   click is told "Already saved by …", or "Already saved" if the clicker can't see the saver.

## Left to the builder

- Component structure and names in the web app, following the existing chat and admin pages.
- Exact copy on cards and sheets, in the house voice: short, warm, saying what will happen.
- The slug rule for `saved/<slug>/` and `inputs/` (it must be collision-safe and path-safe).
- Whether the shelf projection's search uses Marten's full-text index or `ILIKE` at first, given small
  numbers.
