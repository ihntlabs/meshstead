import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import MemoryImportDialog from '@/features/settings/components/MemoryImportDialog.vue'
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
    expect(wrapper.find('[data-empty]').text()).toContain('Memories learned from threads appear here.')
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
    document.querySelector<HTMLElement>('[data-confirm-action]')!.click()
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
    document.querySelector<HTMLElement>('[data-confirm-action]')!.click()
    await flush()
    expect(stub.calls).toContain('DELETE /api/me/learned/l1')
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
})

describe('Memory portability UI', () => {
  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('renders Import and Export (JSON/Markdown) actions on MemoriesPage', async () => {
    setActivePinia(createPinia())
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input)
        if (url.startsWith('/api/agents')) {
          return new Response(JSON.stringify([{ id: 'jules', displayName: 'Jules' }]), {
            status: 200,
            headers: { 'content-type': 'application/json' },
          })
        }
        return new Response(JSON.stringify({ items: [], next: null }), {
          status: 200,
          headers: { 'content-type': 'application/json' },
        })
      }),
    )

    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:all(.*)*', component: { template: '<div />' } }] })
    const wrapper = mount(MemoriesPage, {
      global: {
        plugins: [router, queryPlugin(testQueryClient())],
        stubs: {
          AdminPage: { template: '<div><slot /></div>' },
        },
      },
    })
    mounted.push(wrapper)
    await flushPromises()

    expect(wrapper.find('[data-open-import]').exists()).toBe(true)
    expect(wrapper.find('[data-export-menu]').exists()).toBe(true)
  })

  it('runs 2-step preview and import flow in MemoryImportDialog', async () => {
    setActivePinia(createPinia())
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input)
      if (url.endsWith('/api/me/memories/import/preview')) {
        return new Response(
          JSON.stringify({
            totalCount: 2,
            addCount: 1,
            duplicateCount: 1,
            tooLongCount: 0,
            overLimitCount: 0,
            remainingCapacity: 999,
            truncated: false,
            items: [
              { text: 'Prefers concise replies', status: 'add', agent: '', allAgents: true },
              { text: 'Existing note', status: 'duplicate', agent: '', allAgents: true },
            ],
          }),
          { status: 200, headers: { 'content-type': 'application/json' } },
        )
      }
      if (url.endsWith('/api/me/memories/import')) {
        return new Response(
          JSON.stringify({
            addedCount: 1,
            duplicateCount: 1,
            tooLongCount: 0,
            overLimitCount: 0,
            remainingCapacity: 998,
            addedMemories: [{ id: 'm1', text: 'Prefers concise replies', agent: '', allAgents: true, at: '2026-05-01T00:00:00Z' }],
          }),
          { status: 200, headers: { 'content-type': 'application/json' } },
        )
      }
      return new Response(JSON.stringify({}), { status: 200, headers: { 'content-type': 'application/json' } })
    })
    vi.stubGlobal('fetch', fetchMock)

    const wrapper = mount(MemoryImportDialog, {
      props: {
        open: true,
        agents: [{ id: 'jules', displayName: 'Jules' } as never],
      },
      global: {
        plugins: [queryPlugin(testQueryClient())],
        stubs: {
          Dialog: { props: ['open'], template: '<div v-if="open"><slot /></div>' },
          DialogContent: { template: '<div><slot /></div>' },
          DialogHeader: { template: '<div><slot /></div>' },
          DialogTitle: { template: '<h2><slot /></h2>' },
          DialogDescription: { template: '<p><slot /></p>' },
          DialogFooter: { template: '<div><slot /></div>' },
        },
      },
    })
    mounted.push(wrapper)

    await flushPromises()
    expect(wrapper.text()).toContain('Personal Knowledge Collection')

    await wrapper.find('[data-import-textarea]').setValue('- Prefers concise replies\n- Existing note')
    await wrapper.find('[data-preview-btn]').trigger('click')
    await flushPromises()

    expect(wrapper.find('[data-preview-counts]').text()).toContain('1 to add')
    expect(wrapper.find('[data-preview-counts]').text()).toContain('1 duplicates')
    expect(wrapper.find('[data-import-btn]').text()).toContain('Import 1 memory')

    await wrapper.find('[data-import-btn]').trigger('click')
    await flushPromises()

    expect(wrapper.emitted('imported')).toBeTruthy()
    expect(wrapper.emitted('update:open')?.[0]).toEqual([false])
  })

  it('switches to People cards view, displays facts with source links, and forgets a fact', async () => {
    const { wrapper, stub } = await mountPage([truck], {
      'GET /api/me/people-cards': {
        status: 200,
        body: [
          {
            personId: 'p-self',
            displayName: 'Jeff',
            isSelf: true,
            facts: [privateLearned],
          },
          {
            personId: 'p-amanda',
            displayName: 'Amanda',
            isSelf: false,
            facts: [roomLearned],
          },
        ],
      },
      'DELETE /api/me/learned/l1': { status: 204, body: undefined },
    })

    await wrapper.get('[data-view-people]').trigger('click')
    await flush()

    const cards = wrapper.findAll('[data-person-card]')
    expect(cards.length).toBe(2)
    expect(cards[0]!.text()).toContain('Jeff')
    expect(cards[0]!.text()).toContain('You')
    expect(cards[0]!.text()).toContain('Ella starts college in August.')
    expect(cards[0]!.find('a').attributes('href')).toBe('/rooms/r-priv/threads/t-priv')

    expect(cards[1]!.text()).toContain('Amanda')
    expect(cards[1]!.text()).toContain('Team deploys on Tuesdays.')

    await cards[0]!.get('[data-forget-card-fact]').trigger('click')
    await flush()
    expect(stub.calls).not.toContain('DELETE /api/me/learned/l1')
    document.querySelector<HTMLElement>('[data-confirm-action]')!.click()
    await flush()
    expect(stub.calls).toContain('DELETE /api/me/learned/l1')
  })

  it('toggles includeLearned on Export JSON and Markdown download URLs', async () => {
    const { wrapper } = await mountPage([truck])

    await wrapper.get('[data-export-menu]').trigger('keydown', { key: 'Enter' })
    await flush()

    const jsonBefore = document.querySelector<HTMLAnchorElement>('[data-export-json]')
    const mdBefore = document.querySelector<HTMLAnchorElement>('[data-export-markdown]')
    expect(jsonBefore?.getAttribute('href')).toBe('/api/me/memories/export?format=json')
    expect(mdBefore?.getAttribute('href')).toBe('/api/me/memories/export?format=markdown')

    const toggle = document.querySelector<HTMLElement>('[data-export-include-learned]')!
    toggle.click()
    await flush()

    expect(document.querySelector<HTMLAnchorElement>('[data-export-json]')?.getAttribute('href')).toBe(
      '/api/me/memories/export?format=json&includeLearned=true',
    )
    expect(document.querySelector<HTMLAnchorElement>('[data-export-markdown]')?.getAttribute('href')).toBe(
      '/api/me/memories/export?format=markdown&includeLearned=true',
    )
  })

  it('discloses when the org external memory provider does not support deletion', async () => {
    const { wrapper } = await mountPage([truck], {
      'GET /api/me/known': {
        status: 200,
        body: { items: knownOf([truck], []), next: null, externalMemoryWithoutDeletion: true },
      },
    })

    expect(wrapper.find('[data-external-memory-deletion-notice]').text()).toContain('does not support deletion')

    await wrapper.find('[data-forget]').trigger('click')
    await flush()
    expect(document.body.textContent).toContain('external memory provider does not support deletion')
  })
})
