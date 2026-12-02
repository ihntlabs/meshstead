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
  it('says what was remembered', async () => {
    const { wrapper } = await mountLines([finn])
    expect(wrapper.find('[data-remembered]').text()).toBe('Jules remembered: Finn turns 4')
  })
})
