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
import ChatMenu from '../components/ChatMenu.vue'
import Composer from '../components/Composer.vue'
import MessageView from '../components/MessageView.vue'
import RoomList from '../components/RoomList.vue'
import RoomMenu from '../components/RoomMenu.vue'
import ThreadList from '../components/ThreadList.vue'
import { useChat } from '../store'
import type { ChatMessage, Room, Thread } from '../types'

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
      'POST /api/people/p2/direct-room': { status: 200, body: { id: 'dm-2' } },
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

    const w = mount(RoomList)
    expect(w.text()).toContain('People')
    expect(w.text()).toContain('Bob')
    expect(w.text()).toContain('Charlie')
    expect(w.findAll('[data-unread-badge]').map((b) => b.text())).toEqual(['3', '5'])
    expect(w.findAll('[data-muted-indicator]')).toHaveLength(1)

    const charlieBtn = w.findAll('button').find((b) => b.text().includes('Charlie'))!
    await charlieBtn.trigger('click')
    expect(w.emitted('openPerson')).toEqual([['p3']])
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
})
