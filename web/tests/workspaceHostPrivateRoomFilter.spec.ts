import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import QuickJumpDialog from '@/app/QuickJumpDialog.vue'
import { useQuickJump } from '@/app/useQuickJump'
import { useSession } from '@/features/auth/store'
import RoomList from '@/features/chat/components/RoomList.vue'
import RoomMembersPanel from '@/features/chat/components/RoomMembersPanel.vue'
import ShareTargetPage from '@/features/chat/pages/ShareTargetPage.vue'
import { useChat } from '@/features/chat/store'
import type { AgentSummary, Room } from '@/features/chat/types'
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

const sampleAgents: AgentSummary[] = [
  { id: 'native-a', displayName: 'Ada Native', runtime: 'Native' },
  {
    id: 'acp-personal',
    displayName: 'Personal Codex',
    runtime: 'ExternalAcp',
    isPersonalExternal: true,
  },
  {
    id: 'wh-shared',
    displayName: 'Shared Build Codex',
    runtime: 'ExternalAcp',
    isPersonalExternal: false,
  },
]

const sharedRoom: Room = {
  id: 'r-shared',
  kind: 'Shared',
  name: 'Engineering',
  agents: ['native-a', 'wh-shared'],
  people: ['p1'],
  owner: 'p1',
  canManage: true,
  archivedAt: null,
  archivedBy: null,
}

const mounted: VueWrapper[] = []

function setupStores() {
  stubApi({
    'GET /api/rooms': { status: 200, body: [sharedRoom] },
    'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Alex', role: 'Admin' }] },
    'GET /api/agents': { status: 200, body: sampleAgents },
    'GET /api/skills/unread': { status: 200, body: [] },
    'GET /api/jobs/inbox/unread': { status: 200, body: { count: 0 } },
  })
  const pinia = createPinia()
  setActivePinia(pinia)
  const session = useSession(pinia)
  session.me = { personId: 'p1', displayName: 'Alex', role: 'Admin', orgName: 'Riverside' }
  const chat = useChat(pinia)
  chat.rooms = [sharedRoom]
  chat.people = [{ id: 'p1', displayName: 'Alex', role: 'Admin' }]
  chat.agents = sampleAgents
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
  return { pinia, chat, router }
}

describe('WorkspaceHost shared-room-only ACP agent private-room filtering', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()?.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  it('excludes shared WorkspaceHost ACP agents from RoomList newAgents while keeping personal & native agents', async () => {
    const { pinia, router } = setupStores()
    const wrapper = mount(RoomList, {
      props: { currentRoomId: null, loading: false },
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
    })
    mounted.push(wrapper)
    await flush()

    expect(wrapper.text()).toContain('Ada Native')
    expect(wrapper.text()).toContain('Personal Codex')
    expect(wrapper.text()).not.toContain('Shared Build Codex')
  })

  it('excludes shared WorkspaceHost ACP agents from QuickJumpDialog while keeping personal & native agents', async () => {
    const { pinia, router } = setupStores()
    useQuickJump().openQuickJump()
    const wrapper = mount(QuickJumpDialog, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: {
          Dialog: { template: '<div><slot /></div>' },
          DialogContent: { template: '<div><slot /></div>' },
          DialogHeader: { template: '<div><slot /></div>' },
          DialogTitle: { template: '<h2><slot /></h2>' },
          DialogDescription: { template: '<p><slot /></p>' },
        },
      },
    })
    mounted.push(wrapper)
    await flush()

    expect(wrapper.text()).toContain('Ada Native')
    expect(wrapper.text()).toContain('Personal Codex')
    expect(wrapper.text()).not.toContain('Shared Build Codex')
  })

  it('excludes shared WorkspaceHost ACP agents from ShareTargetPage while keeping personal & native agents', async () => {
    const { pinia, router } = setupStores()
    await router.push('/share?text=hello')
    const wrapper = mount(ShareTargetPage, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: { AppShell: { template: '<div><slot /></div>' } },
      },
    })
    mounted.push(wrapper)
    await flush()

    expect(wrapper.text()).toContain('Ada Native')
    expect(wrapper.text()).toContain('Personal Codex')
    expect(wrapper.text()).not.toContain('Shared Build Codex')
  })

  it('omits Private chat action for shared WorkspaceHost ACP agents in RoomMembersPanel', async () => {
    const { pinia, router } = setupStores()
    const wrapper = mount(RoomMembersPanel, {
      props: { room: sharedRoom, wide: true, open: true },
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: {
          DropdownMenu: { template: '<div><slot /></div>' },
          DropdownMenuTrigger: { template: '<div><slot /></div>' },
          DropdownMenuContent: { template: '<div><slot /></div>' },
          DropdownMenuItem: {
            props: ['disabled'],
            template: '<button data-menu-item><slot /></button>',
          },
        },
      },
    })
    mounted.push(wrapper)
    await flush()

    const nativeRow = wrapper.find('[data-member-row="agent:native-a"]')
    const sharedRow = wrapper.find('[data-member-row="agent:wh-shared"]')
    expect(nativeRow.exists()).toBe(true)
    expect(sharedRow.exists()).toBe(true)
    expect(nativeRow.text()).toContain('Private chat')
    expect(sharedRow.text()).not.toContain('Private chat')
    expect(sharedRow.text()).toContain('Mention')
  })
})
