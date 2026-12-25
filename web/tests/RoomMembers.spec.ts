import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useSession } from '@/features/auth/store'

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

import RoomList from '@/features/chat/components/RoomList.vue'
import RoomMembersPanel from '@/features/chat/components/RoomMembersPanel.vue'
import { useChat } from '@/features/chat/store'
import type { Room, Thread } from '@/features/chat/types'

function queryPlugin(): [typeof VueQueryPlugin, { queryClient: QueryClient }] {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return [VueQueryPlugin, { queryClient: client }]
}

type FetchMockReply = { status: number; body?: unknown }
type FetchRouteHandler = FetchMockReply | ((body: unknown) => FetchMockReply)

function stubFetch(routes: Record<string, FetchRouteHandler> = {}) {
  const calls: { method: string; path: string; body: unknown }[] = []
  const mock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString()
    const method = (init?.method ?? 'GET').toUpperCase()
    const path = url.split('?')[0]!
    const rawBody = typeof init?.body === 'string' ? JSON.parse(init.body) : undefined
    calls.push({ method, path, body: rawBody })

    const handler = routes[`${method} ${url}`] ?? routes[`${method} ${path}`]
    if (!handler) {
      return new Response(JSON.stringify(method === 'GET' ? [] : {}), {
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
    id: 'r-shared',
    kind: 'Shared',
    name: 'Group Chat',
    agents: ['a1'],
    people: ['p1', 'p2'],
    owner: 'p1',
    canManage: true,
    archivedAt: null,
    archivedBy: null,
    openToOrg: false,
    unreadCount: 0,
    notificationLevel: 'All',
    mutedUntil: null,
    mainThreadId: 't-main',
    ...overrides,
  }
}

function makeThread(overrides: Partial<Thread> = {}): Thread {
  return {
    id: 't-main',
    title: 'Main',
    startedAt: '2026-12-01T10:00:00Z',
    listening: [],
    canDelete: false,
    isMain: true,
    ...overrides,
  }
}

async function settle() {
  await flushPromises()
  await flushPromises()
}

describe('Room members panel and compact room summary', () => {
  beforeEach(() => {
    localStorage.clear()
    setActivePinia(createPinia())
    const session = useSession()
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Acme' }
    stubFetch()
  })

  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('RoomList shows compact member counts instead of listing all attendee names', () => {
    const chat = useChat()
    chat.people = [
      { id: 'p1', displayName: 'Jeff', role: 'Admin' },
      { id: 'p2', displayName: 'Andy', role: 'Member' },
      { id: 'p3', displayName: 'BrianH', role: 'Member' },
      { id: 'p4', displayName: 'Wes', role: 'Member' },
      { id: 'p5', displayName: 'Coop', role: 'Member' },
    ]
    chat.agents = [
      { id: 'codewriter', displayName: 'CodeWriter' },
      { id: 'qabot', displayName: 'QABot' },
      { id: 'stevebot', displayName: 'SteveBot' },
    ]
    chat.rooms = [
      makeRoom({
        id: 'r1',
        name: 'Group Chat',
        people: ['p1', 'p2', 'p3', 'p4', 'p5'],
        agents: ['codewriter', 'qabot', 'stevebot'],
      }),
      makeRoom({
        id: 'r2',
        name: 'All Hands',
        openToOrg: true,
        people: ['p1', 'p2', 'p3', 'p4'],
        agents: ['codewriter'],
      }),
    ]

    const w = mount(RoomList, { attachTo: document.body })
    expect(w.text()).toContain('5 people · 3 agents')
    expect(w.text()).toContain('Everyone (4) · 1 agent')
    expect(w.text()).not.toContain('Jeff, Andy, BrianH')
    w.unmount()
  })

  it('useChat defaults membersPanelPreferredOpen to true and persists changes to localStorage', () => {
    const chat1 = useChat()
    expect(chat1.membersPanelPreferredOpen).toBe(true)

    chat1.setMembersPanelPreferredOpen(false)
    expect(chat1.membersPanelPreferredOpen).toBe(false)
    expect(localStorage.getItem('meshstead.chat.membersPanelOpen')).toBe('false')

    setActivePinia(createPinia())
    const chat2 = useChat()
    expect(chat2.membersPanelPreferredOpen).toBe(false)

    chat2.setMembersPanelPreferredOpen(true)
    expect(localStorage.getItem('meshstead.chat.membersPanelOpen')).toBe('true')
  })

  it('RoomMembersPanel groups online/away people, agents, and offline people, and filters when 8+ members', async () => {
    const chat = useChat()
    chat.people = [
      { id: 'p1', displayName: 'Jeff', role: 'Admin' },
      { id: 'p2', displayName: 'Andy', role: 'Member' },
      { id: 'p3', displayName: 'Wes', role: 'Member' },
      { id: 'p4', displayName: 'BrianH', role: 'Member' },
      { id: 'p5', displayName: 'Coop', role: 'Member' },
      { id: 'p6', displayName: 'Dana', role: 'Member' },
    ]
    chat.agents = [
      { id: 'codewriter', displayName: 'CodeWriter', role: 'Engineer' },
      { id: 'qabot', displayName: 'QABot', role: 'Tester' },
    ]
    chat.presence = { p1: 'online', p2: 'away' }
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't-main'
    chat.threads = [makeThread({ id: 't-main' })]
    chat.onListeningChanged({ threadId: 't-main', listening: [{ agent: 'codewriter', expiresAt: '2099-01-01T00:00:00Z' }] })

    const room = makeRoom({
      id: 'r1',
      people: ['p1', 'p2', 'p3', 'p4', 'p5', 'p6'],
      agents: ['codewriter', 'qabot'],
      owner: 'p1',
    })

    const w = mount(RoomMembersPanel, {
      props: { open: true, room, wide: true },
      global: { plugins: [queryPlugin()] },
      attachTo: document.body,
    })

    expect(w.text()).toContain('Online (2)')
    expect(w.text()).toContain('Agents (2)')
    expect(w.text()).toContain('Offline (4)')
    expect(w.text()).toContain('Owner')
    expect(w.text()).toContain('(you)')
    expect(w.text()).toContain('Away')
    expect(w.text()).toContain('Active in thread')

    const filterInput = w.get('[data-member-filter]')
    await filterInput.setValue('qa')
    expect(w.text()).toContain('QABot')
    expect(w.text()).not.toContain('CodeWriter')
    expect(w.text()).not.toContain('Andy')

    w.unmount()
  })

  it('RoomMembersPanel row actions support DM, private chat, mention, and manage removal', async () => {
    const people = [
      { id: 'p1', displayName: 'Jeff', role: 'Admin' as const },
      { id: 'p2', displayName: 'Andy', role: 'Member' as const },
    ]
    const agents = [{ id: 'codewriter', displayName: 'CodeWriter' }]
    const calls = stubFetch({
      'GET /api/people': { status: 200, body: people },
      'GET /api/agents': { status: 200, body: agents },
      'POST /api/people/p2/direct-room': { status: 200, body: { roomId: 'dm-p2' } },
      'POST /api/agents/codewriter/private-room': { status: 200, body: { roomId: 'priv-cw' } },
      'PUT /api/rooms/r1/people': { status: 204 },
      'PUT /api/rooms/r1/agents': { status: 204 },
    })

    const chat = useChat()
    chat.people = people
    chat.agents = agents
    chat.presence = { p1: 'online', p2: 'online' }

    const room = makeRoom({
      id: 'r1',
      people: ['p1', 'p2'],
      agents: ['codewriter'],
      owner: 'p1',
      canManage: true,
    })

    const w = mount(RoomMembersPanel, {
      props: { open: true, room, wide: true },
      global: { plugins: [queryPlugin()] },
      attachTo: document.body,
    })

    // Self row has no action menu
    expect(w.find('[data-member-menu="person:p1"]').exists()).toBe(false)

    // Person -> Message
    await w.get('[data-member-menu="person:p2"]').trigger('click')
    await settle()
    const messageItem = Array.from(document.body.querySelectorAll('[role="menuitem"]')).find((el) =>
      el.textContent?.trim() === 'Message',
    ) as HTMLElement
    expect(messageItem).toBeDefined()
    messageItem.click()
    await settle()
    expect(calls.some((c) => c.method === 'POST' && c.path === '/api/people/p2/direct-room')).toBe(true)
    expect(w.emitted('openRoom')?.[0]).toEqual(['dm-p2'])

    // Person -> Mention
    await w.get('[data-member-menu="person:p2"]').trigger('click')
    await settle()
    const mentionPerson = Array.from(document.body.querySelectorAll('[role="menuitem"]')).find((el) =>
      el.textContent?.trim() === 'Mention',
    ) as HTMLElement
    mentionPerson.click()
    await settle()
    expect(w.emitted('mention')?.[0]).toEqual(['Andy'])

    // Person -> Remove from room (preserves me = p1)
    await w.get('[data-member-menu="person:p2"]').trigger('click')
    await settle()
    const removePerson = Array.from(document.body.querySelectorAll('[role="menuitem"]')).find((el) =>
      el.textContent?.includes('Remove from room'),
    ) as HTMLElement
    expect(removePerson).toBeDefined()
    removePerson.click()
    await settle()
    expect(calls.some((c) => c.method === 'PUT' && c.path === '/api/rooms/r1/people' && JSON.stringify(c.body) === JSON.stringify(['p1']))).toBe(true)

    // Agent -> Private chat
    await w.get('[data-member-menu="agent:codewriter"]').trigger('click')
    await settle()
    const privateChat = Array.from(document.body.querySelectorAll('[role="menuitem"]')).find((el) =>
      el.textContent?.trim() === 'Private chat',
    ) as HTMLElement
    privateChat.click()
    await settle()
    expect(calls.some((c) => c.method === 'POST' && c.path === '/api/agents/codewriter/private-room')).toBe(true)
    expect(w.emitted('openRoom')?.[1]).toEqual(['priv-cw'])

    // Agent -> Mention (uses agent.id)
    await w.get('[data-member-menu="agent:codewriter"]').trigger('click')
    await settle()
    const mentionAgent = Array.from(document.body.querySelectorAll('[role="menuitem"]')).find((el) =>
      el.textContent?.trim() === 'Mention',
    ) as HTMLElement
    mentionAgent.click()
    await settle()
    expect(w.emitted('mention')?.[1]).toEqual(['codewriter'])

    // Agent -> Remove from room
    await w.get('[data-member-menu="agent:codewriter"]').trigger('click')
    await settle()
    const removeAgent = Array.from(document.body.querySelectorAll('[role="menuitem"]')).find((el) =>
      el.textContent?.includes('Remove from room'),
    ) as HTMLElement
    removeAgent.click()
    await settle()
    expect(calls.some((c) => c.method === 'PUT' && c.path === '/api/rooms/r1/agents' && JSON.stringify(c.body) === JSON.stringify([]))).toBe(true)

    w.unmount()
  })

  it('RoomMembersPanel hides manage actions when canManage is false or room is openToOrg', async () => {
    const chat = useChat()
    chat.people = [
      { id: 'p1', displayName: 'Jeff', role: 'Member' },
      { id: 'p2', displayName: 'Andy', role: 'Member' },
    ]
    chat.agents = [{ id: 'codewriter', displayName: 'CodeWriter' }]

    const room = makeRoom({
      id: 'r1',
      people: ['p1', 'p2'],
      agents: ['codewriter'],
      owner: 'p2',
      canManage: false,
      openToOrg: true,
    })

    const w = mount(RoomMembersPanel, {
      props: { open: true, room, wide: true },
      global: { plugins: [queryPlugin()] },
      attachTo: document.body,
    })

    expect(w.find('[data-manage-people]').exists()).toBe(false)
    expect(w.find('[data-manage-agents]').exists()).toBe(false)

    await w.get('[data-member-menu="person:p2"]').trigger('click')
    await settle()
    const items = Array.from(document.body.querySelectorAll('[role="menuitem"]')).map((el) => el.textContent?.trim())
    expect(items).toEqual(['Message', 'Mention'])

    await w.get('[data-member-menu="person:p2"]').trigger('keydown', { key: 'Escape' })
    await settle()
    w.unmount()
  })
})
