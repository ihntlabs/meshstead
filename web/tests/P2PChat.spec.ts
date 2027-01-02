import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useSession } from '@/features/auth/store'
import RoomsAdminPage from '@/features/admin/pages/RoomsAdminPage.vue'

vi.mock('@/shared/realtime/hub', () => ({
  createHub: () => ({
    start: vi.fn().mockResolvedValue(undefined),
    join: vi.fn().mockResolvedValue(undefined),
    leave: vi.fn().mockResolvedValue(undefined),
    stop: vi.fn().mockResolvedValue(undefined),
  }),
}))
const toastMock = vi.hoisted(() => Object.assign(vi.fn(), { info: vi.fn(), error: vi.fn(), success: vi.fn() }))
vi.mock('vue-sonner', () => ({ toast: toastMock }))
import ChatMenu from '@/features/chat/components/ChatMenu.vue'
import Composer from '@/features/chat/components/Composer.vue'
import MessageView from '@/features/chat/components/MessageView.vue'
import RoomList from '@/features/chat/components/RoomList.vue'
import RoomMenu from '@/features/chat/components/RoomMenu.vue'
import ThreadList from '@/features/chat/components/ThreadList.vue'
import { useChat } from '@/features/chat/store'
import type { ChatMessage, Room, Thread } from '@/features/chat/types'

function queryPlugin(): [typeof VueQueryPlugin, { queryClient: QueryClient }] {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return [VueQueryPlugin, { queryClient: client }]
}

type FetchMockReply = { status: number; body?: unknown }
type FetchRouteHandler = FetchMockReply | ((body: unknown) => FetchMockReply)

function stubFetch(routes: Record<string, FetchRouteHandler>) {
  const calls: { method: string; path: string; body: unknown }[] = []
  const mock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString()
    const method = (init?.method ?? 'GET').toUpperCase()
    const path = url.split('?')[0]!
    const key = `${method} ${url}`
    const pathKey = `${method} ${path}`
    const rawBody = typeof init?.body === 'string' ? JSON.parse(init.body) : undefined
    calls.push({ method, path, body: rawBody })

    const handler = routes[key] ?? routes[pathKey]
    if (!handler) {
      return new Response(JSON.stringify({}), {
        status: method === 'GET' ? 200 : 204,
        headers: { 'Content-Type': 'application/json' },
      })
    }
    const reply = typeof handler === 'function' ? handler(rawBody) : handler
    return new Response(reply.body !== undefined ? JSON.stringify(reply.body) : null, {
      status: reply.status,
      headers: { 'Content-Type': 'application/json' },
    })
  })
  vi.stubGlobal('fetch', mock)
  return calls
}

function makeRoom(overrides: Partial<Room> = {}): Room {
  return {
    id: 'r1',
    kind: 'Shared',
    name: 'General',
    agents: [],
    people: ['p1', 'p2'],
    owner: 'p1',
    canManage: true,
    archivedAt: null,
    archivedBy: null,
    ...overrides,
  }
}

function makeThread(overrides: Partial<Thread> = {}): Thread {
  return {
    id: 't1',
    title: 'Thread One',
    startedAt: '2026-12-01T10:00:00Z',
    listening: [],
    canDelete: true,
    ...overrides,
  }
}

async function settle() {
  await flushPromises()
  await flushPromises()
}

describe('P2P Chat & Notifications', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    useSession().me = { personId: 'p1', displayName: 'Alice', role: 'Admin', orgName: 'Acme' }
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('opens a direct room via POST /api/people/{personId}/direct-room and returns id', async () => {
    const calls = stubFetch({
      'POST /api/people/p2/direct-room': { status: 200, body: { roomId: 'dm-2' } },
      'GET /api/rooms': { status: 200, body: [makeRoom({ id: 'dm-2', kind: 'Direct', name: 'Bob', people: ['p1', 'p2'] })] },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Alice', role: 'Admin' }, { id: 'p2', displayName: 'Bob', role: 'Member' }] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const chat = useChat()
    const roomId = await chat.openDirectRoom('p2')
    expect(roomId).toBe('dm-2')
    expect(calls.some((c) => c.method === 'POST' && c.path === '/api/people/p2/direct-room')).toBe(true)
    expect(chat.rooms.some((r) => r.id === 'dm-2' && r.kind === 'Direct')).toBe(true)
  })

  it('evaluates isMuted for All, MentionsOnly, indefinite Muted, future mutedUntil, and expired mutedUntil', () => {
    const chat = useChat()
    const future = new Date(Date.now() + 60 * 60_000).toISOString()
    const past = new Date(Date.now() - 60_000).toISOString()

    expect(chat.isMuted({ notificationLevel: 'All', mutedUntil: null })).toBe(false)
    expect(chat.isMuted({ notificationLevel: 'MentionsOnly', mutedUntil: null })).toBe(false)
    expect(chat.isMuted({ notificationLevel: 'Muted', mutedUntil: null })).toBe(true)
    expect(chat.isMuted({ notificationLevel: 'Muted', mutedUntil: future })).toBe(true)
    expect(chat.isMuted({ notificationLevel: 'Muted', mutedUntil: past })).toBe(false)
  })

  it('auto-marks thread as read on open and on live messagePosted while viewing', async () => {
    const msg1: ChatMessage = {
      messageId: 'm1',
      threadId: 't1',
      authorKind: 'Person',
      authorId: 'p2',
      authorName: 'Bob',
      text: 'Hello',
      at: '2026-12-01T10:05:00Z',
      turnId: null,
    }
    const calls = stubFetch({
      'GET /api/rooms/r1/threads': { status: 200, body: [makeThread({ id: 't1', hasUnread: true })] },
      'GET /api/threads/t1/messages': { status: 200, body: [msg1] },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
      'GET /api/threads/t1/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t1/turns/running': { status: 200, body: [] },
      'GET /api/threads/t1/files': { status: 200, body: [] },
      'GET /api/threads/t1/previews': { status: 200, body: [] },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t1/activity': { status: 200, body: { threadId: 't1', subagentRuns: [], processes: [] } },
      'PUT /api/threads/t1/read': { status: 204 },
    })

    const chat = useChat()
    chat.rooms = [makeRoom({ id: 'r1', unreadCount: 1 })]
    chat.currentRoomId = 'r1'
    chat.threads = [makeThread({ id: 't1', hasUnread: true })]

    await chat.openThread('t1')
    await settle()

    const readCall = calls.find((c) => c.method === 'PUT' && c.path === '/api/threads/t1/read')
    expect(readCall).toBeDefined()
    expect(readCall?.body).toEqual({ lastReadAt: '2026-12-01T10:05:00Z', lastReadMessageId: 'm1' })
    expect(chat.threads[0]!.hasUnread).toBe(false)
    expect(chat.rooms[0]!.unreadCount).toBe(0)

    const msg2: ChatMessage = {
      messageId: 'm2',
      threadId: 't1',
      authorKind: 'Person',
      authorId: 'p2',
      authorName: 'Bob',
      text: 'Follow up',
      at: '2026-12-01T10:06:00Z',
      turnId: null,
    }
    chat.onMessagePosted(msg2)
    await settle()

    const readCalls = calls.filter((c) => c.method === 'PUT' && c.path === '/api/threads/t1/read')
    expect(readCalls).toHaveLength(2)
    expect(readCalls[1]!.body).toEqual({ lastReadAt: '2026-12-01T10:06:00Z', lastReadMessageId: 'm2' })
    expect(chat.threads[0]!.lastMessageAt).toBe('2026-12-01T10:06:00Z')
  })

  it('RoomList renders People DM section, unread badges, and mute indicators', async () => {
    const chat = useChat()
    chat.people = [
      { id: 'p1', displayName: 'Alice', role: 'Admin' },
      { id: 'p2', displayName: 'Bob', role: 'Member' },
      { id: 'p3', displayName: 'Charlie', role: 'Member' },
    ]
    chat.rooms = [
      makeRoom({ id: 'dm-2', kind: 'Direct', name: 'Bob', people: ['p1', 'p2'], unreadCount: 3, notificationLevel: 'Muted', mutedUntil: null }),
      makeRoom({ id: 'r-shared', kind: 'Shared', name: 'Team', people: ['p1', 'p2'], unreadCount: 5 }),
    ]

    const w = mount(RoomList, { attachTo: document.body })
    expect(w.text()).toContain('Direct messages')
    expect(w.text()).toContain('Bob')
    expect(w.text()).not.toContain('Charlie')
    expect(w.findAll('[data-unread-badge]').map((b) => b.text())).toEqual(['3', '5'])
    expect(w.findAll('[data-muted-indicator]')).toHaveLength(1)

    await w.get('[data-new-dm]').trigger('click')
    await settle()
    const charlieBtn = [...document.body.querySelectorAll('button')].find((b) => b.textContent?.includes('Charlie'))!
    expect(charlieBtn).toBeDefined()
    charlieBtn.click()
    await settle()
    expect(w.emitted('openPerson')).toEqual([['p3']])
    w.unmount()
  })

  it('RoomsAdminPage excludes Direct rooms from admin room management UI', async () => {
    stubFetch({
      'GET /api/admin/rooms': {
        status: 200,
        body: [
          makeRoom({ id: 'r-shared', kind: 'Shared', name: 'Engineering' }),
          makeRoom({ id: 'dm-1', kind: 'Direct', name: 'Bob', people: ['p1', 'p2'] }),
        ],
      },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Alice', role: 'Admin' }] },
      'GET /api/agents': { status: 200, body: [] },
    })

    const w = mount(RoomsAdminPage, {
      global: {
        plugins: [queryPlugin()],
        stubs: { AdminPage: { template: '<div><slot /></div>' }, RoomChats: true, RoomMenu: true },
      },
    })
    await settle()

    expect(w.find('[data-room="r-shared"]').exists()).toBe(true)
    expect(w.find('[data-room="dm-1"]').exists()).toBe(false)
  })

  it('ThreadList shows unread indicator and mute icon', () => {
    const chat = useChat()
    chat.rooms = [makeRoom({ id: 'r1' })]
    chat.currentRoomId = 'r1'
    chat.threads = [
      makeThread({ id: 't1', title: 'Unread Thread', hasUnread: true, notificationLevel: 'All' }),
      makeThread({ id: 't2', title: 'Muted Thread', hasUnread: false, notificationLevel: 'Muted', mutedUntil: null }),
    ]

    const w = mount(ThreadList, { global: { plugins: [queryPlugin()] } })
    expect(w.findAll('[data-unread-dot]')).toHaveLength(1)
    expect(w.findAll('[data-muted-icon]')).toHaveLength(1)
  })

  it('ChatMenu and RoomMenu expose notification/mute controls and send PUT mute requests', async () => {
    const calls = stubFetch({
      'GET /api/rooms/r1/notices': { status: 200, body: [] },
      'PUT /api/threads/t1/mute': { status: 204 },
      'PUT /api/rooms/r1/mute': { status: 204 },
    })
    const chat = useChat()
    const r = makeRoom({ id: 'r1', kind: 'Direct', name: 'Bob' })
    const t = makeThread({ id: 't1', title: 'Chat 1' })
    chat.rooms = [r]
    chat.currentRoomId = 'r1'
    chat.threads = [t]

    const chatMenu = mount(ChatMenu, { props: { thread: t }, global: { plugins: [queryPlugin()] }, attachTo: document.body })
    await chatMenu.get('button').trigger('click')
    await settle()

    const notifTrigger = Array.from(document.body.querySelectorAll('[role="menuitem"]')).find((el) =>
      el.textContent?.includes('Notifications (All)'),
    ) as HTMLElement
    expect(notifTrigger).toBeDefined()
    notifTrigger.click()
    await settle()

    const mute1h = Array.from(document.body.querySelectorAll('[role="menuitem"]')).find((el) =>
      el.textContent?.includes('Mute for 1 hour'),
    ) as HTMLElement
    expect(mute1h).toBeDefined()
    mute1h.click()
    await settle()

    expect(calls.some((c) => c.method === 'PUT' && c.path === '/api/threads/t1/mute' && JSON.stringify(c.body) === JSON.stringify({ level: 'Muted', durationMinutes: 60 }))).toBe(true)
    expect(chat.threads[0]!.notificationLevel).toBe('Muted')
    chatMenu.unmount()
    document.body.innerHTML = ''

    const roomMenu = mount(RoomMenu, { props: { room: r }, global: { plugins: [queryPlugin()] }, attachTo: document.body })
    await roomMenu.get('button').trigger('click')
    await settle()

    const roomNotifTrigger = Array.from(document.body.querySelectorAll('[role="menuitem"]')).find((el) =>
      el.textContent?.includes('Notifications (All)'),
    ) as HTMLElement
    roomNotifTrigger.click()
    await settle()

    const mentionsOnly = Array.from(document.body.querySelectorAll('[role="menuitem"]')).find((el) =>
      el.textContent?.includes('Mentions only'),
    ) as HTMLElement
    mentionsOnly.click()
    await settle()

    expect(calls.some((c) => c.method === 'PUT' && c.path === '/api/rooms/r1/mute' && JSON.stringify(c.body) === JSON.stringify({ level: 'MentionsOnly', durationMinutes: null }))).toBe(true)
    expect(chat.rooms[0]!.notificationLevel).toBe('MentionsOnly')
    roomMenu.unmount()
  })

  it('ChatMenu exposes Rename thread dialog, sends PUT /api/threads/:id/title, and updates store title', async () => {
    const calls = stubFetch({
      'PUT /api/threads/t1/title': { status: 204 },
    })
    const chat = useChat()
    const r = makeRoom({ id: 'r1', kind: 'Shared', name: 'General' })
    const t = makeThread({ id: 't1', title: 'Old title', isMain: false })
    chat.rooms = [r]
    chat.currentRoomId = 'r1'
    chat.threads = [t]

    const chatMenu = mount(ChatMenu, { props: { thread: t }, global: { plugins: [queryPlugin()] }, attachTo: document.body })
    await chatMenu.get('button').trigger('click')
    await settle()

    const renameItem = Array.from(document.body.querySelectorAll('[role="menuitem"]')).find((el) =>
      el.textContent?.includes('Rename thread'),
    ) as HTMLElement
    expect(renameItem).toBeDefined()
    renameItem.click()
    await settle()

    const input = document.body.querySelector('input[type="text"]') as HTMLInputElement
    expect(input).not.toBeNull()
    expect(input.value).toBe('Old title')

    input.value = 'New thread title'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    await settle()

    const form = document.body.querySelector('form') as HTMLFormElement
    form.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await settle()

    expect(calls.some((c) => c.method === 'PUT' && c.path === '/api/threads/t1/title' && JSON.stringify(c.body) === JSON.stringify({ title: 'New thread title' }))).toBe(true)
    expect(chat.threads[0]!.title).toBe('New thread title')
    chatMenu.unmount()
  })

  it('Composer supports @person alongside @agent autocomplete including multi-word names', async () => {
    const w = mount(Composer, {
      props: {
        agents: [{ id: 'carlos', displayName: 'Carlos' }],
        people: [
          { id: 'p2', displayName: 'Bob' },
          { id: 'p3', displayName: 'Test Tester' },
        ],
      },
      attachTo: document.body,
    })
    const box = w.get('textarea')
    await box.setValue('ping @bo')
    expect(w.text()).toContain('Bob')
    expect(w.text()).toContain('Person')

    await box.trigger('keydown', { key: 'Enter' })
    expect((box.element as HTMLTextAreaElement).value).toBe('ping @Bob ')
    expect(w.find('[role="listbox"]').exists()).toBe(false)

    await box.setValue('ping @Test Te')
    expect(w.text()).toContain('Test Tester')
    await box.trigger('keydown', { key: 'Enter' })
    expect((box.element as HTMLTextAreaElement).value).toBe('ping @Test Tester ')
    expect(w.find('[role="listbox"]').exists()).toBe(false)
    w.unmount()
  })

  it('MessageView highlights @mention tokens in prose including multi-word names while skipping code blocks', () => {
    const w = mount(MessageView, {
      props: {
        message: {
          messageId: 'm1',
          threadId: 't1',
          authorKind: 'Person',
          authorId: 'p2',
          authorName: 'Bob',
          text: 'Hey @carlos and @alice, check `@not-a-mention`',
          at: '2026-12-01T10:00:00Z',
          turnId: null,
        },
      },
    })
    const mentions = w.findAll('.md-mention').map((el) => el.text())
    expect(mentions).toEqual(['@carlos', '@alice'])

    const multi = mount(MessageView, {
      props: {
        mentionNames: ['Test Tester', 'Jeff', 'bill'],
        message: {
          messageId: 'm2',
          threadId: 't1',
          authorKind: 'Person',
          authorId: 'p1',
          authorName: 'Jeff',
          text: '@Test Tester hey @bill, not @Test Testerino',
          at: '2026-12-01T10:00:00Z',
          turnId: null,
        },
      },
    })
    expect(multi.findAll('.md-mention').map((el) => el.text())).toEqual(['@Test Tester', '@bill', '@Test'])
  })

  it('Direct and Shared rooms open straight into their main stream on mobile and use main-thread', async () => {
    Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })
    const { getActivePinia } = await import('pinia')
    const { createMemoryHistory, createRouter } = await import('vue-router')
    const ChatPage = (await import('@/features/chat/pages/ChatPage.vue')).default

    vi.stubGlobal('matchMedia', vi.fn(() => ({
      matches: false,
      media: '',
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
    })))

    const directRoom = makeRoom({ id: 'dm1', kind: 'Direct', name: 'Test Tester', people: ['p1', 'p2'] })
    const sharedRoom = makeRoom({ id: 'sh1', kind: 'Shared', name: 'Testing 2', people: ['p1', 'p2'], agents: ['bill'] })

    const calls = stubFetch({
      'GET /api/rooms': { status: 200, body: [directRoom, sharedRoom] },
      'GET /api/people': {
        status: 200,
        body: [
          { id: 'p1', displayName: 'Jeff', role: 'Admin' },
          { id: 'p2', displayName: 'Test Tester', role: 'Member' },
        ],
      },
      'GET /api/agents': { status: 200, body: [{ id: 'bill', displayName: 'Bill' }] },
      'GET /api/rooms/dm1/threads': { status: 200, body: [] },
      'GET /api/rooms/sh1/threads': { status: 200, body: [] },
      'GET /api/rooms/sh1/notices': { status: 200, body: [] },
      'POST /api/rooms/dm1/main-thread': { status: 200, body: { threadId: 't-dm-main' } },
      'POST /api/rooms/sh1/main-thread': { status: 200, body: { threadId: 't-sh-main' } },
      'GET /api/threads/t-dm-main/messages?last=101': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/messages?last=101': { status: 200, body: [] },
      'GET /api/threads/t-dm-main/approvals': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/approvals': { status: 200, body: [] },
      'GET /api/threads/t-dm-main/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t-dm-main/turns/running': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/turns/running': { status: 200, body: [] },
      'GET /api/threads/t-dm-main/files': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/files': { status: 200, body: [] },
      'GET /api/threads/t-dm-main/previews': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/previews': { status: 200, body: [] },
      'GET /api/threads/t-dm-main/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t-dm-main/activity': { status: 200, body: { subagentRuns: [], processes: [] } },
      'GET /api/threads/t-sh-main/activity': { status: 200, body: { subagentRuns: [], processes: [] } },
      'GET /api/threads/t-dm-main/remembered': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/remembered': { status: 200, body: [] },
      'POST /api/threads/t-dm-main/messages': { status: 200, body: { messageId: 'm-dm-1' } },
      'POST /api/threads/t-sh-main/messages': { status: 200, body: { messageId: 'm-sh-1' } },
      'PUT /api/threads/t-dm-main/read': { status: 204 },
      'PUT /api/threads/t-sh-main/read': { status: 204 },
    })

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/', name: 'home', component: { render: () => null } },
        { path: '/rooms/:roomId', name: 'room', component: { render: () => null } },
        { path: '/rooms/:roomId/new', name: 'new-thread', component: { render: () => null } },
        { path: '/rooms/:roomId/threads/:threadId', name: 'thread', component: { render: () => null } },
      ],
    })
    await router.push('/rooms/dm1')

    const chat = useChat()
    chat.rooms = [directRoom, sharedRoom]
    chat.people = [
      { id: 'p1', displayName: 'Jeff', role: 'Admin' },
      { id: 'p2', displayName: 'Test Tester', role: 'Member' },
    ]
    chat.agents = [{ id: 'bill', displayName: 'Bill' }]

    const w = mount(ChatPage, {
      global: {
        plugins: [getActivePinia()!, router, queryPlugin()],
        stubs: {
          AppShell: { template: '<div><slot /></div>' },
          NavButton: { template: '<div />' },
          SpeakerAvatar: { template: '<div />' },
          WorkspaceFilesPanel: { template: '<div />' },
          WorkspacePreviewPanel: { template: '<div />' },
          AgentScreenPanel: { template: '<div />' },
          RememberedLines: { template: '<div />' },
          RoomNotices: { template: '<div />' },
        },
      },
      attachTo: document.body,
    })
    await settle()

    expect(w.find('[aria-label="Conversation"]').exists()).toBe(true)
    expect(w.find('[aria-label="Conversations"]').exists()).toBe(false)
    expect(w.get('h2').text()).toBe('Test Tester')

    await chat.send('hey in dm')
    await settle()
    expect(calls.some((c) => c.method === 'POST' && c.path === '/api/rooms/dm1/main-thread')).toBe(true)
    expect(calls.some((c) => c.method === 'POST' && c.path === '/api/rooms/dm1/threads')).toBe(false)
    expect(w.get('h2').text()).toBe('Test Tester')

    await router.push('/rooms/sh1')
    await settle()
    expect(w.find('[aria-label="Conversation"]').exists()).toBe(true)
    expect(w.find('[data-open-threads]').exists()).toBe(true)
    expect(w.get('h2').text()).toBe('Testing 2')

    await chat.send('@Test Tester hey')
    await settle()
    expect(calls.some((c) => c.method === 'POST' && c.path === '/api/rooms/sh1/main-thread')).toBe(true)
    expect(calls.some((c) => c.method === 'POST' && c.path === '/api/rooms/sh1/threads')).toBe(false)
    expect(w.get('h2').text()).toBe('Testing 2')
    w.unmount()
  })

  it('opens workspace preview in a new tab on a room main stream where route.params.threadId is unset', async () => {
    Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })
    const { getActivePinia } = await import('pinia')
    const { createMemoryHistory, createRouter } = await import('vue-router')
    const ChatPage = (await import('@/features/chat/pages/ChatPage.vue')).default

    vi.stubGlobal('matchMedia', vi.fn(() => ({
      matches: true,
      media: '',
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
    })))

    const fakeTab = { opener: window as Window | null, location: { href: '' }, close: vi.fn() }
    const openSpy = vi.fn(() => fakeTab)
    vi.stubGlobal('open', openSpy)

    const sharedRoom = makeRoom({
      id: 'sh1',
      kind: 'Shared',
      name: 'Testing 2',
      people: ['p1', 'p2'],
      agents: ['bill'],
      mainThreadId: 't-sh-main',
    })

    const calls = stubFetch({
      'GET /api/rooms': { status: 200, body: [sharedRoom] },
      'GET /api/people': {
        status: 200,
        body: [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }],
      },
      'GET /api/agents': { status: 200, body: [{ id: 'bill', displayName: 'Bill' }] },
      'GET /api/rooms/sh1/threads': { status: 200, body: [{ id: 't-sh-main', roomId: 'sh1', title: 'Main', isMain: true, startedAt: '2026-01-01T00:00:00Z', lastMessageAt: '2026-01-01T00:00:01Z', unreadCount: 0 }] },
      'GET /api/rooms/sh1/notices': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/messages?last=101': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/approvals': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/turns/running': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/files': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/previews': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/activity': { status: 200, body: { subagentRuns: [], processes: [] } },
      'GET /api/threads/t-sh-main/remembered': { status: 200, body: [] },
      'PUT /api/threads/t-sh-main/read': { status: 204 },
      'POST /api/threads/t-sh-main/preview': {
        status: 200,
        body: { url: 'https://meshstead-preview.ihnt.dev/p/abc/', port: 5173, path: '/' },
      },
    })

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/', name: 'home', component: { render: () => null } },
        { path: '/rooms/:roomId', name: 'room', component: { render: () => null } },
        { path: '/rooms/:roomId/new', name: 'new-thread', component: { render: () => null } },
        { path: '/rooms/:roomId/threads/:threadId', name: 'thread', component: { render: () => null } },
      ],
    })
    await router.push('/rooms/sh1')

    const chat = useChat()
    chat.rooms = [sharedRoom]
    chat.people = [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }]
    chat.agents = [{ id: 'bill', displayName: 'Bill' }]
    chat.currentThreadId = 't-sh-main'

    const WorkspacePreviewPanelStub = {
      name: 'WorkspacePreviewPanel',
      props: ['open', 'threadId', 'wide', 'target'],
      emits: ['update:open', 'openTab'],
      template: '<button data-test-popout @click="$emit(\'openTab\', { port: 5173, path: \'/\', title: \'Dev\' })">Pop out</button>',
    }

    const w = mount(ChatPage, {
      global: {
        plugins: [getActivePinia()!, router, queryPlugin()],
        stubs: {
          AppShell: { template: '<div><slot /></div>' },
          NavButton: { template: '<div />' },
          SpeakerAvatar: { template: '<div />' },
          WorkspaceFilesPanel: { template: '<div />' },
          WorkspacePreviewPanel: WorkspacePreviewPanelStub,
          AgentScreenPanel: { template: '<div />' },
          RememberedLines: { template: '<div />' },
          RoomNotices: { template: '<div />' },
        },
      },
      attachTo: document.body,
    })
    await settle()

    await w.get('[data-test-popout]').trigger('click')
    await settle()

    expect(openSpy).toHaveBeenCalledWith('', '_blank')
    expect(calls.some((c) => c.method === 'POST' && c.path === '/api/threads/t-sh-main/preview')).toBe(true)
    expect(fakeTab.opener).toBeNull()
    expect(fakeTab.location.href).toBe('https://meshstead-preview.ihnt.dev/p/abc/')
    w.unmount()
  })

  it('loads main thread content on hard refresh when chat.rooms populates after openRoom', async () => {
    Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })
    const { getActivePinia } = await import('pinia')
    const { createMemoryHistory, createRouter } = await import('vue-router')
    const ChatPage = (await import('@/features/chat/pages/ChatPage.vue')).default

    vi.stubGlobal('matchMedia', vi.fn(() => ({
      matches: true,
      media: '',
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
    })))

    const sharedRoom = makeRoom({
      id: 'sh1',
      kind: 'Shared',
      name: 'Testing 2',
      people: ['p1', 'p2'],
      agents: ['bill'],
      mainThreadId: 't-sh-main',
    })

    const calls = stubFetch({
      'GET /api/rooms/sh1/threads': {
        status: 200,
        body: [{ id: 't-sh-main', roomId: 'sh1', title: 'Main', isMain: true, startedAt: '2026-01-01T00:00:00Z', lastMessageAt: '2026-01-01T00:00:01Z', unreadCount: 0 }],
      },
      'GET /api/rooms/sh1/notices': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/messages?last=101': {
        status: 200,
        body: [
          {
            messageId: 'm1',
            threadId: 't-sh-main',
            turnId: 'turn1',
            role: 'Assistant',
            speaker: 'bill',
            text: 'Restored after hard refresh',
            at: '2026-01-01T00:00:01Z',
          },
        ],
      },
      'GET /api/threads/t-sh-main/approvals': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/turns/running': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/files': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/previews': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/activity': { status: 200, body: { subagentRuns: [], processes: [] } },
      'GET /api/threads/t-sh-main/remembered': { status: 200, body: [] },
      'PUT /api/threads/t-sh-main/read': { status: 204 },
    })

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/', name: 'home', component: { render: () => null } },
        { path: '/rooms/:roomId', name: 'room', component: { render: () => null } },
        { path: '/rooms/:roomId/new', name: 'new-thread', component: { render: () => null } },
        { path: '/rooms/:roomId/threads/:threadId', name: 'thread', component: { render: () => null } },
      ],
    })
    await router.push('/rooms/sh1')

    const chat = useChat()
    // Simulate hard refresh: directory hasn't populated chat.rooms yet when ChatPage mounts.
    chat.rooms = []
    chat.people = [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }]
    chat.agents = [{ id: 'bill', displayName: 'Bill' }]

    const w = mount(ChatPage, {
      global: {
        plugins: [getActivePinia()!, router, queryPlugin()],
        stubs: {
          AppShell: { template: '<div><slot /></div>' },
          NavButton: { template: '<div />' },
          SpeakerAvatar: { template: '<div />' },
          WorkspaceFilesPanel: { template: '<div />' },
          WorkspacePreviewPanel: { template: '<div />' },
          AgentScreenPanel: { template: '<div />' },
          RememberedLines: { template: '<div />' },
          RoomNotices: { template: '<div />' },
        },
      },
      attachTo: document.body,
    })
    await settle()

    expect(chat.currentThreadId).toBeNull()

    // Directory finishes loading after openRoom already ran:
    chat.rooms = [sharedRoom]
    await settle()

    expect(chat.currentThreadId).toBe('t-sh-main')
    expect(calls.some((c) => c.method === 'GET' && c.path === '/api/threads/t-sh-main/messages')).toBe(true)
    expect(w.text()).toContain('Restored after hard refresh')
    w.unmount()
  })

  it('navigating to /rooms/:roomId/new from a shared room main stream clears currentThreadId and back restores main stream', async () => {
    Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })
    const { getActivePinia } = await import('pinia')
    const { createMemoryHistory, createRouter } = await import('vue-router')
    const ChatPage = (await import('@/features/chat/pages/ChatPage.vue')).default

    vi.stubGlobal('matchMedia', vi.fn(() => ({
      matches: true,
      media: '',
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
    })))

    const sharedRoom = makeRoom({ id: 'sh1', kind: 'Shared', name: 'Engineering', agents: ['bill'], people: ['p1'], mainThreadId: 't-sh-main' })
    const now = '2026-04-12T10:00:00.000Z'
    stubFetch({
      'GET /api/rooms': { status: 200, body: [sharedRoom] },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }] },
      'GET /api/agents': { status: 200, body: [{ id: 'bill', displayName: 'Bill' }] },
      'GET /api/rooms/sh1/threads': {
        status: 200,
        body: [{ id: 't-sh-main', roomId: 'sh1', title: 'Engineering', startedAt: now, lastMessageAt: now, isMain: true }],
      },
      'GET /api/rooms/sh1/notices': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/messages?last=101': {
        status: 200,
        body: [{ messageId: 'm1', threadId: 't-sh-main', authorKind: 'Person', authorId: 'p1', authorName: 'Jeff', text: 'Main stream message', at: now, turnId: null }],
      },
      'GET /api/threads/t-sh-main/approvals': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/turns/running': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/files': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/previews': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/citations': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/activity': { status: 200, body: { subagentRuns: [], processes: [] } },
      'GET /api/threads/t-sh-main/remembered': { status: 200, body: [] },
      'PUT /api/threads/t-sh-main/read': { status: 204 },
    })

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/', name: 'home', component: { render: () => null } },
        { path: '/rooms/:roomId', name: 'room', component: { render: () => null } },
        { path: '/rooms/:roomId/new', name: 'new-thread', component: { render: () => null } },
        { path: '/rooms/:roomId/threads/:threadId', name: 'thread', component: { render: () => null } },
      ],
    })
    await router.push('/rooms/sh1')

    const chat = useChat()
    chat.rooms = [sharedRoom]
    chat.people = [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }]
    chat.agents = [{ id: 'bill', displayName: 'Bill' }]

    const w = mount(ChatPage, {
      global: {
        plugins: [getActivePinia()!, router, queryPlugin()],
        stubs: {
          AppShell: { template: '<div><slot /></div>' },
          NavButton: { template: '<div />' },
          SpeakerAvatar: { template: '<div />' },
          WorkspaceFilesPanel: { template: '<div />' },
          WorkspacePreviewPanel: { template: '<div />' },
          AgentScreenPanel: { template: '<div />' },
          RememberedLines: { template: '<div />' },
          RoomNotices: { template: '<div />' },
        },
      },
      attachTo: document.body,
    })
    await settle()

    expect(chat.currentThreadId).toBe('t-sh-main')
    expect(chat.messages.length).toBe(1)

    // Navigate to /rooms/sh1/new (same roomId, same undefined threadId, composingNew: false -> true)
    await router.push('/rooms/sh1/new')
    await settle()

    expect(chat.currentThreadId).toBeNull()
    expect(chat.messages.length).toBe(0)
    expect(w.text()).toContain('New thread')

    // Navigating back to /rooms/sh1 reopens the shared room main stream
    await router.push('/rooms/sh1')
    await settle()

    expect(chat.currentThreadId).toBe('t-sh-main')
    expect(chat.messages.length).toBe(1)
    w.unmount()
  })

  it('send with asNewThread: true starts a new thread even if currentThreadId was set', async () => {
    const sharedRoom = makeRoom({ id: 'sh1', kind: 'Shared', name: 'Engineering', agents: ['bill'], people: ['p1'], mainThreadId: 't-sh-main' })
    const now = '2026-04-12T10:00:00.000Z'
    const calls = stubFetch({
      'GET /api/rooms': { status: 200, body: [sharedRoom] },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }] },
      'GET /api/agents': { status: 200, body: [{ id: 'bill', displayName: 'Bill' }] },
      'GET /api/rooms/sh1/threads': {
        status: 200,
        body: [{ id: 't-sh-main', roomId: 'sh1', title: 'Engineering', startedAt: now, lastMessageAt: now, isMain: true }],
      },
      'GET /api/threads/t-sh-main/messages?last=101': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/approvals': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/turns/running': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/files': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/previews': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/citations': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t-sh-main/activity': { status: 200, body: { subagentRuns: [], processes: [] } },
      'GET /api/threads/t-brand-new/messages?last=101': { status: 200, body: [] },
      'GET /api/threads/t-brand-new/approvals': { status: 200, body: [] },
      'GET /api/threads/t-brand-new/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t-brand-new/turns/running': { status: 200, body: [] },
      'GET /api/threads/t-brand-new/files': { status: 200, body: [] },
      'GET /api/threads/t-brand-new/previews': { status: 200, body: [] },
      'GET /api/threads/t-brand-new/citations': { status: 200, body: [] },
      'GET /api/threads/t-brand-new/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t-brand-new/activity': { status: 200, body: { subagentRuns: [], processes: [] } },
      'POST /api/rooms/sh1/threads': { status: 201, body: { threadId: 't-brand-new' } },
      'POST /api/threads/t-brand-new/messages': { status: 202, body: { messageId: 'm-new' } },
    })

    const chat = useChat()
    chat.rooms = [sharedRoom]
    await chat.openRoom('sh1')
    await chat.openThread('t-sh-main')

    const tid = await chat.send('Fresh topic', undefined, { asNewThread: true })
    expect(tid).toBe('t-brand-new')
    expect(calls.some((c) => c.method === 'POST' && c.path === '/api/rooms/sh1/threads')).toBe(true)
    expect(calls.some((c) => c.method === 'POST' && c.path === '/api/threads/t-brand-new/messages')).toBe(true)
  })

  it('onMessageAlert updates cross-room unread state and triggers click-to-jump toast when notify is true', async () => {
    toastMock.mockClear()
    const dmRoom = makeRoom({ id: 'dm-wes', kind: 'Direct', name: 'Wes', people: ['p1', 'p2'], unreadCount: 0 })
    const sharedRoom = makeRoom({ id: 'sh1', kind: 'Shared', name: 'Engineering', people: ['p1', 'p2'], unreadCount: 0 })
    const calls = stubFetch({
      'GET /api/rooms': { status: 200, body: [{ ...dmRoom, unreadCount: 1 }, sharedRoom] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })

    const navSpy = vi.fn()
    const chat = useChat()
    chat.router = { push: navSpy } as never
    chat.rooms = [dmRoom, sharedRoom]
    chat.currentRoomId = 'sh1'
    chat.currentThreadId = 't-sh-main'
    chat.threads = [
      makeThread({ id: 't-sh-main', title: 'Engineering', isMain: true, hasUnread: false }),
      makeThread({ id: 't-sh-side', title: 'Side topic', isMain: false, hasUnread: false }),
    ]

    // 1. Alert for the currently open thread is ignored.
    chat.onMessageAlert({
      roomId: 'sh1',
      threadId: 't-sh-main',
      messageId: 'm0',
      roomKind: 'Shared',
      isMainThread: true,
      authorKind: 'Person',
      authorId: 'p2',
      authorName: 'Wes',
      title: 'Wes in Engineering',
      preview: 'ignored',
      at: '2026-12-08T12:00:00Z',
      notify: true,
    })
    expect(toastMock).not.toHaveBeenCalled()

    // 2. DM alert for another room bumps unreadCount, refreshes directory, and pops toast with Open action -> /rooms/dm-wes.
    chat.onMessageAlert({
      roomId: 'dm-wes',
      threadId: 't-dm-wes',
      messageId: 'm1',
      roomKind: 'Direct',
      isMainThread: true,
      authorKind: 'Person',
      authorId: 'p2',
      authorName: 'Wes',
      title: 'Wes',
      preview: 'Hey, got a minute?',
      at: '2026-12-08T12:01:00Z',
      notify: true,
    })
    await settle()

    expect(chat.rooms.find((r) => r.id === 'dm-wes')?.unreadCount).toBe(1)
    expect(calls.some((c) => c.method === 'GET' && c.path === '/api/rooms')).toBe(true)
    expect(toastMock).toHaveBeenCalledTimes(1)
    const [toastTitle, toastOpts] = toastMock.mock.calls[0]!
    expect(toastTitle).toBe('Wes')
    expect(toastOpts.description).toBe('Hey, got a minute?')
    toastOpts.action.onClick()
    expect(navSpy).toHaveBeenCalledWith('/rooms/dm-wes')

    // 3. Alert for another thread in the open room with notify: false marks hasUnread without toasting.
    toastMock.mockClear()
    chat.onMessageAlert({
      roomId: 'sh1',
      threadId: 't-sh-side',
      messageId: 'm2',
      roomKind: 'Shared',
      isMainThread: false,
      authorKind: 'Person',
      authorId: 'p2',
      authorName: 'Wes',
      title: 'Wes in Engineering',
      preview: 'muted update',
      at: '2026-12-08T12:02:00Z',
      notify: false,
    })
    await settle()

    expect(chat.threads.find((t) => t.id === 't-sh-side')?.hasUnread).toBe(true)
    expect(chat.threads.find((t) => t.id === 't-sh-side')?.lastMessageAt).toBe('2026-12-08T12:02:00Z')
    expect(toastMock).not.toHaveBeenCalled()
  })
})
