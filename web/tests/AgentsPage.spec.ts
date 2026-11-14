import { mount, flushPromises } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import AgentsPage from '@/features/admin/pages/AgentsPage.vue'
import { useChat } from '@/features/chat/store'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

const carlos = { id: 'carlos', displayName: 'Carlos', role: 'Finds things out.', soul: '', provider: 'deepseek', model: 'deepseek-v4.1-flash', tools: ['web_fetch'], contextWindow: 64000, commandSeconds: 45 }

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
    'GET /api/admin/soul-templates': { status: 200, body: [{ id: 'coder', title: 'Coder', summary: 'Writes and runs code.', suggestedTools: [], soul: 'You write careful code.' }] },
    'GET /api/agents/carlos/platform-prompt': { status: 200, body: { nameLine: 'You are Carlos.', blocks: [], tailExample: '', listeningExample: '' } },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
  })
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(AgentsPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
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

  it('a_new_agent_is_created_not_updated', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })
    fetchMock.mockImplementation(async (url: RequestInfo | URL, init?: RequestInit) =>
      init?.method === 'POST' && String(url) === '/api/agents' ? new Response(null, { status: 201 }) : new Response(JSON.stringify([carlos]), { status: 200, headers: { 'Content-Type': 'application/json' } }),
    )
    await wrapper.findAll('button').find((b) => b.text().includes('New agent'))!.trigger('click')
    await flush()
    await wrapper.get('input#agent-id').setValue('ada')
    await wrapper.get('form').trigger('submit')
    await flush()

    const calls = fetchMock.mock.calls.map(([url, init]) => `${init?.method ?? 'GET'} ${url}`)
    expect(calls).toContain('POST /api/agents')
    expect(calls.some((c) => c.startsWith('PUT '))).toBe(false)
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

  it('an_agents_role_is_shown_when_editing', async () => {
    const { wrapper } = await mountPage({ models: null })

    expect((wrapper.get('input#agent-role').element as HTMLInputElement).value).toBe('Finds things out.')
    expect(wrapper.get('label[for=agent-role]').text()).toBe('Role (one line)')
    expect(wrapper.get('input#agent-role').attributes('maxlength')).toBe('160')
    expect(wrapper.text()).toContain(
      'What this agent is for. Other agents in a shared room are told it, and people there may hear it from them. Leave empty if it has no set role.',
    )
    // One line: an input, not a textarea.
    expect(wrapper.get('#agent-role').element.tagName).toBe('INPUT')
  })

  it('a_role_is_sent_on_create_and_update', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })
    const lastWith = (method: string) => fetchMock.mock.calls.filter(([, init]) => init?.method === method).at(-1)!

    // The page does not trim: the server does.
    await wrapper.get('input#agent-role').setValue('  Reads the docs.  ')
    await wrapper.get('form').trigger('submit')
    await flush()
    expect(JSON.parse(lastWith('PUT')[1]!.body as string).role).toBe('  Reads the docs.  ')

    fetchMock.mockImplementation(async (url: RequestInfo | URL, init?: RequestInit) =>
      init?.method === 'POST' && String(url) === '/api/agents' ? new Response(null, { status: 201 }) : new Response(JSON.stringify([carlos]), { status: 200, headers: { 'Content-Type': 'application/json' } }),
    )
    await wrapper.findAll('button').find((b) => b.text().includes('New agent'))!.trigger('click')
    await flush()
    expect((wrapper.get('input#agent-role').element as HTMLInputElement).value).toBe('')
    await wrapper.get('input#agent-id').setValue('ada')
    await wrapper.get('input#agent-role').setValue('  Keeps the lists.  ')
    await wrapper.get('form').trigger('submit')
    await flush()
    expect(JSON.parse(lastWith('POST')[1]!.body as string).role).toBe('  Keeps the lists.  ')
  })

  it('saving_an_agent_edited_for_another_reason_keeps_its_role', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })

    // Only the context window is touched; the role is not.
    await wrapper.get('input#agent-context-window').setValue('48000')
    await wrapper.get('form').trigger('submit')
    await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    const body = JSON.parse(put![1]!.body as string)
    expect(body.contextWindow).toBe(48000)
    expect(body.role).toBe('Finds things out.')
  })

  it('an_agent_with_no_role_in_the_list_is_saved_with_an_empty_one', async () => {
    const { role: _role, ...noRole } = carlos
    stubApi({
      'GET /api/agents': { status: 200, body: [noRole] },
      'GET /api/admin/providers': { status: 200, body: ['deepseek'] },
      'GET /api/admin/providers/deepseek/models': { status: 200, body: { models: null } },
      'GET /api/admin/tools': { status: 200, body: [] },
      'GET /api/admin/soul-templates': { status: 200, body: [] },
      'GET /api/agents/carlos/platform-prompt': { status: 200, body: { nameLine: '', blocks: [], tailExample: '', listeningExample: '' } },
      'PUT /api/agents/carlos': { status: 204 },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
    })
    const fetchMock = vi.mocked(globalThis.fetch)
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(AgentsPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()

    expect((wrapper.get('input#agent-role').element as HTMLInputElement).value).toBe('')
    await wrapper.get('form').trigger('submit')
    await flush()
    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(JSON.parse(put![1]!.body as string).role).toBe('')
  })

  it('a_role_the_server_refuses_shows_its_message', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })
    fetchMock.mockImplementation(async (_url: RequestInfo | URL, init?: RequestInit) =>
      init?.method === 'PUT'
        ? new Response(JSON.stringify({ title: 'A role is one line of up to 160 characters.' }), { status: 400, headers: { 'Content-Type': 'application/problem+json' } })
        : new Response(JSON.stringify([carlos]), { status: 200, headers: { 'Content-Type': 'application/json' } }),
    )

    await wrapper.get('form').trigger('submit')
    await flush()
    await flush()

    expect(wrapper.get('[data-error]').text()).toBe('A role is one line of up to 160 characters.')
  })

  it('picking_a_template_fills_a_blank_role_and_keeps_a_written_one', async () => {
    const { wrapper } = await mountPage({ models: null })
    const role = () => (wrapper.get('input#agent-role').element as HTMLInputElement).value
    const useCoder = async () => {
      await wrapper.get('[data-use-soul]').trigger('click')
      await flush()
    }
    const confirmReplace = async () => {
      // When the persona is written, the picker asks first; the dialog teleports to the body.
      const button = document.querySelector('[data-replace]') as HTMLButtonElement | null
      button?.click()
      await flush()
      return button
    }

    // A written role is kept. (The persona is empty here, so the first pick applies without asking.)
    expect(role()).toBe('Finds things out.')
    await useCoder()
    await confirmReplace()
    expect(role()).toBe('Finds things out.')

    // A role of only spaces counts as blank and is filled with the template's summary. The persona is written by now, so the picker asks.
    await wrapper.get('input#agent-role').setValue('   ')
    await useCoder()
    expect(await confirmReplace()).not.toBeNull()
    expect(role()).toBe('Writes and runs code.')
  })

  it('a_failed_first_load_shows_why_and_no_empty_state', async () => {
    stubApi({
      'GET /api/agents': { status: 500, body: { title: 'The list could not be read.' } },
      'GET /api/admin/providers': { status: 200, body: ['deepseek'] },
      'GET /api/admin/tools': { status: 200, body: [] },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    // The app shell loads this same directory itself; give it one already so only the page's load can fail.
    useChat().rooms = [{ id: 'r0', kind: 'Private', name: 'A room', agents: [], people: [], owner: null, canManage: false, archivedAt: null, archivedBy: null }]
    const wrapper = mount(AgentsPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-error]').text()).toBe('The list could not be read.')
    expect(wrapper.text()).not.toContain(carlos.displayName) // no agent chip, not an empty list dressed up as loaded
  })
})
