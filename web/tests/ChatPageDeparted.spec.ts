import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import { createMemoryHistory, createRouter } from 'vue-router'
import ChatPage from '@/features/chat/pages/ChatPage.vue'
import { useChat } from '@/features/chat/store'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

// The page opens a hub connection; these specs are about navigation, so the hub is a stand-in.
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

/** jsdom has no `window.matchMedia`; the page's `useMediaQuery` needs one, and it never matches here. */
function stubMatchMedia() {
  const mql = {
    matches: false,
    media: '',
    onchange: null,
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    addListener: vi.fn(),
    removeListener: vi.fn(),
    dispatchEvent: vi.fn(() => false),
  }
  vi.stubGlobal('matchMedia', vi.fn(() => mql))
}

/**
 * Mounts the real ChatPage on a memory-history router at `path`, with the chat api stubbed the way the store
 * specs do it. The route drives the page; the store only knows what it had open.
 */
async function mountChatPage(path: string) {
  const pinia = createPinia()
  setActivePinia(pinia)
  stubApi({
    // The rooms the person is in: a directory that lacked the open room would say they had been taken out of it.
    'GET /api/rooms': { status: 200, body: ['r1', 'r2'].map((id) => ({ id, kind: 'Shared', name: id, agents: [], people: [], owner: null, canManage: false, archivedAt: null, archivedBy: null })) },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    'GET /api/rooms/r1/threads': { status: 200, body: [] },
    'GET /api/rooms/r2/threads': { status: 200, body: [] },
    'GET /api/threads/t1/messages': { status: 200, body: [] },
    'GET /api/threads/t1/approvals': { status: 200, body: [] },
    'GET /api/threads/t1/files': { status: 200, body: [] },
    'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
  })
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
        Conversation: { template: '<div data-conversation />' },
        ThreadList: { emits: ['leaveThread'], template: `<button data-thread-list @click="$emit('leaveThread', 't1')" />` },
        RoomMenu: { template: '<div />' },
        NavButton: { template: '<div />' },
        SpeakerAvatar: { template: '<div />' },
      },
    },
    attachTo: document.body,
  })
  await flush()
  return { wrapper, router, chat: useChat() }
}

describe('ChatPage leaves a deleted room or chat', () => {
  beforeEach(() => {
    stubMatchMedia()
    vi.spyOn(toast, 'info').mockImplementation(() => '')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('a_deleted_room_that_is_open_sends_you_home', async () => {
    const { router, chat } = await mountChatPage('/rooms/r1/threads/t1')
    expect(chat.currentRoomId).toBe('r1')

    chat.onRoomDeleted({ roomId: 'r1', threadId: null })
    await flush()

    expect(router.currentRoute.value.path).toBe('/')
  })

  it('a_deleted_chat_that_is_open_sends_you_back_to_its_room', async () => {
    const { router, chat } = await mountChatPage('/rooms/r1/threads/t1')
    expect(chat.currentThreadId).toBe('t1')

    chat.onThreadDeleted({ roomId: 'r1', threadId: 't1' })
    await flush()

    expect(router.currentRoute.value.path).toBe('/rooms/r1')
    // The notice is how the page tells you why the chat went; the hide test below relies on this spy seeing it.
    expect(toast.info).toHaveBeenCalledWith('That thread was deleted.')
  })

  it('hiding_the_open_chat_brings_you_back_to_its_room_without_a_deleted_notice', async () => {
    // A wide screen shows the conversation list beside the open chat, which is where its menu is.
    vi.stubGlobal('matchMedia', vi.fn(() => ({ matches: true, media: '', addEventListener: vi.fn(), removeEventListener: vi.fn() })))
    const { router, wrapper } = await mountChatPage('/rooms/r1/threads/t1')
    expect(router.currentRoute.value.path).toBe('/rooms/r1/threads/t1')

    await wrapper.get('[data-thread-list]').trigger('click')
    await flush()

    expect(router.currentRoute.value.path).toBe('/rooms/r1')
    // Hiding is the person's own choice, not a deletion: no notice says the chat was deleted.
    expect(toast.info).not.toHaveBeenCalledWith('That chat was deleted.')
  })

  it('a_deleted_room_that_is_not_the_open_room_leaves_the_route_alone', async () => {
    const { router, chat } = await mountChatPage('/rooms/r1/threads/t1')
    expect(chat.currentRoomId).toBe('r1')

    chat.onRoomDeleted({ roomId: 'r9', threadId: null })
    await flush()

    expect(router.currentRoute.value.path).toBe('/rooms/r1/threads/t1')
  })

  // These two set `departed` by hand, past the store's own "is it the room I have open" guard, so what is under test is
  // the page's guard: a departure must only act on the room (and, for a chat, the thread) the route actually shows.

  it('a_departure_for_a_room_the_route_has_left_is_ignored', async () => {
    const { router, chat } = await mountChatPage('/rooms/r1/threads/t1')
    await router.push('/rooms/r2')
    await flush()
    await flush()
    expect(router.currentRoute.value.path).toBe('/rooms/r2')

    // The store still had r1 open when the route moved on to r2; its late departure for r1 must not drag the route back.
    chat.departed = { roomId: 'r1', threadId: null, at: Date.now() }
    await flush()

    expect(router.currentRoute.value.path).toBe('/rooms/r2')
  })

  it('a_departure_for_another_chat_of_the_room_is_ignored', async () => {
    const { router, chat } = await mountChatPage('/rooms/r1/threads/t1')
    expect(chat.currentThreadId).toBe('t1')

    // t2 was deleted, not the t1 the route shows: the page stays put.
    chat.departed = { roomId: 'r1', threadId: 't2', at: Date.now() }
    await flush()

    expect(router.currentRoute.value.path).toBe('/rooms/r1/threads/t1')
  })
})
