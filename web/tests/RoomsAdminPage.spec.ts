import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import RoomsAdminPage from '@/features/admin/pages/RoomsAdminPage.vue'
import { useSession } from '@/features/auth/store'
import { useChat } from '@/features/chat/store'
import type { PersonSummary, Room } from '@/features/chat/types'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

// Signing in makes the chat store open a hub connection; this page is not about the hub, so it is a stand-in.
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))
Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

type Person = PersonSummary
type Agent = { id: string; displayName: string; soul: string; provider: string; model: string; tools: string[]; contextWindow: number | null; commandSeconds: number | null }

const gardener: Person = { id: 'p1', displayName: 'The gardener', role: 'Member' }
const reader: Person = { id: 'p2', displayName: 'The reader', role: 'Member' }
const admin: Person = { id: 'p-admin', displayName: 'The admin', role: 'Admin' }
/** A shared room as the server lists it for an admin: every manage item is theirs. */
const room = (over: Partial<Room> & Pick<Room, 'id' | 'name' | 'people'>): Room => ({
  kind: 'Shared', agents: [], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null, ...over,
})
const FIXED_AT = '2026-11-12T12:00:00Z'
const cartographer: Agent = { id: 'a1', displayName: 'The cartographer', soul: '', provider: '', model: '', tools: [], contextWindow: null, commandSeconds: null }

/** `me`: who is signed in (an admin who is not in any room, unless a test says otherwise). `extra`: more routes. `directory`: what the chat's own room list holds. */
async function mountPage(
  rooms: Room[],
  roomsRoute: Route = { status: 200, body: rooms },
  guestsSeeEarlierFiles = false,
  opts: { me?: Person; extra?: Record<string, Route>; directory?: Room[]; open?: string } = {},
) {
  const stub = stubApi({
    'GET /api/admin/room-settings': { status: 200, body: { guestsSeeEarlierFiles } },
    'PUT /api/admin/room-settings': { status: 204 },
    'GET /api/admin/rooms': roomsRoute,
    'GET /api/people': { status: 200, body: [gardener, reader, admin] },
    'GET /api/agents': { status: 200, body: [cartographer] },
    'POST /api/rooms': { status: 201, body: { roomId: 'r2' } },
    'PUT /api/rooms/r1/people': { status: 204 },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: opts.directory ?? [] },
    ...opts.extra,
  } satisfies Record<string, Route>)
  const pinia = createPinia()
  setActivePinia(pinia)
  const me = opts.me ?? admin
  // The person first: the chat store drops everything it holds when the signed-in person changes.
  useSession().me = { personId: me.id, displayName: me.displayName, role: me.role, orgName: 'Home' }
  const chat = useChat()
  // What the app shell has done before any admin page opens: the directory is read.
  await chat.loadDirectory()
  if (opts.open) chat.currentRoomId = opts.open
  stub.calls.length = 0
  const wrapper = mount(RoomsAdminPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, chat, ...stub }
}

describe('RoomsAdminPage', () => {
  beforeEach(() => {
    vi.spyOn(toast, 'error').mockImplementation(() => '')
    vi.spyOn(toast, 'success').mockImplementation(() => '')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
    document.body.innerHTML = ''
  })

  it('lists_the_rooms_with_their_people_and_the_pick_lists', async () => {
    const { wrapper } = await mountPage([room({ id: 'r1', name: 'Kitchen table', people: ['p1'] })])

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
    const { wrapper, calls, fetchMock } = await mountPage([room({ id: 'r1', name: 'Kitchen table', people: ['p1'] })])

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

  it('the_admin_page_names_each_rooms_owner', async () => {
    const { wrapper } = await mountPage([
      room({ id: 'r1', name: 'Kitchen table', people: ['p1', 'p2'], owner: 'p1' }),
      // The owner left the room (or was never in it): the person exists, but is not someone to name as looking after it.
      room({ id: 'r2', name: 'Attic', people: ['p1'], owner: 'p2' }),
      room({ id: 'r3', name: 'Cellar', people: ['p1'], owner: null }),
    ])

    expect(wrapper.get('[data-room="r1"] [data-owner]').text()).toBe('Owner: The gardener')
    expect(wrapper.get('[data-room="r2"] [data-owner]').text()).toBe('Owner: No one in the room')
    expect(wrapper.get('[data-room="r3"] [data-owner]').text()).toBe('Owner: No one in the room')
  })

  it('an_archived_room_wears_an_archived_badge_and_an_active_one_does_not', async () => {
    const { wrapper } = await mountPage([
      room({ id: 'r1', name: 'Kitchen table', people: ['p1'] }),
      room({ id: 'r2', name: 'Attic', people: ['p1'], archivedAt: FIXED_AT, archivedBy: 'p-admin' }),
    ])

    expect(wrapper.find('[data-room="r1"] [data-archived]').exists()).toBe(false)
    expect(wrapper.get('[data-room="r2"] [data-archived]').text()).toBe('Archived')
  })

  it('an_admin_deletes_a_chat_by_its_date_and_starter', async () => {
    const { wrapper, calls, fetchMock, chat } = await mountPage([room({ id: 'r1', name: 'Kitchen table', people: ['p1'] })], undefined, false, {
      extra: {
        // The server sends no title. One is put here anyway, so that a page that shows it fails.
        'GET /api/admin/rooms/r1/threads': {
          status: 200,
          body: [
            { id: 'c1', startedAt: FIXED_AT, startedBy: 'p2', messages: 3, title: 'Secret plans' },
            { id: 'c2', startedAt: FIXED_AT, startedBy: null, messages: 1, title: 'Another secret' },
          ],
        },
        // The admin is not in the room, so the server declines to count.
        'GET /api/threads/c1/loss': { status: 404 },
        'DELETE /api/threads/c1': { status: 200, body: { threadId: 'c1', requestedAt: FIXED_AT, completedAt: null } },
      },
    })

    // Nothing is read until the disclosure is opened.
    expect(calls).not.toContain('GET /api/admin/rooms/r1/threads')
    const disclosure = wrapper.findAll('[data-room="r1"] button').find((b) => b.text() === 'Chats')!
    expect(disclosure.attributes('aria-expanded')).toBe('false')
    await disclosure.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(disclosure.attributes('aria-expanded')).toBe('true')
    const lines = wrapper.findAll('[data-room="r1"] [data-chat-line]').map((l) => l.text())
    expect(lines).toEqual(['Started 12 November 2026 by The reader, 3 messages', 'Started 12 November 2026 by Someone, 1 message'])
    expect(wrapper.get('[data-room="r1"]').text()).not.toContain('Secret plans')
    expect(wrapper.get('[data-room="r1"]').text()).not.toContain('Another secret')

    // The server declined to count, so the dialog has no counts to wait for: it says so, and still asks.
    await wrapper.findAll('[data-room="r1"] [data-chat="c1"] button').find((b) => b.text() === 'Delete this chat')!.trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    const dialog = document.querySelector('[role="dialog"]') as HTMLElement
    expect(dialog.textContent).toContain("You aren't in this room, so what it holds isn't shown to you.")
    expect(dialog.textContent).toContain('It is gone now, and out of backups after the retention period.')
    expect(calls).toContain('GET /api/threads/c1/loss')
    expect(dialog.textContent).not.toContain('Reading what this deletes')
    expect(calls).not.toContain('DELETE /api/threads/c1')

    const del = [...dialog.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Delete') as HTMLButtonElement
    expect(del.disabled).toBe(false)
    del.click()
    for (let i = 0; i < 4; i++) await flush()

    const deletes = fetchMock.mock.calls.filter(([, init]) => init?.method === 'DELETE').map(([input]) => String(input))
    expect(deletes).toEqual(['/api/threads/c1'])
    // The deleter hears once, and the chats are read again.
    expect(toast.success).toHaveBeenCalledTimes(1)
    expect(toast.success).toHaveBeenCalledWith('Chat deleted.')
    expect(toast.error).not.toHaveBeenCalled()
    expect(chat.departed).toBeNull()
    expect(calls.filter((c) => c === 'GET /api/admin/rooms/r1/threads')).toHaveLength(2)
    expect(document.querySelector('[role="dialog"]')).toBeNull()
  })

  it('a_room_with_no_chats_says_so', async () => {
    const { wrapper } = await mountPage([room({ id: 'r1', name: 'Kitchen table', people: ['p1'] })], undefined, false, {
      extra: { 'GET /api/admin/rooms/r1/threads': { status: 200, body: [] } },
    })
    await wrapper.findAll('[data-room="r1"] button').find((b) => b.text() === 'Chats')!.trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(wrapper.get('[data-room="r1"] [data-no-chats]').text()).toBe('No chats yet.')
  })

  it('a_failed_chat_list_says_so', async () => {
    const { wrapper } = await mountPage([room({ id: 'r1', name: 'Kitchen table', people: ['p1'] })], undefined, false, {
      extra: { 'GET /api/admin/rooms/r1/threads': { status: 500, body: { title: 'The chats could not be read.' } } },
    })
    await wrapper.findAll('[data-room="r1"] button').find((b) => b.text() === 'Chats')!.trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(wrapper.get('[data-room="r1"] [data-chats-error]').text()).toBe('The chats could not be read.')
  })

  describe('a_room_menu_action_reads_the_admin_list_again', () => {
    const settle = async () => { for (let i = 0; i < 4; i++) await flush() }
    const menuItem = (label: string) => [...document.querySelectorAll<HTMLElement>('[role="menuitem"]')].find((e) => e.textContent?.trim() === label)!
    const dialog = () => document.querySelector('[role="dialog"]') as HTMLElement | null
    const dialogButton = (label: string) => [...dialog()!.querySelectorAll('button')].find((b) => b.textContent?.trim() === label) as HTMLButtonElement
    async function typeName(value: string) {
      const input = dialog()!.querySelector<HTMLInputElement>('input[type="text"]')!
      input.value = value
      input.dispatchEvent(new Event('input'))
      await settle()
    }
    const roomRoutes = {
      'PUT /api/rooms/r1/name': { status: 204 },
      'PUT /api/rooms/r1/owner': { status: 204 },
      'POST /api/rooms/r1/archive': { status: 204 },
      'POST /api/rooms/r1/restore': { status: 204 },
      'POST /api/rooms/r1/leave': { status: 204 },
      'GET /api/rooms/r1/loss': { status: 404 },
      'DELETE /api/rooms/r1': { status: 200, body: { roomId: 'r1', requestedAt: FIXED_AT, completedAt: null } },
      'GET /api/rooms/r1/notices': { status: 200, body: [] },
    } satisfies Record<string, Route>

    const cases: { action: string; archived?: boolean; me?: Person; call: string; run: () => Promise<void> }[] = [
      { action: 'rename', call: 'PUT /api/rooms/r1/name', run: async () => { menuItem('Rename').click(); await settle(); await typeName('Allotment'); dialogButton('Save').click() } },
      { action: 'people', call: 'PUT /api/rooms/r1/people', run: async () => { menuItem('People').click(); await settle(); dialogButton('Save').click() } },
      { action: 'hand_on', call: 'PUT /api/rooms/r1/owner', run: async () => { menuItem('Hand this room to…').click(); await settle(); dialogButton('The reader').click(); await settle(); dialogButton('Hand over').click() } },
      { action: 'archive', call: 'POST /api/rooms/r1/archive', run: async () => { menuItem('Archive').click() } },
      { action: 'restore', archived: true, call: 'POST /api/rooms/r1/restore', run: async () => { menuItem('Restore').click() } },
      { action: 'archive_instead_of_delete', call: 'POST /api/rooms/r1/archive', run: async () => { menuItem('Delete').click(); await settle(); dialogButton('Archive instead').click() } },
      { action: 'delete', call: 'DELETE /api/rooms/r1', run: async () => { menuItem('Delete').click(); await settle(); await typeName('Kitchen table'); dialogButton('Delete').click() } },
      { action: 'leave', me: reader, call: 'POST /api/rooms/r1/leave', run: async () => { menuItem('Leave').click() } },
    ]

    it.each(cases)('$action', async ({ archived, me, call, run }) => {
      const { wrapper, calls } = await mountPage(
        [room({ id: 'r1', name: 'Kitchen table', people: ['p1', 'p2'], owner: 'p1', archivedAt: archived ? FIXED_AT : null, archivedBy: archived ? 'p-admin' : null })],
        undefined, false, { me: me ?? admin, extra: roomRoutes },
      )
      expect(calls.filter((c) => c === 'GET /api/admin/rooms')).toHaveLength(1)
      await wrapper.get('button[aria-label="Actions for Kitchen table"]').trigger('click')
      await settle()
      await run()
      await settle()

      expect(calls).toContain(call)
      expect(calls.filter((c) => c === 'GET /api/admin/rooms')).toHaveLength(2)
    })

    it('deleting_from_the_admin_page_withholds_the_counts_and_leaves_an_open_room_alone', async () => {
      const elsewhere = room({ id: 'r9', name: 'Elsewhere', people: ['p-admin'], owner: 'p-admin' })
      const { wrapper, chat, calls } = await mountPage(
        [room({ id: 'r1', name: 'Kitchen table', people: ['p1', 'p2'] })], undefined, false,
        { extra: roomRoutes, directory: [elsewhere], open: 'r9' },
      )
      await wrapper.get('button[aria-label="Actions for Kitchen table"]').trigger('click')
      await settle()
      menuItem('Delete').click()
      await settle()

      expect(calls).toContain('GET /api/rooms/r1/loss')
      // A refusal to count is not a failure and not "still reading": the name stands in the way.
      expect(dialog()!.textContent).toContain("You aren't in this room, so what it holds isn't shown to you.")
      expect(dialog()!.textContent).toContain('It is gone now, and out of backups after the retention period.')
      expect(dialog()!.textContent).not.toContain('Reading what this deletes')
      expect(dialog()!.textContent).not.toContain('backups within')
      expect(dialogButton('Delete').disabled).toBe(true)
      await typeName('Kitchen table')
      dialogButton('Delete').click()
      await settle()

      expect(calls).toContain('DELETE /api/rooms/r1')
      // One toast for the deleter; the room open elsewhere is still open and nobody was sent home.
      expect(toast.success).toHaveBeenCalledTimes(1)
      expect(toast.success).toHaveBeenCalledWith('Room deleted.')
      expect(toast.error).not.toHaveBeenCalled()
      expect(chat.departed).toBeNull()
      expect(chat.currentRoomId).toBe('r9')
    })
  })
})
