import { mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import EmbeddingsCard from '@/features/admin/components/EmbeddingsCard.vue'
import { flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

async function mountCard(routes: Record<string, Route> = {}) {
  const stub = stubApi({
    'GET /api/admin/embeddings': {
      status: 200,
      body: { enabled: false, provider: null, model: null, source: 'off', updatedAt: null },
    },
    'GET /api/admin/provider-settings': {
      status: 200,
      body: [
        { name: 'ollama', kind: 'openai-compatible', baseUrl: 'http://localhost:11434/v1', source: 'stored', keySet: false, keyLast4: null, keyUnreadable: false },
        { name: 'anthropic', kind: 'anthropic', baseUrl: 'https://api.anthropic.com', source: 'stored', keySet: true, keyLast4: '1234', keyUnreadable: false },
      ],
    },
    'PUT /api/admin/embeddings': { status: 204 },
    'POST /api/admin/embeddings/test': {
      status: 200,
      body: { ok: true, dimensions: 768, key: 'ollama/nomic-embed-text/768', latencyMs: 18, error: null },
    },
    'POST /api/admin/embeddings/reembed': {
      status: 200,
      body: { collectionsQueued: 2, documentsQueued: 14 },
    },
    ...routes,
  })
  const wrapper = mount(EmbeddingsCard, {
    attachTo: document.body,
    global: { plugins: [queryPlugin(testQueryClient())] },
  })
  await flush()
  await flush()
  return { wrapper, ...stub }
}

describe('EmbeddingsCard', () => {
  beforeEach(() => {
    Element.prototype.hasPointerCapture ??= () => false
    Element.prototype.scrollIntoView ??= () => {}
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    vi.spyOn(toast, 'error').mockImplementation(() => '')
  })

  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  it('shows Full-Text Only when disabled and allows configuring, testing, and saving an OpenAI-compatible provider', async () => {
    const { wrapper, fetchMock } = await mountCard()
    expect(wrapper.text()).toContain('Full-Text Only')
    expect(wrapper.find('form').exists()).toBe(false)

    await wrapper.get('[data-capability-configure]').trigger('click')
    await flush()
    await wrapper.get('#embeddings-model').setValue('nomic-embed-text')

    const testBtn = wrapper.findAll('button').find((b) => b.text() === 'Test')!
    await testBtn.trigger('click')
    await flush()
    expect(wrapper.text()).toContain('768 dimensions')

    await wrapper.get('form').trigger('submit')
    await flush()

    const puts = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')
    expect(puts).toHaveLength(1)
    expect(JSON.parse(puts[0]![1]!.body as string)).toEqual({
      enabled: true,
      provider: 'ollama',
      model: 'nomic-embed-text',
    })
    expect(toast.success).toHaveBeenCalledWith('Embeddings saved.')
  })

  it('shows Hybrid badge and re-embed all knowledge button when enabled', async () => {
    const { wrapper, fetchMock } = await mountCard({
      'GET /api/admin/embeddings': {
        status: 200,
        body: { enabled: true, provider: 'ollama', model: 'nomic-embed-text', source: 'stored', updatedAt: null },
      },
    })
    expect(wrapper.text()).toContain('Hybrid (FTS + Vector)')
    const reembedBtn = wrapper.findAll('button').find((b) => b.text().includes('Re-embed all knowledge'))!
    await reembedBtn.trigger('click')
    await flush()

    const posts = fetchMock.mock.calls.filter(([url, init]) => String(url).endsWith('/reembed') && init?.method === 'POST')
    expect(posts).toHaveLength(1)
    expect(toast.success).toHaveBeenCalledWith('Queued 14 documents across 2 collections.')
  })
})
