import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import ProvidersPage from '@/features/admin/pages/ProvidersPage.vue'
import { chooseOption, flush, optionsOf, queryPlugin, stubApi, stubApiDeferred, testQueryClient } from './helpers'
import { keys } from '@/shared/query/keys'

const stored = { name: 'deepseek', kind: 'openai-compatible', baseUrl: 'https://api.deepseek.com/v1', source: 'stored', keySet: true, keyLast4: '7890', keyUnreadable: false }
const configured = { ...stored, name: 'local', source: 'config', keyLast4: null }

async function mountPage(providers: unknown[]) {
  const stub = stubApi({
    'GET /api/admin/provider-settings': { status: 200, body: providers },
    'PUT /api/admin/providers/deepseek': { status: 204 },
    'PUT /api/admin/providers/openrouter': { status: 204 },
    'PUT /api/admin/providers/anthropic': { status: 204 },
    'PUT /api/admin/providers/gemini': { status: 204 },
    'GET /api/admin/search': { status: 200, body: { kind: 'off', url: null, keySet: false, keyLast4: null } },
    'GET /api/admin/embeddings': { status: 200, body: { enabled: false, provider: null, model: null, source: 'off', updatedAt: null } },
    'GET /api/admin/providers': { status: 200, body: [] },
    'GET /api/admin/image-gen': { status: 200, body: { kind: 'off', provider: null, url: null, model: null, defaultSize: '1024x1024', defaultQuality: 'auto', keySet: false, keyLast4: null, updatedAt: null } },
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

type Wrapper = Awaited<ReturnType<typeof mountPage>>['wrapper']
const value = (wrapper: Wrapper, id: string) => (wrapper.get(`input#${id}`).element as HTMLInputElement).value
const pickKind = (wrapper: Wrapper, label: string) => chooseOption(wrapper.get('#provider-kind').element, label)
const button = (wrapper: Wrapper, label: string) => wrapper.findAll('button').find((b) => b.text().trim() === label)
const openEdit = async (wrapper: Wrapper, name: string) => {
  await wrapper.get(`[data-provider-card="${name}"] [data-edit-provider]`).trigger('click')
  await flush()
}
const openAdd = async (wrapper: Wrapper) => {
  await wrapper.get('[data-add-provider]').trigger('click')
  await flush()
}

describe('ProvidersPage', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('shows_the_last_four_and_never_a_key', async () => {
    const { wrapper } = await mountPage([stored])
    expect(wrapper.find('[data-provider-editor]').exists()).toBe(false)
    await openEdit(wrapper, 'deepseek')

    const key = wrapper.get('input#provider-key').element as HTMLInputElement
    expect(key.value).toBe('')
    expect(key.type).toBe('password')
    expect(key.placeholder).toBe('•••• 7890')
    expect(wrapper.text()).toContain('Leave empty to keep the current key.')
  })

  it('saving_sends_null_when_the_key_is_left_empty', async () => {
    const { wrapper, fetchMock } = await mountPage([stored])
    await openEdit(wrapper, 'deepseek')

    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(JSON.parse(put![1]!.body as string)).toEqual({ kind: 'openai-compatible', baseUrl: 'https://api.deepseek.com/v1', apiKey: null })
  })

  it('a_typed_key_is_sent_and_then_cleared', async () => {
    const { wrapper, fetchMock } = await mountPage([stored])
    await openEdit(wrapper, 'deepseek')

    await wrapper.get('input#provider-key').setValue('sk-new')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    const body = JSON.parse(put![1]!.body as string)
    expect(body.apiKey).toBe('sk-new')
    await openEdit(wrapper, 'deepseek')
    expect((wrapper.get('input#provider-key').element as HTMLInputElement).value).toBe('')
  })

  it('a_configured_provider_is_read_only', async () => {
    const { wrapper } = await mountPage([configured])
    await openEdit(wrapper, 'local')

    expect(wrapper.get('input#provider-base-url').attributes('disabled')).toBeDefined()
    expect(wrapper.get('input#provider-name').attributes('disabled')).toBeDefined()
    expect(wrapper.get('input#provider-key').attributes('disabled')).toBeDefined()
    expect(wrapper.findAll('button').find((b) => b.text() === 'Save provider')!.attributes('disabled')).toBeDefined()
    expect(wrapper.text()).toContain('Managed in server configuration.')
    expect(wrapper.findAll('button').some((b) => b.text() === 'Remove')).toBe(false)
  })

  it('removing_keeps_the_form_busy_until_the_request_settles', async () => {
    let listed = [stored]
    const { release } = stubApiDeferred(
      {
        get 'GET /api/admin/provider-settings'() { return { status: 200, body: listed } },
        'GET /api/admin/search': { status: 200, body: { kind: 'off', url: null, keySet: false, keyLast4: null } },
        'GET /api/admin/embeddings': { status: 200, body: { enabled: false, provider: null, model: null, source: 'off', updatedAt: null } },
        'GET /api/admin/providers': { status: 200, body: [] },
        'GET /api/admin/image-gen': { status: 200, body: { kind: 'off', provider: null, url: null, model: null, defaultSize: '1024x1024', defaultQuality: 'auto', keySet: false, keyLast4: null, updatedAt: null } },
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
    for (let i = 0; i < 4; i++) await flush()
    const confirmBtn = document.body.querySelector('[data-testid="confirm-remove-provider"]') as HTMLButtonElement
    expect(confirmBtn).toBeTruthy()
    confirmBtn.click()
    await flush()
    expect(remove.attributes('disabled')).toBeDefined()
    expect(confirmBtn.disabled).toBe(true)

    listed = []
    release({ status: 204 })
    for (let i = 0; i < 4; i++) await flush()
    expect(wrapper.findAll('button').some((b) => b.text() === 'Remove')).toBe(false)
    wrapper.unmount()
  })

  it('a_failed_first_load_shows_why_and_no_empty_state', async () => {
    stubApi({
      'GET /api/admin/provider-settings': { status: 500, body: { title: 'The list could not be read.' } },
      'GET /api/admin/search': { status: 200, body: { kind: 'off', url: null, keySet: false, keyLast4: null } },
    'GET /api/admin/embeddings': { status: 200, body: { enabled: false, provider: null, model: null, source: 'off', updatedAt: null } },
    'GET /api/admin/providers': { status: 200, body: [] },
    'GET /api/admin/image-gen': { status: 200, body: { kind: 'off', provider: null, url: null, model: null, defaultSize: '1024x1024', defaultQuality: 'auto', keySet: false, keyLast4: null, updatedAt: null } },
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

  it('a_preset_fills_the_name_and_address', async () => {
    const { wrapper } = await mountPage([])
    await pickKind(wrapper, 'OpenRouter')
    expect(value(wrapper, 'provider-name')).toBe('openrouter')
    expect(value(wrapper, 'provider-base-url')).toBe('https://openrouter.ai/api/v1')
    expect(wrapper.text()).toContain('Lowercase letters, digits and dashes, starting with a letter.')
  })

  it('a_typed_name_survives_a_change_of_preset', async () => {
    const { wrapper } = await mountPage([])
    await pickKind(wrapper, 'OpenRouter')
    await wrapper.get('input#provider-name').setValue('router')
    await pickKind(wrapper, 'Groq')
    expect(value(wrapper, 'provider-name')).toBe('router')
    expect(value(wrapper, 'provider-base-url')).toBe('https://api.groq.com/openai/v1')

    await pickKind(wrapper, 'Custom OpenAI-compatible')
    await wrapper.get('input#provider-name').setValue('mine')
    await pickKind(wrapper, 'OpenAI')
    expect(value(wrapper, 'provider-name')).toBe('mine') // a name typed under Custom is the person's too
  })

  it('changing_preset_clears_a_typed_key', async () => {
    const { wrapper } = await mountPage([])
    await pickKind(wrapper, 'OpenAI')
    await wrapper.get('input#provider-key').setValue('sk-for-openai-only')
    await pickKind(wrapper, 'OpenRouter')
    expect(value(wrapper, 'provider-key')).toBe('')
  })

  it('add_says_it_means_a_new_provider', async () => {
    const { wrapper, fetchMock } = await mountPage([])
    await pickKind(wrapper, 'OpenRouter')
    await wrapper.get('input#provider-key').setValue('sk-or-1234567890')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(String(put![0])).toContain('/api/admin/providers/openrouter')
    expect(JSON.parse(put![1]!.body as string)).toEqual({ kind: 'openai-compatible', baseUrl: 'https://openrouter.ai/api/v1', apiKey: 'sk-or-1234567890', create: true })
  })

  it('a_name_already_used_cannot_be_added', async () => {
    const { wrapper, fetchMock } = await mountPage([{ ...stored, name: 'DeepSeek' }]) // a configured name may differ in case
    await openAdd(wrapper)
    await pickKind(wrapper, 'DeepSeek')

    expect(wrapper.text()).toContain('A provider named deepseek already exists.')
    const submitBtn = wrapper.get('[data-provider-editor] button[type="submit"]')
    expect(submitBtn.attributes('disabled')).toBeDefined()
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(false)
  })

  it('a_local_preset_says_where_localhost_is', async () => {
    const { wrapper } = await mountPage([])
    await pickKind(wrapper, 'Ollama')
    expect(value(wrapper, 'provider-base-url')).toBe('http://localhost:11434/v1')
    expect(wrapper.text()).toContain('rather than localhost')
  })

  it('other_leaves_the_address_to_type', async () => {
    const { wrapper } = await mountPage([])
    await pickKind(wrapper, 'OpenAI')
    await pickKind(wrapper, 'Custom OpenAI-compatible')
    expect(value(wrapper, 'provider-base-url')).toBe('')
    expect(value(wrapper, 'provider-name')).toBe('')
  })

  it('the_chatgpt_choice_is_off_when_the_org_has_one', async () => {
    const chatgpt = { name: 'chatgpt', kind: 'chatgpt-account', baseUrl: null, source: 'stored', keySet: false, keyLast4: null, keyUnreadable: false,
      account: { email: 'person@example.test', plan: 'plus', needsSignIn: false } }
    const { wrapper } = await mountPage([chatgpt])
    await openAdd(wrapper)

    const options = await optionsOf(wrapper.get('#provider-kind').element)
    expect(options.find((o) => o.label === 'ChatGPT account (sign in)')!.disabled).toBe(true)
    expect(options.find((o) => o.label === 'OpenAI')!.disabled).toBe(false)
  })

  it('opens_from_a_cached_list', async () => {
    // A return visit: the list is already in the cache, so the page shows the summary card without auto-opening edit mode.
    stubApi({
      'GET /api/admin/provider-settings': { status: 200, body: [stored] },
      'GET /api/admin/search': { status: 200, body: { kind: 'off', url: null, keySet: false, keyLast4: null } },
    'GET /api/admin/embeddings': { status: 200, body: { enabled: false, provider: null, model: null, source: 'off', updatedAt: null } },
    'GET /api/admin/providers': { status: 200, body: [] },
    'GET /api/admin/image-gen': { status: 200, body: { kind: 'off', provider: null, url: null, model: null, defaultSize: '1024x1024', defaultQuality: 'auto', keySet: false, keyLast4: null, updatedAt: null } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const client = testQueryClient()
    client.setQueryData(keys.providers.all(), [stored])
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(ProvidersPage, { global: { plugins: [pinia, queryPlugin(client)] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('[data-provider-card="deepseek"]').exists()).toBe(true)
    expect(wrapper.find('[data-provider-editor]').exists()).toBe(false)
    await openEdit(wrapper, 'deepseek')
    expect(value(wrapper, 'provider-base-url')).toBe('https://api.deepseek.com/v1')
  })

  it('picking_the_same_kind_again_keeps_what_was_typed', async () => {
    const { wrapper } = await mountPage([])
    await pickKind(wrapper, 'OpenRouter')
    await wrapper.get('input#provider-base-url').setValue('https://openrouter.example/v1')
    await wrapper.get('input#provider-key').setValue('sk-or-1234567890')
    await pickKind(wrapper, 'OpenRouter')
    expect(value(wrapper, 'provider-base-url')).toBe('https://openrouter.example/v1')
    expect(value(wrapper, 'provider-key')).toBe('sk-or-1234567890')
  })

  it('a_new_chatgpt_sign_in_says_it_means_a_new_one', async () => {
    const { fetchMock } = stubApi({
      'GET /api/admin/provider-settings': { status: 200, body: [] },
      'POST /api/admin/providers/chatgpt/chatgpt-sign-in': { status: 200, body: { signInId: 's1', userCode: 'ABCD-1234', verificationUrl: 'https://auth.openai.com/codex/device', expiresAt: '2030-01-01T00:00:00Z' } },
      'GET /api/admin/search': { status: 200, body: { kind: 'off', url: null, keySet: false, keyLast4: null } },
    'GET /api/admin/embeddings': { status: 200, body: { enabled: false, provider: null, model: null, source: 'off', updatedAt: null } },
    'GET /api/admin/providers': { status: 200, body: [] },
    'GET /api/admin/image-gen': { status: 200, body: { kind: 'off', provider: null, url: null, model: null, defaultSize: '1024x1024', defaultQuality: 'auto', keySet: false, keyLast4: null, updatedAt: null } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(ProvidersPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()
    await pickKind(wrapper, 'ChatGPT account (sign in)')
    await button(wrapper, 'Sign in with ChatGPT')!.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const start = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')
    expect(String(start![0])).toBe('/api/admin/providers/chatgpt/chatgpt-sign-in?create=true')
    // While it waits, Add provider can't be opened over it.
    expect(wrapper.get('[data-add-provider]').attributes('disabled')).toBeDefined()
  })

  it('an_existing_provider_says_what_it_is', async () => {
    const { wrapper } = await mountPage([stored, { ...configured, name: 'echo', kind: 'echo', baseUrl: null }])
    await openEdit(wrapper, 'deepseek')
    expect(wrapper.get('[data-provider-kind]').text()).toBe('DeepSeek')
    await openEdit(wrapper, 'echo')
    expect(wrapper.get('[data-provider-kind]').text()).toBe('echo')
  })

  it('signs in with a device code', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    try {
      const chatgpt = { name: 'chatgpt', kind: 'chatgpt-account', baseUrl: null, source: 'stored', keySet: false, keyLast4: null, keyUnreadable: false,
        account: { email: 'person@example.test', plan: 'plus', needsSignIn: false } }
      let listed: unknown[] = []
      const { calls } = stubApi({
        get 'GET /api/admin/provider-settings'() { return { status: 200, body: listed } },
        'POST /api/admin/providers/chatgpt/chatgpt-sign-in': { status: 200, body: { signInId: 's1', userCode: 'ABCD-1234', verificationUrl: 'https://auth.openai.com/codex/device', expiresAt: '2030-01-01T00:00:00Z' } },
        'POST /api/admin/providers/chatgpt/chatgpt-sign-in/s1/check': { status: 200, body: { state: 'done' } },
        'GET /api/admin/search': { status: 200, body: { kind: 'off', url: null, keySet: false, keyLast4: null } },
        'GET /api/admin/embeddings': { status: 200, body: { enabled: false, provider: null, model: null, source: 'off', updatedAt: null } },
        'GET /api/admin/providers': { status: 200, body: [] },
        'GET /api/admin/image-gen': { status: 200, body: { kind: 'off', provider: null, url: null, model: null, defaultSize: '1024x1024', defaultQuality: 'auto', keySet: false, keyLast4: null, updatedAt: null } },
        'GET /api/rooms': { status: 200, body: [] },
        'GET /api/people': { status: 200, body: [] },
        'GET /api/agents': { status: 200, body: [] },
      })
      const pinia = createPinia()
      setActivePinia(pinia)
      const wrapper = mount(ProvidersPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
      for (let i = 0; i < 4; i++) await flush()

      await pickKind(wrapper, 'ChatGPT account (sign in)')
      expect(value(wrapper, 'provider-name')).toBe('chatgpt')
      await wrapper.findAll('button').find((b) => b.text() === 'Sign in with ChatGPT')!.trigger('click')
      for (let i = 0; i < 4; i++) await flush()

      expect(wrapper.text()).toContain('ABCD-1234')
      expect(wrapper.find('a[href="https://auth.openai.com/codex/device"]').exists()).toBe(true)
      expect(wrapper.text()).toContain('Waiting for approval')
      expect(wrapper.get('#provider-kind').attributes('disabled')).toBeDefined() // a pending sign-in can't be swapped for another draft
      expect(wrapper.get('input#provider-name').attributes('disabled')).toBeDefined()

      listed = [chatgpt]
      await vi.advanceTimersByTimeAsync(5000)
      for (let i = 0; i < 6; i++) await flush()

      expect(calls).toContain('POST /api/admin/providers/chatgpt/chatgpt-sign-in/s1/check')
      expect(wrapper.text()).toContain('Signed in as person@example.test · Plus')
      expect(wrapper.text()).not.toContain('Waiting for approval')
    } finally {
      vi.useRealTimers()
    }
  })

  it('shows a lost sign-in', async () => {
    const lost = { name: 'chatgpt', kind: 'chatgpt-account', baseUrl: null, source: 'stored', keySet: false, keyLast4: null, keyUnreadable: false,
      account: { email: 'person@example.test', plan: 'plus', needsSignIn: true } }
    const { wrapper } = await mountPage([lost])
    expect(wrapper.text()).toContain('Sign-in required')
    await openEdit(wrapper, 'chatgpt')

    expect(wrapper.text()).toContain('Signed out. Sign in again to keep using it.')
    expect(wrapper.findAll('button').some((b) => b.text() === 'Sign in again')).toBe(true)
    expect(wrapper.find('input#provider-key').exists()).toBe(false)
  })

  it('anthropic_preset_fills_and_submits_anthropic_kind', async () => {
    const { wrapper, fetchMock } = await mountPage([])
    await pickKind(wrapper, 'Anthropic')
    expect(value(wrapper, 'provider-name')).toBe('anthropic')
    expect(value(wrapper, 'provider-base-url')).toBe('https://api.anthropic.com')

    await wrapper.get('input#provider-key').setValue('sk-ant-1234567890')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(String(put![0])).toContain('/api/admin/providers/anthropic')
    expect(JSON.parse(put![1]!.body as string)).toEqual({
      kind: 'anthropic',
      baseUrl: 'https://api.anthropic.com',
      apiKey: 'sk-ant-1234567890',
      create: true,
    })
  })

  it('editing_an_anthropic_provider_keeps_its_kind_and_label', async () => {
    const anthropic = { name: 'anthropic', kind: 'anthropic', baseUrl: 'https://api.anthropic.com', source: 'stored', keySet: true, keyLast4: '7890', keyUnreadable: false }
    const { wrapper, fetchMock } = await mountPage([anthropic])
    await openEdit(wrapper, 'anthropic')

    expect(wrapper.get('[data-provider-kind]').text()).toBe('Anthropic')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(JSON.parse(put![1]!.body as string)).toEqual({
      kind: 'anthropic',
      baseUrl: 'https://api.anthropic.com',
      apiKey: null,
    })
  })

  it('gemini_preset_fills_and_submits_gemini_kind', async () => {
    const { wrapper, fetchMock } = await mountPage([])
    await pickKind(wrapper, 'Google Gemini')
    expect(value(wrapper, 'provider-name')).toBe('gemini')
    expect(value(wrapper, 'provider-base-url')).toBe('https://generativelanguage.googleapis.com')

    await wrapper.get('input#provider-key').setValue('AIzaSy-secret-key-1234')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(String(put![0])).toContain('/api/admin/providers/gemini')
    expect(JSON.parse(put![1]!.body as string)).toEqual({
      kind: 'gemini',
      baseUrl: 'https://generativelanguage.googleapis.com',
      apiKey: 'AIzaSy-secret-key-1234',
      create: true,
    })
  })

  it('editing_a_gemini_provider_keeps_its_kind_and_label', async () => {
    const gemini = { name: 'gemini', kind: 'gemini', baseUrl: 'https://generativelanguage.googleapis.com', source: 'stored', keySet: true, keyLast4: '1234', keyUnreadable: false }
    const { wrapper, fetchMock } = await mountPage([gemini])
    await openEdit(wrapper, 'gemini')

    expect(wrapper.get('[data-provider-kind]').text()).toBe('Google Gemini')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(JSON.parse(put![1]!.body as string)).toEqual({
      kind: 'gemini',
      baseUrl: 'https://generativelanguage.googleapis.com',
      apiKey: null,
    })
  })

  it('discovers_local_runtimes_and_fills_keyless_provider_form', async () => {
    const stub = stubApi({
      'GET /api/admin/provider-settings': { status: 200, body: [] },
      'POST /api/admin/providers/discover-local': {
        status: 200,
        body: {
          runtimes: [
            {
              kind: 'ollama',
              suggestedSlug: 'ollama',
              baseUrl: 'http://localhost:11434/v1',
              models: ['llama3.2:latest', 'qwen2.5:14b'],
            },
          ],
        },
      },
      'PUT /api/admin/providers/ollama': { status: 204 },
      'GET /api/admin/providers': { status: 200, body: [] },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(ProvidersPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()

    await wrapper.get('[data-discover-local]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-discovered-runtime="ollama"]').text()).toContain('llama3.2:latest')
    await wrapper.get('[data-use-local-runtime]').trigger('click')
    await flush()

    expect(value(wrapper, 'provider-name')).toBe('ollama')
    expect(value(wrapper, 'provider-base-url')).toBe('http://localhost:11434/v1')
    expect(value(wrapper, 'provider-key')).toBe('')

    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = stub.fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(String(put![0])).toContain('/api/admin/providers/ollama')
    expect(JSON.parse(put![1]!.body as string)).toEqual({
      kind: 'openai-compatible',
      baseUrl: 'http://localhost:11434/v1',
      apiKey: null,
      create: true,
    })
  })

  it('local_and_custom_presets_clarify_optional_api_key_and_lmstudio_container_url', async () => {
    const { wrapper } = await mountPage([])
    const discovery = wrapper.get('[data-local-discovery-card]')
    expect(discovery.text()).toContain('unauthenticated Ollama, LM Studio, or OpenAI-compatible runtimes')
    expect(discovery.text()).toContain('Add provider → Custom OpenAI-compatible')

    await pickKind(wrapper, 'LM Studio')
    expect(wrapper.text()).toContain('http://host.docker.internal:1234/v1')
    expect(wrapper.text()).toContain('Optional for unauthenticated local or LAN runtimes; enter a key if your server requires one.')

    await pickKind(wrapper, 'Custom OpenAI-compatible')
    expect(wrapper.text()).toContain('Optional for unauthenticated local or LAN runtimes; enter a key if your server requires one.')
  })
})
