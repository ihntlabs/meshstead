import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import { sendAwayWithNotice } from '@/features/chat/lib/sendAway'
import { useChat } from '@/features/chat/store'
import { stubApi } from './helpers'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => ({ join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) })) }))

describe('sendAwayWithNotice', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    vi.mocked(toast.success).mockClear()
    vi.mocked(toast.error).mockClear()
  })
  afterEach(() => vi.unstubAllGlobals())

  // The chip, the working bubble and the approval card all report a Send away through this one helper.
  it('says_the_agent_stopped_listening_or_gives_the_servers_reason', async () => {
    const chat = useChat()
    chat.agents = [{ id: 'jules', displayName: 'Jules' }]
    chat.currentThreadId = 't1'

    stubApi({ 'POST /api/threads/t1/agents/jules/send-away': { status: 204 } })
    await sendAwayWithNotice('jules')
    expect(vi.mocked(toast.success).mock.calls).toEqual([['Jules stopped listening.']])
    expect(toast.error).not.toHaveBeenCalled()

    vi.mocked(toast.success).mockClear()
    stubApi({ 'POST /api/threads/t1/agents/jules/send-away': { status: 403, body: { title: 'You are not in this room.' } } })
    await sendAwayWithNotice('jules')
    expect(vi.mocked(toast.error).mock.calls).toEqual([['You are not in this room.']])
    expect(toast.success).not.toHaveBeenCalled()
  })
})
