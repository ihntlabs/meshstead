# Meshstead: event retention, stream shape and chat deletion (design note)

> **Renamed 2026-11-12:** circle → org; group rooms → shared rooms; "group" is reserved for a planned nestable
> subdivision with flat membership. The text below keeps the old words.

Date: 2026-11-12. Owner: Jeff Johnson. Reads with the roadmap
(`2026-11-10-hermes-parity-roadmap-design.md`) and the release list (`docs/release-0.1.0.md`):
partitioning is on the 0.1.0 exit checklist; per-turn streams and "delete this chat" are 0.2.
Decisions marked **Jeff** were made on 2026-11-11; the rest are *Fable's call*.

## Why

Every turn event is appended to its conversation's stream, so a private chat is one stream that
grows forever. Measured on 2026-11-11: 10 MB of database after 2 days, 268 events in 5 streams,
about 5 KB a turn. Fine at home. Not fine hosted, or after years, or once mail arrives (M3).

Nearly all of that weight is two events: `TurnStepDecided` (tool arguments) and `ToolCallCompleted`
(tool output, up to 1,000,000 bytes each of stdout and stderr). Each is stored twice: once as an
event, once in the `TurnStepRecord` document. A third copy of a writing call's answer sits in
`ToolRun.Reply`.

## What was checked

Against the code and the Marten 9.59.0 package on 2026-11-11:
- All six projections are inline. There is no async daemon.
- Nothing reads raw events. History, the prompt and "Show N steps" read documents through
  `IConversationReader`.
- Every writer of a thread takes its exclusive lock: `TurnWriter` and `PostMessage` both call
  `FetchForExclusiveWriting<ConversationThread>`.
- **Turn ids are not random.** `TurnIds.ForTrigger` derives them from the trigger message and the
  agent. This matters in §3.
- `TombstoneStream`, `UseArchivedStreamPartitioning`, `EnableStrictStreamIdentityEnforcement`,
  `QueryStreamStates`, `IncludeArchivedEvents` and event data masking
  (`AddMaskingRuleForProtectedInformation`, `Advanced.ApplyEventDataMasking`) all exist in 9.59.
- Marten refuses an append to an archived stream and has no un-archive.

Not checked, and so the plan's first task: that masking reaches events in the archived partition,
and what `ApplyAllDatabaseChangesOnStartup` does when it meets an unpartitioned store.

## 1. The new stream shape

**Jeff:** lasting facts stay on the conversation stream. Turn internals move to a stream per turn.

### Which events go where

| Stream | Id | Events |
|---|---|---|
| Conversation (`ConversationThread`) | `ThreadId`, as today | `ThreadStarted`, `MessagePosted`, `AgentEngaged`, `AgentDisengaged`, `ThreadCompacted`, `ApprovalRequested`, `ApprovalDecided`, and the turn's boundaries: `TurnQueued`, `TurnWaiting`, `TurnSkipped`, `TurnStarted`, `TurnParked`, `TurnResumed`, `TurnCompleted`, `TurnFailed`, `TurnPassed` |
| Turn (`Turn`, a new marker type) | `TurnId` | `TurnOpened` (new), `TurnStepDecided`, `TurnStepRetried`, `ToolCallCompleted` |

*Fable's call*, with reasons:
- **The boundary events stay on the conversation.** They are the claim: `ActiveTurn` and `Waiting`
  are built from them, and the snapshot only sees its own stream. They are small, and "who answered
  what, and how it ended" is a lasting fact.
- **`ThreadCompacted` stays.** Prompts depend on the summary, and `UpToVersion` is a position in
  the conversation stream.
- **Step events move.** They carry the weight and the lease: a turn's lease is read from its step
  events' times.
- **`TurnOpened(TurnId, ThreadId, Agent, TriggerMessageId, At)`** starts the turn stream, in the
  same write as `TurnStarted`. Streams need a declared type (`UseMandatoryStreamTypeDeclaration`),
  and the stream should say which chat it belongs to. A skipped turn never claims, so it has no
  stream.

The conversation stream still grows forever, but by a few small events per turn plus the messages
themselves, which are kept forever anyway.

### How the conversation refers to turn streams

`TurnStarted.TurnId` is the turn stream's id. No pointer event is added. `TurnRecord` gets an index
on `ThreadId`; that is the list of a chat's turns, and deletion uses it.

### Projections

Each keys on a turn or message id, not on the stream, so each reads both kinds of stream with small
changes.

- **`TurnRecord`** (multi-stream, keyed on `ITurnEvent.TurnId`): unchanged in shape. It stops
  taking `ThreadId` from `e.StreamId`. New fields: `EndedAt`, `PayloadsRemovedAt`,
  `LastInputTokens`.
- **`TurnStepRecord`** (keyed on turn and step): fed by step events on the turn stream and by
  approvals on the conversation stream. `ThreadId` comes from the event. `Version` is retired: it
  was a conversation position and is now meaningless. A step is placed by the message it answers,
  which is already the rule in `PromptHistory.Weave` and `Compaction`. Ties between two turns
  answering one message break on a new `Sequence` (the store-wide event sequence), then `TurnId`.
- **`ProviderCallRecord`**: `ThreadId` from the event, not `e.StreamId`.
- **`ConversationThread`** snapshot: stops applying `TurnStepDecided`. `LastInputTokens` moves to
  `TurnRecord`; the size check in `DecideNextHandler` reads the current turn's record, or the
  agent's latest earlier turn in the chat when that turn is newer than the last summary. The
  snapshot gains `StartedBy` (§6).
- **`MessageRecord`, `ThreadSummaryRecord`**: unchanged.

To carry the thread id, `TurnStepDecided` gains a trailing `Guid? ThreadId = null`. Readers use
`d.ThreadId ?? e.StreamId`. An event written before the field existed sits on its conversation
stream, where the stream id is the thread id. That one line is the whole both-shapes reader.

All three turn projections set `IncludeArchivedEvents = true`, so a rebuild still sees finished
turns (§4).

### Concurrency and ordering

**The thread lock stays the only lock.** `TurnWriter` keeps taking
`FetchForExclusiveWriting<ConversationThread>(threadId)` and appends step events to the turn stream
with a plain `Append` in the same session. One transaction still carries the events, the inline
projections and the outbox.

- Order inside a turn stream is the order of thread-lock holders. No second lock, no lock ordering,
  no new deadlock.
- `TurnRecord` is written from two streams. Because every such write holds the thread lock, two
  writers can never update one record at once.
- A step write no longer bumps the conversation stream's version. `MessageRecord.Version` stays the
  authoritative order of messages and gets denser.
- Wolverine's partitioning by `ThreadId` is unchanged.

A lock per turn, so tool results stop contending with people posting, is possible later. It is not
needed on one node and it is where the risk is.

## 2. Migration from today's shape

**Leave old events where they are. Readers handle both shapes. Rebuild nothing.** *Fable's call.*

- Marten cannot move events between streams. Rewriting history to save a few megabytes is the
  wrong trade.
- The readers key on turn id, so an old turn whose steps sit on the conversation stream projects
  exactly as before. A chat may be mixed: old turns in the old shape, new turns in the new.
- A turn running during the upgrade finishes in the old shape. The rule is one line in
  `TurnWriter`: a turn with a `TurnOpened` writes steps to its own stream; a turn without one
  writes to the conversation.
- Old `TurnStepRecord` documents have no `Sequence`. They sort by the message they answer, then by
  their old `Version`.
- Old steps are never archived. They are bounded by what existed at the upgrade. Their heavy
  payloads are still removed after 90 days (§5), and deleting the chat removes them (§6).

**Downtime: the ordinary restart of an upgrade.** No script, no rebuild.

## 3. Partitioning

**Jeff:** on early, while the tables are near-empty. It ships in 0.1.0:

```csharp
opts.Events.UseArchivedStreamPartitioning = true;
```

- **Fresh installs need no migration.** 0.1.0 is the first public release, so every public store
  is created partitioned.
- **Until 0.2 nothing is archived**, so the cold partition is empty and the flag costs nothing.
  Archiving without partitioning would change what queries see, not what the database holds.

**Strict identity enforcement stays off.** *Fable's call*, and it corrects the backlog note, which
said the ids are Marten Guids. Turn ids are derived, so the same id can be asked for twice, and
under partitioning a `StartStream` on an archived id succeeds silently. What stops it is the claim:
it reads `TurnRecord` under the thread lock and never starts a finished turn. That gets a test
(§7). The strict option adds an unpartitioned table with a row per stream for ever, which is the
growth this note removes.

**The one-time script** is for stores made before the flag: today, one install of 10 MB. By hand,
not at startup:
1. Stop the core. Run `deploy/backup.sh`.
2. Note `select count(*)` for `mt_events` and `mt_streams`.
3. Write the patch with the JasperFx command line (`db-patch`), read it, and apply it with `psql`
   in one transaction. Postgres cannot partition a populated table in place, so the patch copies,
   drops, recreates and copies back.
4. Check the counts match and both tables are partitioned. Start the core.

Downtime: about a minute at this size. It runs before `v0.1.0` is tagged.

## 4. Archiving rules

- **A turn stream is archived when its turn ends**: `TurnCompleted`, `TurnFailed` or `TurnPassed`.
  A parked turn is still live and is not archived.
- **Archiving is its own durable message.** The write that ends a turn publishes
  `ArchiveTurn(ThreadId, TurnId)` in the same outbox. Its handler archives the stream and deletes
  the turn's `ToolRun` documents, which only guard against redelivery while the turn runs.
  Archiving moves rows between partitions, so it stays off the reply path. It also avoids appending
  to and archiving one stream in a single session. It is idempotent.
- **Nothing is appended after the end.** A late tool result is dropped today by the guard on
  `TurnRecord.Status`. That guard now matters more, because Marten refuses the append and cannot
  un-archive. A refused append is a bug: send it to the error queue, never retry it.
- **Projections.** They are inline, so they ran before the archive, and their documents stay.
  Marten never removes a document because its events were archived. `IncludeArchivedEvents` keeps
  rebuilds whole. A future async projection must make that choice explicitly; the default skips
  archived events.
- **History and "Show N steps" are unaffected.** They read `TurnStepRecord` documents. Any future
  reader of raw turn events must ask with `MaybeArchived()`. A layout test pins that raw event
  reads live in one place.

Archiving alone moves only the event copy to cold storage. The document copy stays hot until §5
removes it.

## 5. Retention of heavy payloads

**Jeff:** heavy tool outputs are kept for a limited time, then compacted. Messages are kept forever.

**What is removed, 90 days after the turn ended** (`Retention:ToolOutputDays`, default 90; 0 keeps
everything):
- `ToolCallCompleted.Content`, and its copy in `StepCall.Content`.
- A call's `ArgumentsJson` when it is over 2,000 characters (a `write_file` body, for example), in
  `TurnStepDecided.Calls`, `StepCall` and `ApprovalRequested`.
- `TurnStepDecided.UnpostedText`.

**What stays:** the tool's name, its outcome, times, visibility, token usage, short arguments, and
the agent's own text. And every message.

**What replaces it.** `ToolCallCompleted` gains `DateTimeOffset? ContentRemovedAt` and
`int? ContentBytes`. The content becomes empty. `StepCall` gets the same two fields.

**How.** *Fable's call:* Marten's event data masking, not `CompactStreamAsync`. Compaction swaps
events for a `Compacted<T>` snapshot that three of our projections would not understand, and a
rebuild would then lose every old step. Masking rewrites the events in place, so events and
documents stay in step and a rebuild gives the same answer.

A daily job (a Wolverine schedule) finds `TurnRecord`s with `EndedAt` before the cutoff and no
`PayloadsRemovedAt`. For each, in one unit of work: mask the turn's events, strip its
`TurnStepRecord`s, set `PayloadsRemovedAt`. For an old-shape turn the mask targets the conversation
stream, filtered to that turn's events. It is idempotent and works in batches.

**What a reader sees.** The step still shows in "Show N steps": the tool, its outcome, and "Output
removed after 90 days (12 KB)". The model sees the same line in place of the result, never an empty
string it could mistake for real output. In practice such steps sit behind a summary.

## 6. "Delete this chat"

A chat is a thread.

### Who

- **Jeff: the person who started the chat owns its lifecycle.** That is `ThreadStarted.StartedBy`.
  Only they see "Delete this chat". The snapshot does not carry `StartedBy` today; it is added, and
  for a thread whose snapshot predates it the endpoint reads the stream's first event.
- **Jeff: everyone else gets "Hide for me" at most.** A `HiddenThread` document per person and
  thread, not an event: it is a preference, not a fact of the chat. `ListThreads` leaves hidden
  chats out; a "Hidden" filter shows them, with Unhide. Hiding deletes nothing and stops no turn.

### Order of operations

`DELETE /api/threads/{id}`, with two options: *also clear the workspace*, *forget what was learned*.

1. **Close, in one write under the thread lock.** Append `ThreadClosed(By, At)`. Fail the active
   turn (`TurnFailed`, "chat-deleted") and skip the waiting ones. Store the audit record. Publish
   `DeleteThread` in the outbox. From this commit, posting and claiming on the chat answer 404, and
   every late model or tool result is dropped by the existing guard.
2. **Stop what is running.** Ask the sandbox to stop the turn's open commands. If one cannot be
   stopped it ends at its own limit (ten minutes at most) and its result is dropped.
3. **Delete what lives outside the database first**, while the database still says what it is: the
   chat's artifacts (0.2: every artifact row carries its `ThreadId`) and its turns' checkpoints.
4. **Tombstone and delete together.** **Jeff:** in the same unit of work, because Marten leaves
   projections in place. Turn by turn, in batches of 500: `TombstoneStream(turnId)` with that
   turn's `TurnRecord`, `TurnStepRecord`s and `ToolRun`s. Then the last unit of work: tombstone the
   conversation stream and delete its `MessageRecord`s, `ThreadSummaryRecord`s, `HiddenThread`s and
   the `ConversationThread` snapshot. The conversation goes last because it is what a retry starts
   from.
5. **Tell connected clients** (`ThreadDeleted`), and mark the audit record complete.

**What is left alone**
- **Jeff: the workspace**, unless the owner ticks the option. It belongs to a person and an agent,
  not to a chat. A room's workspace goes with the room, never with one chat.
- "Always allow" rules granted from a card in the chat. They are the person's settings.
- `ProviderCallRecord`. Usage must still add up. It holds ids and counts, no content.

### Memory

Nothing to forget until memory exists (M1d). This note sets one requirement on that design: **every
memory records the chats it was learned from.** The dialog then offers "Also forget what the agent
learned here", ticked by default. A memory learned only from this chat is deleted. One with other
sources stays and drops this source. Left unticked, the dialog says the agent may still remember
things from the chat.

### Backups

Nightly dumps are kept 14 days (`deploy/backup.sh`). The confirm dialog says so:

> Delete this chat for everyone in it? It is gone now, and out of backups within 14 days.

The number comes from the backup setting. With an off-box copy configured it adds: "Copies you keep
elsewhere are yours to remove." Two more places can hold content for a while. Wolverine's
dead-letter table may hold a tool result; set dead letters to expire at 14 days so the sentence
stays true. And restoring a backup brings back chats deleted after it was taken; the README's
restore section says so.

### Idempotency and audit

- A second `DELETE` finds the audit record and answers as the first did. A retried `DeleteThread`
  repeats every step safely: a missing stream, document or file is a no-op.
- A redelivered `RunTurn` or tool result for a deleted chat finds no thread and is dropped.
- **The audit record holds no content.** `ThreadDeletion { Id = ThreadId, CircleId, RoomId,
  RequestedBy, RequestedAt, CompletedAt, ClearedWorkspace, ForgotLearned, Messages, Turns }`. No
  title, no text, no file names. It is kept, and admins can list it.

## 7. Tests that matter

Real Postgres, in the web suite's style, each with a control.

Stream shape
- `a_turns_steps_land_on_its_own_stream_and_its_messages_on_the_conversation`
- `a_turn_begun_before_the_upgrade_finishes_on_the_conversation_stream` (control: a new turn in the
  same chat uses its own stream).
- `an_old_chat_and_a_new_chat_read_the_same_through_the_reader`
- `two_results_for_one_turn_at_once_lose_neither` (control: the same without the thread lock loses
  one, shown at the projection).

Archiving
- `a_finished_turn_is_archived_and_show_steps_still_reads_it`
- `a_parked_turn_is_not_archived`
- `a_late_result_for_an_archived_turn_is_dropped_not_appended` (control: the same result while the
  turn runs is appended).
- `a_redelivered_run_turn_for_an_archived_turn_starts_no_second_stream`
- `a_rebuild_keeps_the_steps_of_archived_turns` (control: without `IncludeArchivedEvents` it loses
  them).

Retention
- `output_older_than_the_limit_is_removed_from_the_event_and_the_record` (control: a day younger is
  kept).
- `a_message_is_never_removed_however_old`
- `removed_output_reads_as_removed_not_as_empty`, to people and in the prompt.
- `a_rebuild_after_removal_does_not_bring_output_back`
- `an_old_shape_turn_loses_its_output_and_its_messages_stay`

Deletion
- `only_the_person_who_started_a_chat_can_delete_it` (control: they can).
- `hiding_a_chat_hides_it_for_one_person_and_deletes_nothing`
- `a_deleted_chat_leaves_no_event_document_or_file` (control: the chat beside it in the same room is
  untouched).
- `deleting_a_chat_stops_its_running_turn_and_drops_the_late_result`
- `deleting_a_chat_keeps_the_workspace_unless_asked` (control: asked, it is cleared).
- `a_delete_interrupted_half_way_finishes_when_run_again`
- `deleting_twice_answers_the_same_and_records_once`
- `the_audit_record_holds_no_title_text_or_file_name`

## 8. Still open

1. **Does masking reach archived events?** If not, the retention job masks by event id with SQL.
2. **What does startup do with an unpartitioned store?** It must refuse with a pointer to the
   script, not migrate quietly.
3. **A chat whose starter has left the circle.** Probably an admin may delete it, on the starter's
   behalf, as with approvals.
4. **Other people's memories from a group chat.** Does the starter's "forget" reach memories scoped
   to someone else?
5. **Is 90 days per install or per circle?** Per install now; a hosted service will want both.
6. **Checkpoints have no retention of their own.** They hold file contents and outlive the 90 days.
7. **Deleting a person, or a room.** Each is its own erasure and reuses step 4. Not designed here.
8. **Hosted backups.** A deletion log kept outside the database, replayed after a restore.
