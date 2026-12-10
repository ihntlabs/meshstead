import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { useQuickJump } from '@/app/useQuickJump'
import { useSession } from '@/features/auth/store'
import Conversation from '@/features/chat/components/Conversation.vue'
import { setPendingDraft } from '@/features/chat/lib/pendingDraft'
import ChatPage from '@/features/chat/pages/ChatPage.vue'
import { useChat } from '@/features/chat/store'
import type { ChatMessage, Room, Thread } from '@/features/chat/types'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('@/shared/realtime/hub', () => ({
  createHub: () => ({
    start: vi.fn().mockResolvedValue(undefined),
    stop: vi.fn().mockResolvedValue(undefined),
    on: vi.fn(),
    off: vi.fn(),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    invoke: vi.fn(),
    send: vi.fn(),
    state: 'Disconnected',
  }),
}))

function makeMessage(id: string, version: number, at = '2026-12-01T12:00:00Z'): ChatMessage {
  return {
    messageId: id,
    threadId: 't1',
    authorKind: 'Person',
    authorId: 'p1',
    authorName: 'Alex',
    text: `Message ${id}`,
    at,
    turnId: null,
    version,
  }
}

describe('Wave 2B chat UX', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
    localStorage.clear()
  })

  it('sorts activeRooms by lastActivityAt desc (nulls last, name asc) and threads by recent activity', async () => {
    stubApi({})
    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat(pinia)

    const rooms: Room[] = [
      { id: 'r-null-b', kind: 'Shared', name: 'Beta', agents: [], people: ['p1'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null, lastActivityAt: null },
      { id: 'r-old', kind: 'Shared', name: 'Old', agents: [], people: ['p1'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null, lastActivityAt: '2026-12-01T10:00:00Z' },
      { id: 'r-null-a', kind: 'Shared', name: 'Alpha', agents: [], people: ['p1'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null, lastActivityAt: null },
      { id: 'r-new', kind: 'Shared', name: 'New', agents: [], people: ['p1'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null, lastActivityAt: '2026-12-01T12:00:00Z' },
    ]
    chat.rooms = rooms
    expect(chat.activeRooms.map((r) => r.id)).toEqual(['r-new', 'r-old', 'r-null-a', 'r-null-b'])

    // Live alert promotes r-old above r-new
    chat.onMessageAlert({
      roomId: 'r-old',
      threadId: 't-other',
      messageId: 'm-alert',
      roomKind: 'Shared',
      isMainThread: false,
      authorKind: 'Person',
      authorId: 'p2',
      authorName: 'Sam',
      title: 'Old',
      preview: 'Ping',
      at: '2026-12-01T13:00:00Z',
      notify: false,
    })
    expect(chat.activeRooms.map((r) => r.id)).toEqual(['r-old', 'r-new', 'r-null-a', 'r-null-b'])

    // Thread live reorder on onMessagePosted
    const t1: Thread = { id: 't1', title: 'First', startedAt: '2026-12-01T08:00:00Z', lastMessageAt: '2026-12-01T09:00:00Z', listening: [], canDelete: true }
    const t2: Thread = { id: 't2', title: 'Second', startedAt: '2026-12-01T10:00:00Z', lastMessageAt: '2026-12-01T11:00:00Z', listening: [], canDelete: true }
    chat.currentRoomId = 'r-new'
    chat.currentThreadId = 't1'
    chat.threads = [t2, t1]

    chat.onMessagePosted(makeMessage('m-live', 5, '2026-12-01T14:00:00Z'))
    expect(chat.threads.map((t) => t.id)).toEqual(['t1', 't2'])
  })

  it('paginates older messages with 101-row probe and deduplicates on prepend', async () => {
    const firstPage = Array.from({ length: 101 }, (_, i) => makeMessage(`m-${i + 10}`, i + 10))
    const olderPage = [makeMessage('m-8', 8), makeMessage('m-9', 9), makeMessage('m-11', 11)]

    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      if (url.pathname === '/api/threads/t1/messages') {
        const before = url.searchParams.get('beforeVersion')
        const body = before ? olderPage : firstPage
        return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.pathname.startsWith('/api/threads/t1/')) {
        return new Response(JSON.stringify([]), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.pathname.startsWith('/api/rooms/')) {
        return new Response(JSON.stringify([]), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      return new Response(JSON.stringify({}), { status: 200, headers: { 'Content-Type': 'application/json' } })
    })
    vi.stubGlobal('fetch', fetchMock)

    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat(pinia)

    await chat.openThread('t1')
    expect(chat.hasOlderMessages).toBe(true)
    expect(chat.messages).toHaveLength(100)
    expect(chat.messages[0]?.messageId).toBe('m-11')

    await chat.loadOlderMessages()
    expect(chat.hasOlderMessages).toBe(false)
    expect(chat.messages).toHaveLength(102)
    expect(chat.messages.slice(0, 3).map((m) => m.messageId)).toEqual(['m-8', 'm-9', 'm-11'])
  })

  it('retries a failed turn and removes it from failures on success', async () => {
    const { calls } = stubApi({
      'POST /api/threads/t1/turns/turn-1/retry': { status: 200, body: { turnId: 'turn-1' } },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat(pinia)
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'turn-1', threadId: 't1', agent: 'a1' })
    chat.onTurnFailed({ turnId: 'turn-1', message: 'Upstream timeout' })

    expect(chat.liveTimeline.some((item) => item.kind === 'failed' && item.turnId === 'turn-1')).toBe(true)

    await chat.retryTurn('turn-1')
    expect(calls).toContain('POST /api/threads/t1/turns/turn-1/retry')
    expect(chat.liveTimeline.some((item) => item.kind === 'failed')).toBe(false)
  })

  it('Conversation renders Load older messages, highlights ?messageId, and appends pending draft', async () => {
    stubApi({
      'GET /api/threads/t1/remembered': { status: 200, body: [] },
      'GET /api/voice/status': { status: 200, body: { sttEnabled: false, ttsEnabled: false, sttKind: 'provider' } },
      'GET /api/preview/config': { status: 200, body: { enabled: false, wildcard: false } },
      'GET /api/gifs/status': { status: 200, body: { enabled: false } },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession(pinia)
    session.me = { personId: 'p1', displayName: 'Alex', role: 'Member', orgName: 'Riverside' }

    const chat = useChat(pinia)
    chat.rooms = [
      { id: 'r1', kind: 'Shared', name: 'General', agents: [], people: ['p1'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null },
    ]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.hasOlderMessages = true
    chat.messages = [makeMessage('m-target', 1)]

    // Pre-existing draft in localStorage + pending draft waiting for room r1
    localStorage.setItem('meshstead:chat-drafts:v1:p1', JSON.stringify({ 'thread:t1': 'Existing draft' }))
    setPendingDraft('r1', 'Appended text')

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
    })
    await router.push('/rooms/r1/threads/t1?messageId=m-target')

    const scrollSpy = vi.fn()
    Element.prototype.scrollIntoView = scrollSpy
    Element.prototype.scrollTo = vi.fn()

    const wrapper = mount(Conversation, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
    })
    await flush()

    expect(wrapper.find('[data-load-older]').exists()).toBe(true)
    expect(scrollSpy).toHaveBeenCalled()
    expect(wrapper.get('[data-message-id="m-target"]').classes()).toContain('ring-2')
    const textarea = wrapper.get('textarea').element as HTMLTextAreaElement
    expect(textarea.value).toBe('Existing draft\n\nAppended text')

    wrapper.unmount()
  })

  it('ChatPage header search button opens QuickJump scoped to currentRoomId', async () => {
    stubApi({
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/rooms/r1/threads': { status: 200, body: [{ id: 't1', title: 'Thread 1', startedAt: '2026-12-01T10:00:00Z', listening: [], canDelete: true }] },
      'GET /api/threads/t1/messages': { status: 200, body: [] },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
      'GET /api/threads/t1/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t1/turns/running': { status: 200, body: [] },
      'GET /api/threads/t1/files': { status: 200, body: [] },
      'GET /api/threads/t1/previews': { status: 200, body: [] },
      'GET /api/threads/t1/citations': { status: 200, body: [] },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t1/activity': { status: 200, body: { threadId: 't1', subagentRuns: [], processes: [] } },
      'GET /api/rooms/r1/notices': { status: 200, body: [] },
      'GET /api/voice/status': { status: 200, body: { sttEnabled: false, ttsEnabled: false, sttKind: 'provider' } },
      'GET /api/preview/config': { status: 200, body: { enabled: false, wildcard: false } },
      'GET /api/gifs/status': { status: 200, body: { enabled: false } },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession(pinia)
    session.me = { personId: 'p1', displayName: 'Alex', role: 'Member', orgName: 'Riverside' }
    const chat = useChat(pinia)
    chat.rooms = [
      { id: 'r1', kind: 'Shared', name: 'General', agents: [], people: ['p1'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null },
    ]
    chat.currentRoomId = 'r1'
    chat.threads = [{ id: 't1', title: 'Thread 1', startedAt: '2026-12-01T10:00:00Z', listening: [], canDelete: true }]

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/rooms/:roomId', name: 'room', component: ChatPage },
        { path: '/rooms/:roomId/threads/:threadId', name: 'thread', component: ChatPage },
        { path: '/:pathMatch(.*)*', component: { render: () => null } },
      ],
    })
    await router.push('/rooms/r1/threads/t1')

    const wrapper = mount(ChatPage, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
    })
    await flush()

    const qj = useQuickJump()
    qj.open.value = false
    qj.scopedRoomId.value = null

    await wrapper.get('[data-open-search]').trigger('click')
    expect(qj.open.value).toBe(true)
    expect(qj.scopedRoomId.value).toBe('r1')

    qj.open.value = false
    wrapper.unmount()
  })

  it('highlights ?messageId= once and does not re-scroll to it when subsequent messages arrive', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession(pinia)
    session.me = { personId: 'p1', displayName: 'Alex', role: 'Member', orgName: 'Riverside' }
    const chat = useChat(pinia)
    chat.rooms = [
      { id: 'r1', kind: 'Shared', name: 'General', agents: [], people: ['p1'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null },
    ]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.threads = [{ id: 't1', title: 'General', startedAt: '2026-12-01T10:00:00Z', listening: [], canDelete: true, isMain: true }]
    chat.messages = [
      {
        messageId: 'm-target',
        threadId: 't1',
        authorKind: 'Person',
        authorId: 'p1',
        authorName: 'Alex',
        text: 'Target message',
        at: '2026-12-01T10:00:00Z',
        turnId: null,
        version: 1,
      },
    ]

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
    })
    await router.push('/rooms/r1/threads/t1?messageId=m-target')

    const scrollSpy = vi.fn()
    HTMLElement.prototype.scrollIntoView = scrollSpy

    const wrapper = mount(Conversation, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
    })
    await flush()
    expect(scrollSpy).toHaveBeenCalledTimes(1)

    chat.onMessagePosted({
      messageId: 'm-later',
      threadId: 't1',
      authorKind: 'Person',
      authorId: 'p1',
      authorName: 'Alex',
      text: 'Later message',
      at: '2026-12-01T10:01:00Z',
      turnId: null,
      version: 2,
    })
    await flush()
    expect(scrollSpy).toHaveBeenCalledTimes(1)
    wrapper.unmount()
  })
})
