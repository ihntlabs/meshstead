import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { createAppRouter } from '@/app/router'
import SignInChooser from '@/features/auth/components/SignInChooser.vue'
import SignInPage from '@/features/auth/pages/SignInPage.vue'
import { useSession } from '@/features/auth/store'
import BoardSettingsDialog from '@/features/boards/components/BoardSettingsDialog.vue'
import CardDetailDialog from '@/features/boards/components/CardDetailDialog.vue'
import type { BoardSummary, WorkCard } from '@/features/boards/types'
import AdminConfigRequestCard from '@/features/chat/components/AdminConfigRequestCard.vue'
import MailCalConfigRequestCard from '@/features/chat/components/MailCalConfigRequestCard.vue'
import NewRoomDialog from '@/features/chat/components/NewRoomDialog.vue'
import ChatPage from '@/features/chat/pages/ChatPage.vue'
import { useChat } from '@/features/chat/store'
import type { AdminConfigRequest, MailCalConfigRequest, Room, Thread } from '@/features/chat/types'
import CollectionEditorModal from '@/features/knowledge/components/CollectionEditorModal.vue'
import DocumentViewerModal from '@/features/knowledge/components/DocumentViewerModal.vue'
import KnowledgePage from '@/features/knowledge/pages/KnowledgePage.vue'
import ListsPage from '@/features/lists/pages/ListsPage.vue'
import SetupPage from '@/features/setup/pages/SetupPage.vue'
import AuthLayout from '@/shared/ui/AuthLayout.vue'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('@simplewebauthn/browser', () => ({
  startRegistration: vi.fn(async () => ({ id: 'cred' })),
  startAuthentication: vi.fn(async () => ({ id: 'cred' })),
  browserSupportsWebAuthn: () => true,
}))

vi.mock('@/shared/realtime/hub', () => ({
  createHub: vi.fn(() => ({
    start: vi.fn(async () => {}),
    join: vi.fn(async () => {}),
    leave: vi.fn(async () => {}),
    stop: vi.fn(async () => {}),
    connected: { value: false },
  })),
}))

Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

function makeCard(overrides: Partial<WorkCard> = {}): WorkCard {
  return {
    id: 'card-1',
    boardId: 'board-1',
    number: 7,
    title: 'Fix priority autosave',
    description: 'Details',
    column: 'InProgress',
    position: 0,
    priority: 'Medium',
    labels: ['ux'],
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
    createdAt: '2026-12-01T00:00:00Z',
    updatedAt: '2026-12-01T00:00:00Z',
    comments: [],
    auditTrail: [],
    ...overrides,
  }
}

function makeAdminConfigRequest(overrides: Partial<AdminConfigRequest> = {}): AdminConfigRequest {
  return {
    id: 'cfg-1',
    threadId: 't1',
    turnId: 'u1',
    agent: 'jules',
    targetPersonId: 'p1',
    target: 'provider',
    title: 'Connect Anthropic',
    description: 'Configure your Anthropic API key securely.',
    presetId: 'anthropic',
    providerName: 'anthropic',
    providerKind: 'anthropic',
    endpointUrl: 'https://api.anthropic.com',
    endpointHost: 'api.anthropic.com',
    isPinnedPreset: true,
    allowKeyless: false,
    suggestedModel: 'claude-sonnet-4-6',
    switchAgentId: 'jules',
    voiceCapability: null,
    voiceId: null,
    channelId: null,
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
    canSubmit: false,
    canCancel: false,
    createdAt: '2026-12-12T01:00:00Z',
    submittedAt: null,
    cancelledAt: null,
    ...overrides,
  }
}

function makeMailCalRequest(overrides: Partial<MailCalConfigRequest> = {}): MailCalConfigRequest {
  return {
    id: 'mc-1',
    threadId: 't1',
    turnId: 'u1',
    agent: 'jules',
    targetPersonId: 'p2',
    target: 'fastmail',
    title: 'Connect Fastmail',
    description: 'Connect your personal Fastmail account securely.',
    presetId: 'fastmail',
    isPinnedPreset: true,
    defaultLabel: 'fastmail',
    suggestedAddress: 'alice@fastmail.com',
    imapEndpoint: 'imap.fastmail.com:993',
    imapUseTls: true,
    smtpEndpoint: 'smtp.fastmail.com:465',
    smtpUseTls: true,
    calDavUrl: 'https://caldav.fastmail.com/',
    endpointHost: 'imap.fastmail.com:993',
    offerCalDav: true,
    defaultAccessMode: 'full',
    status: 'pending',
    outcomeSummary: null,
    canSubmit: false,
    canCancel: false,
    createdAt: '2026-12-13T01:00:00Z',
    submittedAt: null,
    cancelledAt: null,
    ...overrides,
  }
}

describe('Wave 1 Chat / Boards / Knowledge / Lists / Setup / Auth UX fixes', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    window.location.hash = ''
    window.sessionStorage.clear()
  })

  afterEach(() => {
    window.location.hash = ''
    window.sessionStorage.clear()
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('CardDetailDialog emits immediate update when Priority changes', async () => {
    const wrapper = mount(CardDetailDialog, {
      props: { card: makeCard({ priority: 'Medium' }), assignees: [], busy: false },
      attachTo: document.body,
    })
    await flushPromises()

    const select = document.body.querySelector<HTMLSelectElement>('#detail-priority')!
    expect(select).not.toBeNull()
    select.value = 'Urgent'
    select.dispatchEvent(new Event('change'))
    await flushPromises()

    expect(wrapper.emitted('update')).toEqual([['card-1', { priority: 'Urgent' }]])
  })

  it('BoardSettingsDialog, NewRoomDialog, and CollectionEditorModal constrain dialog height for scrolling', async () => {
    stubApi({ 'GET /api/groups': { status: 200, body: [] } })
    const board: BoardSummary = {
      id: 'b1',
      name: 'Product',
      description: '',
      scope: 'Org',
      roomId: null,
      columnCounts: { Backlog: 0, Ready: 0, InProgress: 0, InReview: 0, Blocked: 0, Done: 0 },
      totalCards: 0,
      settings: {
        autoDispatch: true,
        reviewerAgentId: null,
        coordinatorAgentId: null,
        workflowRoomId: null,
        maxConcurrentDispatches: 2,
        maxHandoffsPerCard: 6,
        denyAndCarryOn: false,
      },
      createdAt: '2026-12-01T00:00:00Z',
      updatedAt: '2026-12-01T00:00:00Z',
    }

    const w1 = mount(BoardSettingsDialog, {
      props: { open: true, board, assignees: [], busy: false },
      attachTo: document.body,
    })
    await flushPromises()
    const c1 = document.body.querySelector('[data-slot="dialog-content"]')
    expect(c1?.className).toContain('max-h-[90dvh]')
    expect(c1?.className).toContain('overflow-y-auto')
    w1.unmount()

    const w2 = mount(NewRoomDialog, {
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    await flushPromises()
    const c2 = document.body.querySelector('[data-slot="dialog-content"]')
    expect(c2?.className).toContain('max-h-[90dvh]')
    expect(c2?.className).toContain('overflow-y-auto')
    w2.unmount()

    const w3 = mount(CollectionEditorModal, {
      props: { open: true, collection: null },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    await flushPromises()
    const c3 = document.body.querySelector('[data-slot="dialog-content"]')
    expect(c3?.className).toContain('max-h-[90dvh]')
    expect(c3?.className).toContain('overflow-y-auto')
    w3.unmount()
  })

  it('AdminConfigRequestCard and MailCalConfigRequestCard show waiting copy and conditional cancel for non-submitters', async () => {
    const adminCard = mount(AdminConfigRequestCard, {
      props: { configRequest: makeAdminConfigRequest({ canSubmit: false, canCancel: false }), agentName: 'Jules' },
    })
    expect(adminCard.find('[data-admin-config-form]').exists()).toBe(false)
    expect(adminCard.get('[data-admin-config-waiting]').text()).toContain('organization administrator')
    expect(adminCard.find('[data-admin-config-cancel]').exists()).toBe(false)

    await adminCard.setProps({ configRequest: makeAdminConfigRequest({ canSubmit: false, canCancel: true }) })
    await adminCard.get('[data-admin-config-cancel]').trigger('click')
    expect(adminCard.emitted('cancel')).toHaveLength(1)

    const mailCard = mount(MailCalConfigRequestCard, {
      props: {
        configRequest: makeMailCalRequest({ canSubmit: false, canCancel: false }),
        agentName: 'Jules',
        targetName: 'Alice',
      },
    })
    expect(mailCard.find('[data-mailcal-config-form]').exists()).toBe(false)
    expect(mailCard.get('[data-mailcal-config-waiting]').text()).toBe('Waiting for Alice to connect their account.')
    expect(mailCard.find('[data-mailcal-config-cancel]').exists()).toBe(false)

    await mailCard.setProps({ configRequest: makeMailCalRequest({ canSubmit: false, canCancel: true }) })
    await mailCard.get('[data-mailcal-config-cancel]').trigger('click')
    expect(mailCard.emitted('cancel')).toHaveLength(1)
  })

  it('ChatPage mobile shared-room side-thread never renders duplicate RoomMenu + ChatMenu ellipsis triggers', async () => {
    vi.stubGlobal('matchMedia', vi.fn(() => ({
      matches: false,
      media: '',
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
    })))

    const sharedRoom: Room = {
      id: 'r1',
      kind: 'Shared',
      name: 'Engineering',
      agents: ['jules'],
      people: ['p1', 'p2'],
      owner: 'p1',
      canManage: true,
      archivedAt: null,
      archivedBy: null,
      mainThreadId: 't-main',
    }
    const sideThread: Thread = {
      id: 't-side',
      title: 'Deploy checklist',
      startedAt: '2026-12-01T00:00:00Z',
      listening: [],
      canDelete: true,
      isMain: false,
    }

    stubApi({
      'GET /api/rooms': { status: 200, body: [sharedRoom] },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }] },
      'GET /api/agents': { status: 200, body: [{ id: 'jules', displayName: 'Jules' }] },
      'GET /api/rooms/r1/threads': { status: 200, body: [sideThread] },
      'GET /api/rooms/r1/notices': { status: 200, body: [] },
      'GET /api/threads/t-side/messages': { status: 200, body: [] },
      'GET /api/threads/t-side/approvals': { status: 200, body: [] },
      'GET /api/threads/t-side/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t-side/turns/running': { status: 200, body: [] },
      'GET /api/threads/t-side/files': { status: 200, body: [] },
      'GET /api/threads/t-side/previews': { status: 200, body: [] },
      'GET /api/threads/t-side/citations': { status: 200, body: [] },
      'GET /api/threads/t-side/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t-side/activity': { status: 200, body: { threadId: 't-side', subagentRuns: [], processes: [] } },
      'GET /api/threads/t-side/remembered': { status: 200, body: [] },
      'PUT /api/threads/t-side/read': { status: 204 },
    })

    const session = useSession()
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Acme' }
    const chat = useChat()
    chat.rooms = [sharedRoom]
    chat.threads = [sideThread]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't-side'

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/', name: 'home', component: { render: () => null } },
        { path: '/rooms/:roomId', name: 'room', component: { render: () => null } },
        { path: '/rooms/:roomId/new', name: 'new-thread', component: { render: () => null } },
        { path: '/rooms/:roomId/threads/:threadId', name: 'thread', component: { render: () => null } },
      ],
    })
    await router.push('/rooms/r1/threads/t-side')

    const wrapper = mount(ChatPage, {
      global: {
        plugins: [router, queryPlugin(testQueryClient())],
        stubs: {
          AppShell: { template: '<div><slot /></div>' },
          Conversation: { template: '<div />' },
          NavButton: { template: '<div />' },
          SpeakerAvatar: { template: '<div />' },
          RoomNotices: { template: '<div />' },
        },
      },
      attachTo: document.body,
    })
    await flushPromises()

    const header = wrapper.get('section[aria-label="Conversation"] header')
    const actionMenuButtons = header.findAll('button[aria-label^="Actions for "]')
    expect(actionMenuButtons).toHaveLength(1)
    expect(actionMenuButtons[0]!.attributes('aria-label')).toBe('Actions for Deploy checklist')
    expect(header.find('[data-mobile-room-tools]').exists()).toBe(true)
  })

  it('DocumentViewerModal forwards embeddingsEnabled, disables Re-embed when disabled, and always renders Close for viewers', async () => {
    stubApi({
      'GET /api/knowledge/collections/col-1/documents/chunks': {
        status: 200,
        body: {
          documentId: 'doc-1',
          path: 'notes/guide.md',
          title: 'Guide',
          embeddingsConfigured: false,
          activeEmbeddingKey: null,
          totalChunks: 1,
          embeddedChunks: 0,
          staleChunks: 0,
          chunks: [
            {
              id: 'c1',
              chunkIndex: 0,
              headingPath: 'Intro',
              text: 'Hello world',
              charCount: 11,
              status: 'missing',
              embeddingKey: null,
              dimensions: 0,
            },
          ],
        },
      },
    })

    const doc = {
      id: 'doc-1',
      collectionId: 'col-1',
      path: 'notes/guide.md',
      title: 'Guide',
      sourceUrl: null,
      contentType: 'text/markdown',
      content: 'Hello world',
      contentHash: 'abc123',
      tags: [],
      aliases: [],
      links: [],
      byteCount: 11,
      chunkCount: 1,
      updatedAt: '2026-12-01T00:00:00Z',
    }

    // Read-only viewer still gets a Close button and max-h-[90dvh]
    const viewerWrapper = mount(DocumentViewerModal, {
      props: { open: true, collectionId: 'col-1', document: doc, canManage: false, embeddingsEnabled: false },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    await flushPromises()

    const contentEl = document.body.querySelector('[data-slot="dialog-content"]')
    expect(contentEl?.className).toContain('max-h-[90dvh]')
    const closeBtn = document.body.querySelector<HTMLButtonElement>('[data-close-document]')
    expect(closeBtn).not.toBeNull()
    expect(document.body.querySelector('[data-delete-document]')).toBeNull()
    closeBtn!.click()
    await flushPromises()
    expect(viewerWrapper.emitted('update:open')).toEqual([[false]])
    viewerWrapper.unmount()

    // Manager with embeddingsEnabled=false sees disabled Re-embed button with explanatory title
    const managerWrapper = mount(DocumentViewerModal, {
      props: { open: true, collectionId: 'col-1', document: doc, canManage: true, embeddingsEnabled: false },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    await flushPromises()

    document.body.querySelector<HTMLButtonElement>('[data-doc-chunks-tab]')!.click()
    await vi.waitFor(() => {
      const reembedBtn = document.body.querySelector<HTMLButtonElement>('[data-reembed-document]')
      expect(reembedBtn).not.toBeNull()
      expect(reembedBtn!.disabled).toBe(true)
      expect(reembedBtn!.title).toContain('embedding')
    })
    managerWrapper.unmount()
  })

  it('KnowledgePage exposes aria-label on the icon-only delete collection button', async () => {
    stubApi({
      'GET /api/knowledge/capabilities': {
        status: 200,
        body: { directorySyncEnabled: false, embeddingsEnabled: false, embeddingsProvider: null, embeddingsModel: null },
      },
      'GET /api/knowledge/collections': {
        status: 200,
        body: [
          {
            id: 'col-1',
            slug: 'notes',
            name: 'Notes',
            description: '',
            scopeKind: 'Personal',
            ownerPersonId: 'p1',
            groupIds: [],
            canManage: true,
            documentCount: 0,
            chunkCount: 0,
            totalBytes: 0,
            source: {
              kind: 'manual',
              directoryPath: null,
              gitRepoUrl: null,
              gitBranch: null,
              pathPrefix: null,
              hasAuthToken: false,
              authTokenLast4: null,
              hasWebhookSecret: false,
              ignoreGlobs: [],
              syncIntervalMinutes: 15,
              writebackSubfolder: null,
              lastSyncedAt: null,
              lastSyncError: null,
              lastSyncSummary: null,
            },
            createdAt: '2026-12-01T00:00:00Z',
            updatedAt: '2026-12-01T00:00:00Z',
          },
        ],
      },
      'GET /api/knowledge/collections/col-1/documents': { status: 200, body: [] },
    })

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = mount(KnowledgePage, {
      global: {
        plugins: [[VueQueryPlugin, { queryClient: qc }]],
        stubs: { RouterLink: { template: '<a><slot /></a>' } },
      },
    })
    await flushPromises()

    const deleteBtn = wrapper.get('[data-delete-collection]')
    expect(deleteBtn.attributes('aria-label')).toBe('Delete collection')
    expect(deleteBtn.attributes('title')).toBe('Delete collection')
  })

  it('ListsPage surfaces active filter chip with Show all lists reset and shows destructive alert on API error', async () => {
    const chat = useChat()
    chat.rooms = [
      { id: 'r1', kind: 'Shared', name: 'Kitchen', agents: [], people: ['p1'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null },
    ]

    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
        if (url.pathname === '/api/lists') {
          const body = url.searchParams.get('roomId') === 'r1'
            ? []
            : [
                {
                  id: 'l1',
                  name: 'Groceries',
                  scopeKind: 'person',
                  roomId: null,
                  roomName: null,
                  roomArchived: false,
                  totalCount: 1,
                  doneCount: 0,
                  updatedAt: '2026-12-01T00:00:00Z',
                },
              ]
          return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
        }
        if (url.pathname === '/api/lists/l1') {
          return new Response(
            JSON.stringify({
              id: 'l1',
              name: 'Groceries',
              scopeKind: 'person',
              roomId: null,
              roomName: null,
              roomArchived: false,
              updatedAt: '2026-12-01T00:00:00Z',
              items: [],
            }),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          )
        }
        throw new Error(`unexpected fetch: ${url.pathname}${url.search}`)
      }),
    )

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/lists', component: ListsPage },
        { path: '/lists/:listId', component: ListsPage },
      ],
    })
    await router.push('/lists?roomId=r1')
    await router.isReady()

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = mount(ListsPage, {
      global: {
        plugins: [router, [VueQueryPlugin, { queryClient: qc }]],
        stubs: { AppShell: { template: '<div><slot /></div>' }, NavButton: { template: '<div />' } },
      },
    })
    await flushPromises()

    expect(wrapper.get('[data-lists-filter-chip]').text()).toContain('Kitchen')
    expect(wrapper.text()).toContain('No lists in this view')
    expect(wrapper.text()).not.toContain('No lists yet')
    await wrapper.get('[data-clear-lists-filter]').trigger('click')
    await flushPromises()

    expect(router.currentRoute.value.query).toEqual({})
    expect(wrapper.text()).toContain('Groceries')
    wrapper.unmount()

    // Error state renders destructive alert instead of "No lists yet"
    stubApi({
      'GET /api/lists': { status: 500, body: { title: 'Database offline' } },
    })
    const errRouter = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/lists', component: ListsPage }],
    })
    await errRouter.push('/lists')
    await errRouter.isReady()

    const errQc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const errWrapper = mount(ListsPage, {
      global: {
        plugins: [errRouter, [VueQueryPlugin, { queryClient: errQc }]],
        stubs: { AppShell: { template: '<div><slot /></div>' }, NavButton: { template: '<div />' } },
      },
    })
    await flushPromises()

    expect(errWrapper.find('[data-lists-error]').exists()).toBe(true)
    expect(errWrapper.get('[data-lists-error]').text()).toContain('Database offline')
    expect(errWrapper.text()).not.toContain('No lists yet')
  })

  it('SetupPage persists setup token and Quick Start state across reload via sessionStorage and widens AuthLayout', async () => {
    stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: true } },
      'POST /api/setup': { status: 200, body: { personId: 'p1', inviteCode: 'inv-1' } },
      'POST /api/auth/invite': { status: 200, body: { displayName: 'Jeff', hasName: false, suggested: 'jeff' } },
      'POST /api/auth/password/register': { status: 204 },
      'GET /api/me': { status: 200, body: { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Acme' } },
      'POST /api/admin/providers/discover-local': { status: 200, body: { runtimes: [] } },
    })

    window.location.hash = '#token=survives-reload'
    const router = createAppRouter(createMemoryHistory())
    await router.push('/setup')
    const firstMount = mount(SetupPage, { global: { plugins: [router] } })
    await flush()

    expect(window.location.hash).toBe('')
    expect(window.sessionStorage.getItem('meshstead.setup.token')).toBe('survives-reload')
    firstMount.unmount()

    // Reload with empty hash: setup form still renders using stashed sessionStorage token
    const reloadedMount = mount(SetupPage, { global: { plugins: [router] } })
    await flush()
    expect(reloadedMount.find('#org').exists()).toBe(true)

    await reloadedMount.get('#org').setValue('Acme')
    await reloadedMount.get('#name').setValue('Jeff')
    await reloadedMount.get('form').trigger('submit')
    for (let i = 0; i < 3; i++) await flush()

    // Token cleared once account creation succeeds
    expect(window.sessionStorage.getItem('meshstead.setup.token')).toBeNull()

    await reloadedMount.get('#invite-password').setValue('a long new password')
    await reloadedMount.get('form[data-way="password"]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(window.sessionStorage.getItem('meshstead.setup.quickstart')).toBe('1')
    expect(reloadedMount.find('[data-setup-quickstart]').exists()).toBe(true)
    expect(reloadedMount.get('.auth-stack').classes()).toContain('max-w-2xl')
    reloadedMount.unmount()

    // Reload during Quick Start preserves Quick Start step
    const quickStartReload = mount(SetupPage, { global: { plugins: [router] } })
    await flush()
    expect(quickStartReload.find('[data-setup-quickstart]').exists()).toBe(true)
    await quickStartReload.get('[data-quickstart-skip]').trigger('click')
    expect(window.sessionStorage.getItem('meshstead.setup.quickstart')).toBeNull()
  })

  it('AuthLayout defaults to max-w-[26rem] and expands to max-w-2xl when wide is true', () => {
    const narrow = mount(AuthLayout, { slots: { default: '<p>Login</p>' } })
    expect(narrow.get('.auth-stack').classes()).toContain('max-w-[26rem]')
    expect(narrow.get('.auth-stack').classes()).not.toContain('max-w-2xl')

    const wide = mount(AuthLayout, { props: { wide: true }, slots: { default: '<p>Quickstart</p>' } })
    expect(wide.get('.auth-stack').classes()).toContain('max-w-2xl')
    expect(wide.get('.auth-stack').classes()).not.toContain('max-w-[26rem]')
  })

  it('SignInChooser places #invite-email inside form[data-way="password"]', async () => {
    stubApi({
      'POST /api/auth/invite': { status: 200, body: { displayName: 'Alice', hasName: false, suggested: 'alice', hasEmail: false } },
    })

    const wrapper = mount(SignInChooser, {
      props: { inviteCode: 'abc' },
      global: { stubs: { RouterLink: { template: '<a><slot /></a>' } } },
    })
    for (let i = 0; i < 3; i++) await flush()

    const form = wrapper.get('form[data-way="password"]')
    const emailInput = form.find('#invite-email')
    expect(emailInput.exists()).toBe(true)
    expect((emailInput.element as HTMLInputElement).form).toBe(form.element)
  })

  it('SignInPage preserves password on 500 error and clears password on 401 error', async () => {
    const { table } = (() => {
      const t = {
        'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
        'GET /api/me': { status: 401 },
        'GET /api/auth/oidc/status': { status: 200, body: { enabled: false, ssoOnly: false, displayName: null } },
        'POST /api/auth/password/signin': { status: 500, body: { title: 'Temporary outage' } },
      }
      stubApi(t)
      return { table: t }
    })()

    const router = createAppRouter(createMemoryHistory())
    await router.push('/signin')
    const wrapper = mount(SignInPage, { global: { plugins: [router] } })

    await wrapper.get('#signin-name').setValue('jeff')
    await wrapper.get('#signin-password').setValue('my-secret-password')
    await wrapper.get('form[data-way="password"]').trigger('submit')
    for (let i = 0; i < 3; i++) await flush()

    expect(wrapper.get('[data-signin-error]').text()).toContain('Temporary outage')
    expect((wrapper.get('#signin-password').element as HTMLInputElement).value).toBe('my-secret-password')

    table['POST /api/auth/password/signin'] = { status: 401, body: { title: "That name and password don't match." } }
    await wrapper.get('form[data-way="password"]').trigger('submit')
    for (let i = 0; i < 3; i++) await flush()

    expect(wrapper.get('[data-signin-error]').text()).toContain("That name and password don't match.")
    expect((wrapper.get('#signin-password').element as HTMLInputElement).value).toBe('')
  })
})
