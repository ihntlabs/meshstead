import { createPinia, setActivePinia } from 'pinia'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { useChat } from '@/features/chat/store'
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
})
