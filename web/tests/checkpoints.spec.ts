import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useChat } from '@/features/chat/store'
import { flush, stubApi } from './helpers'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))

const cp = (turnId: string) => ({ turnId, agent: 'jules', createdAt: '2026-11-10T12:15:00Z', undone: false, canUndo: true, canRedo: false, alsoUndoes: [], whyNot: null })

/** fetch that answers the undo/redo with a bare status line (no JSON body), and the reload with `list`. */
function bareStatus(status: number, statusText: string, list: unknown[] = []) {
  const fetchMock = vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
    if ((init?.method ?? 'GET') === 'GET') return new Response(JSON.stringify(list), { status: 200, headers: { 'Content-Type': 'application/json' } })
    return new Response(null, { status, statusText })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

describe('checkpoints in the store', () => {
  beforeEach(() => setActivePinia(createPinia()))
  afterEach(() => vi.unstubAllGlobals())

  it('a_failed_turn_reloads_the_checkpoints_even_without_a_typing_bubble', async () => {
    const { calls } = stubApi({ 'GET /api/threads/t1/checkpoints': { status: 200, body: [cp('u1')] } })
    const chat = useChat()
    chat.currentThreadId = 't1'

    chat.onTurnFailed({ turnId: 'u1', message: "Jules couldn't answer just now." }) // no bubble for u1
    await flush()

    expect(calls).toContain('GET /api/threads/t1/checkpoints')
    expect(chat.checkpoints).toHaveLength(1)
  })

  it('a_completed_turn_reloads_the_checkpoints_even_without_a_typing_bubble', async () => {
    const { calls } = stubApi({ 'GET /api/threads/t1/checkpoints': { status: 200, body: [] } })
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnCompleted({ turnId: 'u1' })
    await flush()
    expect(calls).toContain('GET /api/threads/t1/checkpoints')
  })

  it('a_reload_that_changes_the_head_checkpoint_clears_the_error', async () => {
    stubApi({ 'GET /api/threads/t1/checkpoints': { status: 200, body: [cp('u2'), cp('u1')] } })
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.checkpoints = [cp('u1')] as never
    chat.undoError = 'Something is still changing these files.'

    await chat.reloadCheckpoints('t1')

    expect(chat.undoError).toBeNull()
  })

  it('a_reload_with_the_same_head_keeps_the_error', async () => {
    stubApi({ 'GET /api/threads/t1/checkpoints': { status: 200, body: [cp('u1')] } })
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.checkpoints = [cp('u1')] as never
    chat.undoError = 'Something is still changing these files.'

    await chat.reloadCheckpoints('t1')

    expect(chat.undoError).toBe('Something is still changing these files.')
  })

  it('a_bare_status_line_or_an_empty_message_gets_the_stores_own_words', async () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.checkpoints = [cp('u1')] as never

    bareStatus(404, 'Not Found', [cp('u1')])
    await chat.undo(chat.checkpoints[0]!)
    expect(chat.undoError).toBe('That could not be undone.')

    bareStatus(500, '', [cp('u1')]) // the client falls back to "Request failed (500)"
    await chat.undo(chat.checkpoints[0]!)
    expect(chat.undoError).toBe('That could not be undone.')

    bareStatus(404, 'Not Found', [{ ...cp('u1'), undone: true, canRedo: true }])
    await chat.redo(chat.checkpoints[0]!)
    expect(chat.undoError).toBe('That could not be redone.')
  })
})
