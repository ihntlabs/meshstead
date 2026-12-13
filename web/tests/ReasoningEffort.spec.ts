import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { describe, expect, it, vi } from 'vitest'
import AgentsPage from '@/features/admin/pages/AgentsPage.vue'
import Composer from '@/features/chat/components/Composer.vue'
import ReasoningEffortPill from '@/features/chat/components/ReasoningEffortPill.vue'
import { chooseOption, flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('@/shared/realtime/hub', () => ({
  createHub: vi.fn(() => ({
    start: vi.fn(async () => {}),
    join: vi.fn(async () => {}),
    leave: vi.fn(async () => {}),
    stop: vi.fn(async () => {}),
  })),
}))

describe('ReasoningEffortPill', () => {
  it('defaults to Auto, opens popover, selects an effort level, and closes', async () => {
    const wrapper = mount(ReasoningEffortPill, { attachTo: document.body })
    const trigger = wrapper.get('[data-reasoning-effort-trigger]')

    expect(trigger.text()).toContain('Auto')
    expect(wrapper.find('[data-reasoning-effort-menu]').exists()).toBe(false)

    await trigger.trigger('click')
    expect(wrapper.find('[data-reasoning-effort-menu]').exists()).toBe(true)

    await wrapper.get('[data-reasoning-effort-option="High"]').trigger('click')
    expect(wrapper.find('[data-reasoning-effort-menu]').exists()).toBe(false)
    expect(trigger.text()).toContain('High')
    expect(wrapper.emitted('update:modelValue')?.[0]).toEqual(['High'])

    wrapper.unmount()
  })
})

describe('Composer reasoning effort integration', () => {
  it('omits reasoningEffort when Auto and includes it when overridden', async () => {
    const wrapper = mount(Composer, {
      props: { showReasoningEffort: true },
      attachTo: document.body,
    })

    // Default Auto: emits plain [text] with no effort override.
    await wrapper.get('textarea').setValue('Hello there')
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('send')?.[0]).toEqual(['Hello there'])

    // Select High effort and send again.
    await wrapper.get('[data-reasoning-effort-trigger]').trigger('click')
    await wrapper.get('[data-reasoning-effort-option="High"]').trigger('click')
    await wrapper.get('textarea').setValue('Solve this deeply')
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('send')?.[1]).toEqual(['Solve this deeply', undefined, 'High'])

    // Switching to a human-only room hides the pill and suppresses any previously chosen effort.
    await wrapper.setProps({ showReasoningEffort: false })
    await wrapper.get('textarea').setValue('Hey human')
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('send')?.[2]).toEqual(['Hey human'])

    wrapper.unmount()
  })
})

describe('AgentsPage default reasoning effort', () => {
  it('loads and saves defaultReasoningEffort on agent edit', async () => {
    const stub = stubApi({
      'GET /api/agents': {
        status: 200,
        body: [
          {
            id: 'jules',
            displayName: 'Jules',
            role: 'Helper',
            soul: '',
            provider: 'anthropic',
            model: 'claude-sonnet-4-20250514',
            tools: ['read_file'],
            contextWindow: null,
            commandSeconds: null,
            defaultReasoningEffort: 'Medium',
          },
        ],
      },
      'GET /api/admin/providers': { status: 200, body: ['anthropic'] },
      'GET /api/admin/providers/anthropic/models': { status: 200, body: { models: ['claude-sonnet-4-20250514'] } },
      'GET /api/admin/tools': {
        status: 200,
        body: [{ name: 'read_file', description: 'Read a file.', effect: 'Read' }],
      },
      'PUT /api/agents/jules': { status: 204 },
      'GET /api/admin/soul-templates': { status: 200, body: [] },
      'GET /api/agents/jules/platform-prompt': {
        status: 200,
        body: { nameLine: 'You are Jules.', blocks: [], tailExample: '', listeningExample: '' },
      },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/admin/sandbox': {
        status: 200,
        body: {
          configured: true,
          reachable: true,
          imagePresent: true,
          warnings: [],
          problem: null,
          network: { on: true, since: null, byName: null },
          machine: { memoryMb: 2048, totalMemoryMb: 0, imageHasContainers: true, containersSupported: true, guestCompose: false },
        },
      },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(AgentsPage, {
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    for (let i = 0; i < 4; i++) await flush()

    const trigger = wrapper.get('#agent-reasoning-effort')
    expect(trigger.text()).toContain('Medium')

    await chooseOption(trigger.element, 'High')
    await flushPromises()

    await wrapper.get('form#agent-form').trigger('submit')
    await vi.waitFor(() => {
      const put = stub.fetchMock.mock.calls.find(([url, init]) => String(url).endsWith('/api/agents/jules') && init?.method === 'PUT')
      expect(put).toBeDefined()
      const body = JSON.parse(String(put![1]?.body ?? '{}'))
      expect(body.defaultReasoningEffort).toBe('High')
    })

    wrapper.unmount()
  })
})
