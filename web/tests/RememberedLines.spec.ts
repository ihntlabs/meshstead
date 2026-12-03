import { mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import type { RememberedItem } from '@/features/chat/api'
import RememberedLines from '@/features/chat/components/RememberedLines.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []
const finn: RememberedItem = { kind: 'learned', id: 'l1', agent: 'jules', text: 'Finn turns 4', at: '2026-11-30T12:00:00Z' }

async function mountLines(items: RememberedItem[], extra: Record<string, Route> = {}) {
  const stub = stubApi({
    'GET /api/threads/t1/remembered': { status: 200, body: items },
    'GET /api/agents': {
      status: 200,
      body: [
        { id: 'jules', displayName: 'Jules' },
        { id: 'bill', displayName: 'Bill' },
        { id: 'scout', displayName: 'Scout' },
        { id: 'nova', displayName: 'Nova' },
      ],
    },
    ...extra,
  })
  const wrapper = mount(RememberedLines, { props: { threadId: 't1' }, global: { plugins: [queryPlugin(testQueryClient())] } })
  mounted.push(wrapper)
  await flush()
  await flush()
  return { wrapper, stub }
}

afterEach(() => mounted.splice(0).forEach((w) => w.unmount()))

describe('the remembered lines', () => {
  it('says what was remembered', async () => {
    const { wrapper } = await mountLines([finn])
    expect(wrapper.find('[data-remembered]').text()).toBe('Jules remembered: Finn turns 4')
    expect(wrapper.find('[data-remembered-toggle]').exists()).toBe(false)
  })

  it('collapses multiple remembered items from one agent behind a toggle', async () => {
    const { wrapper } = await mountLines([
      finn,
      { kind: 'learned', id: 'l2', agent: 'jules', text: 'Jeff likes espresso', at: '2026-11-30T12:01:00Z' },
    ])

    const toggle = wrapper.get('[data-remembered-toggle]')
    expect(toggle.text()).toBe('Jules remembered 2 things')
    expect(toggle.attributes('aria-expanded')).toBe('false')
    expect(wrapper.findAll('[data-remembered]')).toHaveLength(0)

    await toggle.trigger('click')
    expect(toggle.attributes('aria-expanded')).toBe('true')
    expect(wrapper.findAll('[data-remembered]').map((w) => w.text())).toEqual([
      'Jules remembered: Finn turns 4',
      'Jules remembered: Jeff likes espresso',
    ])

    await toggle.trigger('click')
    expect(toggle.attributes('aria-expanded')).toBe('false')
    expect(wrapper.findAll('[data-remembered]')).toHaveLength(0)
  })

  it('summarizes multiple agents in order and handles 3+ agents cleanly', async () => {
    const { wrapper: two } = await mountLines([
      { kind: 'learned', id: 'b1', agent: 'bill', text: 'Note 1', at: '2026-11-30T12:00:00Z' },
      { kind: 'learned', id: 'b2', agent: 'bill', text: 'Note 2', at: '2026-11-30T12:01:00Z' },
      { kind: 'learned', id: 's1', agent: 'scout', text: 'Note 3', at: '2026-11-30T12:02:00Z' },
    ])
    expect(two.get('[data-remembered-toggle]').text()).toBe('Bill and Scout remembered 3 things')

    const { wrapper: three } = await mountLines([
      { kind: 'learned', id: 'b1', agent: 'bill', text: 'Note 1', at: '2026-11-30T12:00:00Z' },
      { kind: 'learned', id: 's1', agent: 'scout', text: 'Note 2', at: '2026-11-30T12:01:00Z' },
      { kind: 'learned', id: 'n1', agent: 'nova', text: 'Note 3', at: '2026-11-30T12:02:00Z' },
    ])
    expect(three.get('[data-remembered-toggle]').text()).toBe('Bill, Scout, and 1 other remembered 3 things')
  })
})
