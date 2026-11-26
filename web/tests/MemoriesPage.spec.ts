import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import type { KnownItem, LearnedMemory, Memory } from '@/features/settings/memoriesApi'
import MemoriesPage from '@/features/settings/pages/MemoriesPage.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []
const truck: Memory = { id: 'm1', text: 'Jeff drives a blue truck', agent: 'jules', allAgents: false, at: '2026-11-25T12:00:00Z' }
const privateLearned: LearnedMemory = {
  id: 'l1',
  text: 'Ella starts college in August.',
  agent: 'jules',
  at: '2026-11-25T12:00:00Z',
  from: { kind: 'private', roomId: 'r-priv', roomName: 'Private', threadId: 't-priv' },
}
const roomLearned: LearnedMemory = {
  id: 'l2',
  text: 'Team deploys on Tuesdays.',
  agent: 'jules',
  at: '2026-11-25T13:00:00Z',
  from: { kind: 'room', roomId: 'r-fam', roomName: 'Family', threadId: 't-fam' },
}

/** The one list the page reads: notes first, then learned facts, as the server would merge them. */
const knownOf = (memories: Memory[], learned: LearnedMemory[]): KnownItem[] => [
  ...memories.map((m) => ({ kind: 'note' as const, id: m.id, text: m.text, agent: m.agent, allAgents: m.allAgents, at: m.at, from: null })),
  ...learned.map((l) => ({ kind: 'learned' as const, id: l.id, text: l.text, agent: l.agent, allAgents: false, at: l.at, from: l.from })),
]

async function mountPage(memories: Memory[], extra: Record<string, Route> = {}, learned: LearnedMemory[] = [], next: string | null = null) {
  const routes: Record<string, Route> = {
    'GET /api/me/known': { status: 200, body: { items: knownOf(memories, learned), next } },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [{ id: 'jules', displayName: 'Jules' }] },
    ...extra,
  }
  const stub = stubApi(routes)
  setActivePinia(createPinia())
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:all(.*)*', component: { template: '<div />' } }] })
  const wrapper = mount(MemoriesPage, { global: { plugins: [router, queryPlugin(testQueryClient())] }, attachTo: document.body })
  mounted.push(wrapper)
  await flush()
  return { wrapper, stub, routes }
}

afterEach(() => mounted.splice(0).forEach((w) => w.unmount()))

describe('the memory page', () => {
  it('lists what is remembered', async () => {
    const { wrapper } = await mountPage([truck])
    expect(wrapper.find('[data-memory]').text()).toContain('Jeff drives a blue truck')
  })

  it('says so when there is nothing', async () => {
    const { wrapper } = await mountPage([])
    expect(wrapper.find('[data-empty]').text()).toContain('Nothing yet. Agents learn from your chats after they go quiet.')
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

  it('says which agents use each memory', async () => {
    const { wrapper } = await mountPage([truck, { ...truck, id: 'm2', allAgents: true }, { ...truck, id: 'm3', agent: '' }])
    const rows = wrapper.findAll('[data-memory]').map((row) => row.find('[data-who]').text())
    expect(rows[0]).toContain('Only Jules')
    expect(rows[1]).toContain('All my agents')
    expect(rows[2]).toContain('No agent')
  })

  it('gives a memory to all my agents, and sends no words with it', async () => {
    const { wrapper, stub } = await mountPage([truck], { 'PUT /api/me/memories/m1': { status: 200, body: { ...truck, allAgents: true } } })
    await wrapper.find('[data-all-agents] [role="checkbox"]').trigger('click')
    await flush()
    const put = stub.fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(JSON.parse(put![1]!.body as string)).toEqual({ allAgents: true })
  })

  it('says why a change was refused', async () => {
    const { wrapper } = await mountPage([truck], { 'PUT /api/me/memories/m1': { status: 404, body: { detail: 'It is gone.' } } })
    await wrapper.find('[data-all-agents] [role="checkbox"]').trigger('click')
    await flush()
    expect(wrapper.find('[data-error]').text()).toContain('It is gone.')
  })

  it('lists learned memories even when notes are empty, links back to the source chat, and forgets after confirmation', async () => {
    const { wrapper, stub } = await mountPage([], { 'DELETE /api/me/learned/l1': { status: 204, body: undefined } }, [privateLearned, roomLearned])

    const rows = wrapper.findAll('[data-learned]')
    expect(rows.length).toBe(2)
    expect(rows[0].text()).toContain('Ella starts college in August.')
    expect(rows[0].find('[data-learned-meta]').text()).toContain('Jules')
    expect(rows[0].find('a').text()).toBe('From your private chat')
    expect(rows[0].find('a').attributes('href')).toBe('/rooms/r-priv/threads/t-priv')

    expect(rows[1].find('a').text()).toBe('From Family')
    expect(rows[1].find('a').attributes('href')).toBe('/rooms/r-fam/threads/t-fam')

    await rows[0].find('[data-forget-learned]').trigger('click')
    await flush()
    expect(stub.calls).not.toContain('DELETE /api/me/learned/l1')
    document.querySelector<HTMLElement>('[data-confirm]')!.click()
    await flush()
    expect(stub.calls).toContain('DELETE /api/me/learned/l1')
  })

  it('a fact kept from a deleted chat says so and has no link', async () => {
    const kept: LearnedMemory = { ...roomLearned, id: 'l9', from: { kind: 'deleted', roomId: '', roomName: '', threadId: '' } }
    const { wrapper } = await mountPage([], {}, [kept])
    const row = wrapper.find('[data-learned]')
    expect(row.text()).toContain('From a deleted chat')
    expect(row.find('a').exists()).toBe(false)
  })

  it('is one list with a badge for each kind', async () => {
    const { wrapper } = await mountPage([truck], {}, [privateLearned])
    const badges = wrapper.findAll('[data-badge]').map((b) => b.text())
    expect(badges).toEqual(['Pinned', 'Learned'])
  })

  it('searches as you type, after a pause', async () => {
    const { wrapper, stub } = await mountPage([truck])
    await wrapper.find('[data-search]').setValue('truck')
    await new Promise((r) => setTimeout(r, 350))
    await flush()
    const urls = stub.fetchMock.mock.calls.map(([input]) => String(input)).filter((u) => u.includes('/api/me/known'))
    expect(urls.at(-1)).toContain('q=truck')
  })

  it('shows more when there is more', async () => {
    const { wrapper, stub, routes } = await mountPage([truck], {}, [], 'cursor-1')
    expect(wrapper.find('[data-more]').exists()).toBe(true)
    routes['GET /api/me/known'] = { status: 200, body: { items: knownOf([{ ...truck, id: 'm9', text: 'An older note' }], []), next: null } }
    await wrapper.find('[data-more]').trigger('click')
    await flush()
    const urls = stub.fetchMock.mock.calls.map(([input]) => String(input)).filter((u) => u.includes('/api/me/known'))
    expect(urls.at(-1)).toContain('after=cursor-1')
    expect(wrapper.findAll('[data-memory]').map((r) => r.text())).toEqual([expect.stringContaining('Jeff drives a blue truck'), expect.stringContaining('An older note')])
    expect(wrapper.find('[data-more]').exists()).toBe(false)
  })

  it('a fact from a chat you are not in says so and has no link', async () => {
    const other: LearnedMemory = { ...roomLearned, id: 'l8', from: { kind: 'elsewhere', roomId: '', roomName: '', threadId: '' } }
    const { wrapper } = await mountPage([], {}, [other])
    const row = wrapper.find('[data-learned]')
    expect(row.text()).toContain("From a chat you're not in")
    expect(row.find('a').exists()).toBe(false)
  })
})
