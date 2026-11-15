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

  describe('when the server answers 409 because a turn holds the lock', () => {
    const route = 'POST /api/threads/t1/agents/jules/send-away'
    const respond = (status: number, body?: unknown) =>
      new Response(body === undefined ? null : JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
    const sendAwayWith = async (...statuses: number[]) => {
      const { calls, fetchMock } = stubApi({ [route]: { status: 204 } })
      for (const status of statuses) {
        fetchMock.mockImplementationOnce(async () => {
          calls.push(route)
          return status === 204 ? respond(204) : respond(status, { title: `Refused with ${status}.` })
        })
      }
      const chat = useChat()
      chat.agents = [{ id: 'jules', displayName: 'Jules' }]
      chat.currentThreadId = 't1'
      const done = sendAwayWithNotice('jules')
      await vi.advanceTimersByTimeAsync(1000)
      await done
      return calls
    }

    beforeEach(() => vi.useFakeTimers())
    afterEach(() => vi.useRealTimers())

    it('tries_once_more_after_a_short_wait_and_reports_the_success', async () => {
      const calls = await sendAwayWith(409, 204)
      expect(calls).toEqual([route, route])
      expect(vi.mocked(toast.success).mock.calls).toEqual([['Jules stopped listening.']])
      expect(toast.error).not.toHaveBeenCalled()
    })

    it('gives_the_error_toast_once_when_the_retry_loses_too', async () => {
      const calls = await sendAwayWith(409, 409)
      expect(calls).toEqual([route, route])
      expect(vi.mocked(toast.error).mock.calls).toEqual([['Refused with 409.']])
      expect(toast.success).not.toHaveBeenCalled()
    })

    it('does_not_retry_a_403', async () => {
      const calls = await sendAwayWith(403)
      expect(calls).toEqual([route])
      expect(vi.mocked(toast.error).mock.calls).toEqual([['Refused with 403.']])
    })

    it('does_not_retry_a_204', async () => {
      const calls = await sendAwayWith(204)
      expect(calls).toEqual([route])
      expect(toast.success).toHaveBeenCalledTimes(1)
    })
  })
})
