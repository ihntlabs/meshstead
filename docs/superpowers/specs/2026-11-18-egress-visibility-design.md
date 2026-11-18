# Network activity: what left a workspace, to where, how much

Status: design and plan, revision 2. Docs only. On `origin/dev` d6d47ed. Revision 2 applies review 1
(`.superpowers/sdd/egress-visibility/review-1.md`, "sound with changes") with the coordinator's rulings: every must-fix
and should-fix, the delete list, and the three open questions decided. Section 12 lists what changed. Room network is
on `feat/rooms-network`, not yet on `dev`; nothing here depends on it (section 9).

---

## 0. The problem, and the answer in one paragraph

Once the org's network switch is on, a command in a workspace can send anything it can see to any public host on 443,
with no card. Blocking a method is pointless: data leaves by GET queries, PUT, any upload or git push, and the guard
sees only `host:port` of an HTTPS tunnel, never a method, path or body. Credentials are never in a container, and a
connection is signed only by a tool at its recorded origin, so acting as the owner is already gated. What is left is
anonymous data leaving. **The owner's ruling: detection, not prevention.** The core already records, for every
command, each host and port it reached, how many connections, the bytes each way and every refusal (the `EgressRecord`
behind the model's Network line). Today that record goes to the model and the log, then is dropped. **The answer:
keep it for 30 days, one small document per command that used the network, and show it to the people the command's
output belongs to on one page, Settings → Network activity.** No card, no mark on a chat, no threshold, no new rule:
the row carries the same label as the command's result. It is a quiet record a person can look at, so that raising
the network dial is a knowing act (the human is accountable).

## 1. Decided

**Taken by the owner (2026-11-18):**
1. Visibility, as detection. No prevention: no POST block, no TLS interception, no allowed-hosts mode now.
2. After each command: the destination hosts and the bytes sent and received, shown where the right person can read it.
3. No marking of chats, no new cards, no new friction.
4. Agents are generally well behaved: build the smallest thing. A quiet record, not a guardrail: no unusual-activity
   signal, no highlighting, no thresholds, no per-turn line in the chat.
5. **Retention is 30 days, enforced on the read.**
6. **A room's rows go to all its current members** (the result's label; a new member reads history).
7. **No admin numbers.** Admin → Network does not change.

**This design's defaults (settled in review 1):**
1. **One record, two readers.** The model keeps the Network line exactly as today (`NetworkLine.cs`); people get the
   same `EgressRecord`, stored. No new counting, no new concept.
2. **One document per command window that had at least one connection** (allowed or refused; a refusal-only window
   writes one). A command with no connection writes nothing. Insert only, so two commands of one turn never contend.
3. **The core counts.** The relay reports every chunk (`EgressRelay.cs:58-59` → `EgressWindows.Moved`, `:203`), and the
   window folds it into rows (`MovedLocked`, `:412`). The sandbox forwarder is not asked for anything.
4. **The label is the result's label.** A row's readers are the `Visibility` the command's result got
   (`Workspaces.VisibilityAsync`: the workspace's scope and the tags of what was written into it), judged against the
   org as it is now (`VisibilityPolicy.CanSee`).
5. **A name carrying a key is never stored.** The window keeps no host for it (`EgressWindows.cs:152`); the store keeps
   that null, and every rendering writes `(a name carrying a key)` on the verdict (`EgressRow.HostHidden`, `:552`).
6. **One surface: Settings → Network activity**, newest first, one list for everything the person may see.
7. **Deleting a chat or a room deletes its rows** in the same unit of work.

## 2. What is recorded

One `NetworkUse` document per command window:

| Field | What | Why |
|---|---|---|
| `Id` | new Guid | insert only |
| `OrgId`, `RoomId`, `ThreadId` | the turn's ids | find, link to the chat ("Open chat"), delete with it |
| `Agent` | the agent's id | which agent ran it |
| `ClosedAt` | when the window closed | "when"; retention; order |
| `Scope`, `Tags` | the result's `Visibility` | the label; `Scope.Kind` also says person or room workspace |
| `Allowed`, `Refused`, `Up`, `Down` | the record's totals | the block's summary; the "more" line |
| `Rows` | at most 32 (`EgressRecord.MaxRows`): `Host` (lower case, null when it carried a key), `Port`, `Refusal` and `Figure` (null when allowed), `Count`, `Up`, `Down`, `Cut` | one line per host, port and verdict |
| `More` | rows left out after 32 | "and 12 more hosts" |

**Never recorded:** a URL, path, query string, header or body (the guard cannot see them under CONNECT, and must not log
what it can), an address that carried a key, the workspace key, a chat title, any of the command's text or output.

**What a host can hold.** A host on the wire is ASCII letters, digits and `. - _ : [ ]`, at most 255 characters
(`EgressWire.IsHost`, `:239`), so a stored host cannot carry markup, bidi or format characters, and a document stays
near 10 KB at most. The page still renders it as text only (no `v-html`), and punycode stays as written, never decoded.
`Figure` is a port, an open limit or seconds, never text. A key split across several host names is not caught by
`KeyShapes.Carries` and is stored: inherent, and covered by the label.

**Bytes are tunnel bytes**, TLS included, as the relay moved them. They say how much, not what.

**Two commands at once in one workspace** share their connections: a connection counts for every window open on its key
(`Register`, `:76`), so it appears in both records, bytes counted twice, and under the other command's chat and agent.
Same workspace, same label: no leak. Blocks are not meant to be added up.

**Where it is written.** In `CommandRun.RunAsync`, after the window is disposed, on every path (the `finally`, after
`NoteCallEndedAsync`): when the record is not empty, the label is read (`VisibilityAsync`) and the row inserted
(`NetworkUseStore.AddAsync`, in `Meshstead.Tools` beside `CheckpointStore`), both with `CancellationToken.None`. So a
command the person stopped, or one that timed out, still leaves its row: that is the one most likely to be looked up.
- **The label read fails:** nothing is written. The result is not shown either (`ReadFailedText`); a default label would
  be a second rule. The log line per host remains (`EgressWindows.LogRecord`, `:336`).
- **The insert fails:** the command's result is returned as usual, and a warning is logged with the exception type only.

**Not recorded:** refusals made with no command running (no turn to attribute; the log counts them once a minute,
unchanged), and `web_fetch`, `web_search` and connection calls (host-side tool calls whose arguments are already on the
step record; this page is about the workspace's way out).

**A crash mid-command.** The window and the relays live in the core's memory. A core that stops loses that window's
record; its connections die with it, so nothing more leaves unrecorded. Accepted: no pending row is written first.

**Cost.** Nothing new in the relay path. One insert per command that used the network, at most ~10 KB.

## 3. Who sees it

A private command's destinations are close to content: they say what someone browsed. The authority design's floor
(invariant 8) says admins operate without reading content, and its section 3.1 bans any admin answer with a count per
chat, per room or per person's private room. So:

1. **A private chat's rows: that person only.** The scope is the person, so `CanSee` answers only them.
2. **A shared room whose turn had one person in its audience** runs in that person's own workspace
   (`ListStore.HomeScope`, used by `Workspaces.For`), so its row is person-scoped though its `RoomId` is the shared room.
   It stays that person's: a member who joins later does not see it, and the person keeps it after leaving the room.
3. **A shared room with two or more in the audience: the room's members now.** A member who leaves stops seeing them at
   once; a new member sees the room's earlier rows, as with its chats (authority §3.9).
4. **Tags narrow it further**, exactly as for the result (`CanSee` step 2). A later reclassification leaves the row's
   copied tag in place: narrower, never wider.
5. **Admins see nothing here as admins.** An admin who is a member sees a room's rows like its chats; to look at another
   room they join it, which the room sees. An operator with host access can read the core's log, which already carries
   one line per host; that is the host operator's, outside the app's floors (invariant 8, last sentence), and unchanged.
6. **Someone who may not see a row gets the same answer as if it did not exist** (invariant 7): rows are filtered, never
   redacted, and neither a short page nor the cap line says that anything was left out (section 4).

## 4. Where it is shown

**Settings → Network activity** (`/settings/network`), next to Approvals and Jobs. One endpoint,
`GET /api/network-activity`, signed-in person, no parameters.

**The read (`NetworkUseStore.ListAsync`), filter before cap:**
1. The query holds the scope arm and the time: `OrgId` is the caller's org, `ClosedAt` within the last 30 days, and
   `Scope` is the caller's person scope or a room scope of a room the caller is in now. Newest first.
2. Each row then passes `CanSee(caller, row label, org now)`, which adds the tags.
3. Rows are read in batches until 200 have passed or none are left. The cap line ("Showing the newest 200.") appears
   only when 200 visible rows were returned and more visible rows exist; hidden rows never shorten a page or show it.

Each command window is one block:

```
Today 14:02 · Research agent · Private · Open chat
  pypi.org:443 · 4 connections · sent 9 KB · received 3.1 MB
  (a name carrying a key) · refused: <EgressWire.Says sentence>
  and 12 more hosts · sent 48 MB · received 2 KB
  1 refused
```

- "Private" or the room's name, from the rooms list the client already holds ("A room" when it is not there). The
  answer carries ids only, no title. (As built: a block says `private` when its row's scope is the person's own, so a one-person-audience row in a shared room reads "Private".) "Open chat" links by room and thread id; the time identifies the turn.
- The "more" line shows the remainder: the totals minus the rows shown. The window keeps its first 32 hosts
  (`RowLocked`, `:432`), so a command that touches 32 harmless hosts first still cannot send the rest unseen.
- Sizes follow `NetworkLine.Size` (decimal units), mirrored in one small web helper; a refusal uses the Network line's
  sentence (`EgressWire.Says`); a cut adds its note (`EgressEnds.Note`).
- Page head: "What your agents' commands connected to, from your own workspaces and the rooms you are in. Only the
  address and how much went each way are kept, never what was sent. Kept for 30 days." Empty: "No network activity
  in the last 30 days."

**Relation to the Network line.** Same record, same host rule, same refusal sentences. The model's line is per command,
in the result; the page is the person's view of those lines over time. No second concept.

**A per-turn line in the chat: not built.** It needs a new conversation item kind and a label per line in rooms, and
most people do not need a line under every reply. The E1 footer (E1 plan Task 14) stays not built; this page replaces it.

## 5. Retention and deletion

- **30 days, on the read** (section 4, step 1), so the page's "Kept for 30 days" is true whether or not anyone writes.
- **The prune:** after an insert, at most once an hour per process (an in-memory timestamp; one core process holds the
  windows, egress Decided 17), `DeleteWhere<NetworkUse>(n => n.ClosedAt < now - 30 days)` for the whole install, in its
  own session. A failure is logged by type and swallowed: it never sits in, or fails, a command's result. No sweep job
  and no count cap.
- **Indexes:** (`Scope`, `ClosedAt`) for the list, `ClosedAt` for the prune, `ThreadId` for the erase; the list query
  gets an `IndexUsageTests` entry, as the other plain documents have. (Review 1 named (`RoomId`, `ClosedAt`); with the
  scope arm in the query the list reads by `Scope`, so that is the index that serves it.)
- **Deleting a chat:** `ThreadEraser.EraseAsync` gains `DeleteWhere<NetworkUse>(n => n.ThreadId == threadId)` beside the
  checkpoint line (`ThreadEraser.cs:37`); `SweepDeletedThreadHandler` gains the same (`:42`), for a command still running
  when the chat went.
- **Deleting a room:** its chats are erased one by one (each takes its rows); the final commit in `DeleteRoomHandler`
  gains `DeleteWhere<NetworkUse>(n => n.RoomId == roomId)` beside `:77`. A row written after that commit (the later sweep
  returns at `:73` when the room is gone) is unreadable (no member left) and goes with the 30-day prune. That holds for room-scoped rows. A person-scoped row made in a
  shared room by a one-person audience (`RoomId` = the room) stays readable to that person after the room is deleted, until each
  chat's 720 s sweep (by `ThreadId`) or the 30-day prune removes it; it is their own command, not a privacy leak, only a gap in
  "deleting a room deletes its rows" (NA-2 may drop rows whose room no longer exists). NA-2 keeps them: a person also keeps the rows of their own person-scope commands after leaving the room, though not the result itself (the message gate hides a person-scoped message in a room once its person has left); the row is no wider than the person's own workspace, which they keep.
- **Clearing a workspace** on chat delete does not touch other chats' rows: they belong to those chats.
- **A person leaving the org:** their private rows have no reader (`CanSee` step 1) and are gone within 30 days.
- The delete dialog's loss counts do not list network rows. Backups hold rows like everything else.

## 6. An "unusual" signal: not built

- **Highlight a window over N MB:** adds a threshold (a tunable, a concept, a copy line) and turns a record into a
  judgment. The page shows bytes; large numbers stand out.
- **A host seen for the first time:** needs a per-workspace host index or a query per row. Not worth it.
- **A refusal alert:** refusals are what the model saw; a person reads them on the page.

## 7. Floors, tests and mutation plan

Floors (full mutation proofs: each mutation named, run red, then restored):

- **F1 Read floor.** One table test through the endpoint (Alba). People: A and B are members of shared room S (B joined
  after R3 was made); C is in the org and not in S; an admin not in S; D was a member of S and left; E is in another org.

  | Row | Made | Label | Sees it |
  |---|---|---|---|
  | R1 | A's private chat | person A | A |
  | R2 | S, audience of two | room S | A, B |
  | R3 | S, audience of one (A) | person A, `RoomId` S | A |
  | R4 | S, workspace tagged T; T's rule lists A only | room S + tag T | A |

  C, the admin, D and E each get exactly the empty answer. Mutations, each recorded red: drop `CanSee` (B sees R4);
  label the row with the turn's room scope and no tags instead of the result's label (B sees R3 and R4); drop both
  the scope arm and `CanSee` (B sees R1 and R3, C sees R1). Dropping the scope arm alone stays green by design: the
  arm narrows the read, `CanSee` is the floor.
- **F1b Cap after filter.** 200 rows newer than one row B may see, all tagged T: B gets exactly that one row and no cap
  line. Mutation: cap in SQL before `CanSee` → red.
- **F2 A key-carrying host is never stored.** Through a real window (`EgressWindows.OpenAsync`, `Register`, `Admit`)
  with a held secret in the host: the stored document's raw JSON, read from Postgres, holds no fragment of the name; the
  answer and the page show `(a name carrying a key)`. Control: an ordinary host is stored. Mutations: keep the host on a
  carrying name at `EgressWindows.cs:152` → red; render `Host` without `HostHidden` in the web helper → web test red.
- **F3 No unlabelled row.** A label read that throws writes nothing; a row carries exactly the result's scope and tags.
  Mutation: write before the label read → red.

Plain code (one sampled mutation per area):
- **Write:** no connection writes nothing; a refusal-only window writes a row; a cancelled command that connected has
  its row (S1); a failed insert still returns the result.
- **Retention:** a 31-day-old row is not returned even when no prune ran; the prune deletes it; a 29-day-old row stays.
- **Deletion:** deleting a chat, the late sweep and deleting a room each remove their rows; another chat's rows stay.
- **Web:** a block, a refused row with its sentence, the "more" line with its remainder, the empty and cap lines.

Architecture:
- `ReadPathTests`: `NetworkUse` is read only through `NetworkUseStore` (lands with the read, in NA-2).
- `EndpointAuthorizationTests`: the route is a signed-in person's (not admin, not anonymous).
- `IndexUsageTests`: the list query uses (`Scope`, `ClosedAt`).
- `AdminAnswerTests`: no change, no admin route. `ToolsModuleTests` holds: the store takes room ids from the endpoint.

## 8. What to delete, or not build

- An unusual-activity signal of any kind: thresholds, highlighting, first-seen hosts, alerts.
- A per-turn line in the chat (the E1 footer, Task 14).
- Admin totals, an admin activity view, any change to Admin → Network.
- A room filter (`?room=`) and a room-menu item: one page, and each block names its room. Add back when asked.
- `WorkspaceKind` (it is `Scope.Kind`), `TurnId` (nothing reads it), `OpenedAt` (not in the record; one time is enough).
- A sweep job and a per-workspace count cap; a pending row before the command.
- Storing refusals with no command running, or host-side tool calls.
- An event stream for network use; per-host times; paging past 200, search, export.
- The egress design's "never built: an egress stream or page" is now half reversed (a page over an existing record,
  still no stream). Note it in that doc when this lands.

## 9. Slices, models and estimate

Three small PRs, each from `origin/dev`. On `dev` a shared room's command is refused (`SharedRoom`), so room rows hold
refusals only until `feat/rooms-network` lands; it does not touch `Workspaces.For`, so labels are the same either way.

| Task | What | Implementer | Review |
|---|---|---|---|
| **NA-1 Store and write** | `NetworkUse`, `NetworkUseStore.AddAsync` and the hourly prune, the write in `CommandRun.RunAsync` (every path, no token), the deletes in `ThreadEraser`, the sweep and `DeleteRoomHandler`, the indexes; F2, F3, the write, prune and deletion tests | Sonnet | Opus (persistence, privacy) |
| **NA-2 Read and endpoint** | `NetworkUseStore.ListAsync` (scope arm, 30 days, `CanSee`, cap after filter), `GET /api/network-activity` (ids, no titles), `ReadPathTests`, `EndpointAuthorizationTests`, `IndexUsageTests`; F1, F1b, the read-side retention test | Sonnet | Opus (privacy floor) |
| **NA-3 Page** | Settings → Network activity, the size helper, the copy in section 4, web tests | Pi | Claude reads the diff and reruns the gates |

Estimate: about 300 lines of production code and 550 of tests. NA-1 and NA-2 about half a day each with review, NA-3
a few hours. NA-2 needs NA-1; NA-3 needs NA-2's answer type only.

## 10. Later (one line each)

- **Allowed-hosts mode:** an org list read with the policy in `EgressWindows.OpenAsync` and checked in
  `EgressDecision.Decide` after `CarriesKey` and `TooFast`, before the org-switch rule; this page is where a person would
  pick entries from.
- **Soft byte ceiling per command** (the one-workspace plan's cut `DownBytesPerCommand`/`UpBytesPerCommand`): checked in
  `EgressWindow.MovedLocked`, cutting with a new `EgressEnd` that the page and the Network line show as a cut note.
- **A count cap per workspace**, only if measurement shows 30 days is too much for a busy workspace.

## 11. What was not verified

- Whether the `EgressWire.Says` sentences, written for the model, read well to a person (NA-3 checks; changes none).
- Real row volumes per workspace per day: no live switch has been on long enough to measure.

## 12. What changed in revision 2

- M1: F1 gains R3 (one-person audience in a shared room) and R4 (tagged room row), so each named mutation can fail.
- M2: the scope arm and 30 days are in the query, `CanSee` adds tags, the cap counts visible rows only; F1b.
- M3: resolved by deleting `?room=` and the room-menu item.
- S1: the label read and insert run with no token on every path; a stopped command keeps its row.
- S2: the "more" line shows the remainder bytes. S3: retention on the read; install-wide prune in its own session;
  indexes and `IndexUsageTests`. S4: host content bounds stated. S5: concurrent commands stated. S6: private rooms are
  plural (the read starts from scopes, not "the private room"); `OpenedAt` dropped. Revision 1's unverified room-label
  item is now verified (the room branch leaves `Workspaces` and `ListStore` unchanged).
- Deleted: `WorkspaceKind`, `TurnId`, `OpenedAt`. The list read moved from NA-1 to NA-2. The three open questions are
  decided (section 1, items 5-7), so the open-questions section is gone.
- One departure from review 1's wording: the list index is (`Scope`, `ClosedAt`), not (`RoomId`, `ClosedAt`), because
  M2's scope arm makes the list read by scope.
