import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import ProvidersPage from '@/features/admin/pages/ProvidersPage.vue'
import { flush, queryPlugin, stubApi, stubApiDeferred, testQueryClient } from './helpers'

const stored = { name: 'deepseek', kind: 'openai-compatible', baseUrl: 'https://api.deepseek.com/v1', source: 'stored', keySet: true, keyLast4: '7890', keyUnreadable: false }
const configured = { ...stored, name: 'local', source: 'config', keyLast4: null }

async function mountPage(providers: unknown[]) {
  const stub = stubApi({
    'GET /api/admin/provider-settings': { status: 200, body: providers },
    'PUT /api/admin/providers/deepseek': { status: 204 },
    'GET /api/admin/search': { status: 200, body: { kind: 'off', url: null, keySet: false, keyLast4: null } },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
  })
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(ProvidersPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

describe('ProvidersPage', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('shows_the_last_four_and_never_a_key', async () => {
    const { wrapper } = await mountPage([stored])

    const key = wrapper.get('input#provider-key').element as HTMLInputElement
    expect(key.value).toBe('')
    expect(key.type).toBe('password')
    expect(key.placeholder).toBe('•••• 7890')
    expect(wrapper.text()).toContain('Leave empty to keep the current key.')
  })

  it('saving_sends_null_when_the_key_is_left_empty', async () => {
    const { wrapper, fetchMock } = await mountPage([stored])

    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(JSON.parse(put![1]!.body as string)).toEqual({ kind: 'openai-compatible', baseUrl: 'https://api.deepseek.com/v1', apiKey: null })
  })

  it('a_typed_key_is_sent_and_then_cleared', async () => {
    const { wrapper, fetchMock } = await mountPage([stored])

    await wrapper.get('input#provider-key').setValue('sk-new')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    const body = JSON.parse(put![1]!.body as string)
    expect(body.apiKey).toBe('sk-new')
    expect((wrapper.get('input#provider-key').element as HTMLInputElement).value).toBe('')
  })

  it('a_configured_provider_is_read_only', async () => {
    const { wrapper } = await mountPage([configured])

    expect(wrapper.get('input#provider-base-url').attributes('disabled')).toBeDefined()
    expect(wrapper.get('input#provider-name').attributes('disabled')).toBeDefined()
    expect(wrapper.get('input#provider-key').attributes('disabled')).toBeDefined()
    expect(wrapper.findAll('button').find((b) => b.text() === 'Save provider')!.attributes('disabled')).toBeDefined()
    expect(wrapper.text()).toContain("Set in the server's configuration. Change it there.")
    expect(wrapper.findAll('button').some((b) => b.text() === 'Remove')).toBe(false)
  })

  it('removing_keeps_the_form_busy_until_the_request_settles', async () => {
    const { release } = stubApiDeferred(
      {
        'GET /api/admin/provider-settings': { status: 200, body: [stored] },
        'GET /api/admin/search': { status: 200, body: { kind: 'off', url: null, keySet: false, keyLast4: null } },
        'GET /api/rooms': { status: 200, body: [] },
        'GET /api/people': { status: 200, body: [] },
        'GET /api/agents': { status: 200, body: [] },
      },
      'DELETE /api/admin/providers/deepseek',
    )
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(ProvidersPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()

    const remove = wrapper.findAll('button').find((b) => b.text() === 'Remove')!
    await remove.trigger('click')
    await flush()
    expect(remove.attributes('disabled')).toBeDefined()

    release({ status: 204 })
    for (let i = 0; i < 4; i++) await flush()
    expect(wrapper.findAll('button').some((b) => b.text() === 'Remove')).toBe(false)
  })

  it('the_web_search_card_sits_under_the_providers', async () => {
    const { wrapper } = await mountPage([stored])

    const providers = wrapper.get('input#provider-key').element
    const search = wrapper.get('#search-kind').element
    expect(providers.compareDocumentPosition(search) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    expect(wrapper.text()).toContain('Web search')
    // The providers page's own error line is not the search card's: a provider's failed load says nothing about search.
    expect(wrapper.find('[data-error]').exists()).toBe(false)
  })

  it('a_failed_first_load_shows_why_and_no_empty_state', async () => {
    stubApi({
      'GET /api/admin/provider-settings': { status: 500, body: { title: 'The list could not be read.' } },
      'GET /api/admin/search': { status: 200, body: { kind: 'off', url: null, keySet: false, keyLast4: null } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(ProvidersPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-error]').text()).toBe('The list could not be read.')
    expect(wrapper.text()).not.toContain('deepseek') // no provider chip, not an empty list dressed up as loaded
  })
})
