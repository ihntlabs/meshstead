import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { beforeEach, describe, expect, it } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import ListsPage from '@/features/lists/pages/ListsPage.vue'
import { stubApi } from './helpers'

describe('ListsPage', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
  })

  function setupApi() {
    const lists = [
      {
        id: 'list-1',
        name: 'Shopping',
        scopeKind: 'person',
        roomId: null,
        roomName: null,
        roomArchived: false,
        totalCount: 2,
        doneCount: 1,
        updatedAt: '2030-01-01T00:00:00Z',
      },
    ]
    const detail = {
      id: 'list-1',
      name: 'Shopping',
      scopeKind: 'person',
      roomId: null,
      roomName: null,
      roomArchived: false,
      updatedAt: '2030-01-01T00:00:00Z',
      items: [
        { id: 'item-1', text: 'Milk', done: false, addedAt: '2030-01-01T00:00:00Z', addedBy: 'p1', addedByName: 'Alice' },
        { id: 'item-2', text: 'Bread', done: true, addedAt: '2030-01-01T00:00:00Z', addedBy: 'p1', addedByName: 'Alice' },
      ],
    }

    const updatedWithEggs = {
      ...detail,
      items: [
        ...detail.items,
        { id: 'item-3', text: 'Eggs', done: false, addedAt: '2030-01-01T00:00:00Z', addedBy: 'p1', addedByName: 'Alice' },
      ],
    }

    const { fetchMock } = stubApi({
      'GET /api/lists': { status: 200, body: lists },
      'GET /api/lists/list-1': { status: 200, body: detail },
      'POST /api/lists/list-1/items': { status: 200, body: updatedWithEggs },
      'PATCH /api/lists/list-1/items/item-1': { status: 200, body: updatedWithEggs },
      'POST /api/lists/list-1/clear-completed': {
        status: 200,
        body: { ...updatedWithEggs, items: updatedWithEggs.items.filter((i) => !i.done) },
      },
    })
    return { fetchMock, detail }
  }

  async function mountLists() {
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/lists', component: ListsPage },
        { path: '/lists/:listId', component: ListsPage },
      ],
    })
    await router.push('/lists/list-1')
    await router.isReady()

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = mount(ListsPage, {
      global: {
        plugins: [router, [VueQueryPlugin, { queryClient: qc }]],
        stubs: { AppShell: { template: '<div><slot /></div>' }, NavButton: { template: '<div />' } },
      },
    })
    await flushPromises()
    return { wrapper, router }
  }

  it('renders lists, toggles items, adds new item, and clears completed', async () => {
    const { fetchMock } = setupApi()
    const { wrapper } = await mountLists()

    expect(wrapper.text()).toContain('Shopping')
    expect(wrapper.text()).toContain('Milk')
    expect(wrapper.text()).toContain('Bread')

    await wrapper.get('input[aria-label="New list item"]').setValue('Eggs')
    await wrapper.get('form').trigger('submit.prevent')
    await flushPromises()

    expect(fetchMock).toHaveBeenCalledWith('/api/lists/list-1/items', expect.objectContaining({ method: 'POST' }))
    expect(wrapper.text()).toContain('Eggs')

    await wrapper.get('button[aria-label="Mark Milk done"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/lists/list-1/items/item-1', expect.objectContaining({ method: 'PATCH' }))

    const clearBtn = wrapper.findAll('button').find((b) => b.text() === 'Clear completed')
    expect(clearBtn?.exists()).toBe(true)
    await clearBtn!.trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/lists/list-1/clear-completed', expect.objectContaining({ method: 'POST' }))
  })
})
