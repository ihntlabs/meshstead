import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import Conversation from '@/features/chat/components/Conversation.vue'
import { useChat } from '@/features/chat/store'
import { queryPlugin, stubApi, testQueryClient } from './helpers'

const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))
vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))
Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

describe('a turn rebuilt after a reload, in the conversation', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('a_parked_turn_this_viewer_holds_no_card_for_reads_working_not_thinking_with_a_clock', async () => {
    stubApi({
      'GET /api/threads/t1/messages': { status: 200, body: [] },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
      'GET /api/threads/t1/files': { status: 200, body: [] },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t1/turns/running': {
        status: 200,
        body: [{ turnId: 'u1', agent: 'jules', listening: false, startedAt: new Date(Date.now() - 3 * 3_600_000).toISOString(), step: 2, tool: null }],
      },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    await chat.openThread('t1')
    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })

    expect(wrapper.get('.step-now').text()).toBe('jules is working · step 2')
  })
})
