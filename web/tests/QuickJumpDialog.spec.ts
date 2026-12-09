import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import QuickJumpDialog from '@/app/QuickJumpDialog.vue'
import { useQuickJump } from '@/app/useQuickJump'
import { useSession } from '@/features/auth/store'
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

async function mountQuickJump(role: 'Member' | 'Admin') {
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
  session.me = { personId: 'p1', displayName: 'Alex', role, orgName: 'Riverside' }

  const chat = useChat(pinia)
  chat.rooms = [
    { id: 'r1', kind: 'Shared', name: 'General', agents: [], people: ['p1'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null },
    { id: 'r2', kind: 'Shared', name: 'Old Room', agents: [], people: ['p1'], owner: 'p1', canManage: true, archivedAt: '2026-01-01T00:00:00Z', archivedBy: 'p1' },
  ]
  chat.agents = [
    { id: 'a1', displayName: 'Researcher', role: 'Deep research' },
  ]
  chat.people = [
    { id: 'p1', displayName: 'Alex', role },
    { id: 'p2', displayName: 'Sam', role: 'Member' },
  ]

  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
  await router.push('/')

  const wrapper = mount(QuickJumpDialog, {
    global: { plugins: [pinia, router] },
    attachTo: document.body,
  })
  await flush()
  return { wrapper, router }
}

describe('QuickJumpDialog', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('opens on Cmd+K and custom event, filters admin destinations by role, and navigates with keyboard', async () => {
    const member = await mountQuickJump('Member')
    try {
      window.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', metaKey: true, bubbles: true }))
      await flush()

      const input = document.body.querySelector('input[aria-label="Quick jump search"]') as HTMLInputElement
      expect(input).not.toBeNull()
      expect(document.body.textContent).toContain('General')
      expect(document.body.textContent).not.toContain('Old Room')
      expect(document.body.textContent).toContain('Researcher')
      expect(document.body.textContent).toContain('Sam')
      expect(document.body.textContent).not.toContain('Semantic Embeddings')

      // ArrowDown + Enter navigates to the second item (Researcher -> openPrivateRoom)
      input.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true }))
      await flush()
      input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))
      await flush()
      await flush()

      expect(member.router.currentRoute.value.fullPath).toBe('/rooms/priv-1')
      expect(document.body.querySelector('input[aria-label="Quick jump search"]')).toBeNull()
    } finally {
      member.wrapper.unmount()
    }

    // Admin sees capabilities & Semantic Embeddings and can open via custom event
    const admin = await mountQuickJump('Admin')
    try {
      useQuickJump().openQuickJump()
      await flush()

      const adminInput = document.body.querySelector('input[aria-label="Quick jump search"]') as HTMLInputElement
      expect(adminInput).not.toBeNull()
      expect(document.body.textContent).toContain('Semantic embeddings')

      adminInput.value = 'Semantic embeddings'
      adminInput.dispatchEvent(new Event('input', { bubbles: true }))
      await flush()

      adminInput.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))
      await flush()
      await flush()

      expect(admin.router.currentRoute.value.fullPath).toBe('/admin/agents?tab=capabilities#embeddings')
    } finally {
      admin.wrapper.unmount()
    }
  })
})
