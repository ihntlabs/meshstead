import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import UsagePage from '@/features/admin/pages/UsagePage.vue'
import { flush, type Route, stubApi } from './helpers'

async function mountPage(rows: unknown) {
  const stub = stubApi({
    'GET /api/admin/usage': { status: 200, body: rows },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
  } satisfies Record<string, Route>)
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(UsagePage, { global: { plugins: [pinia] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

describe('UsagePage', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('shows_each_row_and_a_total', async () => {
    const { wrapper } = await mountPage([
      { day: '2026-11-10', agent: 'jules', provider: 'deepseek', model: 'deepseek-flash', calls: 3, inputTokens: 1200, outputTokens: 300, cachedInputTokens: 1000 },
      { day: '2026-11-09', agent: 'jules', provider: 'deepseek', model: 'deepseek-flash', calls: 2, inputTokens: 300, outputTokens: 50, cachedInputTokens: 0 },
    ])

    expect(wrapper.findAll('tr[data-row]')).toHaveLength(2)
    const first = wrapper.findAll('tr[data-row]')[0]!.text()
    expect(first).toContain('2026-11-10')
    expect(first).toContain('deepseek / deepseek-flash')
    expect(first).toContain('1,200')
    const total = wrapper.get('tr[data-total]').text()
    expect(total).toContain('Total')
    expect(total).toContain('5')
    expect(total).toContain('1,500')
    expect(total).toContain('350')
    expect(total).toContain('1,000')
  })

  it('says_so_when_there_is_nothing', async () => {
    const { wrapper } = await mountPage([])

    expect(wrapper.text()).toContain('No model calls in the last 30 days.')
    expect(wrapper.find('table').exists()).toBe(false)
  })
})
