import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import ListeningChips from '@/features/chat/components/ListeningChips.vue'
import { useChat } from '@/features/chat/store'
import { flush, stubApi } from './helpers'

const NOW = new Date('2026-11-10T18:00:00Z').getTime()
const inMinutes = (m: number) => new Date(NOW + m * 60_000).toISOString()

describe('listening', () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval', 'Date'] })
    vi.setSystemTime(NOW)
    setActivePinia(createPinia())
  })
  afterEach(() => {
    vi.useRealTimers()
    vi.unstubAllGlobals()
  })

  it('listening_chip_hides_after_expiry', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'

    chat.onListeningChanged({ threadId: 't1', listening: [{ agent: 'carlos', expiresAt: inMinutes(1) }] })
    expect(chat.listening.map((l) => l.agent)).toEqual(['carlos'])

    vi.advanceTimersByTime(2 * 60_000)
    expect(chat.listening).toEqual([])
  })

  it('listening_for_another_thread_is_kept_for_that_thread', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onListeningChanged({ threadId: 't2', listening: [{ agent: 'carlos', expiresAt: inMinutes(30) }] })
    expect(chat.listening).toEqual([])
    chat.currentThreadId = 't2'
    expect(chat.listening.map((l) => l.agent)).toEqual(['carlos'])
  })

  it('send_away_calls_the_api_and_clears_the_chip', async () => {
    const { calls } = stubApi({ 'POST /api/threads/t1/agents/carlos/send-away': { status: 204 } })
    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    chat.agents = [{ id: 'carlos', displayName: 'Carlos' }]
    chat.currentThreadId = 't1'
    chat.onListeningChanged({ threadId: 't1', listening: [{ agent: 'carlos', expiresAt: inMinutes(30) }] })

    const wrapper = mount(ListeningChips, { global: { plugins: [pinia] } })
    expect(wrapper.text()).toContain('Carlos is listening')

    await wrapper.get('button').trigger('click')
    await flush()

    expect(calls).toContain('POST /api/threads/t1/agents/carlos/send-away')
    expect(wrapper.text()).not.toContain('Carlos is listening')
  })
})
