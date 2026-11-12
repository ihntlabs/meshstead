import { mount, flushPromises } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import AgentsPage from '@/features/admin/pages/AgentsPage.vue'
import { flush, stubApi } from './helpers'

const carlos = { id: 'carlos', displayName: 'Carlos', soul: '', provider: 'deepseek', model: 'deepseek-v4.1-flash', tools: ['web_fetch'], contextWindow: 64000, commandSeconds: 45 }

async function mountPage(models: { models: string[] | null; error?: string | null }) {
  const stub = stubApi({
    'GET /api/agents': { status: 200, body: [carlos] },
    'GET /api/admin/providers': { status: 200, body: ['deepseek'] },
    'GET /api/admin/providers/deepseek/models': { status: 200, body: models },
    'GET /api/admin/tools': {
      status: 200,
      body: [
        { name: 'web_fetch', description: 'Read a web page.', effect: 'Read' },
        { name: 'list_clear', description: 'Delete a list.', effect: 'Destructive' },
      ],
    },
    'PUT /api/agents/carlos': { status: 204 },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
  })
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(AgentsPage, { global: { plugins: [pinia] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

describe('AgentsPage', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('offers_the_providers_models_and_flags_one_it_does_not_offer', async () => {
    const { wrapper, calls } = await mountPage({ models: ['deepseek-flash', 'deepseek-v4-pro'] })

    expect(calls).toContain('GET /api/admin/providers/deepseek/models')
    expect(wrapper.find('input#agent-model').exists()).toBe(false) // a choice, not free text
    expect(wrapper.text()).toContain("deepseek doesn't offer deepseek-v4.1-flash")
  })

  it('falls_back_to_typing_when_the_provider_cannot_be_asked', async () => {
    const { wrapper } = await mountPage({ models: null, error: 'HTTP 401: Your api key is invalid' })

    expect((wrapper.get('input#agent-model').element as HTMLInputElement).value).toBe('deepseek-v4.1-flash')
    expect(wrapper.text()).toContain('HTTP 401: Your api key is invalid')
  })

  it('ticks_the_agents_tools_and_saves_them_sorted', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })

    expect((wrapper.get('input#agent-tool-web_fetch').element as HTMLInputElement).checked).toBe(true)
    expect((wrapper.get('input#agent-tool-list_clear').element as HTMLInputElement).checked).toBe(false)
    await wrapper.get('input#agent-tool-list_clear').trigger('change')

    await wrapper.get('form').trigger('submit')
    await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    const body = JSON.parse(put![1]!.body as string)
    expect(body.tools).toEqual(['list_clear', 'web_fetch'])
    expect(body.contextWindow).toBe(64000)
    expect(wrapper.text()).toContain('asks first')
  })

  it('an_empty_context_window_is_sent_as_null', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })

    await wrapper.get('input#agent-context-window').setValue('')
    await wrapper.get('form').trigger('submit')
    await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    const body = JSON.parse(put![1]!.body as string)
    expect(body.contextWindow).toBeNull()
  })

  it('command_time_is_sent_when_set_and_null_when_empty', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })
    const lastPut = () => fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT').at(-1)!

    await wrapper.get('[data-command-seconds]').setValue('300')
    await wrapper.get('form').trigger('submit')
    await flush()
    let body = JSON.parse(lastPut()[1]!.body as string)
    expect(body.commandSeconds).toBe(300)

    await wrapper.get('[data-command-seconds]').setValue('')
    await wrapper.get('form').trigger('submit')
    await flush()
    body = JSON.parse(lastPut()[1]!.body as string)
    expect(body.commandSeconds).toBeNull()
  })

  it('a_command_time_outside_30_to_600_cannot_be_saved', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })

    for (const bad of ['29', '601']) {
      await wrapper.get('[data-command-seconds]').setValue(bad)
      expect(wrapper.text()).toContain('Between 30 and 600.')
      expect((wrapper.get('button[type=submit]').element as HTMLButtonElement).disabled).toBe(true)
    }
    // Submitting anyway (Enter in a field) still saves nothing.
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(false)

    await wrapper.get('[data-command-seconds]').setValue('300')
    expect(wrapper.text()).not.toContain('Between 30 and 600.')
    expect((wrapper.get('button[type=submit]').element as HTMLButtonElement).disabled).toBe(false)
  })

  it('an_agents_command_time_is_shown_when_editing', async () => {
    const { wrapper } = await mountPage({ models: null })

    expect((wrapper.get('[data-command-seconds]').element as HTMLInputElement).value).toBe('45')
  })
})
