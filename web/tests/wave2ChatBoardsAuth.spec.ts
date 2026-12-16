import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory } from 'vue-router'
import { createAppRouter } from '@/app/router'
import SignInChooser from '@/features/auth/components/SignInChooser.vue'
import SignInPage from '@/features/auth/pages/SignInPage.vue'
import { useSession } from '@/features/auth/store'
import WorkCardItem from '@/features/boards/components/WorkCardItem.vue'
import BoardsPage from '@/features/boards/pages/BoardsPage.vue'
import type { BoardDetail, BoardListResponse, WorkCard } from '@/features/boards/types'
import AdminConfigRequestCard from '@/features/chat/components/AdminConfigRequestCard.vue'
import EmojiPicker from '@/features/chat/components/EmojiPicker.vue'
import MessageReactionBar from '@/features/chat/components/MessageReactionBar.vue'
import RoomMembersPanel from '@/features/chat/components/RoomMembersPanel.vue'
import VoiceCallBar from '@/features/chat/components/VoiceCallBar.vue'
import { useChat } from '@/features/chat/store'
import type { AdminConfigRequest, Room } from '@/features/chat/types'
import CreateListDialog from '@/features/lists/components/CreateListDialog.vue'
import SetupQuickStart from '@/features/setup/components/SetupQuickStart.vue'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('@/shared/realtime/hub', () => ({
  createHub: vi.fn(() => ({
    start: vi.fn(async () => {}),
    join: vi.fn(async () => {}),
    leave: vi.fn(async () => {}),
    stop: vi.fn(async () => {}),
  })),
}))

function makeAdminRequest(overrides: Partial<AdminConfigRequest> = {}): AdminConfigRequest {
  return {
    id: 'cfg-w2',
    threadId: 't1',
    turnId: 'u1',
    agent: 'jules',
    targetPersonId: 'p1',
    target: 'channel',
    title: 'Connect Slack',
    description: 'Configure Slack tokens.',
    presetId: 'slack',
    providerName: null,
    providerKind: null,
    endpointUrl: null,
    endpointHost: null,
    isPinnedPreset: true,
    allowKeyless: false,
    suggestedModel: null,
    switchAgentId: null,
    voiceCapability: null,
    voiceId: null,
    channelId: 'slack',
    channelAgentId: null,
    mcpSlug: null,
    mcpName: null,
    mcpTransport: null,
    mcpAuthKind: null,
    mcpAuthHeaderName: null,
    mcpTrust: null,
    mcpCommand: null,
    mcpArgs: [],
    mcpPlainEnv: {},
    mcpSecretEnvKeys: [],
    mcpAutoEnableTools: true,
    status: 'pending',
    outcomeSummary: null,
    canSubmit: true,
    canCancel: true,
    createdAt: '2026-12-16T00:00:00Z',
    submittedAt: null,
    cancelledAt: null,
    ...overrides,
  }
}

function makeCard(overrides: Partial<WorkCard> = {}): WorkCard {
  return {
    id: 'c-1',
    boardId: 'b-1',
    number: 1,
    title: 'Hoisted move dialog card',
    description: '',
    column: 'Ready',
    position: 0,
    priority: 'Medium',
    labels: [],
    acceptanceCriteria: [],
    assignee: null,
    blockedReason: null,
    linkedRoomId: null,
    linkedThreadId: null,
    dispatchStatus: 'Idle',
    activeDispatchTurnId: null,
    lastDispatchSummary: null,
    dispatchedAt: null,
    createdByKind: 'Person',
    createdById: 'p1',
    createdByName: 'Jeff',
    createdAt: '2026-12-16T00:00:00Z',
    updatedAt: '2026-12-16T00:00:00Z',
    comments: [],
    auditTrail: [],
    ...overrides,
  }
}

describe('Wave 2 Chat / Boards / Lists / Knowledge / Setup / Auth hygiene', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
    document.body.innerHTML = ''
  })

  it('SignInPage and SignInChooser render SecretInput with preserved autocomplete and working toggle', async () => {
    stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 401 },
      'GET /api/auth/oidc/status': { status: 200, body: { enabled: false, ssoOnly: false, displayName: null } },
      'POST /api/auth/invite': { status: 200, body: { displayName: 'Alice', hasName: false, suggested: 'alice', hasEmail: false } },
    })

    const router = createAppRouter(createMemoryHistory())
    await router.push('/signin')
    const signIn = mount(SignInPage, { global: { plugins: [router] } })
    await flush()

    const pw = signIn.get('#signin-password')
    expect(pw.attributes('type')).toBe('password')
    expect(pw.attributes('autocomplete')).toBe('current-password')
    await signIn.get('[data-secret-toggle]').trigger('click')
    expect(pw.attributes('type')).toBe('text')
    signIn.unmount()

    const chooser = mount(SignInChooser, {
      props: { inviteCode: 'inv-1' },
      global: { stubs: { RouterLink: { template: '<a><slot /></a>' } } },
    })
    for (let i = 0; i < 3; i++) await flush()

    const invitePw = chooser.get('#invite-password')
    expect(invitePw.attributes('type')).toBe('password')
    expect(invitePw.attributes('autocomplete')).toBe('new-password')
    await chooser.get('[data-secret-toggle]').trigger('click')
    expect(invitePw.attributes('type')).toBe('text')
    chooser.unmount()
  })

  it('AdminConfigRequestCard toggles Slack tokens and stdio MCP env vars independently', async () => {
    const slackWrapper = mount(AdminConfigRequestCard, {
      props: { configRequest: makeAdminRequest(), agentName: 'Jules' },
    })

    const botInput = slackWrapper.get('[data-admin-config-input="botToken"]')
    const appInput = slackWrapper.get('[data-admin-config-input="appToken"]')
    const slackToggles = slackWrapper.findAll('[data-secret-toggle]')
    expect(slackToggles).toHaveLength(2)

    expect(botInput.attributes('type')).toBe('password')
    expect(appInput.attributes('type')).toBe('password')

    await slackToggles[0]!.trigger('click')
    expect(botInput.attributes('type')).toBe('text')
    expect(appInput.attributes('type')).toBe('password')

    await slackToggles[1]!.trigger('click')
    expect(appInput.attributes('type')).toBe('text')
    slackWrapper.unmount()

    const mcpWrapper = mount(AdminConfigRequestCard, {
      props: {
        configRequest: makeAdminRequest({
          target: 'mcp_server',
          channelId: null,
          mcpTransport: 'stdio',
          mcpAuthKind: 'none',
          mcpCommand: 'npx',
          mcpArgs: ['-y', '@acme/mcp'],
          mcpSecretEnvKeys: ['FIRST_SECRET', 'SECOND_SECRET'],
        }),
        agentName: 'Jules',
      },
    })

    const first = mcpWrapper.get('[data-admin-config-env-input="FIRST_SECRET"]')
    const second = mcpWrapper.get('[data-admin-config-env-input="SECOND_SECRET"]')
    const envToggles = mcpWrapper.findAll('[data-secret-toggle]')
    expect(envToggles).toHaveLength(2)

    await envToggles[0]!.trigger('click')
    expect(first.attributes('type')).toBe('text')
    expect(second.attributes('type')).toBe('password')
    mcpWrapper.unmount()
  })

  it('RoomMembersPanel renders identical Open-to-org badge, empty people fallback, and coarse Manage touch target on desktop and mobile', async () => {
    const session = useSession()
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Acme' }
    const chat = useChat()
    chat.people = [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }]
    chat.agents = [{ id: 'jules', displayName: 'Jules' }] as never
    chat.presence = { p1: 'online' }

    const openOrgRoom: Room = {
      id: 'r1',
      kind: 'Shared',
      name: 'General',
      agents: ['jules'],
      people: ['p1'],
      owner: 'p1',
      canManage: true,
      openToOrg: true,
      archivedAt: null,
      archivedBy: null,
    }

    const desktop = mount(RoomMembersPanel, {
      props: { room: openOrgRoom, wide: true, open: true },
      global: { plugins: [queryPlugin(testQueryClient())] },
    })
    expect(desktop.get('[data-open-to-org-badge]').text()).toBe('Open to org')
    expect(desktop.get('[data-manage-agents]').classes()).toContain('pointer-coarse:min-h-11')
    desktop.unmount()

    const mobile = mount(RoomMembersPanel, {
      props: { room: openOrgRoom, wide: false, open: true },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    await flushPromises()
    expect(document.body.querySelector('[data-open-to-org-badge]')?.textContent?.trim()).toBe('Open to org')
    expect(document.body.querySelector('[data-manage-agents]')?.className).toContain('pointer-coarse:min-h-11')
    mobile.unmount()
    document.body.innerHTML = ''

    const emptyPeopleRoom: Room = { ...openOrgRoom, people: [], openToOrg: false }
    const mobileEmpty = mount(RoomMembersPanel, {
      props: { room: emptyPeopleRoom, wide: false, open: true },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    await flushPromises()
    expect(document.body.textContent).toContain('People — 0')
    expect(document.body.querySelector('[data-manage-people]')?.className).toContain('pointer-coarse:min-h-11')
    mobileEmpty.unmount()
  })

  it('WorkCardItem un-nests move trigger from card button and BoardsPage hoists a single MoveCardDialog with board tabs ARIA', async () => {
    const card1 = makeCard({ id: 'c-1', number: 1, title: 'First', column: 'Ready', position: 0 })
    const card2 = makeCard({ id: 'c-2', number: 2, title: 'Second', column: 'Ready', position: 1 })

    const itemWrapper = mount(WorkCardItem, { props: { card: card1 } })
    const article = itemWrapper.get('article')
    expect(article.attributes('role')).toBeUndefined()
    const moveBtn = itemWrapper.get('[data-card-move-trigger="c-1"]')
    expect(moveBtn.element.closest('button[data-card-id]')).toBeNull()
    expect(itemWrapper.find('[data-card-move-menu]').exists()).toBe(false)
    itemWrapper.unmount()

    const session = useSession()
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Acme' }
    const list: BoardListResponse = {
      boards: [
        {
          id: 'b-1',
          name: 'Engineering',
          description: '',
          scope: 'org:o1',
          roomId: null,
          columnCounts: { Backlog: 0, Ready: 2, InProgress: 0, InReview: 0, Blocked: 0, Done: 0 },
          totalCards: 2,
          settings: {
            autoDispatch: true,
            reviewerAgentId: null,
            coordinatorAgentId: null,
            workflowRoomId: null,
            maxConcurrentDispatches: 2,
            maxHandoffsPerCard: 6,
            denyAndCarryOn: false,
          },
          createdAt: '2026-12-16T00:00:00Z',
          updatedAt: '2026-12-16T00:00:00Z',
        },
      ],
      assignees: [],
      sharedRooms: [],
    }
    const detail: BoardDetail = {
      id: 'b-1',
      name: 'Engineering',
      description: '',
      scope: 'org:o1',
      roomId: null,
      cards: [card1, card2],
      assignees: [],
      createdAt: '2026-12-16T00:00:00Z',
      updatedAt: '2026-12-16T00:00:00Z',
    }
    stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 200, body: session.me },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/boards': { status: 200, body: list },
      'GET /api/boards/b-1': { status: 200, body: detail },
    })

    const router = createAppRouter(createMemoryHistory())
    await router.push('/boards')
    const wrapper = mount(BoardsPage, {
      global: {
        plugins: [router, queryPlugin(testQueryClient())],
        stubs: { AppSidebar: { template: '<div />' } },
      },
      attachTo: document.body,
    })
    await flush()
    await flush()

    const boardTab = wrapper.get('[role="tablist"] [role="tab"]')
    expect(boardTab.attributes('aria-selected')).toBe('true')
    expect(document.body.querySelectorAll('[data-card-move-menu]')).toHaveLength(0)

    await wrapper.get('[data-card-move-trigger="c-1"]').trigger('click')
    await flush()
    expect(document.body.querySelectorAll('[data-card-move-menu]')).toHaveLength(1)
    expect(document.body.querySelector('[data-card-move-menu]')?.textContent).toContain('Move #1')
    wrapper.unmount()
  })

  it('SetupQuickStart labels empty-models local input, provides model suggestions, and supports arrow keys on provider radiogroup', async () => {
    stubApi({
      'POST /api/admin/providers/discover-local': {
        status: 200,
        body: {
          runtimes: [
            { kind: 'ollama', baseUrl: 'http://127.0.0.1:11434/v1', suggestedSlug: 'ollama', models: [] },
          ],
        },
      },
    })

    const wrapper = mount(SetupQuickStart, { attachTo: document.body })
    await flush()

    const fallbackInput = wrapper.get('[data-quickstart-local-model]')
    expect(fallbackInput.attributes('aria-label')).toBe('Ollama model name')

    const chips = wrapper.findAll('[data-quickstart-model-suggestion]')
    expect(chips.length).toBeGreaterThan(1)
    await chips[1]!.trigger('click')
    expect((wrapper.get('[data-quickstart-model]').element as HTMLInputElement).value).toBe(chips[1]!.text())

    const anthropicRadio = wrapper.get('[data-quickstart-preset="anthropic"]')
    expect(anthropicRadio.attributes('tabindex')).toBe('0')
    await anthropicRadio.trigger('keydown', { key: 'ArrowRight' })
    expect(wrapper.get('[data-quickstart-preset="openai"]').attributes('aria-checked')).toBe('true')
    expect(wrapper.get('[data-quickstart-preset="openai"]').attributes('tabindex')).toBe('0')
    wrapper.unmount()
  })

  it('CreateListDialog uses fieldset/legend instead of a label pointing at a div', async () => {
    const wrapper = mount(CreateListDialog, {
      props: { open: true, rooms: [], busy: false, error: null },
      attachTo: document.body,
    })
    await flushPromises()
    const legend = document.body.querySelector('fieldset legend')
    expect(legend?.textContent?.trim()).toBe('Who can see it')
    wrapper.unmount()
  })

  it('VoiceCallBar, MessageReactionBar, and EmojiPicker expose >=44px pointer-coarse touch targets', () => {
    const call = mount(VoiceCallBar, {
      props: { phase: 'listening', handsFree: false, muted: false, speechDetected: false, manualRecording: false, micLevel: 0.2 },
    })
    for (const btn of call.findAll('button')) {
      expect(btn.classes()).toContain('pointer-coarse:min-h-11')
    }
    call.unmount()

    const reactions = mount(MessageReactionBar, {
      props: { canReact: true, canEdit: true, canDelete: true, canListen: true, canShare: true, copyText: 'hi' },
    })
    for (const btn of reactions.findAll('button')) {
      expect(btn.classes()).toContain('pointer-coarse:min-h-11')
    }
    reactions.unmount()

    const picker = mount(EmojiPicker)
    const swatches = picker.findAll('[role="group"][aria-label="Skin tone selector"] button')
    expect(swatches.length).toBeGreaterThan(0)
    for (const s of swatches) {
      expect(s.classes()).toContain('pointer-coarse:min-h-11')
      expect(s.classes()).toContain('pointer-coarse:min-w-11')
    }
    picker.unmount()
  })
})
