import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import ChatMenu from '@/features/chat/components/ChatMenu.vue'
import ThreadList from '@/features/chat/components/ThreadList.vue'
import { useChat } from '@/features/chat/store'
import type { Loss, Thread } from '@/features/chat/types'
import { openedMenu, queryPlugin, testQueryClient } from './helpers'

const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

const thread = (id: string, over: Partial<Thread> = {}): Thread => ({ id, title: `Chat ${id}`, startedAt: '2026-11-11T19:47:00Z', listening: [], canDelete: false, ...over })
const loss: Loss = { chats: 1, sharedFiles: 2, sharedBytes: 10, workspace: 'hidden', workspaceFiles: null, workspaceBytes: null, backupDays: 30, offBoxCopy: false }

type Reply = { status: number; body?: unknown }
/** A reply that is worked out when the request arrives, or one that waits until `release` is called. */
type Route = Reply | (() => Reply) | { wait: Promise<Reply> }
/** Stubs fetch by method, path and query string, and records each call as "METHOD /path[?query]". */
function stubFetch(routes: Record<string, Route>) {
  const calls: string[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
    const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}${url.search}`
    calls.push(key)
    const found = routes[key]
    if (!found) throw new Error(`unexpected fetch: ${key}`)
    const route = typeof found === 'function' ? found() : 'wait' in found ? await found.wait : found
    return new Response(route.body === undefined ? null : JSON.stringify(route.body), { status: route.status, headers: { 'Content-Type': 'application/json' } })
  }))
  return calls
}

/** A reply held back until the test lets it go. */
function held() {
  let release!: (r: Reply) => void
  const wait = new Promise<Reply>((resolve) => { release = resolve })
  return { route: { wait }, release }
}

const wrappers: VueWrapper[] = []
function setup(threads: Thread[], roomKind: 'Private' | 'Shared' = 'Shared') {
  const pinia = createPinia()
  setActivePinia(pinia)
  const chat = useChat()
  chat.rooms = [{ id: 'r1', kind: roomKind, name: 'Garden', agents: [], people: [], owner: null, canManage: false, archivedAt: null, archivedBy: null }]
  chat.currentRoomId = 'r1'
  chat.threads = threads
  return { chat, plugins: [pinia, queryPlugin(testQueryClient())] }
}
const mountMenu = (t: Thread) => {
  const { plugins, chat } = setup([t])
  const w = mount(ChatMenu, { props: { thread: t }, global: { plugins }, attachTo: document.body })
  wrappers.push(w)
  return { w, chat }
}
const mountList = (threads: Thread[], roomKind: 'Private' | 'Shared' = 'Shared') => {
  const { plugins, chat } = setup(threads, roomKind)
  const w = mount(ThreadList, { global: { plugins }, attachTo: document.body })
  wrappers.push(w)
  return { w, chat }
}

const settle = () => flushPromises()
/** The menu the last openMenu opened: items are looked up inside it, never document-wide, so a menu left over from elsewhere cannot answer. */
let opened: HTMLElement | null = null
async function openMenu(w: VueWrapper, title: string) {
  const trigger = w.get(`button[aria-label="Actions for ${title}"]`)
  opened = await openedMenu(async () => {
    await trigger.trigger('click')
    await settle()
  })
}
const itemsOf = () => [...opened!.querySelectorAll<HTMLElement>('[role="menuitem"]')]
const menuItems = () => itemsOf().map((e) => e.textContent?.trim())
const menuItem = (label: string) => itemsOf().find((e) => e.textContent?.trim() === label)!
const dialog = () => document.querySelector('[role="dialog"]') as HTMLElement | null
const dialogButton = (label: string) => [...dialog()!.querySelectorAll('button')].find((b) => b.textContent?.trim() === label) as HTMLButtonElement

beforeEach(() => vi.spyOn(toast, 'error').mockImplementation(() => ''))
afterEach(() => {
  while (wrappers.length) wrappers.pop()!.unmount()
  document.body.innerHTML = ''
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('ChatMenu', () => {
  it('anyone_who_may_delete_a_chat_is_offered_hide_as_well', async () => {
    stubFetch({})
    const starter = mountMenu(thread('t1', { canDelete: true }))
    await openMenu(starter.w, 'Chat t1')
    // Pin first, then Hide, rename, continue, recording toggle, yolo toggle, notifications submenu, Delete after it as the destructive item.
    expect(menuItems()).toEqual(['Pin thread', 'Hide thread', 'Rename thread', 'Continue in new thread', 'Off the record', 'Enable auto-approve', 'Notifications (All)', 'Delete thread'])
  })

  it('everyone_else_is_offered_only_hide', async () => {
    stubFetch({})
    const member = mountMenu(thread('t2', { canDelete: false }))
    await openMenu(member.w, 'Chat t2')
    expect(menuItems()).toEqual(['Pin thread', 'Hide thread', 'Rename thread', 'Continue in new thread', 'Off the record', 'Enable auto-approve', 'Notifications (All)'])
  })

  it('toggles_yolo_mode_with_confirm_dialog', async () => {
    const until = '2099-01-01T20:00:00Z'
    const calls = stubFetch({
      'PUT /api/threads/t1/yolo': () => ({ status: 200, body: { active: true, until } }),
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    useSession().me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Org' }
    const chat = useChat()
    chat.rooms = [{ id: 'r1', kind: 'Shared', name: 'Garden', agents: [], people: [], owner: null, canManage: false, archivedAt: null, archivedBy: null }]
    chat.currentRoomId = 'r1'
    chat.threads = [thread('t1', { yolo: [] })]
    const w = mount(ThreadList, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    wrappers.push(w)

    await openMenu(w, 'Chat t1')
    expect(menuItems()).toContain('Enable auto-approve')
    menuItem('Enable auto-approve').click()
    await settle()
    expect(dialog()!.textContent).toContain('Enable auto-approve for 8 hours?')
    expect(calls).toEqual([])

    dialogButton('Enable auto-approve').click()
    await settle()
    expect(calls).toEqual(['PUT /api/threads/t1/yolo'])
    expect(chat.threads[0]!.yolo).toEqual([{ personId: 'p1', until }])

    // Now the menu offers Turn off yolo mode, which disables immediately.
    stubFetch({ 'PUT /api/threads/t1/yolo': { status: 200, body: { active: false, until: null } } })
    await openMenu(w, 'Chat t1')
    expect(menuItems()).toContain('Disable auto-approve')
    menuItem('Disable auto-approve').click()
    await settle()
    expect(chat.threads[0]!.yolo).toEqual([])
  })

  it('toggles_off_the_record_and_hides_toggle_when_archived', async () => {
    const calls = stubFetch({ 'POST /api/threads/t1/record': { status: 204 } })
    const { w, chat } = mountList([thread('t1', { offRecord: false })])
    await openMenu(w, 'Chat t1')
    expect(menuItems()).toContain('Off the record')
    menuItem('Off the record').click()
    await settle()
    expect(calls).toEqual(['POST /api/threads/t1/record'])
    expect(chat.threads[0]!.offRecord).toBe(true)

    await openMenu(w, 'Chat t1')
    expect(menuItems()).toContain('Resume memory')
    menuItem('Resume memory').click()
    await settle()
    expect(chat.threads[0]!.offRecord).toBe(false)

    chat.rooms[0]!.archivedAt = '2026-11-12T10:00:00Z'
    await openMenu(w, 'Chat t1')
    expect(menuItems()).toEqual(['Hide thread', 'Notifications (All)'])
  })

  it('hiding_a_chat_one_may_delete_hides_it_for_this_person_only', async () => {
    const calls = stubFetch({ 'PUT /api/threads/t1/hidden': { status: 204 } })
    const success = vi.spyOn(toast, 'success').mockImplementation(() => '')
    const { w, chat } = mountList([thread('t1', { canDelete: true }), thread('t2')])
    await openMenu(w, 'Chat t1')
    menuItem('Hide thread').click()
    await settle()
    expect(calls).toEqual(['PUT /api/threads/t1/hidden'])
    expect(chat.threads.map((t) => t.id)).toEqual(['t2'])
    expect(w.text()).not.toContain('Chat t1')
    expect(success).toHaveBeenCalledWith('Thread hidden.')
    // Nothing was deleted, and no delete question was opened.
    expect(calls.filter((c) => c.startsWith('DELETE'))).toEqual([])
    expect(dialog()).toBeNull()
  })

  it('hiding_takes_the_chat_off_the_list_for_this_person', async () => {
    const calls = stubFetch({ 'PUT /api/threads/t2/hidden': { status: 204 } })
    const { w, chat } = mountList([thread('t1', { canDelete: true }), thread('t2')])
    await openMenu(w, 'Chat t2')
    menuItem('Hide thread').click()
    await settle()
    expect(calls).toContain('PUT /api/threads/t2/hidden')
    expect(chat.threads.map((t) => t.id)).toEqual(['t1'])
    expect(w.text()).not.toContain('Chat t2')
  })

  it('deleting_removes_the_chat_from_the_list', async () => {
    const calls = stubFetch({
      'GET /api/threads/t1/loss': { status: 200, body: loss },
      'DELETE /api/threads/t1': { status: 200, body: { threadId: 't1', requestedAt: '2026-11-12T10:00:00Z', completedAt: null } },
    })
    const { w, chat } = mountList([thread('t1', { canDelete: true }), thread('t2')])
    await openMenu(w, 'Chat t1')
    menuItem('Delete thread').click()
    await settle()
    // The question is up, with the counts the server gave, and nothing is deleted until it is answered.
    expect(dialog()!.textContent).toContain('2 files were shared in this chat.')
    expect(calls).not.toContain('DELETE /api/threads/t1')
    expect(chat.threads.map((t) => t.id)).toEqual(['t1', 't2'])

    dialogButton('Delete').click()
    await settle()

    expect(calls).toContain('DELETE /api/threads/t1')
    expect(chat.threads.map((t) => t.id)).toEqual(['t2'])
    expect(w.text()).not.toContain('Chat t1')
    expect(w.text()).toContain('Chat t2')
  })

  it('a_failed_delete_keeps_the_chat_and_says_why', async () => {
    stubFetch({
      'GET /api/threads/t1/loss': { status: 200, body: loss },
      'DELETE /api/threads/t1': { status: 409, body: { title: 'Something is still running in this chat.' } },
    })
    const { w, chat } = mountList([thread('t1', { canDelete: true })])
    await openMenu(w, 'Chat t1')
    menuItem('Delete thread').click()
    await settle()
    dialogButton('Delete').click()
    await settle()
    expect(chat.threads.map((t) => t.id)).toEqual(['t1'])
    expect(toast.error).toHaveBeenCalledWith('Something is still running in this chat.')
  })

  it('the_workspace_box_is_for_a_chat_in_a_private_room_and_sends_the_choice', async () => {
    const calls = stubFetch({
      'GET /api/threads/t1/loss': { status: 200, body: loss },
      'GET /api/threads/t1/loss?workspace=true': { status: 200, body: { ...loss, workspace: 'known', workspaceFiles: 5, workspaceBytes: 2048 } },
      'DELETE /api/threads/t1?clearWorkspace=true': { status: 200, body: { threadId: 't1', requestedAt: '2026-11-12T10:00:00Z', completedAt: null } },
    })
    const { w } = mountList([thread('t1', { canDelete: true })], 'Private')
    await openMenu(w, 'Chat t1')
    menuItem('Delete thread').click()
    await settle()
    dialog()!.querySelector<HTMLElement>('button[role="checkbox"]')!.click()
    await settle()
    expect(calls).toContain('GET /api/threads/t1/loss?workspace=true')
    expect(dialog()!.textContent).toContain('Workspace contains 5 files (2 KB).')
    dialogButton('Delete').click()
    await settle()
    expect(calls).toContain('DELETE /api/threads/t1?clearWorkspace=true')
  })

  it('a_chat_in_a_shared_room_has_no_workspace_box', async () => {
    stubFetch({ 'GET /api/threads/t1/loss': { status: 200, body: loss } })
    const { w } = mountList([thread('t1', { canDelete: true })], 'Shared')
    await openMenu(w, 'Chat t1')
    menuItem('Delete thread').click()
    await settle()
    expect(dialog()!.textContent).not.toContain('Also clear the workspace')
    expect(dialog()!.querySelectorAll('button[role="checkbox"]')).toHaveLength(0)
  })

  it('a_hidden_chat_shows_under_hidden_with_unhide', async () => {
    const calls = stubFetch({
      'GET /api/rooms/r1/threads?hidden=true': { status: 200, body: [thread('h1', { title: 'Quiet one' })] },
      'DELETE /api/threads/h1/hidden': { status: 204 },
      'GET /api/rooms/r1/threads': { status: 200, body: [thread('t1'), thread('h1', { title: 'Quiet one' })] },
    })
    const { w, chat } = mountList([thread('t1')])
    expect(w.text()).not.toContain('Quiet one')
    expect(calls).toEqual([])

    await w.findAll('button').find((b) => b.text() === 'Hidden')!.trigger('click')
    await settle()
    expect(calls).toContain('GET /api/rooms/r1/threads?hidden=true')
    expect(w.text()).toContain('Quiet one')
    // The ordinary chats are not listed under Hidden.
    expect(w.text()).not.toContain('Chat t1')
    const unhide = w.findAll('button').find((b) => b.text() === 'Unhide')!
    await unhide.trigger('click')
    await settle()

    expect(calls).toContain('DELETE /api/threads/h1/hidden')
    expect(chat.threads.map((t) => t.id)).toEqual(['t1', 'h1'])
    await w.findAll('button').find((b) => b.text() === 'Threads')!.trigger('click')
    expect(w.text()).toContain('Quiet one')
  })

  /** Opens Hidden and presses Unhide on the one hidden chat. */
  async function unhideTheHiddenChat(w: VueWrapper) {
    await w.findAll('button').find((b) => b.text() === 'Hidden')!.trigger('click')
    await settle()
    await w.findAll('button').find((b) => b.text() === 'Unhide')!.trigger('click')
    await settle()
  }
  const hiddenOne = { 'GET /api/rooms/r1/threads?hidden=true': { status: 200, body: [thread('h1', { title: 'Quiet one' })] } }

  it('an_unhidden_chat_whose_list_cannot_be_re_read_says_that_and_not_that_it_was_not_unhidden', async () => {
    const calls = stubFetch({
      ...hiddenOne,
      'DELETE /api/threads/h1/hidden': { status: 204 },
      'GET /api/rooms/r1/threads': { status: 500, body: { title: 'down' } },
    })
    const { w, chat } = mountList([thread('t1')])

    await unhideTheHiddenChat(w)

    expect(calls).toContain('DELETE /api/threads/h1/hidden')
    expect(toast.error).toHaveBeenCalledTimes(1)
    expect(toast.error).toHaveBeenCalledWith("The chat was unhidden, but your list of conversations couldn't be refreshed.")
    // Nothing was written over the list that is shown.
    expect(chat.threads.map((t) => t.id)).toEqual(['t1'])
  })

  it('a_chat_that_cannot_be_unhidden_says_so_and_does_not_re_read_the_list', async () => {
    const calls = stubFetch({
      ...hiddenOne,
      'DELETE /api/threads/h1/hidden': { status: 409, body: { title: 'That chat is gone.' } },
    })
    const { w } = mountList([thread('t1')])

    await unhideTheHiddenChat(w)

    expect(toast.error).toHaveBeenCalledTimes(1)
    expect(toast.error).toHaveBeenCalledWith('That chat is gone.')
    expect(calls).not.toContain('GET /api/rooms/r1/threads')
  })

  it('a_list_read_after_unhiding_does_not_land_in_a_room_that_is_no_longer_open', async () => {
    const slow = held()
    stubFetch({
      ...hiddenOne,
      'DELETE /api/threads/h1/hidden': { status: 204 },
      'GET /api/rooms/r1/threads': slow.route,
    })
    const { w, chat } = mountList([thread('t1')])
    await w.findAll('button').find((b) => b.text() === 'Hidden')!.trigger('click')
    await settle()
    await w.findAll('button').find((b) => b.text() === 'Unhide')!.trigger('click')
    await settle()

    // The person moves to another room while the list is on its way; the old room's answer must not replace theirs.
    chat.currentRoomId = 'r2'
    chat.threads = [thread('other')]
    slow.release({ status: 200, body: [thread('t1'), thread('h1')] })
    await settle()

    expect(chat.threads.map((t) => t.id)).toEqual(['other'])
  })

  it('deleting_the_open_chat_leaves_it_at_once', async () => {
    stubFetch({
      'GET /api/threads/t1/loss': { status: 200, body: loss },
      'DELETE /api/threads/t1': { status: 200, body: { threadId: 't1', requestedAt: '2026-11-12T10:00:00Z', completedAt: null } },
    })
    const { w, chat } = mountList([thread('t1', { canDelete: true }), thread('t2')])
    chat.currentThreadId = 't1'
    await openMenu(w, 'Chat t1')
    menuItem('Delete thread').click()
    await settle()
    dialogButton('Delete').click()
    await settle()
    // The page moves off a chat that has `departed`; the hub's later event would find nothing left to do.
    expect(chat.departed).toMatchObject({ roomId: 'r1', threadId: 't1' })
    expect(chat.currentThreadId).toBeNull()
  })

  it('deleting_another_chat_leaves_the_open_one_alone', async () => {
    stubFetch({
      'GET /api/threads/t2/loss': { status: 200, body: loss },
      'DELETE /api/threads/t2': { status: 200, body: { threadId: 't2', requestedAt: '2026-11-12T10:00:00Z', completedAt: null } },
    })
    const { w, chat } = mountList([thread('t1'), thread('t2', { canDelete: true })])
    chat.currentThreadId = 't1'
    await openMenu(w, 'Chat t2')
    menuItem('Delete thread').click()
    await settle()
    dialogButton('Delete').click()
    await settle()
    expect(chat.departed).toBeNull()
    expect(chat.currentThreadId).toBe('t1')
  })

  it('delete_is_held_while_what_goes_is_read', async () => {
    const slow = held()
    stubFetch({ 'GET /api/threads/t1/loss': slow.route })
    const { w } = mountList([thread('t1', { canDelete: true })])
    await openMenu(w, 'Chat t1')
    menuItem('Delete thread').click()
    await settle()
    expect(dialogButton('Delete').disabled).toBe(true)
    expect(dialog()!.textContent).toContain('Loading deletion summary…')
    slow.release({ status: 200, body: loss })
    await settle()
    expect(dialogButton('Delete').disabled).toBe(false)
    expect(dialog()!.textContent).toContain('purged from backups within 30 days')
  })

  it('a_failed_read_says_so_toasts_and_keeps_delete_held', async () => {
    const calls = stubFetch({ 'GET /api/threads/t1/loss': { status: 500, body: { title: 'The server could not count.' } } })
    const { w, chat } = mountList([thread('t1', { canDelete: true })])
    await openMenu(w, 'Chat t1')
    menuItem('Delete thread').click()
    await settle()
    expect(dialog()!.textContent).toContain('Could not load deletion summary.')
    expect(toast.error).toHaveBeenCalledWith('Could not load deletion summary.')
    expect(dialogButton('Delete').disabled).toBe(true)
    dialogButton('Delete').click()
    await settle()
    expect(calls.filter((c) => c.startsWith('DELETE'))).toEqual([])
    expect(chat.threads.map((t) => t.id)).toEqual(['t1'])
  })

  it('ticking_the_workspace_box_holds_delete_until_the_workspace_answer_arrives', async () => {
    const ticked = held()
    const calls = stubFetch({
      'GET /api/threads/t1/loss': { status: 200, body: loss },
      'GET /api/threads/t1/loss?workspace=true': ticked.route,
      'DELETE /api/threads/t1?clearWorkspace=true': { status: 200, body: { threadId: 't1', requestedAt: '2026-11-12T10:00:00Z', completedAt: null } },
    })
    const { w } = mountList([thread('t1', { canDelete: true })], 'Private')
    await openMenu(w, 'Chat t1')
    menuItem('Delete thread').click()
    await settle()
    expect(dialogButton('Delete').disabled).toBe(false)

    dialog()!.querySelector<HTMLElement>('button[role="checkbox"]')!.click()
    await settle()
    // The unticked answer says nothing of the workspace; Delete waits for the one that does.
    expect(dialogButton('Delete').disabled).toBe(true)
    dialogButton('Delete').click()
    await settle()
    expect(calls.filter((c) => c.startsWith('DELETE'))).toEqual([])

    ticked.release({ status: 200, body: { ...loss, workspace: 'known', workspaceFiles: 5, workspaceBytes: 2048 } })
    await settle()
    expect(dialogButton('Delete').disabled).toBe(false)
    expect(dialog()!.textContent).toContain('Workspace contains 5 files (2 KB).')
  })

  it('hiding_the_open_chat_asks_the_page_to_come_back_to_its_room', async () => {
    stubFetch({ 'PUT /api/threads/t1/hidden': { status: 204 }, 'PUT /api/threads/t2/hidden': { status: 204 } })
    const { w, chat } = mountList([thread('t1'), thread('t2')])
    chat.currentThreadId = 't1'
    await openMenu(w, 'Chat t2')
    menuItem('Hide thread').click()
    await settle()
    // Hiding some other chat leaves the open one where it is.
    expect(w.emitted('leaveThread')).toBeUndefined()

    await openMenu(w, 'Chat t1')
    menuItem('Hide thread').click()
    await settle()
    expect(w.emitted('leaveThread')).toEqual([['t1']])
  })

  it('hiding_a_chat_makes_the_hidden_list_read_again', async () => {
    let reads = 0
    const calls = stubFetch({
      'GET /api/rooms/r1/threads?hidden=true': () => ({ status: 200, body: reads++ === 0 ? [] : [thread('t2')] }),
      'PUT /api/threads/t2/hidden': { status: 204 },
    })
    const { w } = mountList([thread('t1'), thread('t2')])
    const tab = (label: string) => w.findAll('button').find((b) => b.text() === label)!
    await tab('Hidden').trigger('click')
    await settle()
    expect(w.text()).toContain('No hidden threads.')
    await tab('Threads').trigger('click')
    await openMenu(w, 'Chat t2')
    menuItem('Hide thread').click()
    await settle()
    // Inside the cache's fresh window a plain look would reuse the first (empty) answer; the hide made it stale.
    await tab('Hidden').trigger('click')
    await settle()
    expect(calls.filter((c) => c === 'GET /api/rooms/r1/threads?hidden=true')).toHaveLength(2)
    expect(w.text()).toContain('Chat t2')
  })

  it('a_failed_hidden_list_says_so_instead_of_claiming_there_are_none', async () => {
    stubFetch({ 'GET /api/rooms/r1/threads?hidden=true': { status: 500, body: { title: 'nope' } } })
    const { w } = mountList([thread('t1')])
    await w.findAll('button').find((b) => b.text() === 'Hidden')!.trigger('click')
    await settle()
    expect(w.text()).toContain('Could not load hidden threads.')
    expect(w.text()).not.toContain('No hidden threads.')
  })

  it('offers_chat_retention_on_mobile_private_room_only', async () => {
    stubFetch({})
    const pinia = createPinia()
    setActivePinia(pinia)
    useSession().me = { personId: 'p1', displayName: 'Jeff', role: 'Member', orgName: 'Org' }
    const chat = useChat()
    chat.rooms = [{ id: 'r1', kind: 'Private', name: 'Atlas', agents: ['a1'], people: ['p1'], owner: null, canManage: false, archivedAt: null, archivedBy: null, chatRetentionDays: 30 }]
    chat.currentRoomId = 'r1'
    const t = thread('t1', { canDelete: true })
    chat.threads = [t]

    const mobile = mount(ChatMenu, { props: { thread: t, wide: false }, global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    wrappers.push(mobile)
    await openMenu(mobile, 'Chat t1')
    expect(menuItems()).toContain('Chat retention…')
    menuItem('Chat retention…').click()
    await settle()
    expect(dialog()?.getAttribute('data-room-retention-dialog')).not.toBeNull()
    dialogButton('Cancel').click()
    await settle()

    const desktop = mount(ChatMenu, { props: { thread: t, wide: true }, global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    wrappers.push(desktop)
    await openMenu(desktop, 'Chat t1')
    expect(menuItems()).not.toContain('Chat retention…')
  })
})
