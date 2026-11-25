import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import { createMemoryHistory, createRouter } from 'vue-router'
import { useSession } from '@/features/auth/store'
import ChatPage from '@/features/chat/pages/ChatPage.vue'
import { useChat } from '@/features/chat/store'
import type { Loss, PersonSummary, Room, Thread } from '@/features/chat/types'
import { openedMenu, queryPlugin, testQueryClient } from './helpers'

// The page opens a hub connection; these specs are about what the person sees, so the hub is a stand-in.
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

const people: PersonSummary[] = [
  { id: 'p-owner', displayName: 'The owner', role: 'Member' },
  { id: 'p-member', displayName: 'The member', role: 'Member' },
]
const sharedRoom = (over: Partial<Room> = {}): Room => ({
  id: 'r1', kind: 'Shared', name: 'Garden', agents: [], people: ['p-owner', 'p-member'], owner: 'p-owner', canManage: true, archivedAt: null, archivedBy: null, ...over,
})
const thread: Thread = { id: 't1', title: 'Plan the beds', startedAt: '2026-11-11T19:47:00Z', listening: [], canDelete: true }
const loss: Loss = { chats: 1, sharedFiles: 2, sharedBytes: 10, workspace: 'hidden', workspaceFiles: null, workspaceBytes: null, backupDays: 30, offBoxCopy: false }

type Reply = { status: number; body?: unknown }
type Route = Reply | (() => Reply) | { wait: Promise<Reply> }
/** A reply held back until the test lets it go. */
function held() {
  let release!: (r: Reply) => void
  const wait = new Promise<Reply>((resolve) => { release = resolve })
  return { route: { wait }, release }
}

/** The chats the server still has in the room: what a re-read of the list gets, so a deleted chat stays deleted. */
let serverThreads: Thread[] = []
/** The rooms the server lists for this person: what a re-read of the directory gets, so a room they left stays gone. */
let serverRooms: Room[] = []

const wrappers: VueWrapper[] = []
async function mountPage(path: string, routes: Record<string, Route>, me = 'p-owner', room: Room = sharedRoom()) {
  const calls: string[] = []
  serverRooms = [room]
  const table: Record<string, Route> = {
    'GET /api/rooms': () => ({ status: 200, body: serverRooms }),
    'GET /api/people': { status: 200, body: people },
    'GET /api/agents': { status: 200, body: [] },
    'GET /api/rooms/r1/threads': () => ({ status: 200, body: serverThreads }),
    'GET /api/rooms/r1/notices': { status: 200, body: [] },
    'GET /api/threads/t1/messages?last=100': { status: 200, body: [] },
    'GET /api/threads/t1/approvals': { status: 200, body: [] },
    'GET /api/threads/t1/files': { status: 200, body: [] },
    'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
    ...routes,
  }
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
    const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}${url.search}`
    calls.push(key)
    const found = table[key]
    if (!found) throw new Error(`unexpected fetch: ${key}`)
    const reply = typeof found === 'function' ? found() : 'wait' in found ? await found.wait : found
    return new Response(reply.body === undefined ? null : JSON.stringify(reply.body), { status: reply.status, headers: { 'Content-Type': 'application/json' } })
  }))
  // A wide screen shows the room's conversations beside the open one, where both menus are.
  vi.stubGlobal('matchMedia', vi.fn(() => ({ matches: true, media: '', addEventListener: vi.fn(), removeEventListener: vi.fn() })))

  const pinia = createPinia()
  setActivePinia(pinia)
  useSession().me = { personId: me, displayName: 'Me', role: 'Member', orgName: 'Home' }
  const chat = useChat()
  chat.rooms = [room]
  chat.people = people
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/', name: 'home', component: { render: () => null } },
      { path: '/rooms/:roomId', name: 'room', component: { render: () => null } },
      { path: '/rooms/:roomId/threads/:threadId', name: 'thread', component: { render: () => null } },
    ],
  })
  await router.push(path)
  const wrapper = mount(ChatPage, {
    global: {
      plugins: [pinia, router, queryPlugin(testQueryClient())],
      stubs: {
        AppShell: { template: '<div><slot /></div>' },
        Conversation: { template: '<div data-conversation><slot name="end" /></div>' },
        NavButton: { template: '<div />' },
        SpeakerAvatar: { template: '<div />' },
      },
    },
    attachTo: document.body,
  })
  wrappers.push(wrapper)
  await settle()
  return { wrapper, router, chat, calls }
}

const settle = async () => { for (let i = 0; i < 5; i++) await flushPromises() }
/** The menu the last openMenu opened: items are looked up inside it, never document-wide, so a menu left over from elsewhere cannot answer. */
let opened: HTMLElement | null = null
const menuItem = (label: string) => [...opened!.querySelectorAll<HTMLElement>('[role="menuitem"]')].find((e) => e.textContent?.trim() === label)!
const dialog = () => document.querySelector('[role="dialog"]') as HTMLElement | null
const dialogButton = (label: string) => [...dialog()!.querySelectorAll('button')].find((b) => b.textContent?.trim() === label) as HTMLButtonElement
async function openMenu(wrapper: VueWrapper, label: string) {
  const trigger = wrapper.get(`button[aria-label="${label}"]`)
  opened = await openedMenu(async () => {
    await trigger.trigger('click')
    await settle()
  })
}
async function typeName(value: string) {
  const input = dialog()!.querySelector<HTMLInputElement>('input[type="text"]')!
  input.value = value
  input.dispatchEvent(new Event('input'))
  await settle()
}
/** Every toast the person was shown, whatever its kind. */
const toasts = () =>
  [toast.info, toast.success, toast.error, toast.message]
    .flatMap((spy) => vi.mocked(spy).mock.calls.map((c, i) => ({ text: c[0], order: vi.mocked(spy).mock.invocationCallOrder[i]! })))
    .sort((a, b) => a.order - b.order)
    .map((t) => t.text)

beforeEach(() => {
  serverThreads = [thread]
  for (const kind of ['info', 'success', 'error', 'message'] as const) vi.spyOn(toast, kind).mockImplementation(() => '')
})
afterEach(() => {
  while (wrappers.length) wrappers.pop()!.unmount()
  document.body.innerHTML = ''
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

const DELETED_ROOM = { status: 200, body: { roomId: 'r1', requestedAt: '2026-11-12T10:00:00Z', completedAt: null } }
const DELETED_CHAT = { status: 200, body: { threadId: 't1', requestedAt: '2026-11-12T10:00:00Z', completedAt: null } }

/** Deleting the open room from its menu, with the DELETE held until `release`. */
async function startRoomDelete() {
  const slow = held()
  const page = await mountPage('/rooms/r1/threads/t1', { 'GET /api/rooms/r1/loss': { status: 200, body: loss }, 'DELETE /api/rooms/r1': slow.route })
  await openMenu(page.wrapper, 'Actions for Garden')
  menuItem('Delete').click()
  await settle()
  await typeName('Garden')
  dialogButton('Delete').click()
  await settle()
  return { ...page, release: () => slow.release(DELETED_ROOM) }
}

/** Deleting the open chat from its menu, with the DELETE held until `release`. */
async function startChatDelete() {
  const slow = held()
  const page = await mountPage('/rooms/r1/threads/t1', { 'GET /api/threads/t1/loss': { status: 200, body: loss }, 'DELETE /api/threads/t1': slow.route })
  await openMenu(page.wrapper, 'Actions for Plan the beds')
  menuItem('Delete this chat').click()
  await settle()
  dialogButton('Delete').click()
  await settle()
  return { ...page, release: () => slow.release(DELETED_CHAT) }
}

describe('whoever deletes a room or a chat sees exactly one toast', () => {
  it('the_deleter_of_a_room_sees_one_toast_when_the_hub_event_comes_first', async () => {
    const { router, chat, release } = await startRoomDelete()
    await chat.onRoomDeleted({ roomId: 'r1', threadId: null })
    await settle()
    release()
    await settle()
    expect(router.currentRoute.value.path).toBe('/')
    expect(toasts()).toEqual(['Room deleted.'])
  })

  it('the_deleter_of_a_room_sees_one_toast_when_the_http_response_comes_first', async () => {
    const { router, chat, release } = await startRoomDelete()
    release()
    await settle()
    await chat.onRoomDeleted({ roomId: 'r1', threadId: null })
    await settle()
    expect(router.currentRoute.value.path).toBe('/')
    expect(toasts()).toEqual(['Room deleted.'])
  })

  it('someone_else_in_the_room_is_told_it_was_deleted', async () => {
    const { router, chat } = await mountPage('/rooms/r1/threads/t1', {}, 'p-member')
    await chat.onRoomDeleted({ roomId: 'r1', threadId: null })
    await settle()
    expect(router.currentRoute.value.path).toBe('/')
    expect(toasts()).toEqual(['That room was deleted.'])
  })

  it('a_failed_room_delete_does_not_silence_the_next_departure', async () => {
    const page = await mountPage('/rooms/r1/threads/t1', {
      'GET /api/rooms/r1/loss': { status: 200, body: loss },
      'DELETE /api/rooms/r1': { status: 409, body: { title: 'Something is still running in this room.' } },
    })
    await openMenu(page.wrapper, 'Actions for Garden')
    menuItem('Delete').click()
    await settle()
    await typeName('Garden')
    dialogButton('Delete').click()
    await settle()
    expect(toasts()).toEqual(['Something is still running in this room.'])
    // Another person then deletes it for real: this person was not the deleter, and is told.
    await page.chat.onRoomDeleted({ roomId: 'r1', threadId: null })
    await settle()
    expect(toasts()).toEqual(['Something is still running in this room.', 'That room was deleted.'])
  })

  it('the_deleter_of_a_chat_sees_one_toast_when_the_hub_event_comes_first', async () => {
    const { router, chat, release } = await startChatDelete()
    serverThreads = []
    await chat.onThreadDeleted({ roomId: 'r1', threadId: 't1' })
    await settle()
    release()
    await settle()
    expect(router.currentRoute.value.path).toBe('/rooms/r1')
    expect(toasts()).toEqual(['Chat deleted.'])
  })

  it('the_deleter_of_a_chat_sees_one_toast_when_the_http_response_comes_first', async () => {
    const { router, chat, release } = await startChatDelete()
    serverThreads = []
    release()
    await settle()
    await chat.onThreadDeleted({ roomId: 'r1', threadId: 't1' })
    await settle()
    expect(router.currentRoute.value.path).toBe('/rooms/r1')
    expect(toasts()).toEqual(['Chat deleted.'])
  })

  it('someone_else_with_the_chat_open_is_told_it_was_deleted', async () => {
    const { router, chat } = await mountPage('/rooms/r1/threads/t1', {}, 'p-member')
    serverThreads = []
    await chat.onThreadDeleted({ roomId: 'r1', threadId: 't1' })
    await settle()
    expect(router.currentRoute.value.path).toBe('/rooms/r1')
    expect(toasts()).toEqual(['That chat was deleted.'])
  })
})

describe('the open room', () => {
  const notices = [
    { at: '2026-11-12T12:00:00Z', kind: 'Archived', actorName: 'The owner', subjectName: null },
    { at: '2026-11-11T12:00:00Z', kind: 'OwnerChanged', actorName: 'The admin', subjectName: 'The member' },
  ]

  it('the_newest_notice_closes_the_open_conversation', async () => {
    const { wrapper } = await mountPage('/rooms/r1/threads/t1', { 'GET /api/rooms/r1/notices': { status: 200, body: notices } })
    const conversation = wrapper.get('[data-conversation]')
    // Exactly the newest, as a plain line in the conversation: not the older one, and not a message.
    expect(conversation.findAll('[data-notice]').map((n) => n.text())).toEqual(['The owner archived this room'])
    expect(conversation.text()).not.toContain('now looks after')
  })

  it('leaving_the_open_room_sends_you_home', async () => {
    const { router, wrapper, calls } = await mountPage('/rooms/r1/threads/t1', { 'POST /api/rooms/r1/leave': { status: 204 } }, 'p-member', sharedRoom({ canManage: false }))
    await openMenu(wrapper, 'Actions for Garden')
    menuItem('Leave').click()
    await settle()
    expect(calls).toContain('POST /api/rooms/r1/leave')
    expect(router.currentRoute.value.path).toBe('/')
  })

  it('archiving_the_open_room_keeps_you_in_it_read_only_with_the_banner', async () => {
    const archivedAt = '2026-11-12T12:00:00Z'
    let archived = false
    const page = await mountPage('/rooms/r1/threads/t1', {
      'POST /api/rooms/r1/archive': { status: 204 },
    })
    // The directory answers differently once the room is archived.
    const stubbed = vi.mocked(fetch)
    const original = stubbed.getMockImplementation()!
    stubbed.mockImplementation(async (input, init) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      if (url.pathname === '/api/rooms' && (init?.method ?? 'GET') === 'GET' && archived) {
        return new Response(JSON.stringify([sharedRoom({ archivedAt, archivedBy: 'p-owner' })]), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.pathname === '/api/rooms/r1/archive') archived = true
      return original(input, init)
    })

    expect(page.wrapper.text()).not.toContain('Read-only.')
    await openMenu(page.wrapper, 'Actions for Garden')
    menuItem('Archive').click()
    await settle()

    expect(page.router.currentRoute.value.path).toBe('/rooms/r1/threads/t1')
    expect(page.wrapper.text()).toContain('Archived by The owner on 12 November. Read-only.')
  })
})

describe('a room the directory no longer lists', () => {
  const FLAGGED = { status: 204 }
  /** Leaving the open room as a member, with the leave reply held until `release`. */
  async function startLeaving() {
    const slow = held()
    const page = await mountPage('/rooms/r1/threads/t1', { 'POST /api/rooms/r1/leave': slow.route }, 'p-member', sharedRoom({ canManage: false }))
    await openMenu(page.wrapper, 'Actions for Garden')
    menuItem('Leave').click()
    await settle()
    return { ...page, release: () => slow.release(FLAGGED) }
  }
  const read = async (chat: ReturnType<typeof useChat>) => { await chat.loadDirectory().catch(() => {}); await settle() }

  it('leaving_with_the_directory_read_first_sends_you_home_with_only_the_leave_toast', async () => {
    const { router, chat, release } = await startLeaving()
    serverRooms = []
    await read(chat) // the hub's room change makes the page re-read the directory before the reply lands
    expect(router.currentRoute.value.path).toBe('/')
    release()
    await settle()
    expect(router.currentRoute.value.path).toBe('/')
    expect(toasts()).toEqual(['You left Garden.'])
  })

  it('leaving_with_the_reply_first_sends_you_home_with_only_the_leave_toast', async () => {
    const { router, chat, release } = await startLeaving()
    serverRooms = []
    release()
    await settle()
    await read(chat)
    expect(router.currentRoute.value.path).toBe('/')
    expect(toasts()).toEqual(['You left Garden.'])
  })

  it('a_refused_leave_does_not_make_a_later_removal_by_someone_else_look_like_the_persons_own', async () => {
    const page = await mountPage('/rooms/r1/threads/t1', { 'POST /api/rooms/r1/leave': { status: 409, body: { title: "You're the last person here. Delete the room instead." } } }, 'p-member', sharedRoom({ canManage: false }))
    await openMenu(page.wrapper, 'Actions for Garden')
    menuItem('Leave').click()
    await settle()
    expect(page.router.currentRoute.value.path).toBe('/rooms/r1/threads/t1')

    // The leave was refused; now someone else takes this person out of the room.
    serverRooms = []
    await page.chat.onRoomChanged({ roomId: 'r1', threadId: null })
    await settle()
    expect(page.router.currentRoute.value.path).toBe('/')
    expect(toasts()).toEqual(["You're the last person here. Delete the room instead.", "You're no longer in that room."])
  })

  it('a_directory_read_that_stops_listing_a_room_this_person_is_deleting_adds_no_notice', async () => {
    const { router, chat, release } = await startRoomDelete()
    serverRooms = []
    await chat.loadDirectory()
    await settle()
    expect(router.currentRoute.value.path).toBe('/')
    expect(toasts()).toEqual([])
    release()
    await settle()
    expect(toasts()).toEqual(['Room deleted.'])
  })

  it('being_taken_out_of_the_open_room_by_someone_else_sends_you_home_with_one_notice', async () => {
    const { router, chat } = await mountPage('/rooms/r1/threads/t1', {}, 'p-member', sharedRoom({ canManage: false }))
    serverRooms = []
    await chat.onRoomChanged({ roomId: 'r1', threadId: null }) // what the hub sends
    await settle()
    expect(router.currentRoute.value.path).toBe('/')
    expect(toasts()).toEqual(["You're no longer in that room."])
  })

  it('a_failed_directory_read_leaves_the_page_alone', async () => {
    const { router, chat } = await mountPage('/rooms/r1/threads/t1', { 'GET /api/rooms': { status: 500, body: { title: 'nope' } } }, 'p-member', sharedRoom({ canManage: false }))
    await read(chat)
    expect(router.currentRoute.value.path).toBe('/rooms/r1/threads/t1')
    expect(chat.currentRoomId).toBe('r1')
    expect(toasts()).toEqual([])
  })

  it('an_archived_room_is_still_listed_so_you_stay_in_it', async () => {
    const { router, chat } = await mountPage('/rooms/r1/threads/t1', {}, 'p-member', sharedRoom({ canManage: false }))
    serverRooms = [sharedRoom({ canManage: false, archivedAt: '2026-11-12T12:00:00Z', archivedBy: 'p-owner' })]
    await read(chat)
    expect(router.currentRoute.value.path).toBe('/rooms/r1/threads/t1')
    expect(chat.currentRoom?.archivedAt).not.toBeNull()
    expect(toasts()).toEqual([])
  })
})

describe('a question about a room', () => {
  it('goes away when another room is opened, so it is never answered for that one', async () => {
    const { router, wrapper, chat, calls } = await mountPage('/rooms/r1/threads/t1', {
      'GET /api/rooms/r2/threads': { status: 200, body: [] },
      'GET /api/rooms/r2/notices': { status: 200, body: [] },
    })
    chat.rooms = serverRooms = [sharedRoom(), sharedRoom({ id: 'r2', name: 'Kitchen' })]
    await openMenu(wrapper, 'Actions for Garden')
    menuItem("Reset the room's computer").click()
    await settle()
    expect(dialog()!.textContent).toContain("Reset the room's computer?")

    await router.push('/rooms/r2')
    await settle()

    wrapper.get('button[aria-label="Actions for Kitchen"]')
    expect(dialog()).toBeNull()
    expect(calls.filter((c) => !c.startsWith('GET'))).toEqual([])
  })
})

describe('what this person deleted is told apart per room and per chat', () => {
  // The marker is for one id: another room or chat going at the same time is not this person's doing.
  it('another_rooms_departure_is_still_told_while_this_persons_delete_is_pending', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    useSession().me = { personId: 'p-owner', displayName: 'Me', role: 'Member', orgName: 'Home' }
    const chat = useChat()
    chat.beginSelfDelete('room', 'room-a') // the request for A is on its way
    chat.currentRoomId = 'room-b'
    vi.stubGlobal('fetch', vi.fn(async () => new Response('[]', { status: 200, headers: { 'Content-Type': 'application/json' } })))

    await chat.onRoomDeleted({ roomId: 'room-b', threadId: null })
    expect(chat.departed?.own).toBeFalsy()
  })

  it('another_chats_departure_is_still_told_while_this_persons_delete_is_pending', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    useSession().me = { personId: 'p-owner', displayName: 'Me', role: 'Member', orgName: 'Home' }
    const chat = useChat()
    chat.beginSelfDelete('thread', 'chat-a')
    chat.currentRoomId = 'room-b'
    chat.currentThreadId = 'chat-b'
    await chat.onThreadDeleted({ roomId: 'room-b', threadId: 'chat-b' })
    expect(chat.departed?.own).toBeFalsy()
    // Control: the marked chat is this person's own.
    chat.currentThreadId = 'chat-a'
    await chat.onThreadDeleted({ roomId: 'room-b', threadId: 'chat-a' })
    expect(chat.departed?.own).toBe(true)
  })
})
