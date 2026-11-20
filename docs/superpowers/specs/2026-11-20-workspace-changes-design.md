# What changed in a workspace, and a files panel

Status: proposal for Jeff, 2026-11-20. Nothing here is built.

## Problem

The undo card says "<agent> changed files at <time>". It cannot say which files, because the only thing kept about a
turn's files is two hashes: the workspace fingerprint when the turn's undo point was made, and the one when the turn
ended (`WorkspaceCheckpoint.Fingerprint`, `Changes`). The card learns one bit ("the hashes differ").

Undo is also the only place a person can see that anything happened, and on the microVM backend undo is a lot of
machinery (T10: freeze, full image copies, crash-safe restore) for a card that shows no content.

## What we want

1. Say which files a turn added, changed and deleted, on both backends, with no undo point needed.
2. A read-only files panel in the chat: browse the workspace, see what the last turns touched, open a text file.
3. Leave undo as it is on containers. On microVMs it stays unbuilt (T10 parked) until the panel has landed and Jeff
   has seen what an undo would roll back.

## What is already there (verified on origin/dev 6d5eaca)

- `Fingerprints.Script` already walks every entry as the sandbox user inside the machine:
  `find /workspace -xdev -printf '%y %s %T@ %C@ %m %P\0%l\0' | sha256sum`, with an entry cap (200,000, exit 47) and a
  10 s limit. A listing is the same walk without the hash.
- The sandbox API has folder listing and file read (`GET /v1/workspaces/{key}/files?path=`, `FileListing` capped at
  1,000 entries, `FileContent` capped at 1 MB with a binary flag), and the agent's `list_files`/`read_file` use them.
- `CheckpointStore` writes one `WorkspaceCheckpoint` per turn that tried to change a workspace, before its first change;
  `SettleAsync` measures once the turn ends; `ListCheckpoints` and `CheckpointView` already serve the card.
- `CheckpointAuthority.CanSee` already decides who may see a workspace's checkpoints (a person's workspace only that
  person; a room's only members), and `Workspaces` already sequences taint and visibility for every read of a
  workspace.

## Two findings that shape the design

1. **The "before" fingerprint exists only if an undo point was made.** It is taken by the checkpoint call
   (`NoteCallEndedAsync` keeps it only for a Ready point). A microVM with no undo has no before and so can never say
   "changed". Change tracking must therefore stop riding on the undo point.
2. **A full listing does not fit the wire.** 200,000 entries at roughly 60 bytes is 12 MB; the sandbox's output limit is
   1 MB. The listing needs a smaller cap and a fixed ignore list, and falls back to today's "ran commands" card when
   over it.

## Design

### 1. A manifest route in the sandbox

`GET /v1/workspaces/{key}/manifest`, run exactly as the fingerprint is (fixed script, sandbox user, in the workspace's
machine, nothing from the request reaches it). Entries: type, size, mtime, ctime, mode, path, link target. Fixed ignore
list pruned in `find` (`node_modules`, `.git`, `.venv`, `__pycache__`, `.cache`, `.npm`, `.nuget`): a pruned folder is one
entry marked untracked, its contents are not listed. Cap 10,000 entries and the 1 MB output limit; over either, the
answer says "too many" and no diff is made. The shared contract suite gets a row so both backends answer alike.

### 2. A baseline at the turn's first change

Where `CheckpointStore` writes the Pending record (before the first changing call reaches the sandbox), the core also
asks for the manifest and keeps it as a transient `TurnBaseline` Marten document (id = turn id, gzipped JSON, well under
1 MB). If the sandbox cannot answer, the turn is left unmeasured, as today. The baseline is deleted when the turn is
settled (same session, one transaction) and swept after seven days if a turn never settles.

### 3. The diff at settle

`SettleAsync` asks for the manifest again and calls a pure function `ManifestDiff.Between(before, after)`:

- added and deleted paths, and modified files (size, mtime, ctime or mode differ);
- a directory is reported only when added or deleted, never for its own mtime;
- a rename is a delete plus an add (no guessing);
- the result is `TurnChanges`: up to 200 entries per kind, path, size and kind, plus true totals. It is stored on the
  turn's `WorkspaceCheckpoint` (small and capped), and `Changes` becomes `Changed` when the diff is not empty.

Overlapping turns in one workspace still attribute each other's changes, exactly as the fingerprint does today. It is
called out, not fixed.

### 4. The card

`CheckpointView` gains the turn's changes (first five paths, then counts). The card reads "Claude changed 3 files:
notes.md, src/a.ts and 1 new" and a turn with no undo point still gets a card, without the Undo button. The list
endpoint already returns such records; the card component must render the no-button variant (to verify in the plan).

### 5. The files panel

Three Wolverine HTTP endpoints, one per file, pure-function handlers, all behind the existing member gate
(`MemberOfThreadAsync`):

- `GET /api/threads/{threadId}/workspaces`: the workspaces the caller may see among those the thread's turns touched,
  each as an opaque reference, a label and the agent, judged by `CheckpointAuthority.CanSee` against the org now.
- `GET /api/threads/{threadId}/workspaces/{ref}/files?path=`: one folder, from the sandbox listing, with the
  "changed in the last turn" mark merged from the stored `TurnChanges`.
- `GET /api/threads/{threadId}/workspaces/{ref}/file?path=`: a text file up to 1 MB (binary: says so, no bytes).

Reads go through `Workspaces.VisibilityAsync` exactly as `read_file` does, so what a workspace has been given and who
may see it cannot be sidestepped by the panel. The path is checked by the sandbox as it is for the agent's tools. The
reference never contains the workspace key; the endpoint re-derives it from the checkpoints the caller can see.

The UI is a right-hand panel from a "Files" button in the chat header (a full-screen sheet on a phone): a lazy tree,
changed items badged, click to open the file in the existing `FileTextPreview`. Read-only; no download or edit in v1.

## What this does not do

- No line-level diff: the manifest says which files changed, not what changed inside them.
- Nothing inside the ignored folders is tracked.
- Past 10,000 entries a turn's card falls back to "ran commands here".
- No per-file restore.

A content diff needs the old content, which exists in one place: an undo copy made before the turn. If undo is kept,
reading one file from it is a later add-on (untested for ext4 images without root). If undo is dropped, the other
source is a shadow repository kept outside `/workspace`, which is a design of its own. Decide after the panel is live.

## Retiring the fingerprint

The manifest diff makes the hash redundant. A second, small change deletes `Fingerprints.cs`, the fingerprint route,
`RunResult.Fingerprint`, `WriteFileResult.Fingerprint`, `WorkspaceCheckpoint.Fingerprint` (old records tolerate the
missing field) and their goldens, and bumps the sandbox protocol to 5. It is kept out of the first PR so that one stays
additive and the container goldens (byte-identical) only change in the cleanup.

## Tests

Pure `ManifestDiff` cases (add, modify, delete, rename, directory changes, caps, ordering); a contract row for the
route on both backends; Marten tests for baseline, settle, failure leaves the turn unmeasured, baseline deleted;
Alba tests for the three endpoints (non-member 404, another person's private workspace, tainted workspace, archived
room, bad paths); Vue component tests; one Playwright pass on the live site. Mutation proofs in full for the endpoints'
visibility and authority rows, sampled for the diff.

## Build order and cost shape

1. Manifest route, baseline, diff, card (Sonnet implements and reviews): about 0.5M tokens.
2. Panel endpoints (Sonnet implements, **Opus reviews the visibility and authority slice**): about 0.5M plus 0.3M.
3. Panel UI (Sonnet): about 0.4M.
4. Retire the fingerprint (Sonnet, small): about 0.2M.

The first microVM deploy and the flip of Jeff's installation come first and need none of this: the install runs without
undo until this lands.

## Open items for the plan

- Exact derivation of "the thread's workspaces" for the panel (a turn's workspace depends on whether it spoke to one
  person or a group, `Workspaces.For`).
- How the card and the chat behave today for a checkpoint with no undo point (UI, unverified).
- Whether the ignore list should be an admin setting or fixed text (fixed text proposed: nothing from a request
  reaches the script).
