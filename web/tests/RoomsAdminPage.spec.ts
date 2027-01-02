import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import RoomsAdminPage from '@/features/admin/pages/RoomsAdminPage.vue'
import { useSession } from '@/features/auth/store'
import ChatMenu from '@/features/chat/components/ChatMenu.vue'
import { useChat } from '@/features/chat/store'
import type { Loss, PersonSummary, Room } from '@/features/chat/types'
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, type Route, stubApi, stubApiDeferred, testQueryClient } from './helpers'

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
const loss: Loss = { chats: 1, sharedFiles: 2, sharedBytes: 10, workspace: 'hidden', workspaceFiles: null, workspaceBytes: null, backupDays: 30, offBoxCopy: false }

/**
 * Waits for something to be true, instead of guessing how many turns the page needs to get there. It looks every 5 ms, not at the 50 ms
 * default: the page is ready after a turn or two, and roughly forty waits at 50 ms each more than doubled the file's run time.
 */
const until = (check: () => void) => vi.waitFor(check, { timeout: 10_000, interval: 5 })
const wrappers: VueWrapper[] = []
const dialog = () => document.querySelector('[role="dialog"]') as HTMLElement | null
const findButton = (label: string) => [...(dialog()?.querySelectorAll('button') ?? [])].find((b) => b.textContent?.trim() === label) as HTMLButtonElement | undefined
const findItem = (label: string) => [...document.querySelectorAll<HTMLElement>('[role="menuitem"]')].find((e) => e.textContent?.trim() === label)
/**
 * Opens a menu from its button and waits for it to be drawn. A menu that closes again before the test reaches for an item
 * (a stray focus move under load) is opened again; one that is open is left alone.
 */
async function openMenu(wrapper: VueWrapper, name: string) {
  const trigger = wrapper.get(`button[aria-label="Actions for ${name}"]`)
  await until(async () => {
    if (trigger.attributes('data-state') !== 'open') await trigger.trigger('click')
    expect(document.querySelector('[role="menu"]')).not.toBeNull()
  })
}
async function menuItem(label: string) {
  await until(() => expect(findItem(label)).toBeDefined())
  return findItem(label)!
}
async function dialogButton(label: string) {
  await until(() => expect(findButton(label)).toBeDefined())
  return findButton(label)!
}
async function typeName(value: string) {
  await until(() => expect(dialog()?.querySelector('input[type="text"]')).not.toBeNull())
  const input = dialog()!.querySelector<HTMLInputElement>('input[type="text"]')!
  input.value = value
  input.dispatchEvent(new Event('input'))
}
const cartographer: Agent = { id: 'a1', displayName: 'The cartographer', soul: '', provider: '', model: '', tools: [], contextWindow: null, commandSeconds: null }

/** `me`: who is signed in (an admin who is not in any room, unless a test says otherwise). `extra`: more routes. `directory`: what the chat's own room list holds. */
async function mountPage(
  rooms: Room[],
  roomsRoute: Route = { status: 200, body: rooms },
  opts: { me?: Person; extra?: Record<string, Route>; directory?: Room[]; open?: string; hold?: string } = {},
) {
  const table: Record<string, Route> = {
    'GET /api/admin/rooms': roomsRoute,
    'GET /api/people': { status: 200, body: [gardener, reader, admin] },
    'GET /api/agents': { status: 200, body: [cartographer] },
    'POST /api/rooms': { status: 201, body: { roomId: 'r2' } },
    'PUT /api/rooms/r1/people': { status: 204 },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: opts.directory ?? [] },
    ...opts.extra,
  }
  // `hold`: the one route that does not answer until the test calls `release`.
  const stub = opts.hold ? stubApiDeferred(table, opts.hold) : { ...stubApi(table), release: (_route: Route) => {} }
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
  const client = testQueryClient()
  const wrapper = mount(RoomsAdminPage, { global: { plugins: [pinia, queryPlugin(client)] }, attachTo: document.body })
  wrappers.push(wrapper)
  // Every read the page starts on mount has come back, one way or the other.
  await until(() => {
    for (const key of [keys.rooms.all(), keys.people.all(), keys.agents.all()]) {
      expect(['success', 'error']).toContain(client.getQueryState(key)?.status)
    }
  })
  await flush()
  return { wrapper, chat, pinia, client, table, ...stub }
}

// The waits below poll for up to 10 s, so a test is allowed longer than the default 5 s.
describe('RoomsAdminPage', { timeout: 30_000 }, () => {
  beforeEach(() => {
    vi.spyOn(toast, 'error').mockImplementation(() => '')
    vi.spyOn(toast, 'success').mockImplementation(() => '')
  })
  afterEach(() => {
    while (wrappers.length) wrappers.pop()!.unmount()
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('lists_the_rooms_and_the_create_forms_pick_lists', async () => {
    const { wrapper } = await mountPage([room({ id: 'r1', name: 'Kitchen table', people: ['p1'] })])

    const headings = wrapper.findAll('h2').map((h) => h.text())
    expect(headings).toContain('Rooms')
    expect(wrapper.text()).toContain('Kitchen table')
    expect(wrapper.find('form').exists()).toBe(false)

    // Open the New room dialog and verify it offers everyone and every agent.
    await wrapper.get('[data-new-room]').trigger('click')
    await until(() => expect(dialog()?.querySelector('form')).not.toBeNull())
    expect([...dialog()!.querySelectorAll('form label')].map((l) => l.textContent?.trim())).toEqual([
      'Name',
      'Everyone in organizationAutomatically includes current and future members',
      'The gardener',
      'The reader',
      'The admin',
      'The cartographer',
    ])
  })

  it('a_rooms_people_are_changed_through_its_menu_and_the_page_has_no_editor_of_its_own', async () => {
    const { wrapper, calls, fetchMock } = await mountPage([room({ id: 'r1', name: 'Kitchen table', people: ['p1', 'p2'] })])

    // The card holds no checkboxes and no Save people button: the room's People item is the one place to edit them.
    expect(wrapper.findAll('button').some((b) => b.text() === 'Save people')).toBe(false)
    expect(wrapper.get('[data-room="r1"]').findAll('button[role=checkbox]')).toHaveLength(0)

    await openMenu(wrapper, 'Kitchen table')
    ;(await menuItem('Manage members')).click()
    await until(() => expect(dialog()?.textContent).toContain('Members in Kitchen table'))
    const boxes = () => [...dialog()!.querySelectorAll<HTMLElement>('button[role="checkbox"]')]
    // The room's own people are ticked; the admin is not.
    expect(boxes().map((b) => b.getAttribute('data-state'))).toEqual(['checked', 'checked', 'unchecked'])
    boxes()[2]!.click()
    await until(() => expect(boxes()[2]!.getAttribute('data-state')).toBe('checked'))
    ;(await dialogButton('Save')).click()

    await until(() => expect(calls).toContain('PUT /api/rooms/r1/people'))
    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')!
    expect(JSON.parse(put[1]!.body as string)).toEqual(['p1', 'p2', 'p-admin'])
  })

  it('creating_a_room_posts_it_and_refreshes_the_list', async () => {
    const { wrapper, calls, fetchMock } = await mountPage([])

    await wrapper.get('[data-new-room]').trigger('click')
    await until(() => expect(dialog()?.querySelector('input#room-name')).not.toBeNull())
    const nameInput = dialog()!.querySelector<HTMLInputElement>('input#room-name')!
    nameInput.value = 'Kitchen table'
    nameInput.dispatchEvent(new Event('input'))
    await flush()
    dialog()!.querySelector<HTMLFormElement>('form#create-room-form')!.dispatchEvent(new Event('submit', { cancelable: true }))
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('POST /api/rooms')
    const post = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')
    expect(JSON.parse(post![1]!.body as string)).toEqual({ name: 'Kitchen table', people: [], agents: [] })
    expect(calls.filter((c) => c === 'GET /api/admin/rooms')).toHaveLength(2)
    expect(dialog()).toBeNull()
  })

  it('the_page_asks_for_no_room_settings', async () => {
    const { wrapper, calls } = await mountPage([room({ id: 'r1', name: 'Kitchen table', people: ['p1'] })])

    // The rooms and the create form are drawn, and no shared-room setting was asked for or is shown.
    expect(wrapper.get('[data-room="r1"]').text()).toContain('Kitchen table')
    expect(calls.filter((c) => c.includes('/api/admin/room-settings'))).toEqual([])
    expect(wrapper.find('[data-room-settings]').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('earlier files')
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
    expect(wrapper.get('[data-room="r2"] [data-owner]').text()).toBe('Owner: None')
    expect(wrapper.get('[data-room="r3"] [data-owner]').text()).toBe('Owner: None')
  })

  it('an_archived_room_wears_an_archived_badge_and_an_active_one_does_not', async () => {
    const { wrapper } = await mountPage([
      room({ id: 'r1', name: 'Kitchen table', people: ['p1'] }),
      room({ id: 'r2', name: 'Attic', people: ['p1'], archivedAt: FIXED_AT, archivedBy: 'p-admin' }),
    ])

    expect(wrapper.find('[data-room="r1"] [data-archived]').exists()).toBe(false)
    expect(wrapper.get('[data-room="r2"] [data-archived]').text()).toBe('Archived')
  })

  it('shows_a_retention_badge_only_when_chat_retention_is_enabled', async () => {
    const { wrapper } = await mountPage([
      room({ id: 'r1', name: 'Kitchen table', people: ['p1'], chatRetentionDays: 0 }),
      room({ id: 'r2', name: 'Attic', people: ['p1'], chatRetentionDays: 30 }),
      room({ id: 'r3', name: 'Cellar', people: ['p1'], chatRetentionDays: 1 }),
    ])

    expect(wrapper.find('[data-room="r1"] [data-room-retention-badge]').exists()).toBe(false)
    expect(wrapper.get('[data-room="r2"] [data-room-retention-badge]').text()).toBe('Auto-delete: 30 days')
    expect(wrapper.get('[data-room="r3"] [data-room-retention-badge]').text()).toBe('Auto-delete: 1 day')
  })

  const openChats = async (wrapper: VueWrapper) => {
    const disclosure = wrapper.findAll('[data-room="r1"] button').find((b) => b.text() === 'Threads')!
    await disclosure.trigger('click')
    return disclosure
  }
  const chatRows = [
    // The server sends an id and a start time. A title, a starter and a count are put here anyway, so that a page that shows one fails.
    // The two chats started on one day, at different times, so that only the time tells them apart. Newest first, as the server answers.
    { id: 'c2', startedAt: '2026-11-12T15:45:00Z', startedBy: null, messages: 1, title: 'Another secret' },
    { id: 'c1', startedAt: FIXED_AT, startedBy: 'p2', messages: 3, title: 'Secret plans' },
  ]
  const oneRoom = [room({ id: 'r1', name: 'Kitchen table', people: ['p1'] })]
  /** Opens the first chat's delete dialog. */
  async function askToDelete(wrapper: VueWrapper) {
    await openChats(wrapper)
    await until(() => expect(wrapper.find('[data-room="r1"] [data-chat="c1"]').exists()).toBe(true))
    await wrapper.get('[data-room="r1"] [data-chat="c1"] button').trigger('click')
    await until(() => expect(dialog()).not.toBeNull())
  }

  it('an_admin_deletes_a_chat_by_its_date_and_time', async () => {
    const { wrapper, calls, fetchMock, chat, client } = await mountPage(oneRoom, undefined, {
      extra: {
        'GET /api/admin/rooms/r1/threads': { status: 200, body: chatRows },
        // The admin is not in the room, so the server declines to count.
        'GET /api/threads/c1/loss': { status: 404 },
        'DELETE /api/threads/c1': { status: 200, body: { threadId: 'c1', requestedAt: FIXED_AT, completedAt: null } },
      },
    })

    // Nothing is read until the disclosure is opened.
    expect(calls).not.toContain('GET /api/admin/rooms/r1/threads')
    const disclosure = wrapper.findAll('[data-room="r1"] button').find((b) => b.text() === 'Threads')!
    expect(disclosure.attributes('aria-expanded')).toBe('false')
    await disclosure.trigger('click')
    await until(() => expect(wrapper.findAll('[data-room="r1"] [data-chat-line]').map((l) => l.text())).toEqual([
      'Started 12 November 2026, 15:45',
      'Started 12 November 2026, 12:00',
    ]))
    expect(disclosure.attributes('aria-expanded')).toBe('true')
    // The toggle names the list it shows, and each Delete button is described by the line of its own chat.
    const controls = disclosure.attributes('aria-controls')
    expect(controls).toBeTruthy()
    expect(document.getElementById(controls!)?.querySelectorAll('[data-chat-line]')).toHaveLength(2)
    for (const id of ['c1', 'c2']) {
      const row = wrapper.get(`[data-room="r1"] [data-chat="${id}"]`)
      const describedBy = row.get('button').attributes('aria-describedby')
      expect(describedBy).toBeTruthy()
      expect(document.getElementById(describedBy!)).toBe(row.get('[data-chat-line]').element)
    }
    expect(wrapper.get('[data-room="r1"]').text()).not.toContain('Secret plans')
    expect(wrapper.get('[data-room="r1"]').text()).not.toContain('Another secret')
    // No starter's name and no count: only when each chat started.
    const listed = document.getElementById(controls!)!.textContent ?? ''
    expect(listed).not.toContain('The reader')
    expect(listed).not.toMatch(/message/i)

    // The server declined to count, so the dialog has no counts to wait for: it says so, and still asks.
    await wrapper.get('[data-room="r1"] [data-chat="c1"] button').trigger('click')
    await until(() => expect(dialog()?.querySelector('[data-withheld]')?.textContent).toContain('You are not a member of this room, so its contents are hidden.'))
    expect(dialog()!.textContent).toContain('This cannot be undone. Deleted data is purged from backups after the retention period.')
    expect(dialog()!.textContent).not.toContain('Loading deletion summary…')
    expect(calls).toContain('GET /api/threads/c1/loss')
    expect(calls).not.toContain('DELETE /api/threads/c1')
    expect(findButton('Delete')!.disabled).toBe(false)

    findButton('Delete')!.click()
    // The chats are read again once it is gone; that is the last thing the delete does.
    await until(() => expect(calls.filter((c) => c === 'GET /api/admin/rooms/r1/threads')).toHaveLength(2))
    await until(() => expect(dialog()).toBeNull())
    await until(() => expect(client.isFetching() + client.isMutating()).toBe(0))
    const deletes = fetchMock.mock.calls.filter(([, init]) => init?.method === 'DELETE').map(([input]) => String(input))
    expect(deletes).toEqual(['/api/threads/c1'])
    // The deleter hears once.
    expect(toast.success).toHaveBeenCalledTimes(1)
    expect(toast.success).toHaveBeenCalledWith('Thread deleted.')
    expect(toast.error).not.toHaveBeenCalled()
    expect(chat.departed).toBeNull()
  })

  it('an_admin_sees_when_a_chat_started_in_their_own_zone_date_and_time_together', async () => {
    // The suite pins TZ=UTC, where a formatter fixed to UTC reads the same. In Tokyo (UTC+9) 12:00 is 21:00 the same day and 15:45 is
    // 00:45 the next day, so a line fixed to UTC, or one that takes its date and its time from different zones, is wrong.
    const zone = process.env.TZ
    process.env.TZ = 'Asia/Tokyo'
    try {
      const { wrapper } = await mountPage(oneRoom, undefined, { extra: { 'GET /api/admin/rooms/r1/threads': { status: 200, body: chatRows } } })
      await openChats(wrapper)
      await until(() => expect(wrapper.findAll('[data-room="r1"] [data-chat-line]').map((l) => l.text())).toEqual([
        'Started 13 November 2026, 00:45',
        'Started 12 November 2026, 21:00',
      ]))
    } finally {
      if (zone === undefined) delete process.env.TZ
      else process.env.TZ = zone
    }
  })

  describe('a_chat_delete_by_an_admin_who_is_in_the_room', () => {
    // An admin in the room is counted for, like anyone: the dialog holds Delete until it has read what goes.
    const inRoom = [room({ id: 'r1', name: 'Kitchen table', people: ['p1', 'p-admin'] })]
    const threadRoutes = { 'GET /api/admin/rooms/r1/threads': { status: 200, body: chatRows } } satisfies Record<string, Route>

    it('is_held_while_the_counts_are_being_read_and_says_nothing_is_withheld', async () => {
      const { wrapper, calls, release } = await mountPage(inRoom, undefined, { extra: threadRoutes, hold: 'GET /api/threads/c1/loss' })
      await askToDelete(wrapper)
      await until(() => expect(calls).toContain('GET /api/threads/c1/loss'))
      await until(() => expect(dialog()?.querySelector('[data-reading]')).not.toBeNull())
      // Nothing to delete with yet: no consequence sentence, and no claim that the counts are withheld.
      expect(findButton('Delete')!.disabled).toBe(true)
      expect(dialog()!.querySelector('[data-withheld]')).toBeNull()
      expect(dialog()!.textContent).not.toContain('backups within')

      release({ status: 200, body: loss })
      await until(() => expect(findButton('Delete')!.disabled).toBe(false))
      expect(dialog()!.querySelector('[data-reading]')).toBeNull()
      expect(dialog()!.querySelector('[data-withheld]')).toBeNull()
      expect(dialog()!.textContent).toContain('This cannot be undone. Deleted data is purged from backups within 30 days.')
    })

    it('stays_held_when_the_counts_cannot_be_read', async () => {
      const { wrapper, calls } = await mountPage(inRoom, undefined, {
        extra: { ...threadRoutes, 'GET /api/threads/c1/loss': { status: 500, body: { title: 'The server could not count.' } } },
      })
      await askToDelete(wrapper)
      await until(() => expect(dialog()?.querySelector('[data-loss-error]')).not.toBeNull())
      expect(calls).toContain('GET /api/threads/c1/loss')
      expect(dialog()!.textContent).toContain('Could not load deletion summary.')
      expect(dialog()!.querySelector('[data-withheld]')).toBeNull()
      expect(findButton('Delete')!.disabled).toBe(true)
      expect(toast.error).toHaveBeenCalledWith('Could not load deletion summary.')
    })

    it('does_not_leave_the_chat_menu_waiting_on_a_withheld_answer_it_never_asked_for', async () => {
      // The admin page has just been refused counts for c1 (it is not in the room): that null is cached.
      const { wrapper, table, client, pinia } = await mountPage(oneRoom, undefined, {
        extra: { ...threadRoutes, 'GET /api/threads/c1/loss': { status: 404 } },
      })
      await askToDelete(wrapper)
      await until(() => expect(dialog()?.querySelector('[data-withheld]')).not.toBeNull())
      findButton('Cancel')!.click()
      await until(() => expect(dialog()).toBeNull())
      expect(client.getQueryData(keys.lifecycle.adminThreadLoss('c1'))).toBeNull()
      expect(client.getQueryData(keys.lifecycle.threadLoss('c1', false))).toBeUndefined()

      // The same person then opens the same chat's own menu, in the same cache, and the server now counts for them.
      table['GET /api/threads/c1/loss'] = { status: 200, body: loss }
      const menu = mount(ChatMenu, {
        props: { thread: { id: 'c1', title: 'Plan', startedAt: FIXED_AT, listening: [], canDelete: true } },
        global: { plugins: [pinia, queryPlugin(client)] },
        attachTo: document.body,
      })
      wrappers.push(menu)
      await openMenu(menu, 'Plan')
      ;(await menuItem('Delete thread')).click()
      await until(() => expect(findButton('Delete')?.disabled).toBe(false))
      expect(dialog()!.textContent).toContain('This cannot be undone. Deleted data is purged from backups within 30 days.')
      expect(dialog()!.textContent).not.toContain('Loading deletion summary…')
    })

    it('the_two_screens_keep_their_counts_under_different_keys', () => {
      expect(keys.lifecycle.adminThreadLoss('c1')).not.toEqual(keys.lifecycle.threadLoss('c1', false))
      expect(keys.lifecycle.adminThreadLoss('c1')[0]).toBe(keys.lifecycle.root()[0])
    })
  })

  it('a_room_with_no_chats_says_so', async () => {
    const { wrapper } = await mountPage(oneRoom, undefined, {
      extra: { 'GET /api/admin/rooms/r1/threads': { status: 200, body: [] } },
    })
    await openChats(wrapper)
    await until(() => expect(wrapper.get('[data-room="r1"] [data-no-chats]').text()).toBe('No threads yet.'))
  })

  it('a_failed_chat_list_says_so', async () => {
    const { wrapper } = await mountPage(oneRoom, undefined, {
      extra: { 'GET /api/admin/rooms/r1/threads': { status: 500, body: { title: 'Could not load threads.' } } },
    })
    await openChats(wrapper)
    await until(() => expect(wrapper.get('[data-room="r1"] [data-chats-error]').text()).toBe('Could not load threads.'))
  })

  describe('a_room_menu_action_reads_the_admin_list_again', () => {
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
    const click = async (label: string) => (await menuItem(label)).click()
    const press = async (label: string) => {
      const b = await dialogButton(label)
      await until(() => expect(b.disabled).toBe(false))
      b.click()
    }

    const cases: { action: string; archived?: boolean; inRoom?: boolean; call: string; run: () => Promise<void> }[] = [
      { action: 'rename', call: 'PUT /api/rooms/r1/name', run: async () => { await click('Rename'); await typeName('Allotment'); await press('Save') } },
      { action: 'people', call: 'PUT /api/rooms/r1/people', run: async () => { await click('Manage members'); await press('Save') } },
      { action: 'hand_on', call: 'PUT /api/rooms/r1/owner', run: async () => { await click('Transfer ownership…'); (await dialogButton('The reader')).click(); await press('Transfer ownership') } },
      { action: 'archive', call: 'POST /api/rooms/r1/archive', run: async () => { await click('Archive') } },
      { action: 'restore', archived: true, call: 'POST /api/rooms/r1/restore', run: async () => { await click('Restore') } },
      { action: 'archive_instead_of_delete', call: 'POST /api/rooms/r1/archive', run: async () => { await click('Delete'); await press('Archive instead') } },
      { action: 'delete', call: 'DELETE /api/rooms/r1', run: async () => { await click('Delete'); await typeName('Kitchen table'); await press('Delete') } },
      // The admin is in the room (and does not look after it), so Leave is theirs.
      { action: 'leave', inRoom: true, call: 'POST /api/rooms/r1/leave', run: async () => { await click('Leave') } },
    ]

    it.each(cases)('$action', async ({ archived, inRoom, call, run }) => {
      const { wrapper, calls } = await mountPage(
        [room({ id: 'r1', name: 'Kitchen table', people: inRoom ? ['p1', 'p2', 'p-admin'] : ['p1', 'p2'], owner: 'p1', archivedAt: archived ? FIXED_AT : null, archivedBy: archived ? 'p-admin' : null })],
        undefined, { me: admin, extra: roomRoutes },
      )
      expect(calls.filter((c) => c === 'GET /api/admin/rooms')).toHaveLength(1)
      await openMenu(wrapper, 'Kitchen table')
      await run()

      await until(() => expect(calls).toContain(call))
      await until(() => expect(calls.filter((c) => c === 'GET /api/admin/rooms')).toHaveLength(2))
    })

    it('deleting_from_the_admin_page_withholds_the_counts_and_leaves_an_open_room_alone', async () => {
      const elsewhere = room({ id: 'r9', name: 'Elsewhere', people: ['p-admin'], owner: 'p-admin' })
      const { wrapper, chat, calls, client } = await mountPage(
        [room({ id: 'r1', name: 'Kitchen table', people: ['p1', 'p2'] })], undefined,
        { extra: roomRoutes, directory: [elsewhere], open: 'r9' },
      )
      await openMenu(wrapper, 'Kitchen table')
      await click('Delete')
      await until(() => expect(dialog()?.querySelector('[data-withheld]')?.textContent).toContain('You are not a member of this room, so its contents are hidden.'))

      expect(calls).toContain('GET /api/rooms/r1/loss')
      // A refusal to count is not a failure and not "still reading": the name stands in the way.
      expect(dialog()!.textContent).toContain('This cannot be undone. Deleted data is purged from backups after the retention period.')
      expect(dialog()!.textContent).not.toContain('Loading deletion summary…')
      expect(dialog()!.textContent).not.toContain('backups within')
      expect(findButton('Delete')!.disabled).toBe(true)
      await typeName('Kitchen table')
      await press('Delete')

      await until(() => expect(calls).toContain('DELETE /api/rooms/r1'))
      await until(() => expect(dialog()).toBeNull())
      await until(() => expect(client.isFetching() + client.isMutating()).toBe(0))
      // One toast for the deleter; the room open elsewhere is still open and nobody was sent home.
      expect(toast.success).toHaveBeenCalledTimes(1)
      expect(toast.success).toHaveBeenCalledWith('Room deleted.')
      expect(toast.error).not.toHaveBeenCalled()
      expect(chat.departed).toBeNull()
      expect(chat.currentRoomId).toBe('r9')
    })

    it('creates_a_group_scoped_room_and_shows_group_and_agent_badges', async () => {
      const { wrapper, calls, fetchMock } = await mountPage(
        [room({ id: 'r1', name: 'Eng Sync', people: ['p1'], agents: ['a1'], groupId: 'g-eng', openToGroup: true })],
        undefined,
        {
          extra: {
            'GET /api/groups': {
              status: 200,
              body: [{ id: 'g-eng', name: 'Engineering', slug: 'engineering', description: '', members: ['p1'], managers: ['p1'], externalClaim: null, createdAt: FIXED_AT, updatedAt: FIXED_AT }],
            },
          },
        },
      )

      const card = wrapper.get('[data-room="r1"]')
      expect(card.get('[data-room-group]').text()).toBe('Engineering (all members)')
      expect(card.get('[data-room-agents]').text()).toContain('The cartographer')

      await wrapper.get('[data-new-room]').trigger('click')
      await until(() => expect(dialog()?.querySelector('input#room-name')).not.toBeNull())
      const nameInput = dialog()!.querySelector<HTMLInputElement>('input#room-name')!
      nameInput.value = 'Eng Standup'
      nameInput.dispatchEvent(new Event('input'))
      await flush()
      wrapper.findComponent({ name: 'Select' }).vm.$emit('update:modelValue', 'g-eng')
      await flush()
      const checkboxes = [...dialog()!.querySelectorAll<HTMLButtonElement>('button[role="checkbox"]')]
      // Index 0: Everyone in org, Index 1: Open to everyone in this group
      checkboxes[1]!.click()
      await flush()
      dialog()!.querySelector<HTMLFormElement>('form#create-room-form')!.dispatchEvent(new Event('submit', { cancelable: true }))
      for (let i = 0; i < 4; i++) await flush()

      expect(calls).toContain('POST /api/rooms')
      const post = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')
      expect(JSON.parse(post![1]!.body as string)).toEqual({
        name: 'Eng Standup',
        people: [],
        agents: [],
        groupId: 'g-eng',
        openToGroup: true,
      })
    })
  })
})
