import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import type { Memory } from '@/features/settings/memoriesApi'
import MemoriesPage from '@/features/settings/pages/MemoriesPage.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []
const truck: Memory = { id: 'm1', text: 'Jeff drives a blue truck', agent: 'jules', at: '2026-11-25T12:00:00Z' }

async function mountPage(memories: Memory[], extra: Record<string, Route> = {}) {
  const stub = stubApi({
    'GET /api/me/memories': { status: 200, body: memories },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    ...extra,
  })
  setActivePinia(createPinia())
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:all(.*)*', component: { template: '<div />' } }] })
  const wrapper = mount(MemoriesPage, { global: { plugins: [router, queryPlugin(testQueryClient())] }, attachTo: document.body })
  mounted.push(wrapper)
  await flush()
  return { wrapper, stub }
}

afterEach(() => mounted.splice(0).forEach((w) => w.unmount()))

describe('the memory page', () => {
  it('lists what is remembered', async () => {
    const { wrapper } = await mountPage([truck])
    expect(wrapper.find('[data-memory]').text()).toContain('Jeff drives a blue truck')
  })

  it('says so when there is nothing', async () => {
    const { wrapper } = await mountPage([])
    expect(wrapper.find('[data-empty]').exists()).toBe(true)
  })

  it('saves an edit', async () => {
    const { wrapper, stub } = await mountPage([truck], { 'PUT /api/me/memories/m1': { status: 200, body: { ...truck, text: 'A red truck' } } })
    await wrapper.find('[data-edit]').trigger('click')
    await wrapper.find('input[aria-label="Memory"]').setValue('A red truck')
    await wrapper.find('form').trigger('submit')
    await flush()
    expect(stub.calls).toContain('PUT /api/me/memories/m1')
  })

  it('asks before it forgets', async () => {
    const { wrapper, stub } = await mountPage([truck], { 'DELETE /api/me/memories/m1': { status: 200, body: undefined } })
    await wrapper.find('[data-forget]').trigger('click')
    await flush()
    expect(stub.calls).not.toContain('DELETE /api/me/memories/m1')
    document.querySelector<HTMLElement>('[data-confirm]')!.click()
    await flush()
    expect(stub.calls).toContain('DELETE /api/me/memories/m1')
  })
})
