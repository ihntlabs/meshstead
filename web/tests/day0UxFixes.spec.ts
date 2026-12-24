import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useSession } from '@/features/auth/store'
import BoardsPage from '@/features/boards/pages/BoardsPage.vue'
import ActivePreviewsWidget from '@/features/chat/components/ActivePreviewsWidget.vue'
import ChatMobileToolsMenu from '@/features/chat/components/ChatMobileToolsMenu.vue'
import MessageReactions from '@/features/chat/components/MessageReactions.vue'
import ReasoningEffortPill from '@/features/chat/components/ReasoningEffortPill.vue'
import RoomList from '@/features/chat/components/RoomList.vue'
import ChatPage from '@/features/chat/pages/ChatPage.vue'
import { useChat } from '@/features/chat/store'
import ListDetailPanel from '@/features/lists/components/ListDetailPanel.vue'
import PageTabs from '@/shared/ui/PageTabs.vue'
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

function stubMatchMedia(matcher: (query: string) => boolean) {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => ({
    matches: matcher(query),
    media: query,
    onchange: null,
    addListener: vi.fn(),
    removeListener: vi.fn(),
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    dispatchEvent: vi.fn(),
  })))
}

describe('Day-0 UX and mobile layout fixes', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
    localStorage.clear()
  })

  it('ChatPage collapses RoomMembersPanel into a closed overlay sheet at 1280px and docks inline at 1536px+', async () => {
    stubApi({
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/rooms/r1/threads': { status: 200, body: [{ id: 't1', title: 'Main', startedAt: '2026-12-01T10:00:00Z', listening: [], canDelete: false, isMain: true }] },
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

    // 1280px desktop: wide (>=1024px) is true, extraWide (>=1536px) is false
    stubMatchMedia((q) => q.includes('1024px'))
    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession(pinia)
    session.me = { personId: 'p1', displayName: 'Alex', role: 'Admin', orgName: 'Lab' }
    const chat = useChat(pinia)
    chat.rooms = [
      { id: 'r1', kind: 'Shared', name: 'Launch Pad', mainThreadId: 't1', agents: [], people: ['p1'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null },
    ]
    chat.membersPanelPreferredOpen = true

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/rooms/:roomId', name: 'room', component: ChatPage },
        { path: '/:pathMatch(.*)*', component: { render: () => null } },
      ],
    })
    await router.push('/rooms/r1')

    const membersStub = {
      name: 'RoomMembersPanel',
      props: ['open', 'wide', 'room'],
      template: '<div data-members-stub :data-open="String(open)" :data-wide="String(wide)" />',
    }
    const wrapper = mount(ChatPage, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: {
          AppShell: { template: '<div><slot /></div>' },
          Conversation: { template: '<div />' },
          NavButton: { template: '<div />' },
          SpeakerAvatar: { template: '<div />' },
          RoomNotices: { template: '<div />' },
          RoomMembersPanel: membersStub,
        },
      },
    })
    await flush()

    const stub = wrapper.get('[data-members-stub]')
    expect(stub.attributes('data-wide')).toBe('false')
    expect(stub.attributes('data-open')).toBe('false')

    await wrapper.get('[data-open-members]').trigger('click')
    expect(stub.attributes('data-open')).toBe('true')
    wrapper.unmount()

    // 1536px+ ultra-wide desktop: docked inline and honors preferred open state
    stubMatchMedia((q) => q.includes('1024px') || q.includes('1536px'))
    const wrapperWide = mount(ChatPage, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: {
          AppShell: { template: '<div><slot /></div>' },
          Conversation: { template: '<div />' },
          NavButton: { template: '<div />' },
          SpeakerAvatar: { template: '<div />' },
          RoomNotices: { template: '<div />' },
          RoomMembersPanel: membersStub,
        },
      },
    })
    await flush()

    const wideStub = wrapperWide.get('[data-members-stub]')
    expect(wideStub.attributes('data-wide')).toBe('true')
    expect(wideStub.attributes('data-open')).toBe('true')
    wrapperWide.unmount()
  })

  it('ChatMobileToolsMenu exposes folded Threads and Search items for mobile headers', () => {
    const wrapper = mount(ChatMobileToolsMenu, {
      props: {
        showThreads: true,
        threadCount: 2,
        showSearch: true,
        showLists: true,
        showMembers: true,
        memberCount: 4,
        membersOpen: false,
        showScreen: true,
        screenOpen: false,
        showFiles: true,
        filesOpen: false,
      },
      attachTo: document.body,
    })

    const trigger = wrapper.get('[data-mobile-room-tools]')
    expect(trigger.classes()).toContain('pointer-coarse:min-h-11')
    expect(trigger.find('span.bg-primary').exists()).toBe(true)
    wrapper.unmount()
  })

  it('ListDetailPanel stacks header on mobile and gives done-toggle buttons 44px coarse hit boxes', () => {
    const wrapper = mount(ListDetailPanel, {
      props: {
        list: {
          id: 'l1',
          name: 'Release Day Checklist',
          scopeKind: 'room',
          roomId: 'r1',
          roomName: 'Launch Pad',
          roomArchived: false,
          updatedAt: '2026-12-01T12:00:00Z',
          items: [
            { id: 'i1', text: 'Verify backups', done: false, addedAt: '2026-12-01T12:00:00Z', addedBy: 'p1', addedByName: 'Alex' },
          ],
        },
      },
    })

    const header = wrapper.get('header')
    expect(header.classes()).toContain('flex-col')
    expect(header.classes()).toContain('sm:flex-row')

    const checkbox = wrapper.get('button[role="checkbox"]')
    expect(checkbox.classes()).toContain('pointer-coarse:min-h-11')
    expect(checkbox.classes()).toContain('pointer-coarse:min-w-11')
    expect(checkbox.attributes('aria-label')).toBe('Mark Verify backups done')
  })

  it('PageTabs scrolls horizontally on mobile with 44px touch targets', () => {
    const wrapper = mount(PageTabs, {
      props: {
        modelValue: 'sandbox',
        tabs: [
          { id: 'sandbox', label: 'Sandbox' },
          { id: 'hosts', label: 'Hosts & bridges' },
          { id: 'network', label: 'Network rules' },
          { id: 'approvals', label: 'Approvals' },
        ],
      },
    })

    const tablist = wrapper.get('[role="tablist"]')
    expect(tablist.classes()).toContain('flex-nowrap')
    expect(tablist.classes()).toContain('overflow-x-auto')
    expect(tablist.classes()).toContain('sm:flex-wrap')

    const firstTab = wrapper.get('[role="tab"]')
    expect(firstTab.classes()).toContain('pointer-coarse:min-h-11')
    expect(firstTab.classes()).toContain('whitespace-nowrap')
  })

  it('AdminPage mobile header removes negative horizontal margin overflow', async () => {
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
    })
    await router.push('/admin/infrastructure')

    const wrapper = mount(AdminPage, {
      props: {
        title: 'Infrastructure & Safety',
        description: 'Manage infrastructure.',
      },
      global: {
        plugins: [router],
        stubs: {
          AppShell: { template: '<div><slot /></div>' },
          NavButton: { template: '<div />' },
        },
      },
    })

    const mobileTopBar = wrapper.get('header > div')
    expect(mobileTopBar.classes()).not.toContain('-mx-2')
  })

  it('sidebar triggers, reactions, reasoning pill, and active previews enforce 44px coarse touch targets', async () => {
    stubApi({
      'GET /api/previews/active': {
        status: 200,
        body: [{ id: 'pv1', roomId: 'r1', roomName: 'Launch Pad', threadId: 't1', agent: 'a1', agentName: 'Scout', reference: 'ref', ports: [4173], startedAt: '2026-12-01T12:00:00Z' }],
      },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession(pinia)
    session.me = { personId: 'p1', displayName: 'Alex', role: 'Member', orgName: 'Lab' }
    const chat = useChat(pinia)
    chat.rooms = [
      { id: 'r1', kind: 'Shared', name: 'Launch Pad', agents: [], people: ['p1'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null },
    ]

    const roomList = mount(RoomList, { global: { plugins: [pinia] } })
    expect(roomList.get('[data-quick-jump]').classes()).toContain('pointer-coarse:min-h-11')
    expect(roomList.get('[data-section-toggle="agents"]').classes()).toContain('pointer-coarse:min-h-11')

    const reactions = mount(MessageReactions, {
      props: {
        canReact: true,
        myPersonId: 'p1',
        reactions: [{ emoji: '👍', reactors: [{ kind: 'Person', id: 'p1', name: 'Alex' }] }],
      },
    })
    expect(reactions.get('[data-reaction-pill]').classes()).toContain('pointer-coarse:min-h-11')
    expect(reactions.get('[data-reaction-add]').classes()).toContain('pointer-coarse:size-11')

    const effort = mount(ReasoningEffortPill, { props: { modelValue: 'Auto' } })
    expect(effort.get('[data-reasoning-effort-trigger]').classes()).toContain('pointer-coarse:min-h-11')

    const previews = mount(ActivePreviewsWidget, {
      global: {
        plugins: [
          pinia,
          createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] }),
          queryPlugin(testQueryClient()),
        ],
      },
    })
    await flush()
    expect(previews.get('[data-active-previews-trigger]').classes()).toContain('pointer-coarse:min-h-11')
  })

  it('BoardsPage collapses secondary filters behind a mobile Filters toggle', async () => {
    const boardId = '11111111-1111-1111-1111-111111111111'
    stubApi({
      'GET /api/boards': {
        status: 200,
        body: {
          boards: [{
            id: boardId,
            name: 'Launch',
            description: '',
            scope: 'org:o1',
            roomId: null,
            columnCounts: { Backlog: 0, Ready: 0, InProgress: 0, InReview: 0, Blocked: 0, Done: 0 },
            totalCards: 0,
            settings: {
              autoDispatch: false,
              reviewerAgentId: null,
              coordinatorAgentId: null,
              workflowRoomId: null,
              maxConcurrentDispatches: 2,
              maxHandoffsPerCard: 6,
              denyAndCarryOn: false,
            },
            createdAt: '2026-12-01T12:00:00Z',
            updatedAt: '2026-12-01T12:00:00Z',
          }],
          assignees: [],
          sharedRooms: [],
        },
      },
      [`GET /api/boards/${boardId}`]: {
        status: 200,
        body: {
          id: boardId,
          name: 'Launch',
          description: '',
          scope: 'org:o1',
          roomId: null,
          cards: [],
          assignees: [],
          createdAt: '2026-12-01T12:00:00Z',
          updatedAt: '2026-12-01T12:00:00Z',
        },
      },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/boards', component: BoardsPage },
        { path: '/boards/:boardId', component: BoardsPage },
      ],
    })
    await router.push(`/boards/${boardId}`)

    const wrapper = mount(BoardsPage, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: { AppShell: { template: '<div><slot /></div>' }, NavButton: { template: '<div />' } },
      },
    })
    await flush()
    await flush()

    const toggle = wrapper.get('[data-mobile-filters-toggle]')
    expect(toggle.attributes('aria-expanded')).toBe('false')
    expect(wrapper.get('[data-board-filters]').classes()).toContain('hidden')
    expect(wrapper.find('[data-mobile-board-actions]').exists()).toBe(true)

    await toggle.trigger('click')
    expect(toggle.attributes('aria-expanded')).toBe('true')
    expect(wrapper.get('[data-board-filters]').classes()).not.toContain('hidden')
  })
})
