import { mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import type { RememberedItem } from '@/features/chat/api'
import RememberedLines from '@/features/chat/components/RememberedLines.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []
const finn: RememberedItem = { kind: 'learned', id: 'l1', agent: 'jules', text: 'Finn turns 4', basic: true, at: '2026-11-30T12:00:00Z', canMark: true }

async function mountLines(items: RememberedItem[], extra: Record<string, Route> = {}) {
  const stub = stubApi({
    'GET /api/threads/t1/remembered': { status: 200, body: items },
    'GET /api/agents': { status: 200, body: [{ id: 'jules', displayName: 'Jules' }] },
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
  it('says what was remembered, and its person can keep it private', async () => {
    const { wrapper, stub } = await mountLines([finn], { 'PUT /api/me/known/l1/basic': { status: 204 } })
    expect(wrapper.find('[data-remembered]').text()).toContain('Jules remembered: Finn turns 4 (shared in your rooms)')
    const button = wrapper.find('[data-remembered] button')
    expect(button.text()).toBe('Keep private')
    await button.trigger('click')
    await flush()
    const put = stub.fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(JSON.parse(put![1]!.body as string)).toEqual({ basic: false })
  })

  it('reads a private one as private, with the way to share it', async () => {
    const { wrapper } = await mountLines([{ ...finn, basic: false }])
    expect(wrapper.find('[data-remembered]').text()).toContain('Jules remembered: Finn turns 4 (private)')
    expect(wrapper.find('[data-remembered] button').text()).toBe('Share in my rooms')
  })

  it('labels and offers nothing for what is not a person\'s own', async () => {
    const { wrapper } = await mountLines([{ ...finn, basic: null, canMark: false }])
    expect(wrapper.find('[data-remembered]').text()).toBe('Jules remembered: Finn turns 4')
    expect(wrapper.find('[data-remembered] button').exists()).toBe(false)
  })
})
