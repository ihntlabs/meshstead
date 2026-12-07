import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import MemoriesPage from '../pages/MemoriesPage.vue'
import MemoryImportDialog from '../components/MemoryImportDialog.vue'

vi.mock('vue-sonner', () => ({
  toast: {
    info: vi.fn(),
    success: vi.fn(),
    error: vi.fn(),
  },
}))

vi.mock('vue-router', () => ({
  RouterLink: {
    props: ['to'],
    template: '<a :href="to"><slot /></a>',
  },
  useRouter: () => ({ push: vi.fn() }),
}))

describe('Memory portability UI', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('renders Import and Export (JSON/Markdown) actions on MemoriesPage', async () => {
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

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = mount(MemoriesPage, {
      global: {
        plugins: [[VueQueryPlugin, { queryClient: qc }]],
        stubs: {
          AdminPage: { template: '<div><slot /></div>' },
        },
      },
    })
    await flushPromises()

    expect(wrapper.find('[data-open-import]').exists()).toBe(true)
    expect(wrapper.find('[data-export-menu]').exists()).toBe(true)
  })

  it('runs 2-step preview and import flow in MemoryImportDialog', async () => {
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

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = mount(MemoryImportDialog, {
      props: {
        open: true,
        agents: [{ id: 'jules', displayName: 'Jules' } as never],
      },
      global: {
        plugins: [[VueQueryPlugin, { queryClient: qc }]],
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
})
