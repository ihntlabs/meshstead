# Network activity: what left a workspace, to where, how much

Status: design and plan, revision 1. Docs only. Written on `origin/dev` d6d47ed. Room network is on
`feat/rooms-network` (not yet on `dev`); this design does not depend on it (section 9).

---

## 0. The problem, and the answer in one paragraph

Once the org's network switch is on, a command in a workspace can send anything it can see to any public host on 443,
with no card. Blocking a method is pointless: data leaves by GET queries, PUT, any upload or git push, and the guard
sees only `host:port` of an HTTPS tunnel, never a method, path or body. Credentials are never in a container, and a
connection is signed only by a tool at its recorded origin, so acting as the owner is already gated. What is left is
anonymous data leaving. **The owner's ruling: detection, not prevention.** The core already records, for every
command, each host and port it reached, how many connections, the bytes each way and every refusal (the `EgressRecord`
behind the model's Network line). Today that record goes to the model and the log, then is dropped. **The answer:
keep it, for 30 days, in one small document per command that used the network, and show it to the people the command's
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

**This design's defaults:**
1. **One record, two readers.** The model keeps the Network line exactly as today (`NetworkLine.cs`); people get the
   same `EgressRecord`, stored. No new counting, no new concept.
2. **One document per command window that had at least one connection** (allowed or refused). A command with no
   connection writes nothing. Insert only: no update, so two commands of one turn never contend.
3. **The core counts.** The relay already reports every chunk (`EgressRelay.cs:58-59` → `EgressWindows.Moved`,
   `:203`), and the window folds it into rows (`MovedLocked`, `:412`). The sandbox forwarder is not asked for anything.
4. **The label is the result's label.** The row's readers are the `Visibility` the command's result got
   (`Workspaces.VisibilityAsync`: the workspace's scope and the tags of what was written into it), judged against the
   org as it is now (`VisibilityPolicy.CanSee`). A private chat's rows: that person. A room's rows: the room's members,
   as the room's content. No admin, as admin.
5. **A name carrying a key is never stored.** The window already keeps no host for it (`EgressWindows.cs:152`); the
   store keeps that null, and every rendering writes `(a name carrying a key)` on the verdict (`EgressRow.HostHidden`,
   `:552`), as the log and the Network line do.
6. **One surface: Settings → Network activity**, newest first, with a link to it from a shared room's menu.
7. **30 days, then gone.** Deleting a chat or a room deletes its rows with it, in the same unit of work.
8. **Admin → Network does not change.** It stays the list of internal destinations. No admin totals.

## 2. What is recorded

One `NetworkUse` document per command window, written by the command's own run (`CommandRun.RunAsync`, after the
window closed at `:203` and the result's visibility was read):

| Field | What | Why |
|---|---|---|
| `Id` | new Guid | insert only |
| `OrgId`, `RoomId`, `ThreadId`, `TurnId` | the turn's ids | find, link to the chat, delete with it |
| `Agent` | the agent's id | "which agent ran it" |
| `WorkspaceKind` | `Person` or `Room` (from the `p-`/`r-` prefix); not the key | a one-person room may run in a person's workspace |
| `OpenedAt`, `ClosedAt` | the window's first and last moment | "when" |
| `Scope`, `Tags` | the result's `Visibility` | the label (decision 4) |
| `Allowed`, `Refused`, `Up`, `Down` | the record's totals | the row's summary line |
| `Rows` | at most 32 (`EgressRecord.MaxRows`): `Host` (lower case, null when it carried a key), `Port`, `Refusal` and its figure (null when allowed), `Count`, `Up`, `Down`, `Cut` | one line per host, port and verdict |
| `More` | rows left out after 32 | "and 3 more" |

**Never recorded:** a URL, path, query string, header or body (the guard cannot see them under CONNECT, and must not log
what it can), an address that carried a key, the workspace key, a chat title, any of the command's text or output.

**Bytes are tunnel bytes**, TLS included, upstream and downstream, as the relay moved them. They say how much, not what.

**Where it is written.** In `CommandRun.RunAsync`, once `VisibilityAsync` has answered, through one store
(`NetworkUseStore.AddAsync`, in `Meshstead.Tools` beside `CheckpointStore`). If the visibility read throws, nothing is
written (no label, no row). If the write fails, the command's result is returned as usual and a warning is logged with
the exception type only: the record is a convenience, the command already ran, and the log line per host still exists
(`EgressWindows.LogRecord`, `:336`).

**Not recorded:** refusals made with no command running (no turn to attribute; they are counted in the log once a
minute, unchanged), and `web_fetch`, `web_search` and connection calls (host-side tool calls whose arguments are already
on the step record; this page is about the workspace's way out).

**A crash mid-command.** The window lives in the core's memory, as do the relays. A core that stops loses that window's
record; its connections die with it, so nothing more leaves unrecorded after the stop. The log line for that window is
lost too (it is written at close). Accepted: no pending row is written before the command.

**Cost.** Nothing new in the relay path. One insert per command that used the network, a few kilobytes at most
(32 rows). The window's record is already built for the Network line.

## 3. Who sees it

The crux is that a private command's destinations are close to content: they say what someone browsed. The authority
design's floor (invariant 8) says admins operate without reading content, and section 3.1 bans any admin answer with a
count per chat, per room or per person's private room. So:

1. **A private chat's rows: that person only.** The scope is the person (`Scope.Person`), so `CanSee` answers only them.
2. **A room's rows: the room's members now.** A member who leaves stops seeing them at once; a new member sees the
   room's history, as with the room's chats. The person who asked is not singled out: the turn ran for the room.
3. **Tags narrow it further**, exactly as for the result (`CanSee` step 2).
4. **Admins see nothing here as admins.** An admin in a room sees that room's rows as a member, like its chats. To look
   at a room they are not in, an admin joins it, which the room sees (authority §3.9). An operator with host access can
   read the core's log, which already carries one line per host; that is the host operator's, outside the app's floors
   (authority §3.1, invariant 8, last sentence), and unchanged.
5. **Someone who may not see a row gets the same answer as when there is none** (invariant 7): rows are filtered, never
   redacted, and the list does not say how many were left out.
6. **No admin totals.** Org bytes per day or a refusal count would be allowed by the floor, but nothing needs them: an
   admin's lever is the org switch, and turning it off needs no number. Not built (section 8).

## 4. Where it is shown

**Settings → Network activity** (`/settings/network`), next to Approvals and Jobs. One endpoint,
`GET /api/network-activity?room={id?}`, signed-in person, newest first, at most 200 windows.

The endpoint takes the caller's private room and the rooms they are a member of now (optionally just `room`), asks the
store for those rooms' rows newest first, and the store keeps each row only when `CanSee(caller, row label, org now)`.
The room filter narrows the query; `CanSee` is the floor.

Each command window is one block:

```
Today 14:02 · Research agent · Private · Open chat
  pypi.org:443 · 4 connections · sent 9 KB · received 3.1 MB
  files.pythonhosted.org:443 · sent 2 KB · received 41 MB
  (a name carrying a key) · refused: <EgressWire.Says sentence>
  1 refused
```

- "Private" or the room's name (from the rooms list the client already holds; the answer carries only ids).
- "Open chat" links to the chat by room and thread id; the time identifies the turn. No chat title in the answer.
- Sizes use `NetworkLine.Size`'s rule (decimal units), mirrored in one small web helper; a refusal uses the same
  sentence as the Network line (`EgressWire.Says`); a cut adds its note (`EgressEnds.Note`).
- The page's head: "What your agents' commands connected to, from your own workspace and the rooms you are in. Only
  the address and how much went each way are kept, never what was sent. Kept for 30 days." Empty: "No network activity
  in the last 30 days." At the cap: "Showing the newest 200."
- **A shared room's menu** gets one item, "Network activity", linking to `/settings/network?room={id}`. A private chat
  has no room menu; its person goes to Settings.

**Relation to the Network line.** Same record, same host rule, same refusal sentences. The model's line is per
command, in the result; the page is the person's view of those lines over time. No second concept.

**A per-turn line in the chat: deleted.** It is not free: a new conversation item kind, a label per line in rooms, and
a line under replies that most people do not need. The E1 footer (E1 plan Task 14) stays not built; this page replaces
it.

## 5. Retention and deletion

- **30 days.** `NetworkUseStore.AddAsync` also deletes every row older than 30 days, org-wide, at most once an hour per
  process (an in-memory timestamp; `ClosedAt` is indexed). No sweep job, no count cap: a document holds at most 32
  rows, and only a command that used the network writes one, so a workspace grows by its networked commands and no
  faster. A workspace that stops running commands
  keeps at most its last 30 days, then loses them at the next prune anyone triggers.
- **Deleting a chat:** `ThreadEraser.EraseAsync` gains `DeleteWhere<NetworkUse>(n => n.ThreadId == threadId)` beside
  the checkpoint line (`ThreadEraser.cs:37`); `SweepDeletedThreadHandler` gains the same (`:42`), for a command that was
  still running when the chat went.
- **Deleting a room:** its chats are erased one by one (each takes its rows); the final commit in `DeleteRoomHandler`
  gains `DeleteWhere<NetworkUse>(n => n.RoomId == roomId)` beside `:77`, for stragglers.
- **Clearing a workspace** on chat delete does not touch other chats' rows: they belong to those chats.
- **A person leaving the org:** their private rows have no reader left (`CanSee` step 1) and are gone within 30 days,
  as with their other private things (authority §3.9).
- The delete dialog's loss counts do not list network rows (they are history of the chat, not something to weigh).
- Backups hold rows like everything else, for as long as backups are kept.

## 6. An "unusual" signal: not built

Considered and deleted, per the owner's steer:
- **Highlight a window over N MB:** small in code, but it adds a threshold (a tunable, a concept, a copy line) and turns
  a record into a judgment. The page already shows bytes; large numbers stand out on their own.
- **A host seen for the first time:** needs a per-workspace host index or a query per row, and a rule for what "first"
  means across 30 days. Not worth it.
- **A refusal alert:** refusals are already what the model saw; a person reads them on the page.

## 7. Floors, tests and mutation plan

Floors (full mutation proofs: each mutation named, each run red, then restored):

- **F1 Read floor.** One table test through the endpoint (Alba): rows of a private room and of a shared room; viewers:
  the owner or a member (sees them), another person in the org, an admin not in the room, a member who left, a person
  in another org (each gets exactly the empty answer). Mutations: drop `CanSee` → red; query by org only → red; label the
  row with the room's scope instead of the result's (a tagged workspace) → red.
- **F2 A key-carrying host is never stored.** A window whose connection carries a held secret in its name: the stored
  document's raw JSON (read back through Postgres, not the store) holds no fragment of the name; the page and the
  answer show `(a name carrying a key)`. Control: an ordinary host is stored. Mutations: store `Ask.Host` → red; render
  `Host` without `HostHidden` in the web helper → the web test red.
- **F3 No unlabelled row.** A visibility read that throws writes nothing; a row carries exactly the result's scope and
  tags. Mutation: write before the visibility read → red.

Plain code (sampled mutations, one per area):
- **Retention:** a 31-day-old row is gone after the next write past the throttle; a 29-day-old row stays.
- **Deletion:** deleting a chat, the late sweep and deleting a room each remove their rows; control: another chat's rows
  stay.
- **Write:** a command with no connection writes nothing; a failed write still returns the command's result.
- **Web:** the page renders a block, a refused row with its sentence, "1 refused", the empty and cap lines; the room
  menu links with `?room=`.

Architecture:
- `ReadPathTests`: `NetworkUse` is read only through `NetworkUseStore`, which applies `CanSee`.
- `EndpointAuthorizationTests`: the new route is classified as a signed-in person's (not admin, not anonymous).
- `AdminAnswerTests`: no change; no admin route is added. `ToolsModuleTests` keeps holding: the store takes room ids
  from the endpoint and never reads rooms or turns.

Sprawl: F1 is one table of 5 viewers by 2 places; the rest are one test each.

## 8. What to delete, or not build

- An unusual-activity signal of any kind: thresholds, highlighting, first-seen hosts, alerts (section 6).
- A per-turn line in the chat (the E1 footer, Task 14): replaced by the page.
- Admin totals, an admin network-activity view, and any change to Admin → Network.
- A sweep job and a per-workspace count cap: the hourly prune on write and the existing caps suffice.
- Storing refusals with no command running, or host-side tool calls (`web_fetch`, connections).
- A pending row before the command (crash recovery for a record that dies with its connections).
- An event stream for network use; per-host first and last times (the window's times suffice).
- Paging past 200, search, filters other than the room, export.
- From the egress design's "what can we delete": "never built: an egress stream or page" is now half reversed (a page,
  still no stream). Say so in that doc's margin when this lands.

## 9. Slices, models and estimate

Three small PRs, each from `origin/dev`. Room rows show only `SharedRoom` refusals until `feat/rooms-network` lands; no
task waits for it.

| Task | What | Implementer | Review |
|---|---|---|---|
| **NA-1 Store and write** | `NetworkUse`, `NetworkUseStore` (add, list with `CanSee`, hourly prune), the write in `CommandRun.RunAsync`, deletes in `ThreadEraser`, the sweep and `DeleteRoomHandler`, `ReadPathTests` entry; F2, F3, retention, deletion, write tests | Sonnet | Opus (persistence, privacy floor) |
| **NA-2 Endpoint** | `GET /api/network-activity` (caller's rooms, optional `room`), the answer type (ids, no titles), `EndpointAuthorizationTests`; F1 | Sonnet | Opus (privacy floor) |
| **NA-3 Page** | Settings → Network activity, the size helper, the room-menu item, copy from section 4, web tests | Pi | Claude reads the diff and reruns the gates |

Estimate: about 350 lines of production code and 500 of tests across the three; NA-1 and NA-2 half a day each with
review, NA-3 a few hours. NA-2 needs NA-1; NA-3 needs NA-2's answer type only.

## 10. Later (one line each)

- **Allowed-hosts mode:** an org list read with the policy in `EgressWindows.OpenAsync` and checked in
  `EgressDecision.Decide` after `CarriesKey` and `TooFast`, before the org-switch rule; this page's hosts are where a
  person would pick entries from.
- **Soft byte ceiling per command restored** (the one-workspace plan's cut `DownBytesPerCommand`/`UpBytesPerCommand`):
  checked in `EgressWindow.MovedLocked`, cutting the window's connections with a new `EgressEnd` that the page and the
  Network line already show as a cut note.
- **A count cap per workspace**, only if measurement shows 30 days is too much for a busy workspace.

## 11. Open questions for the owner

1. **Retention: 30 days?** Default: 30. Shorter (7) costs less and forgets sooner; longer helps a late look back.
2. **Room rows to all members, or only to the person who asked?** Default: all members, as the room's content (the turn
   ran for the room, and its output already reaches them).
3. **Any admin number at all** (for example, bytes per org per day on Admin → Network)? Default: none.

## 12. What was not verified

- That `feat/rooms-network` labels a room command's result with the room's scope (it should, by `Workspaces.For`); read
  on `dev` only.
- The exact copy of `EgressWire.Says` sentences on the page (they were written for the model; NA-3 checks they read
  well to a person and changes none of them).
- Real row volumes per workspace per day: no live switch has been on long enough to measure.
