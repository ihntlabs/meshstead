import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import { createMemoryHistory, createRouter } from 'vue-router'
import ChatPage from '@/features/chat/pages/ChatPage.vue'
import { useChat } from '@/features/chat/store'
import { createHub } from '@/shared/realtime/hub'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

// The page opens a hub connection; the specs drive its reconnect callback by hand, as the real hub would after a dropped link.
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

function stubMatchMedia() {
  const mql = { matches: false, media: '', onchange: null, addEventListener: vi.fn(), removeEventListener: vi.fn(), addListener: vi.fn(), removeListener: vi.fn(), dispatchEvent: vi.fn(() => false) }
  vi.stubGlobal('matchMedia', vi.fn(() => mql))
}

const room = (id: string) => ({ id, kind: 'Shared', name: id, agents: [], people: [], owner: null, canManage: false, archivedAt: null, archivedBy: null })

/** The page open on a chat in a room the person is in; `routes` is what the server will say from here on (change it to change the world). */
async function openChat() {
  const pinia = createPinia()
  setActivePinia(pinia)
  const routes: Record<string, Route> = {
    'GET /api/rooms': { status: 200, body: [room('r1'), room('r2')] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    'GET /api/rooms/r1/threads': { status: 200, body: [] },
    'GET /api/threads/t1/messages': { status: 200, body: [] },
    'GET /api/threads/t1/approvals': { status: 200, body: [] },
    'GET /api/threads/t1/files': { status: 200, body: [] },
    'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
  }
  stubApi(routes)
  vi.mocked(createHub).mockClear()
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/', name: 'home', component: { render: () => null } },
      { path: '/rooms/:roomId', name: 'room', component: { render: () => null } },
      { path: '/rooms/:roomId/threads/:threadId', name: 'thread', component: { render: () => null } },
    ],
  })
  await router.push('/rooms/r1/threads/t1')
  mount(ChatPage, {
    global: {
      plugins: [pinia, router, queryPlugin(testQueryClient())],
      stubs: { AppShell: { template: '<div><slot /></div>' }, Conversation: { template: '<div />' }, ThreadList: { template: '<div />' }, NavButton: { template: '<div />' }, SpeakerAvatar: { template: '<div />' } },
    },
    attachTo: document.body,
  })
  await flush()
  await flush()
  const chat = useChat()
  expect(chat.currentThreadId).toBe('t1') // control: the chat is open
  const reconnected = vi.mocked(createHub).mock.calls[0]![1] as () => void
  return { router, chat, routes, reconnected }
}

/** Rejections nothing handled while a test runs. */
function collectUnhandled() {
  const seen: unknown[] = []
  const on = (reason: unknown) => seen.push(reason)
  process.on('unhandledRejection', on)
  return { seen, stop: () => process.off('unhandledRejection', on) }
}

describe('a connection that comes back after the room or chat went while it was down', () => {
  beforeEach(() => {
    stubMatchMedia()
    vi.spyOn(toast, 'info').mockImplementation(() => '')
    vi.spyOn(toast, 'error').mockImplementation(() => '')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
    document.body.innerHTML = ''
  })

  it('a_room_that_went_while_away_sends_you_home_with_one_notice', async () => {
    const { router, routes, reconnected } = await openChat()
    const watching = collectUnhandled()
    try {
      // While the link was down the person was taken out of r1: the directory no longer lists it, and its chats are gone to them.
      routes['GET /api/rooms'] = { status: 200, body: [room('r2')] }
      routes['GET /api/threads/t1/messages'] = { status: 404 }
      routes['GET /api/rooms/r1/threads'] = { status: 404 }

      reconnected()
      await flush()
      await flush()
      await flush()

      expect(router.currentRoute.value.path).toBe('/')
      expect(toast.info).toHaveBeenCalledTimes(1)
      expect(toast.info).toHaveBeenCalledWith("You're no longer in that room.")
      expect(toast.error).not.toHaveBeenCalled()
      expect(watching.seen).toEqual([])
    } finally {
      watching.stop()
    }
  })

  it('a_chat_that_went_while_away_sends_you_to_its_room_with_one_notice', async () => {
    const { router, chat, routes, reconnected } = await openChat()
    const watching = collectUnhandled()
    try {
      // The room is still the person's; the chat was deleted meanwhile.
      routes['GET /api/threads/t1/messages'] = { status: 404 }

      reconnected()
      await flush()
      await flush()
      await flush()

      expect(router.currentRoute.value.path).toBe('/rooms/r1')
      expect(chat.currentThreadId).toBeNull()
      expect(toast.info).toHaveBeenCalledTimes(1)
      expect(toast.info).toHaveBeenCalledWith('That chat was deleted.')
      expect(toast.error).not.toHaveBeenCalled()
      expect(watching.seen).toEqual([])
    } finally {
      watching.stop()
    }
  })

  it('a_connection_back_with_everything_where_it_was_leaves_the_person_where_they_are', async () => {
    const { router, chat, reconnected } = await openChat()
    const watching = collectUnhandled()
    try {
      reconnected()
      await flush()
      await flush()
      await flush()

      expect(router.currentRoute.value.path).toBe('/rooms/r1/threads/t1')
      expect(chat.currentThreadId).toBe('t1')
      expect(toast.info).not.toHaveBeenCalled()
      expect(watching.seen).toEqual([])
    } finally {
      watching.stop()
    }
  })

  it('a_directory_that_cannot_be_read_on_reconnect_still_reloads_the_open_chat', async () => {
    const { chat, routes, reconnected } = await openChat()
    const watching = collectUnhandled()
    try {
      routes['GET /api/rooms'] = { status: 500, body: { title: 'down' } }
      routes['GET /api/threads/t1/messages'] = { status: 200, body: [{ messageId: 'm9', threadId: 't1', authorKind: 'Person', authorId: 'p1', authorName: 'The member', text: 'said while away', at: '2026-11-12T10:00:00Z', turnId: null }] }

      reconnected()
      await flush()
      await flush()
      await flush()

      expect(chat.messages.map((m) => m.messageId)).toEqual(['m9'])
      expect(watching.seen).toEqual([])
    } finally {
      watching.stop()
    }
  })
})
