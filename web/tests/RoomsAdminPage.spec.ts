import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import RoomsAdminPage from '@/features/admin/pages/RoomsAdminPage.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

type Person = { id: string; displayName: string; role: 'Admin' | 'Member' | 'Guest' }
type Agent = { id: string; displayName: string; soul: string; provider: string; model: string; tools: string[]; contextWindow: number | null; commandSeconds: number | null }
type Room = { id: string; name: string; people: string[] }

const gardener: Person = { id: 'p1', displayName: 'The gardener', role: 'Member' }
const reader: Person = { id: 'p2', displayName: 'The reader', role: 'Member' }
const cartographer: Agent = { id: 'a1', displayName: 'The cartographer', soul: '', provider: '', model: '', tools: [], contextWindow: null, commandSeconds: null }

async function mountPage(rooms: Room[], roomsRoute: Route = { status: 200, body: rooms }, guestsSeeEarlierFiles = false) {
  const stub = stubApi({
    'GET /api/admin/room-settings': { status: 200, body: { guestsSeeEarlierFiles } },
    'PUT /api/admin/room-settings': { status: 204 },
    'GET /api/admin/rooms': roomsRoute,
    'GET /api/people': { status: 200, body: [gardener, reader] },
    'GET /api/agents': { status: 200, body: [cartographer] },
    'POST /api/rooms': { status: 201, body: { roomId: 'r2' } },
    'PUT /api/rooms/r1/people': { status: 204 },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
  } satisfies Record<string, Route>)
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(RoomsAdminPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

describe('RoomsAdminPage', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('lists_the_rooms_with_their_people_and_the_pick_lists', async () => {
    const { wrapper } = await mountPage([{ id: 'r1', name: 'Kitchen table', people: ['p1'] }])

    const headings = wrapper.findAll('section h2').map((h) => h.text())
    expect(headings).toContain('Rooms')
    expect(wrapper.text()).toContain('Kitchen table')
    // The room's own person is checked in the room's card; the other one is not.
    const boxes = wrapper.findAll('section').at(-1)!.findAll('button[role=checkbox]')
    expect(boxes[0].attributes('data-state')).toBe('checked')
    expect(boxes[1].attributes('data-state')).toBe('unchecked')
  })

  it('creating_a_room_posts_it_and_refreshes_the_list', async () => {
    const { wrapper, calls, fetchMock } = await mountPage([])

    await wrapper.get('input#room-name').setValue('Kitchen table')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('POST /api/rooms')
    const post = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')
    expect(JSON.parse(post![1]!.body as string)).toEqual({ name: 'Kitchen table', people: [], agents: [] })
    expect(calls.filter((c) => c === 'GET /api/admin/rooms')).toHaveLength(2)
    expect((wrapper.get('input#room-name').element as HTMLInputElement).value).toBe('')
  })

  it('saving_a_room_s_people_posts_the_checked_list', async () => {
    const { wrapper, calls, fetchMock } = await mountPage([{ id: 'r1', name: 'Kitchen table', people: ['p1'] }])

    // Check the second person inside the room's card (the pick list above has a checkbox with the same label).
    const roomLabels = wrapper.findAll('label').filter((l) => l.text().includes('The reader'))
    await roomLabels.at(-1)!.find('button[role=checkbox]').trigger('click')
    await flush()

    const save = wrapper.findAll('button').find((b) => b.text() === 'Save people')!
    await save.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('PUT /api/rooms/r1/people')
    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(JSON.parse(put![1]!.body as string)).toEqual(['p1', 'p2'])
  })

  it('the_guest_files_option_shows_the_server_s_value_and_saves_a_change', async () => {
    const { wrapper, calls, fetchMock } = await mountPage([])

    const card = wrapper.get('[data-room-settings]')
    expect(card.text()).toContain('Guests who join a shared room later can see files shared there before they joined.')
    const box = card.get('button[role=checkbox]')
    expect(box.attributes('data-state')).toBe('unchecked')

    await box.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([input, init]) => init?.method === 'PUT' && String(input).endsWith('/api/admin/room-settings'))
    expect(JSON.parse(put![1]!.body as string)).toEqual({ guestsSeeEarlierFiles: true })
    // Read again after the save, so the box shows what the server holds.
    expect(calls.filter((c) => c === 'GET /api/admin/room-settings')).toHaveLength(2)
  })

  it('the_guest_files_option_shows_on_when_the_server_says_so', async () => {
    const { wrapper } = await mountPage([], undefined, true)
    expect(wrapper.get('[data-room-settings] button[role=checkbox]').attributes('data-state')).toBe('checked')
  })

  it('a_failed_first_load_shows_why_and_no_empty_state', async () => {
    const { wrapper } = await mountPage([], { status: 500, body: { title: 'The list could not be read.' } })

    expect(wrapper.get('[data-error]').text()).toBe('The list could not be read.')
    expect(wrapper.findAll('section h2').map((h) => h.text())).not.toContain('Rooms')
  })
})
