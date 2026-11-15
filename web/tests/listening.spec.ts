import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import ListeningChips from '@/features/chat/components/ListeningChips.vue'
import { useChat } from '@/features/chat/store'
import { flush, stubApi } from './helpers'

vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => ({ join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) })) }))
vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))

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

  // The chip reports its Send away through the shared helper, as the bubble and the card do.
  it('the_chip_says_the_agent_stopped_listening', async () => {
    stubApi({ 'POST /api/threads/t1/agents/carlos/send-away': { status: 204 } })
    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    chat.agents = [{ id: 'carlos', displayName: 'Carlos' }]
    chat.currentThreadId = 't1'
    chat.onListeningChanged({ threadId: 't1', listening: [{ agent: 'carlos', expiresAt: inMinutes(30) }] })
    vi.mocked(toast.success).mockClear()

    const wrapper = mount(ListeningChips, { global: { plugins: [pinia] } })
    await wrapper.get('button').trigger('click')
    await flush()

    expect(vi.mocked(toast.success).mock.calls).toEqual([['Carlos stopped listening.']])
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

describe('listening stays current', () => {
  beforeEach(() => setActivePinia(createPinia()))
  afterEach(() => vi.unstubAllGlobals())

  it('opening_a_thread_refreshes_who_is_listening', async () => {
    const later = new Date(Date.now() + 30 * 60_000).toISOString()
    stubApi({
      'GET /api/threads/t2/messages': { status: 200, body: [] },
      'GET /api/rooms/r1/threads': { status: 200, body: [{ id: 't2', title: 'Pickup', startedAt: '2026-11-10T17:00:00Z', listening: [{ agent: 'carlos', expiresAt: later }] }] },
    })
    const chat = useChat()
    chat.currentRoomId = 'r1'

    await chat.openThread('t2') // Amanda engaged Carlos here while this client had another thread open
    await flush()

    expect(chat.listening.map((l) => l.agent)).toEqual(['carlos'])
  })
})
