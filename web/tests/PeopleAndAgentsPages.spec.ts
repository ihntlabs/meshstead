import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import PeoplePage from '@/features/admin/pages/PeoplePage.vue'
import AgentsPage from '@/features/admin/pages/AgentsPage.vue'

vi.mock('vue-sonner', () => ({
  toast: {
    info: vi.fn(),
    success: vi.fn(),
    error: vi.fn(),
  },
}))

describe('PeoplePage and AgentsPage lifecycle controls', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('renders role toggle and deactivate/reactivate buttons in PeoplePage', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input)
        if (url.endsWith('/api/people')) {
          return new Response(
            JSON.stringify([
              { id: 'p1', displayName: 'Alice', role: 'Member', disabledAt: null },
              { id: 'p2', displayName: 'Bob', role: 'Admin', disabledAt: '2026-01-01T00:00:00Z' },
            ]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        return new Response(JSON.stringify([]), { status: 200, headers: { 'content-type': 'application/json' } })
      }),
    )

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = mount(PeoplePage, {
      global: {
        plugins: [[VueQueryPlugin, { queryClient: qc }]],
      },
    })
    await flushPromises()

    expect(wrapper.text()).toContain('Make Admin')
    expect(wrapper.text()).toContain('Deactivate')
    expect(wrapper.text()).toContain('Disabled')
    expect(wrapper.text()).toContain('Reactivate')
  })

  it('renders archive agent button when editing an existing agent in AgentsPage', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input)
        if (url.endsWith('/api/agents')) {
          return new Response(
            JSON.stringify([
              {
                id: 'jules',
                displayName: 'Jules',
                soul: '',
                provider: 'echo',
                model: 'echo-1',
                tools: [],
                contextWindow: null,
                commandSeconds: null,
                role: null,
                containers: false,
                skillReview: true,
                learns: true,
                memoryScope: 'Shared',
                excludePrivateChatsFromSharedMemory: true,
                fallbacks: [],
              },
            ]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.endsWith('/api/admin/providers')) {
          return new Response(JSON.stringify(['echo']), { status: 200, headers: { 'content-type': 'application/json' } })
        }
        if (url.endsWith('/api/admin/sandbox')) {
          return new Response(
            JSON.stringify({
              configured: false,
              reachable: false,
              imagePresent: false,
              warnings: [],
              problem: null,
              network: { on: false, since: null, byName: null },
              machine: null,
              isolation: null,
              isolationReason: null,
              machines: null,
            }),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        return new Response(JSON.stringify([]), { status: 200, headers: { 'content-type': 'application/json' } })
      }),
    )

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/', component: AgentsPage }],
    })
    await router.push('/')
    await router.isReady()

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = mount(AgentsPage, {
      global: {
        plugins: [[VueQueryPlugin, { queryClient: qc }], router],
      },
    })
    await flushPromises()

    expect(wrapper.find('[data-archive-agent]').exists()).toBe(true)
    expect(wrapper.find('[data-archive-agent]').text()).toContain('Archive agent')
    expect(wrapper.find('[data-memory-scope]').exists()).toBe(true)
    expect(wrapper.find('[data-exclude-private-shared]').exists()).toBe(true)
  })
})
