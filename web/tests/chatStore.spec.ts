import { createPinia, setActivePinia } from 'pinia'
import { beforeEach, describe, expect, it } from 'vitest'
import { useChat } from '@/features/chat/store'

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
})
