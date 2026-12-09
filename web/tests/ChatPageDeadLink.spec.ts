import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import { createMemoryHistory, createRouter } from 'vue-router'
import ChatPage from '@/features/chat/pages/ChatPage.vue'
import { useChat } from '@/features/chat/store'
import { flush, queryPlugin, stubApiDeferred, testQueryClient } from './helpers'

// The page opens a hub connection; these specs are about what the person is told, so the hub is a stand-in.
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

function stubMatchMedia() {
  const mql = { matches: false, media: '', onchange: null, addEventListener: vi.fn(), removeEventListener: vi.fn(), addListener: vi.fn(), removeListener: vi.fn(), dispatchEvent: vi.fn(() => false) }
  vi.stubGlobal('matchMedia', vi.fn(() => mql))
}

const room = (id: string) => ({ id, kind: 'Shared', name: id, agents: [], people: [], owner: null, canManage: false, archivedAt: null, archivedBy: null })

/**
 * A link to a room the person is no longer in, opened on a fresh page load: the real page with the real shell, which reads
 * the directory as it mounts. The directory comes back without the room while the room's chat list is still on its way,
 * and then that list fails with a 404.
 */
async function openDeadLink() {
  const pinia = createPinia()
  setActivePinia(pinia)
  const stub = stubApiDeferred(
    {
      'GET /api/rooms': { status: 200, body: [room('r2')] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/rooms/gone/threads': { status: 404, body: { title: 'Not found' } },
    },
    'GET /api/rooms/gone/threads',
  )
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/', name: 'home', component: { render: () => null } },
      { path: '/rooms/:roomId', name: 'room', component: { render: () => null } },
      { path: '/rooms/:roomId/threads/:threadId', name: 'thread', component: { render: () => null } },
    ],
  })
  await router.push('/rooms/gone/threads/t1')
  const wrapper = mount(ChatPage, {
    global: {
      plugins: [pinia, router, queryPlugin(testQueryClient())],
      stubs: {
        // The real AppShell is what reads the directory; its sidebar is not what is under test.
        AppSidebar: { template: '<div />' },
        Conversation: { template: '<div />' },
        ThreadList: { template: '<div />' },
        NavButton: { template: '<div />' },
        SpeakerAvatar: { template: '<div />' },
      },
    },
    attachTo: document.body,
  })
  // The directory has come back (without the room) and the store has judged it; the chat list has not answered yet.
  const chat = useChat()
  await vi.waitFor(() => expect(chat.departed).not.toBeNull())
  return { router, chat, wrapper, answerThreads: () => stub.release({ status: 404, body: { title: 'Not found' } }) }
}

describe('ChatPage opened on a link to a room the person is no longer in', () => {
  beforeEach(() => {
    stubMatchMedia()
    vi.spyOn(toast, 'info').mockImplementation(() => '')
    vi.spyOn(toast, 'error').mockImplementation(() => '')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('a_dead_link_raises_one_toast_not_two', async () => {
    const { router, chat, answerThreads } = await openDeadLink()
    // Control: the directory really did come back without the room while its chat list was pending.
    expect(chat.rooms.map((r) => r.id)).toEqual(['r2'])

    answerThreads()
    // The end state first (sent home, told once why), then that nothing else was said.
    await vi.waitFor(() => expect(router.currentRoute.value.path).toBe('/'))
    await vi.waitFor(() => expect(toast.error).toHaveBeenCalledTimes(1))
    await flush()
    expect(toast.error).toHaveBeenCalledTimes(1)
    expect(toast.error).toHaveBeenCalledWith("That room isn't available. It may have been removed, or you're no longer in it.")
    expect(toast.info).not.toHaveBeenCalled()
  })
})
