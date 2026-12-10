import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { useSession } from '@/features/auth/store'
import { clearPendingDraft, takePendingDraft } from '@/features/chat/lib/pendingDraft'
import ShareTargetPage from '@/features/chat/pages/ShareTargetPage.vue'
import { useChat } from '@/features/chat/store'
import { flush, stubApi } from './helpers'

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

async function mountShareTarget(initialPath: string) {
  stubApi({
    'POST /api/agents/a1/private-room': { status: 200, body: { roomId: 'priv-1' } },
    'POST /api/people/p2/direct-room': { status: 200, body: { roomId: 'dm-1' } },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
  })
  const pinia = createPinia()
  setActivePinia(pinia)
  const session = useSession(pinia)
  session.me = { personId: 'p1', displayName: 'Alex', role: 'Member', orgName: 'Riverside' }

  const chat = useChat(pinia)
  chat.rooms = [
    { id: 'r1', kind: 'Shared', name: 'General', agents: [], people: ['p1'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null },
    { id: 'r2', kind: 'Shared', name: 'Archived', agents: [], people: ['p1'], owner: 'p1', canManage: true, archivedAt: '2026-01-01T00:00:00Z', archivedBy: 'p1' },
  ]
  chat.agents = [
    { id: 'a1', displayName: 'Researcher', role: 'Deep research' },
  ]
  chat.people = [
    { id: 'p1', displayName: 'Alex', role: 'Member' },
    { id: 'p2', displayName: 'Sam', role: 'Member' },
  ]

  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/share', name: 'share-target', component: ShareTargetPage },
      { path: '/rooms/:roomId', name: 'room', component: { render: () => null } },
      { path: '/:pathMatch(.*)*', component: { render: () => null } },
    ],
  })
  await router.push(initialPath)
  await router.isReady()

  const wrapper = mount(ShareTargetPage, {
    global: { plugins: [pinia, router] },
  })
  await flush()
  return { wrapper, router }
}

describe('ShareTargetPage', () => {
  afterEach(() => {
    clearPendingDraft()
    vi.unstubAllGlobals()
  })

  it('populates textarea from title, text, and url while deduplicating url already in text and capping at 10,000 chars', async () => {
    const deduped = await mountShareTarget('/share?title=Note&text=See%20https%3A%2F%2Fexample.com&url=https%3A%2F%2Fexample.com')
    try {
      const textarea = deduped.wrapper.find('textarea').element as HTMLTextAreaElement
      expect(textarea.value).toBe('Note\n\nSee https://example.com')
    } finally {
      deduped.wrapper.unmount()
    }

    const longText = 'x'.repeat(12_000)
    const capped = await mountShareTarget(`/share?text=${encodeURIComponent(longText)}`)
    try {
      const textarea = capped.wrapper.find('textarea').element as HTMLTextAreaElement
      expect(textarea.value.length).toBe(10_000)
    } finally {
      capped.wrapper.unmount()
    }
  })

  it('filters destinations and queues edited draft for an active room', async () => {
    const { wrapper, router } = await mountShareTarget('/share?title=Link&url=https%3A%2F%2Fexample.com')
    try {
      expect(wrapper.text()).toContain('General')
      expect(wrapper.text()).not.toContain('Archived')

      await wrapper.find('textarea').setValue('Edited shared note')
      await wrapper.find('input[type="search"]').setValue('gen')
      expect(wrapper.text()).toContain('General')
      expect(wrapper.text()).not.toContain('Researcher')

      const roomButton = wrapper.findAll('button').find((b) => b.text().includes('General'))
      expect(roomButton).toBeDefined()
      await roomButton!.trigger('click')
      await flush()

      expect(router.currentRoute.value.fullPath).toBe('/rooms/r1')
      expect(takePendingDraft('r1')).toBe('Edited shared note')
    } finally {
      wrapper.unmount()
    }
  })

  it('opens a new thread for a private room or agent and the main room for a direct message', async () => {
    const agentMount = await mountShareTarget('/share?text=Hello%20agent')
    try {
      const agentButton = agentMount.wrapper.findAll('button').find((b) => b.text().includes('Researcher'))
      await agentButton!.trigger('click')
      await flush()
      expect(agentMount.router.currentRoute.value.fullPath).toBe('/rooms/priv-1/new')
      expect(takePendingDraft('priv-1')).toBe('Hello agent')
    } finally {
      agentMount.wrapper.unmount()
    }

    const personMount = await mountShareTarget('/share?text=Hello%20Sam')
    try {
      const personButton = personMount.wrapper.findAll('button').find((b) => b.text().includes('Sam'))
      await personButton!.trigger('click')
      await flush()
      expect(personMount.router.currentRoute.value.fullPath).toBe('/rooms/dm-1')
      expect(takePendingDraft('dm-1')).toBe('Hello Sam')
    } finally {
      personMount.wrapper.unmount()
    }
  })
})
