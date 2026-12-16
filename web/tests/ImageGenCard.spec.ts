import { mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import ImageGenCard from '@/features/admin/components/ImageGenCard.vue'
import { keys } from '@/shared/query/keys'
import { chooseOption, flush, queryPlugin, stubApi, testQueryClient } from './helpers'

const TYPED_KEY = 'test-only-img-key-0123456789'

const offView = {
  kind: 'off',
  provider: null,
  url: null,
  model: null,
  defaultSize: '1024x1024',
  defaultQuality: 'auto',
  keySet: false,
  keyLast4: null,
  updatedAt: null,
  chatGptAvailable: false,
  usingChatGptDefault: false,
}

const openAiView = {
  kind: 'openai',
  provider: null,
  url: null,
  model: 'gpt-image-1',
  defaultSize: '1024x1024',
  defaultQuality: 'auto',
  keySet: true,
  keyLast4: '6789',
  updatedAt: '2026-12-06T00:00:00Z',
  chatGptAvailable: false,
  usingChatGptDefault: false,
}

const chatGptDefaultView = {
  kind: 'chatgpt-account',
  provider: null,
  url: null,
  model: 'gpt-image-2.5',
  defaultSize: '1024x1024',
  defaultQuality: 'auto',
  keySet: false,
  keyLast4: null,
  updatedAt: null,
  chatGptAvailable: true,
  usingChatGptDefault: true,
}

async function settle() {
  await flush()
}

async function mountCard(initialView: Record<string, unknown>, routes: Parameters<typeof stubApi>[0] = {}) {
  const currentView = { ...initialView }
  const stub = stubApi({
    'GET /api/admin/image-gen': { status: 200, body: currentView },
    'GET /api/admin/provider-settings': {
      status: 200,
      body: [{ name: 'openai', kind: 'openai-compatible', baseUrl: 'https://api.openai.com/v1', source: 'stored', keySet: true, keyLast4: '1234', keyUnreadable: false }],
    },
    'PUT /api/admin/image-gen': { status: 204 },
    ...routes,
  })
  const client = testQueryClient()
  const wrapper = mount(ImageGenCard, { global: { plugins: [queryPlugin(client)] }, attachTo: document.body })
  await settle()
  return { wrapper, client, currentView, ...stub }
}

const held = (client: ReturnType<typeof testQueryClient>) =>
  JSON.stringify({
    queries: client.getQueryCache().getAll().map((q) => ({ key: q.queryKey, state: q.state })),
    mutations: client.getMutationCache().getAll().map((m) => ({ key: m.options.mutationKey, state: m.state })),
  })

describe('ImageGenCard', () => {
  beforeEach(() => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    vi.spyOn(toast, 'error').mockImplementation(() => '')
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('saves_openai_setting_and_keeps_key_out_of_query_cache', async () => {
    const { wrapper, client, currentView, fetchMock } = await mountCard(offView)
    const invalidate = vi.spyOn(client, 'invalidateQueries')

    await wrapper.get('[data-capability-configure]').trigger('click')
    await settle()
    await chooseOption(wrapper.get('#image-gen-kind').element, 'OpenAI (GPT Image / DALL·E)')
    await wrapper.get('input#image-gen-key').setValue(TYPED_KEY)
    Object.assign(currentView, openAiView)
    await wrapper.get('form').trigger('submit')
    await settle()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(put).toBeDefined()
    expect(JSON.parse(put![1]!.body as string)).toEqual({
      kind: 'openai',
      provider: null,
      url: null,
      apiKey: TYPED_KEY,
      model: 'gpt-image-1',
      defaultSize: '1024x1024',
      defaultQuality: 'auto',
    })
    await wrapper.get('[data-capability-configure]').trigger('click')
    await settle()
    expect((wrapper.get('input#image-gen-key').element as HTMLInputElement).value).toBe('')
    expect(held(client)).not.toContain(TYPED_KEY)
    expect(invalidate).toHaveBeenCalledWith({ queryKey: keys.tools.root() })
    wrapper.unmount()
  })

  it('shows_masked_key_last4_and_runs_test_endpoint', async () => {
    const { wrapper, fetchMock } = await mountCard(openAiView, {
      'POST /api/admin/image-gen/test': {
        status: 200,
        body: { ok: true, statusCode: 200, latencyMs: 312, imageBytes: 2048, mediaType: 'image/png', error: null },
      },
    })

    await wrapper.get('[data-capability-configure]').trigger('click')
    await settle()
    const keyEl = wrapper.get('input#image-gen-key').element as HTMLInputElement
    expect(keyEl.value).toBe('')
    expect(keyEl.placeholder).toBe('•••• 6789')

    const testBtn = wrapper.findAll('button').find((b) => b.text().trim() === 'Test')!
    await testBtn.trigger('click')
    await settle()

    const post = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')
    expect(post).toBeDefined()
    expect(wrapper.get('[data-image-gen-test-result]').text()).toContain('Connected — generated 2 KB image/png in 312 ms.')
    wrapper.unmount()
  })

  it('turns_off_image_generation', async () => {
    const { wrapper, fetchMock } = await mountCard(openAiView)

    const offBtn = wrapper.findAll('button').find((b) => b.text().trim() === 'Turn off')!
    await offBtn.trigger('click')
    await settle()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(JSON.parse(put![1]!.body as string).kind).toBe('off')
    wrapper.unmount()
  })

  it('shows_chatgpt_default_note_and_turns_off_to_suppress', async () => {
    const { wrapper, fetchMock } = await mountCard(chatGptDefaultView)

    expect(wrapper.get('[data-chatgpt-default-note]').text()).toContain(
      'Automatically enabled via your linked ChatGPT account. Click Turn off to disable.',
    )

    const offBtn = wrapper.findAll('button').find((b) => b.text().trim() === 'Turn off')!
    await offBtn.trigger('click')
    await settle()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(JSON.parse(put![1]!.body as string).kind).toBe('off')
    wrapper.unmount()
  })

  it('disables_chatgpt_option_when_not_available', async () => {
    const { wrapper } = await mountCard(offView)
    await wrapper.get('[data-capability-configure]').trigger('click')
    await settle()
    expect(wrapper.text()).toContain('Link and sign in to a ChatGPT account under Providers to enable ChatGPT account image generation.')
    wrapper.unmount()
  })
})
