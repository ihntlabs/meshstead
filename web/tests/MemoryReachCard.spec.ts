import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import MemoryReachCard from '@/features/admin/components/MemoryReachCard.vue'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

const SAID = 'An agent uses what it learned only with people who could read where it was said.'
const EVERYONE = 'Anything people tell an agent can be used in any chat with anyone in this installation. Choose this only if no one here keeps things from each other.'

async function mountCard(everyone: boolean) {
  const stub = stubApi({
    'GET /api/admin/memory-reach': { status: 200, body: { everyone } },
    'PUT /api/admin/memory-reach': { status: 204 },
  })
  const wrapper = mount(MemoryReachCard, { global: { plugins: [queryPlugin(testQueryClient())] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

describe('MemoryReachCard', () => {
  it('shows both choices with their words and the current one chosen', async () => {
    const { wrapper } = await mountCard(false)
    expect(wrapper.text()).toContain('Memory reach')
    expect(wrapper.text()).toContain('Where it was said')
    expect(wrapper.text()).toContain(SAID)
    expect(wrapper.text()).toContain('Everyone here')
    expect(wrapper.text()).toContain(EVERYONE)
    expect((wrapper.get('input[value="said"]').element as HTMLInputElement).checked).toBe(true)
  })

  it('a cancelled choice leaves where it was said chosen and saves nothing', async () => {
    const { wrapper, fetchMock } = await mountCard(false)
    await wrapper.get('input[value="everyone"]').setValue(true)
    await flush()
    ;(document.body.querySelector('[data-cancel-everyone]') as HTMLButtonElement).click()
    for (let i = 0; i < 3; i++) await flush()
    expect((wrapper.get('input[value="said"]').element as HTMLInputElement).checked).toBe(true)
    expect(fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')).toHaveLength(0)
    wrapper.unmount()
  })

  it('asks before choosing everyone here, then saves it', async () => {
    const { wrapper, fetchMock } = await mountCard(false)
    await wrapper.get('input[value="everyone"]').setValue(true)
    await flush()
    const puts = () => fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')
    expect(puts()).toHaveLength(0)
    const confirm = document.body.querySelector('[data-confirm-everyone]') as HTMLButtonElement
    expect(document.body.querySelector('[role="dialog"]')?.textContent).toContain(EVERYONE)
    confirm.click()
    for (let i = 0; i < 3; i++) await flush()
    expect(puts()).toHaveLength(1)
    expect(JSON.parse(String(puts()[0][1]?.body))).toEqual({ everyone: true })
    wrapper.unmount()
  })
})
