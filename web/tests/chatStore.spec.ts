import { createPinia, setActivePinia } from 'pinia'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { useChat } from '@/features/chat/store'
import type { Listening, Room, Thread } from '@/features/chat/types'
import { queryClient } from '@/shared/query/client'
import { createHub } from '@/shared/realtime/hub'
import { flush, stubApi, stubApiDeferred } from './helpers'

const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

const posted = (over: Partial<Record<string, unknown>> = {}) => ({
  messageId: 'm1',
  threadId: 't1',
  authorKind: 'Agent' as const,
  authorId: 'jules',
  authorName: 'Jules',
  text: 'Hello',
  at: '2026-11-09T20:15:00Z',
  turnId: 'u1',
  ...over,
})

const part = (over: Partial<Record<string, unknown>> = {}) => ({
  threadId: 't1',
  turnId: 'u1',
  seq: 1,
  at: '2026-11-09T20:16:00Z',
  part: {
    partId: 'p1',
    kind: 'file',
    kindVersion: 1,
    callId: null,
    summary: 'notes.md',
    data: { title: 'Notes', mediaType: 'text/markdown', size: 12, sha256: 'abc', display: 'text', source: false, provenance: { class: 'tool', by: 'jules', tool: 'read_file', label: 'Read notes.md' } },
  },
  ...over,
})

const room = (over: Partial<Room> = {}) => ({
  id: 'r1',
  kind: 'Private' as const,
  name: 'A room',
  agents: [] as string[],
  people: [] as string[],
  owner: null,
  canManage: false,
  archivedAt: null,
  archivedBy: null,
  ...over,
})

const thread = (over: Partial<Thread> = {}) => ({
  id: 't1',
  title: 'A chat',
  startedAt: '2026-11-09T20:15:00Z',
  listening: [] as Listening[],
  canDelete: false,
  ...over,
})

describe('chat store', () => {
  beforeEach(() => setActivePinia(createPinia()))

  it('delta_then_posted_replaces_typing_bubble', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'

    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onTurnDelta({ turnId: 'u1', text: 'Hel' })
    chat.onTurnDelta({ turnId: 'u1', text: 'lo' })

    const typing = chat.timeline.filter((i) => i.kind === 'typing')
    expect(typing).toHaveLength(1)
    expect(typing[0]).toMatchObject({ kind: 'typing', text: 'Hello' })
    expect(chat.answering).toBe(true)

    chat.onMessagePosted(posted())

    expect(chat.timeline.filter((i) => i.kind === 'typing')).toHaveLength(0)
    const messages = chat.timeline.filter((i) => i.kind === 'message')
    expect(messages).toHaveLength(1)
    expect(messages[0]).toMatchObject({ kind: 'message', message: { text: 'Hello', turnId: 'u1' } })
    expect(chat.answering).toBe(false)
  })

  it('turn_failed_shows_error_and_keeps_input_enabled', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'

    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onTurnDelta({ turnId: 'u1', text: 'partial ans' })
    chat.onTurnFailed({ turnId: 'u1', message: "Jules couldn't answer just now — try again." })

    expect(chat.timeline.filter((i) => i.kind === 'typing')).toHaveLength(0)
    const failed = chat.timeline.filter((i) => i.kind === 'failed')
    expect(failed).toHaveLength(1)
    expect(failed[0]).toMatchObject({ kind: 'failed', message: "Jules couldn't answer just now — try again." })
    expect(chat.timeline.some((i) => i.kind === 'message')).toBe(false) // the partial text is not kept
    expect(chat.composerDisabled).toBe(false)
  })

  it('turn_failed_keeps_the_provider_detail_admins_receive', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'

    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onTurnFailed({ turnId: 'u1', message: "Jules couldn't answer just now — try again.", detail: 'HTTP 400: unknown model' })

    expect(chat.timeline.find((i) => i.kind === 'failed')).toMatchObject({ detail: 'HTTP 400: unknown model' })
  })

  it('events_for_another_thread_are_ignored', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u9', threadId: 't2', agent: 'jules' })
    chat.onTurnDelta({ turnId: 'u9', text: 'x' })
    chat.onMessagePosted(posted({ messageId: 'm9', threadId: 't2', turnId: 'u9' }))
    expect(chat.timeline).toHaveLength(0)
  })

  it('a_message_seen_twice_is_shown_once', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onMessagePosted(posted({ authorKind: 'Person', turnId: null }))
    chat.onMessagePosted(posted({ authorKind: 'Person', turnId: null }))
    expect(chat.timeline.filter((i) => i.kind === 'message')).toHaveLength(1)
  })

  it('a_turn_part_lands_under_its_answer', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'

    chat.onMessagePosted(posted())
    chat.onTurnPart(part())

    const files = chat.timeline.filter((i) => i.kind === 'files')
    expect(files).toHaveLength(1)
    expect(files[0]).toMatchObject({ kind: 'files', turnId: 'u1', parts: [{ part: { partId: 'p1' } }] })
    const messageIdx = chat.timeline.findIndex((i) => i.kind === 'message')
    expect(chat.timeline[messageIdx + 1]?.kind).toBe('files')
  })

  it('a_part_before_the_answer_moves_under_it_when_the_answer_arrives', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'

    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onTurnPart(part())
    // While the answer is still typing, the files row sits under the bubble.
    let typingIdx = chat.timeline.findIndex((i) => i.kind === 'typing')
    expect(chat.timeline[typingIdx + 1]?.kind).toBe('files')

    chat.onMessagePosted(posted())
    const messageIdx = chat.timeline.findIndex((i) => i.kind === 'message')
    expect(chat.timeline[messageIdx + 1]?.kind).toBe('files')
  })

  it('a_repeated_part_is_kept_once_and_parts_sort_by_seq', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'

    chat.onTurnPart(part({ seq: 2, part: { partId: 'p2', kind: 'file', kindVersion: 1, callId: null, summary: 'other.md', data: null } }))
    chat.onTurnPart(part())
    chat.onTurnPart(part())

    const filesIdx = chat.timeline.findIndex((i) => i.kind === 'files')
    expect(chat.timeline[filesIdx]).toMatchObject({
      kind: 'files',
      parts: [
        { seq: 1, part: { partId: 'p1' } },
        { seq: 2, part: { partId: 'p2' } },
      ],
    })
  })

  it('a_part_whose_turn_is_older_than_the_loaded_messages_is_not_shown', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    // The oldest message loaded; the part's turn answered before it, beyond the last 100.
    chat.onMessagePosted(posted({ messageId: 'm5', turnId: 'u5', at: '2026-11-09T20:15:00Z' }))
    chat.onTurnPart(part({ turnId: 'u0', at: '2026-11-09T20:00:00Z', part: { ...part().part, partId: 'old' } }))
    // Control: a part with its answer loaded is shown, right after it.
    chat.onTurnPart(part({ turnId: 'u5', seq: 9, at: '2026-11-09T20:14:00Z', part: { ...part().part, partId: 'mine' } }))

    const files = chat.timeline.filter((i) => i.kind === 'files')
    expect(files.map((i) => i.kind === 'files' && i.turnId)).toEqual(['u5'])
    expect(chat.timeline.map((i) => i.key)).toEqual(['m5', 'files:u5'])
  })

  it('a_part_from_a_failed_turn_after_reload_sits_by_time_not_at_the_end', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    // The question, and a later turn's answer; the failed turn between them left a file and no message.
    chat.onMessagePosted(posted({ messageId: 'ask', authorKind: 'Person', turnId: null, at: '2026-11-09T20:15:00Z' }))
    chat.onMessagePosted(posted({ messageId: 'later', turnId: 'u2', at: '2026-11-09T20:30:00Z' }))
    chat.onTurnPart(part({ turnId: 'u1', seq: 4, at: '2026-11-09T20:16:00Z' }))
    // Control: a part with its answer loaded sits right after it.
    chat.onTurnPart(part({ turnId: 'u2', seq: 7, at: '2026-11-09T20:29:00Z', part: { ...part().part, partId: 'p2' } }))

    expect(chat.timeline.map((i) => i.key)).toEqual(['ask', 'files:u1', 'later', 'files:u2'])
  })

  it('a_reload_drops_a_live_part_the_server_no_longer_lists', async () => {
    stubApi({
      'GET /api/threads/t1/messages': { status: 200, body: [] },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t1/files': { status: 200, body: [part({ seq: 3, part: { ...part().part, partId: 'listed' } })] },
    })
    const chat = useChat()
    chat.currentThreadId = 't1'
    // Shown live earlier, and since hidden from this viewer (a tag rule, say): the server's list leaves it out.
    chat.onTurnPart(part({ seq: 1, part: { ...part().part, partId: 'hidden' } }))
    // Control: pushed after the list was read, newer than anything in it, so kept.
    chat.onTurnPart(part({ seq: 5, part: { ...part().part, partId: 'newer' } }))

    await chat.openThread('t1', true)
    await flush()

    expect((chat.parts.u1 ?? []).map((p) => p.part.partId)).toEqual(['listed', 'newer'])
  })

  it('a_part_for_another_thread_is_ignored', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnPart(part({ threadId: 't2' }))
    expect(chat.timeline).toHaveLength(0)
  })

  it('opening_a_thread_loads_its_files', async () => {
    const { calls } = stubApi({
      'GET /api/threads/t1/messages': { status: 200, body: [] },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t1/files': { status: 200, body: [part()] },
    })
    const chat = useChat()

    await chat.openThread('t1')
    await flush()

    expect(calls).toContain('GET /api/threads/t1/files')
    expect(chat.timeline).toContainEqual(expect.objectContaining({ kind: 'files', turnId: 'u1' }))
  })

  it('a_part_pushed_while_the_files_load_is_kept', async () => {
    stubApi({
      'GET /api/threads/t1/messages': { status: 200, body: [] },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t1/files': { status: 200, body: [part()] },
    })
    const chat = useChat()

    const opening = chat.openThread('t1')
    chat.onTurnPart(part({ seq: 2, part: { ...part().part, partId: 'p2' } }) as never)
    await opening
    await flush()

    expect((chat.parts.u1 ?? []).map((p) => p.part.partId)).toEqual(['p1', 'p2'])
  })

  it('checkpoints_reload_when_a_turn_completes', async () => {
    const { calls } = stubApi({ 'GET /api/threads/t1/checkpoints': { status: 200, body: [{ turnId: 'u1', agent: 'jules', createdAt: '2026-11-10T12:15:00Z', undone: false, canUndo: true, canRedo: false, alsoUndoes: [], whyNot: null }] } })
    const chat = useChat()
    chat.currentThreadId = 't1'

    chat.onTurnCompleted({ turnId: 'u1' })
    await flush()

    expect(calls).toContain('GET /api/threads/t1/checkpoints')
    expect(chat.checkpoints).toHaveLength(1)
  })

  it('checkpoints_reload_when_the_server_says_they_changed_for_this_thread_only', async () => {
    const { calls } = stubApi({ 'GET /api/threads/t1/checkpoints': { status: 200, body: [] } })
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.checkpoints = [{ turnId: 'u1', agent: 'jules', createdAt: '2026-11-10T12:15:00Z', undone: false, canUndo: true, canRedo: false, alsoUndoes: [], whyNot: null, changedFiles: false }]

    chat.onCheckpointsChanged({ threadId: 't2' })
    await flush()
    expect(calls).not.toContain('GET /api/threads/t1/checkpoints')

    // A turn that only read was measured after it ended: its card goes away.
    chat.onCheckpointsChanged({ threadId: 't1' })
    await flush()
    expect(calls).toContain('GET /api/threads/t1/checkpoints')
    expect(chat.checkpoints).toEqual([])
  })

  it('a_late_checkpoint_answer_for_another_thread_is_dropped', async () => {
    const t2 = [{ turnId: 'u9', agent: 'jules', createdAt: '2026-11-09T09:00:00Z', undone: false, canUndo: true, canRedo: false, alsoUndoes: [], whyNot: null }]
    const { release } = stubApiDeferred(
      {
        'GET /api/threads/t2/messages': { status: 200, body: [] },
        'GET /api/threads/t2/approvals': { status: 200, body: [] },
        'GET /api/threads/t2/checkpoints': { status: 200, body: t2 },
      },
      'GET /api/threads/t1/checkpoints',
    )
    const chat = useChat()
    chat.currentThreadId = 't1'

    chat.onTurnCompleted({ turnId: 'u1' }) // fires a reload of t1's checkpoints, left in flight
    await flush()
    await chat.openThread('t2')
    await flush()
    release({ status: 200, body: [{ turnId: 'u1', agent: 'jules', createdAt: 'x', undone: false, canUndo: true, canRedo: false, alsoUndoes: [], whyNot: null }] })
    await flush()

    // t2 keeps its own checkpoints; t1's late list never lands here.
    expect(chat.checkpoints).toEqual(t2)
  })

  it('the_chat_hub_is_built_with_the_apps_query_client_so_server_events_refresh_cached_answers', async () => {
    vi.mocked(createHub).mockClear()
    stubApi({
      'GET /api/threads/t1/messages': { status: 200, body: [] },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
    })
    const chat = useChat()

    await chat.openThread('t1')

    expect(createHub).toHaveBeenCalledTimes(1)
    expect(vi.mocked(createHub).mock.calls[0][2]?.queryClient).toBe(queryClient)
  })

  it('a_deleted_thread_leaves_the_list_and_closes_if_open', async () => {
    const chat = useChat()
    chat.rooms = [room()]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.threads = [thread()]
    chat.messages = [{ messageId: 'm1', threadId: 't1', authorKind: 'Person', authorId: 'p1', authorName: 'member', text: 'hi', at: '2026-11-09T20:15:00Z', turnId: null }]

    chat.onThreadDeleted({ roomId: 'r1', threadId: 't1' })
    await flush()

    expect(chat.threads.map((t) => t.id)).toEqual([])
    expect(chat.currentThreadId).toBeNull()
    expect(chat.currentRoomId).toBe('r1')
    expect(chat.messages).toEqual([])
    expect(chat.departed).toMatchObject({ roomId: 'r1', threadId: 't1' })
  })

  it('a_deleted_thread_that_is_not_open_leaves_the_open_one_alone', async () => {
    const chat = useChat()
    chat.rooms = [room()]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.threads = [thread(), thread({ id: 't2', title: 'Another' })]

    chat.onThreadDeleted({ roomId: 'r1', threadId: 't2' })
    await flush()

    expect(chat.threads.map((t) => t.id)).toEqual(['t1'])
    expect(chat.currentThreadId).toBe('t1')
    expect(chat.currentRoomId).toBe('r1')
    expect(chat.departed).toBeNull()
  })

  it('a_changed_room_reloads_the_directory', async () => {
    const { calls } = stubApi({
      'GET /api/rooms': { status: 200, body: [room()] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/rooms/r1/threads': { status: 200, body: [thread()] },
    })
    const chat = useChat()
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.threads = [thread()]

    chat.onRoomChanged({ roomId: 'r1', threadId: null })
    await flush()

    expect(calls).toContain('GET /api/rooms')
    expect(calls).toContain('GET /api/rooms/r1/threads')
  })

  it('a_deleted_room_that_is_open_sends_you_home', async () => {
    const { calls } = stubApi({
      // The directory still lists it, so the only thing that can take the page off it is the delete event itself.
      'GET /api/rooms': { status: 200, body: [room()] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const chat = useChat()
    chat.rooms = [room()]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.threads = [thread()]
    chat.messages = [{ messageId: 'm1', threadId: 't1', authorKind: 'Person', authorId: 'p1', authorName: 'member', text: 'hi', at: '2026-11-09T20:15:00Z', turnId: null }]
    chat.onTurnPart(part())
    chat.approvals = [{ turnId: 'u1', callId: 'c1', agent: 'guest', tool: 'shell', arguments: '{}', reason: 'needs a command', owner: 'p1', ownerName: 'owner', target: 'person', canApprove: true, canDeny: true, requestedAt: '2026-11-09T20:16:00Z', expiresAt: '2026-11-09T20:46:00Z', canAllowTurn: false, canAlwaysAllow: false, standingLabel: null, turnLabel: null }]
    expect(chat.messages).toHaveLength(1)
    expect(Object.keys(chat.parts)).toEqual(['u1'])
    expect(chat.approvals).toHaveLength(1)

    chat.onRoomDeleted({ roomId: 'r1', threadId: null })
    await flush()

    expect(calls).toContain('GET /api/rooms')
    expect(chat.currentRoomId).toBeNull()
    expect(chat.currentThreadId).toBeNull()
    expect(chat.threads).toEqual([])
    // The deleted room's conversation goes with it, not just the ids that pointed at it.
    expect(chat.messages).toEqual([])
    expect(chat.parts).toEqual({})
    expect(chat.approvals).toEqual([])
    expect(chat.departed).toMatchObject({ roomId: 'r1', threadId: null })
    // It went because it was deleted, not because a directory read stopped listing it.
    expect(chat.departed?.removed).toBeFalsy()
  })

  it('a_deleted_room_that_is_not_open_leaves_the_open_room_alone', async () => {
    stubApi({
      'GET /api/rooms': { status: 200, body: [room()] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const chat = useChat()
    chat.rooms = [room()]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.threads = [thread()]
    chat.messages = [{ messageId: 'm1', threadId: 't1', authorKind: 'Person', authorId: 'p1', authorName: 'member', text: 'hi', at: '2026-11-09T20:15:00Z', turnId: null }]

    chat.onRoomDeleted({ roomId: 'r2', threadId: null })
    await flush()

    expect(chat.departed).toBeNull()
    expect(chat.currentRoomId).toBe('r1')
    expect(chat.currentThreadId).toBe('t1')
    expect(chat.threads.map((t) => t.id)).toEqual(['t1'])
    expect(chat.messages).toHaveLength(1)
  })

  it('archived_rooms_are_listed_apart', () => {
    const chat = useChat()
    chat.rooms = [room(), room({ id: 'r2', archivedAt: '2026-11-09T20:00:00Z' }), room({ id: 'r3' })]

    expect(chat.activeRooms.map((r) => r.id)).toEqual(['r1', 'r3'])
    expect(chat.archivedRooms.map((r) => r.id)).toEqual(['r2'])
  })
})

/** Directory reads that overlap, each answered when the test says: call n of GET /api/rooms gets `reads[n]`. */
function stubDirectoryReads(reads: Array<Room[] | { wait: Promise<Room[]> }>, other: Record<string, unknown> = {}) {
  let n = 0
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
    const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}`
    let body: unknown
    if (key === 'GET /api/rooms') {
      const next = reads[n++]
      if (!next) throw new Error('unexpected extra directory read')
      body = Array.isArray(next) ? next : await next.wait
    } else if (key === 'GET /api/people' || key === 'GET /api/agents') body = []
    else if (key in other) body = other[key]
    else throw new Error(`unexpected fetch: ${key}`)
    return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
  }))
}
const later = () => {
  let release!: (rooms: Room[]) => void
  const wait = new Promise<Room[]>((resolve) => { release = resolve })
  return { wait, release }
}

describe('the directory read and the open room', () => {
  beforeEach(() => setActivePinia(createPinia()))

  it('an_older_reply_that_lacks_a_room_just_opened_does_not_send_you_home', async () => {
    const slow = later()
    stubDirectoryReads([slow, [room({ id: 'priv' })]], { 'POST /api/agents/a1/private-room': { roomId: 'priv' }, 'GET /api/rooms/priv/threads': [] })
    const chat = useChat()
    const first = chat.loadDirectory() // started with nothing open, still on its way
    const id = await chat.openPrivateRoom('a1')
    await chat.openRoom(id)
    expect(chat.currentRoomId).toBe('priv')

    slow.release([]) // the old answer lands last, without the room
    await first

    expect(chat.departed).toBeNull()
    expect(chat.currentRoomId).toBe('priv')
    expect(chat.rooms.map((r) => r.id)).toEqual(['priv'])
  })

  it('a_room_opened_after_a_read_began_is_never_judged_by_it', async () => {
    const slow = later()
    stubDirectoryReads([slow], { 'GET /api/rooms/z/threads': [] })
    const chat = useChat()
    const read = chat.loadDirectory() // nothing open when it starts
    await chat.openRoom('z') // a room the person was just added to: not in what was asked
    slow.release([room({ id: 'other' })])
    await read
    expect(chat.departed).toBeNull()
    expect(chat.currentRoomId).toBe('z')
  })

  it('of_two_overlapping_reads_only_the_latest_started_is_used', async () => {
    const older = later()
    stubDirectoryReads([older, [room({ id: 'newer' })]])
    const chat = useChat()
    const first = chat.loadDirectory()
    await chat.loadDirectory() // started second, answers first
    expect(chat.rooms.map((r) => r.id)).toEqual(['newer'])
    older.release([room({ id: 'older' })])
    await first
    expect(chat.rooms.map((r) => r.id)).toEqual(['newer'])
  })

  it('the_room_open_when_the_latest_read_began_and_missing_from_it_still_sends_you_home', async () => {
    stubDirectoryReads([[room({ id: 'other' })]], { 'GET /api/rooms/r1/threads': [] })
    const chat = useChat()
    chat.rooms = [room()]
    await chat.openRoom('r1')
    await chat.loadDirectory()
    expect(chat.departed).toMatchObject({ roomId: 'r1', threadId: null, own: false, removed: true })
    expect(chat.currentRoomId).toBeNull()
  })

  it('a_delete_this_person_has_pending_is_theirs_when_a_read_stops_listing_the_room', async () => {
    stubDirectoryReads([[]], { 'GET /api/rooms/r1/threads': [] })
    const chat = useChat()
    chat.rooms = [room()]
    await chat.openRoom('r1')
    chat.beginSelfDelete('room', 'r1')
    await chat.loadDirectory()
    expect(chat.departed).toMatchObject({ roomId: 'r1', own: true, removed: true })
  })
})
