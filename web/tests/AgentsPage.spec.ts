import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import AgentsPage from '@/features/admin/pages/AgentsPage.vue'
import { flush, stubApi } from './helpers'

const carlos = { id: 'carlos', displayName: 'Carlos', soul: '', provider: 'deepseek', model: 'deepseek-v4.1-flash' }

async function mountPage(models: { models: string[] | null; error?: string | null }) {
  const stub = stubApi({
    'GET /api/agents': { status: 200, body: [carlos] },
    'GET /api/admin/providers': { status: 200, body: ['deepseek'] },
    'GET /api/admin/providers/deepseek/models': { status: 200, body: models },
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
})
