import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { nextTick } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import ChatMenu from '@/features/chat/components/ChatMenu.vue'
import RoomFolderDialog from '@/features/chat/components/RoomFolderDialog.vue'
import RoomFolderMoveDialog from '@/features/chat/components/RoomFolderMoveDialog.vue'
import RoomList from '@/features/chat/components/RoomList.vue'
import RoomMenu from '@/features/chat/components/RoomMenu.vue'
import ThreadList from '@/features/chat/components/ThreadList.vue'
import { useChat } from '@/features/chat/store'
import type { ChatFolder, Room, Thread } from '@/features/chat/types'
import { openedMenu, queryPlugin, testQueryClient } from './helpers'

const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))
Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

type Reply = { status: number; body?: unknown }
type Handler = Reply | ((body: unknown) => Reply)

function stubFetch(routes: Record<string, Handler>) {
  const calls: string[] = []
  const bodies: Array<{ key: string; body: unknown }> = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
    const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}${url.search}`
    calls.push(key)
    const parsedBody = typeof init?.body === 'string' ? JSON.parse(init.body) : undefined
    bodies.push({ key, body: parsedBody })
    const found = routes[key]
    if (!found) throw new Error(`unexpected fetch: ${key}`)
    const reply = typeof found === 'function' ? found(parsedBody) : found
    return new Response(reply.body === undefined ? null : JSON.stringify(reply.body), {
      status: reply.status,
      headers: { 'Content-Type': 'application/json' },
    })
  }))
  return { calls, bodies }
}

const room = (id: string, over: Partial<Room> = {}): Room => ({
  id,
  kind: 'Shared',
  name: `Room ${id}`,
  agents: [],
  people: ['p1'],
  owner: 'p1',
  canManage: true,
  archivedAt: null,
  archivedBy: null,
  ...over,
})

const thread = (id: string, over: Partial<Thread> = {}): Thread => ({
  id,
  title: `Thread ${id}`,
  startedAt: '2026-11-11T10:00:00Z',
  listening: [],
  canDelete: false,
  ...over,
})

const wrappers: VueWrapper[] = []

function setupPinia(meFolders?: ChatFolder[], personId = 'p1') {
  const pinia = createPinia()
  setActivePinia(pinia)
  const session = useSession()
  session.me = {
    personId,
    displayName: 'Alice',
    role: 'Member',
    orgName: 'Home',
    ...(meFolders !== undefined ? { chatFolders: meFolders } : {}),
  }
  const chat = useChat()
  return { pinia, session, chat }
}

const dialog = () => document.querySelector('[role="dialog"]') as HTMLElement | null
const alertDialog = () => document.querySelector('[role="alertdialog"]') as HTMLElement | null
const dialogButton = (root: HTMLElement, label: string) =>
  [...root.querySelectorAll('button')].find((b) => b.textContent?.trim() === label) as HTMLButtonElement

beforeEach(() => {
  localStorage.clear()
  vi.spyOn(toast, 'success').mockImplementation(() => '')
  vi.spyOn(toast, 'error').mockImplementation(() => '')
})

afterEach(() => {
  while (wrappers.length) wrappers.pop()!.unmount()
  document.body.innerHTML = ''
  localStorage.clear()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('chat organization (G6)', () => {
  it('hydrates folders immediately from session.me.chatFolders and resets before re-hydrating on person switch', async () => {
    const { session, chat } = setupPinia([{ id: 'f1', name: 'Household' }], 'p1')
    expect(chat.sortedFolders).toEqual([{ id: 'f1', name: 'Household' }])

    // Person switch: old person's folders are cleared and replaced by the new person's folders.
    session.me = {
      personId: 'p2',
      displayName: 'Bob',
      role: 'Member',
      orgName: 'Home',
      chatFolders: [{ id: 'f2', name: 'Work' }],
    }
    await nextTick()
    expect(chat.sortedFolders).toEqual([{ id: 'f2', name: 'Work' }])
  })

  it('tolerates session.me.chatFolders === undefined without wiping existing folders', async () => {
    const { session, chat } = setupPinia(undefined, 'p1')
    chat.setFolders([{ id: 'f1', name: 'Existing' }])
    session.me = { personId: 'p1', displayName: 'Alice', role: 'Member', orgName: 'Home' }
    await nextTick()
    expect(chat.sortedFolders).toEqual([{ id: 'f1', name: 'Existing' }])
  })

  it('keeps loadDirectory at strictly 3 GETs and merges folder labels from rooms', async () => {
    const { calls } = stubFetch({
      'GET /api/rooms': {
        status: 200,
        body: [room('r1', { folderId: 'f2', folderName: 'Work' })],
      },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const { chat } = setupPinia([{ id: 'f1', name: 'Empty Folder' }])
    await chat.loadDirectory()
    expect(calls).toEqual(['GET /api/rooms', 'GET /api/people', 'GET /api/agents'])
    expect(chat.sortedFolders).toEqual([
      { id: 'f1', name: 'Empty Folder' },
      { id: 'f2', name: 'Work' },
    ])
  })

  it('falls back dangling folderId rooms to default sections and hides Agents when all private rooms are pinned or filed', () => {
    const { pinia, chat } = setupPinia([{ id: 'f1', name: 'Work' }])
    chat.agents = [{ id: 'a1', displayName: 'Atlas' }]
    chat.rooms = [
      room('p-room', { kind: 'Private', name: 'Atlas', agents: ['a1'], folderId: 'f1', folderName: 'Work' }),
      room('s-dangling', { kind: 'Shared', name: 'Orphan', folderId: 'deleted-folder', folderName: 'Gone' }),
      room('s-pinned', {
        kind: 'Shared',
        name: 'Pinned Shared',
        pinnedAt: '2026-11-12T10:00:00Z',
        folderId: 'f1',
        folderName: 'Work',
      }),
    ]
    // Mount WITHOUT VueQueryPlugin to assert the RoomList tree is Pinia-only.
    const w = mount(RoomList, { global: { plugins: [pinia] }, attachTo: document.body })
    wrappers.push(w)

    // All private rooms are filed, and there are no unopened new agents -> Agents section hidden.
    expect(w.find('section[aria-label="Agents"]').exists()).toBe(false)
    // Dangling folderId falls back to default Rooms section so the room never vanishes.
    expect(w.get('section[aria-label="Rooms"]').text()).toContain('Orphan')
    // Pinned room renders once in Pinned with a muted folder hint.
    const pinned = w.get('[data-pinned-rooms-section]')
    expect(pinned.text()).toContain('Pinned Shared')
    expect(pinned.get('[data-room-folder-hint]').text()).toContain('Work')
    // Folder section contains only unpinned rooms assigned to it.
    const workSection = w.get('[data-folder-section="f1"]')
    expect(workSection.text()).toContain('Atlas')
    expect(workSection.text()).not.toContain('Pinned Shared')
  })

  it('orders pinned rooms by pinnedAt ascending with activity tie-breaker', () => {
    const { pinia, chat } = setupPinia([])
    chat.rooms = [
      room('r-late', { name: 'Late Pin', pinnedAt: '2026-11-12T12:00:00Z', lastActivityAt: '2026-11-12T15:00:00Z' }),
      room('r-early', { name: 'Early Pin', pinnedAt: '2026-11-12T08:00:00Z', lastActivityAt: '2026-11-12T09:00:00Z' }),
    ]
    const w = mount(RoomList, { global: { plugins: [pinia] }, attachTo: document.body })
    wrappers.push(w)

    const pinnedButtons = w.get('[data-pinned-rooms-section]').findAll('.room-item')
    expect(pinnedButtons.map((b) => b.text())).toEqual([
      expect.stringContaining('Early Pin'),
      expect.stringContaining('Late Pin'),
    ])
  })

  it('deletes a folder via ConfirmDialog and removes its collapsed localStorage key', async () => {
    const { calls } = stubFetch({ 'DELETE /api/me/chat-folders/f1': { status: 204 } })
    localStorage.setItem(
      'meshstead.sidebar.collapsed',
      JSON.stringify({ agents: false, people: false, shared: false, 'folder:f1': true }),
    )
    const { pinia, chat } = setupPinia([{ id: 'f1', name: 'Household' }])
    chat.rooms = [room('r1', { name: 'Kitchen', folderId: 'f1', folderName: 'Household' })]

    const w = mount(RoomList, { global: { plugins: [pinia] }, attachTo: document.body })
    wrappers.push(w)

    const menu = await openedMenu(async () => {
      await w.get('[data-folder-actions]').trigger('click')
      await flushPromises()
    })
    const deleteItem = [...menu.querySelectorAll<HTMLElement>('[role="menuitem"]')].find(
      (el) => el.textContent?.trim() === 'Delete folder…',
    )!
    deleteItem.click()
    await flushPromises()

    expect(alertDialog()?.textContent).toContain('Delete "Household"?')
    alertDialog()!.querySelector<HTMLButtonElement>('[data-testid="confirm-delete-folder"]')!.click()
    await flushPromises()

    expect(calls).toEqual(['DELETE /api/me/chat-folders/f1'])
    expect(chat.sortedFolders).toEqual([])
    expect(chat.rooms[0]!.folderId).toBeNull()
    expect(chat.rooms[0]!.folderName).toBeNull()
    expect(JSON.parse(localStorage.getItem('meshstead.sidebar.collapsed')!)).toEqual({
      agents: false,
      people: false,
      shared: false,
    })
  })

  it('offers Unpin room and Remove from folder on archived pinned/filed RoomMenu', async () => {
    const { calls } = stubFetch({
      'GET /api/rooms/r1/notices': { status: 200, body: [] },
      'DELETE /api/rooms/r1/pin': { status: 204 },
      'DELETE /api/rooms/r1/folder': { status: 204 },
    })
    const { pinia, chat } = setupPinia([{ id: 'f1', name: 'Work' }])
    const archivedRoom = room('r1', {
      name: 'Old Project',
      archivedAt: '2026-11-12T10:00:00Z',
      archivedBy: 'p1',
      pinnedAt: '2026-11-10T10:00:00Z',
      folderId: 'f1',
      folderName: 'Work',
    })
    chat.rooms = [archivedRoom]
    const w = mount(RoomMenu, {
      props: { room: archivedRoom },
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    wrappers.push(w)

    let menu = await openedMenu(async () => {
      await w.get('button[aria-label="Actions for Old Project"]').trigger('click')
      await flushPromises()
    })
    const labels = [...menu.querySelectorAll<HTMLElement>('[role="menuitem"]')].map((e) => e.textContent?.trim())
    expect(labels).toContain('Unpin room')
    expect(labels).toContain('Remove from folder')
    expect(labels).not.toContain('Move to folder…')

    ;[...menu.querySelectorAll<HTMLElement>('[role="menuitem"]')].find((e) => e.textContent?.trim() === 'Unpin room')!.click()
    await flushPromises()

    menu = await openedMenu(async () => {
      await w.get('button[aria-label="Actions for Old Project"]').trigger('click')
      await flushPromises()
    })
    ;[...menu.querySelectorAll<HTMLElement>('[role="menuitem"]')].find((e) => e.textContent?.trim() === 'Remove from folder')!.click()
    await flushPromises()

    expect(calls.filter((c) => !c.startsWith('GET '))).toEqual(['DELETE /api/rooms/r1/pin', 'DELETE /api/rooms/r1/folder'])
    expect(chat.rooms[0]!.pinnedAt).toBeNull()
    expect(chat.rooms[0]!.folderId).toBeNull()
  })

  it('retries only assignRoomFolder without duplicate POST when RoomFolderDialog create succeeds and assign fails', async () => {
    let assignAttempts = 0
    const { calls } = stubFetch({
      'POST /api/me/chat-folders': { status: 201, body: { id: 'f-new', name: 'Bills' } },
      'PUT /api/rooms/r1/folder': () => {
        assignAttempts++
        return assignAttempts === 1 ? { status: 500, body: { title: 'Temporary failure' } } : { status: 204 }
      },
    })
    const { pinia, chat } = setupPinia([])
    chat.rooms = [room('r1', { name: 'Budget' })]

    const w = mount(RoomFolderDialog, {
      props: { open: true, folder: null, assignRoomId: 'r1' },
      global: { plugins: [pinia] },
      attachTo: document.body,
    })
    wrappers.push(w)
    await flushPromises()

    const input = dialog()!.querySelector<HTMLInputElement>('input[type="text"]')!
    input.value = 'Bills'
    input.dispatchEvent(new Event('input'))
    await nextTick()

    dialog()!.querySelector('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flushPromises()

    expect(calls).toEqual(['POST /api/me/chat-folders', 'PUT /api/rooms/r1/folder'])
    expect(dialog()?.querySelector('[data-folder-error]')?.textContent).toContain('Temporary failure')
    expect(w.emitted('saved')).toBeUndefined()

    // Retry submit with the same name: must NOT POST again.
    dialog()!.querySelector('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flushPromises()

    expect(calls).toEqual(['POST /api/me/chat-folders', 'PUT /api/rooms/r1/folder', 'PUT /api/rooms/r1/folder'])
    expect(w.emitted('saved')).toEqual([[{ id: 'f-new', name: 'Bills' }]])
    expect(chat.rooms[0]!.folderId).toBe('f-new')
  })

  it('closes parent RoomFolderMoveDialog when creating and assigning a new folder succeeds', async () => {
    stubFetch({
      'POST /api/me/chat-folders': { status: 201, body: { id: 'f-new', name: 'Errands' } },
      'PUT /api/rooms/r1/folder': { status: 204 },
    })
    const { pinia, chat } = setupPinia([])
    const target = room('r1', { name: 'Groceries' })
    chat.rooms = [target]

    const w = mount(RoomFolderMoveDialog, {
      props: { open: true, room: target },
      global: { plugins: [pinia] },
      attachTo: document.body,
    })
    wrappers.push(w)
    await flushPromises()

    dialogButton(dialog()!, 'New folder…').click()
    await flushPromises()

    const dialogs = [...document.querySelectorAll<HTMLElement>('[role="dialog"]')]
    const createDialog = dialogs[dialogs.length - 1]!
    const input = createDialog.querySelector<HTMLInputElement>('input[type="text"]')!
    input.value = 'Errands'
    input.dispatchEvent(new Event('input'))
    await nextTick()

    createDialog.querySelector('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flushPromises()

    expect(w.emitted('update:open')).toContainEqual([false])
    expect(chat.rooms[0]!.folderId).toBe('f-new')
  })

  it('groups pinned and unpinned threads cleanly in ThreadList and hides pin on main thread', async () => {
    stubFetch({ 'DELETE /api/threads/t-pinned/pin': { status: 204 } })
    const { pinia, chat } = setupPinia([])
    chat.rooms = [room('r1', { name: 'Garden', mainThreadId: 't-main' })]
    chat.currentRoomId = 'r1'
    chat.threads = [
      thread('t-main', { title: 'Garden', isMain: true }),
      thread('t-recent', { title: 'Recent note', lastMessageAt: '2026-11-12T12:00:00Z' }),
      thread('t-pinned', { title: 'Pinned plan', pinnedAt: '2026-11-12T08:00:00Z', lastMessageAt: '2026-11-11T08:00:00Z' }),
    ]

    const w = mount(ThreadList, {
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    wrappers.push(w)

    expect(w.find('[data-thread-group-heading="pinned"]').text()).toBe('Pinned')
    expect(w.find('[data-thread-group-heading="recent"]').text()).toBe('Recent')
    expect(w.get('ul[aria-label="Pinned threads"]').text()).toContain('Pinned plan')
    expect(w.get('ul[aria-label="Threads"]').text()).toContain('Recent note')

    // Unpinning returns to a single heading-less Threads list.
    const menu = await openedMenu(async () => {
      await w.get('button[aria-label="Actions for Pinned plan"]').trigger('click')
      await flushPromises()
    })
    ;[...menu.querySelectorAll<HTMLElement>('[role="menuitem"]')].find((e) => e.textContent?.trim() === 'Unpin thread')!.click()
    await flushPromises()

    expect(w.find('[data-thread-group-heading="pinned"]').exists()).toBe(false)
    expect(w.find('[data-thread-group-heading="recent"]').exists()).toBe(false)

    // Main thread ChatMenu never offers Pin thread.
    const mainMenuWrapper = mount(ChatMenu, {
      props: { thread: thread('t-main', { title: 'Garden', isMain: true }) },
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    wrappers.push(mainMenuWrapper)
    const mainMenu = await openedMenu(async () => {
      await mainMenuWrapper.get('button[aria-label="Actions for Garden"]').trigger('click')
      await flushPromises()
    })
    const mainLabels = [...mainMenu.querySelectorAll<HTMLElement>('[role="menuitem"]')].map((e) => e.textContent?.trim())
    expect(mainLabels).not.toContain('Pin thread')
  })

  it('supports pin/unpin, move, remove, and new folder from the room row Organize menu', async () => {
    const { calls } = stubFetch({
      'PUT /api/rooms/r1/pin': { status: 204 },
      'DELETE /api/rooms/r1/pin': { status: 204 },
      'PUT /api/rooms/r1/folder': { status: 204 },
      'DELETE /api/rooms/r1/folder': { status: 204 },
    })
    const { pinia, chat } = setupPinia([{ id: 'f1', name: 'Work' }])
    chat.rooms = [room('r1', { name: 'Kitchen' })]
    const w = mount(RoomList, { global: { plugins: [pinia] }, attachTo: document.body })
    wrappers.push(w)

    const clickMenuItem = async (label: string) => {
      const menu = await openedMenu(async () => {
        await w.get('[data-room-organize-trigger]').trigger('click')
        await flushPromises()
      })
      const item = [...menu.querySelectorAll<HTMLElement>('[role="menuitem"]')].find(
        (el) => el.textContent?.trim() === label,
      )!
      item.click()
      await flushPromises()
    }

    await clickMenuItem('Pin room')
    expect(chat.rooms[0]!.pinnedAt).toBeTruthy()
    await clickMenuItem('Unpin room')
    expect(chat.rooms[0]!.pinnedAt).toBeNull()
    await clickMenuItem('Work')
    expect(chat.rooms[0]!.folderId).toBe('f1')
    expect(chat.rooms[0]!.folderName).toBe('Work')
    await clickMenuItem('Remove from folder')
    expect(chat.rooms[0]!.folderId).toBeNull()
    expect(chat.rooms[0]!.folderName).toBeNull()

    await clickMenuItem('New folder…')
    expect(dialog()?.textContent).toContain('New folder')
    expect(calls).toEqual([
      'PUT /api/rooms/r1/pin',
      'DELETE /api/rooms/r1/pin',
      'PUT /api/rooms/r1/folder',
      'DELETE /api/rooms/r1/folder',
    ])
  })

  it('persists Pinned section collapse state and displays unread badge when collapsed', async () => {
    const { pinia, chat } = setupPinia([])
    chat.rooms = [
      room('r1', { name: 'Pinned A', pinnedAt: '2026-11-12T08:00:00Z', unreadCount: 2 }),
      room('r2', { name: 'Pinned B', pinnedAt: '2026-11-12T09:00:00Z', unreadCount: 3 }),
    ]
    const w = mount(RoomList, { global: { plugins: [pinia] }, attachTo: document.body })
    wrappers.push(w)

    const pinned = w.get('[data-pinned-rooms-section]')
    expect(pinned.find('[data-section-unread]').exists()).toBe(false)

    await w.get('[data-section-toggle="pinned"]').trigger('click')
    expect(pinned.text()).not.toContain('Pinned A')
    expect(pinned.get('[data-section-unread]').text()).toBe('5')
    expect(JSON.parse(localStorage.getItem('meshstead.sidebar.collapsed')!)).toEqual({
      agents: false,
      people: false,
      shared: false,
      pinned: true,
    })

    const w2 = mount(RoomList, { global: { plugins: [pinia] }, attachTo: document.body })
    wrappers.push(w2)
    expect(w2.get('[data-pinned-rooms-section]').text()).not.toContain('Pinned A')
    expect(w2.get('[data-pinned-rooms-section] [data-section-unread]').text()).toBe('5')
  })

  it('sends DELETE /folder when clearing a dangling folderId via No folder in RoomFolderMoveDialog', async () => {
    const { calls } = stubFetch({ 'DELETE /api/rooms/r1/folder': { status: 204 } })
    const { pinia, chat } = setupPinia([{ id: 'f1', name: 'Work' }])
    const dangling = room('r1', { name: 'Orphan', folderId: 'deleted-folder', folderName: 'Gone' })
    chat.rooms = [dangling]

    const w = mount(RoomFolderMoveDialog, {
      props: { open: true, room: dangling },
      global: { plugins: [pinia] },
      attachTo: document.body,
    })
    wrappers.push(w)
    await flushPromises()

    const noFolderBtn = dialogButton(dialog()!, 'No folder')
    expect(noFolderBtn.getAttribute('aria-pressed')).toBe('false')
    noFolderBtn.click()
    await flushPromises()

    expect(calls).toEqual(['DELETE /api/rooms/r1/folder'])
    expect(chat.rooms[0]!.folderId).toBeNull()
    expect(chat.rooms[0]!.folderName).toBeNull()
    expect(w.emitted('update:open')).toContainEqual([false])
  })

  it('drops stale in-flight mutations after person switch and prevents stale loadFolders from overwriting merged labels', async () => {
    const pending: Array<{ key: string; resolve: (reply: Reply) => void }> = []
    vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}${url.search}`
      return new Promise<Response>((resolve) => {
        pending.push({
          key,
          resolve: (reply) =>
            resolve(
              new Response(reply.body === undefined ? null : JSON.stringify(reply.body), {
                status: reply.status,
                headers: { 'Content-Type': 'application/json' },
              }),
            ),
        })
      })
    }))

    const { session, chat } = setupPinia([{ id: 'f-alice', name: 'Alice Folder' }], 'p-alice')
    chat.rooms = [room('r-alice', { name: 'Alice Room' })]
    chat.threads = [thread('t-alice', { title: 'Alice Thread' })]

    // Start in-flight mutations for Alice.
    const createPromise = chat.createFolder('Alice New')
    const pinRoomPromise = chat.setRoomPinned('r-alice', true)
    const pinThreadPromise = chat.setThreadPinned('t-alice', true)

    // Switch to Bob (triggers reset() -> resetDirectory()).
    session.me = {
      personId: 'p-bob',
      displayName: 'Bob',
      role: 'Member',
      orgName: 'Home',
      chatFolders: [{ id: 'f-bob', name: 'Bob Folder' }],
    }
    await nextTick()
    chat.rooms = [room('r-bob', { name: 'Bob Room' })]
    chat.threads = [thread('t-bob', { title: 'Bob Thread' })]

    // Resolve Alice's stale mutations after switch.
    pending.find((p) => p.key === 'POST /api/me/chat-folders')!.resolve({
      status: 201,
      body: { id: 'f-alice-new', name: 'Alice New' },
    })
    pending.find((p) => p.key === 'PUT /api/rooms/r-alice/pin')!.resolve({ status: 204 })
    pending.find((p) => p.key === 'PUT /api/threads/t-alice/pin')!.resolve({ status: 204 })
    await Promise.all([createPromise, pinRoomPromise, pinThreadPromise])

    expect(chat.sortedFolders).toEqual([{ id: 'f-bob', name: 'Bob Folder' }])
    expect(chat.rooms).toEqual([room('r-bob', { name: 'Bob Room' })])
    expect(chat.threads).toEqual([thread('t-bob', { title: 'Bob Thread' })])

    // Stale in-flight loadFolders() must not overwrite labels merged by a newer loadDirectory().
    pending.length = 0
    const staleFoldersPromise = chat.loadFolders()
    const dirPromise = chat.loadDirectory()
    pending.find((p) => p.key === 'GET /api/rooms')!.resolve({
      status: 200,
      body: [room('r-bob', { folderId: 'f-bob', folderName: 'Bob Renamed' })],
    })
    pending.find((p) => p.key === 'GET /api/people')!.resolve({ status: 200, body: [] })
    pending.find((p) => p.key === 'GET /api/agents')!.resolve({ status: 200, body: [] })
    await dirPromise

    pending.find((p) => p.key === 'GET /api/me/chat-folders')!.resolve({
      status: 200,
      body: [{ id: 'f-bob', name: 'Bob Folder' }],
    })
    await staleFoldersPromise
    expect(chat.sortedFolders).toEqual([{ id: 'f-bob', name: 'Bob Renamed' }])
  })
})
