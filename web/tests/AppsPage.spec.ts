import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import AppsPage from '@/features/apps/pages/AppsPage.vue'
import { useSession } from '@/features/auth/store'
import { clearPendingDraft, takePendingDraft } from '@/features/chat/lib/pendingDraft'
import { useChat } from '@/features/chat/store'
import { queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('@/shared/realtime/hub', () => ({
  createHub: vi.fn(() => ({
    start: vi.fn(async () => {}),
    join: vi.fn(async () => {}),
    leave: vi.fn(async () => {}),
    stop: vi.fn(async () => {}),
  })),
}))

const GROUPS = [
  {
    id: 'group-home',
    name: 'Household',
    slug: 'household',
    description: 'Home group',
    members: ['p-alice', 'p-bob'],
    managers: ['p-alice'],
    externalClaim: null,
    createdAt: '2030-01-01T00:00:00Z',
    updatedAt: '2030-01-01T00:00:00Z',
  },
]

const SAMPLE_APPS = [
  {
    id: 'app-garden',
    slug: 'garden-tracker',
    name: 'Garden Tracker',
    description: 'Watering and harvest log.',
    icon: 'sprout',
    scopeKind: 'Personal' as const,
    ownerPersonId: 'p-alice',
    ownerName: 'Alice',
    groupIds: [],
    groupNames: [],
    currentVersion: 2,
    bundleBytes: 4096,
    canManage: true,
    createdAt: '2030-01-01T00:00:00Z',
    updatedAt: '2030-01-02T00:00:00Z',
  },
  {
    id: 'app-budget',
    slug: 'household-budget',
    name: 'Household Budget',
    description: 'Shared monthly expenses.',
    icon: 'wallet',
    scopeKind: 'Group' as const,
    ownerPersonId: 'p-bob',
    ownerName: 'Bob',
    groupIds: ['group-home'],
    groupNames: ['Household'],
    currentVersion: 1,
    bundleBytes: 6144,
    canManage: false,
    createdAt: '2030-01-01T00:00:00Z',
    updatedAt: '2030-01-02T00:00:00Z',
  },
  {
    id: 'app-status',
    slug: 'homelab-status',
    name: 'Homelab Status',
    description: 'Service checklist for everyone.',
    icon: 'gauge',
    scopeKind: 'Org' as const,
    ownerPersonId: 'p-bob',
    ownerName: 'Bob',
    groupIds: [],
    groupNames: [],
    currentVersion: 1,
    bundleBytes: 2048,
    canManage: false,
    createdAt: '2030-01-01T00:00:00Z',
    updatedAt: '2030-01-02T00:00:00Z',
  },
]

const GARDEN_DETAIL = {
  ...SAMPLE_APPS[0]!,
  bundleSha256: 'abc123',
  sourceRoomId: 'room-1',
  sourceAgentId: 'agent-1',
  sourceWorkspacePath: '/workspace/garden',
  versions: [
    {
      version: 2,
      bundleBytes: 4096,
      bundleSha256: 'abc123',
      changeNote: 'Added harvest chart',
      publishedByPersonId: 'p-alice',
      publishedByAgentId: 'agent-1',
      publishedAt: '2030-01-02T00:00:00Z',
    },
    {
      version: 1,
      bundleBytes: 3072,
      bundleSha256: 'def456',
      changeNote: 'Initial version',
      publishedByPersonId: 'p-alice',
      publishedByAgentId: 'agent-1',
      publishedAt: '2030-01-01T00:00:00Z',
    },
  ],
}

describe('AppsPage', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    clearPendingDraft()
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  async function mountApps(initialPath = '/apps') {
    const session = useSession()
    session.me = { personId: 'p-alice', displayName: 'Alice', role: 'Member', orgName: 'Home' }

    const chat = useChat()
    chat.agents = [
      { id: 'agent-1', displayName: 'Sage', runtime: 'Native' },
      { id: 'agent-2', displayName: 'Wren', runtime: 'Native' },
    ]
    vi.spyOn(chat, 'openPrivateRoom').mockResolvedValue('room-private-1')

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/apps', component: AppsPage },
        { path: '/apps/:appId', component: AppsPage },
        { path: '/rooms/:roomId/new', component: { template: '<div />' } },
      ],
    })
    await router.push(initialPath)
    await router.isReady()

    const qc = testQueryClient()
    const wrapper = mount(AppsPage, {
      attachTo: document.body,
      global: {
        plugins: [router, queryPlugin(qc)],
        stubs: {
          AppShell: { template: '<div><slot /></div>' },
          NavButton: { template: '<div />' },
        },
      },
    })
    await flushPromises()
    return { wrapper, router, chat }
  }

  it('shows the featured builder hero when no apps exist and seeds chat with limits + anti-CRM check', async () => {
    stubApi({
      'GET /api/apps': { status: 200, body: [] },
      'GET /api/apps/limits': {
        status: 200,
        body: {
          maxDatabaseBytes: 512 * 1024 * 1024,
          maxFileBytes: 20 * 1024 * 1024,
          maxFilesPerApp: 400,
          maxTotalFileBytesPerApp: 1024 * 1024 * 1024,
        },
      },
      'GET /api/groups': { status: 200, body: GROUPS },
    })

    const { wrapper, router, chat } = await mountApps()

    expect(wrapper.find('[data-app-builder-hero]').exists()).toBe(true)
    const scrollWrap = wrapper.get('[data-apps-scroll-container]')
    expect(scrollWrap.classes()).toContain('overflow-y-auto')
    expect(scrollWrap.classes()).toContain('overscroll-y-contain')
    expect(wrapper.text()).toContain('Build a Meshstead App with an agent')
    expect(wrapper.get('[data-builder-scope-hint]').text()).toContain('SQLite (512 MiB)')
    expect(wrapper.get('[data-builder-scope-hint]').text()).toContain('photos and files (1 GiB)')
    expect(wrapper.get('[data-builder-scope-hint]').text()).toContain('no custom backend server process')
    expect(wrapper.findAll('[data-starter-chip]')).toHaveLength(5)

    await wrapper.get('[data-starter-chip="garden-tracker"]').trigger('click')
    const ideaEl = wrapper.get('[data-builder-idea]').element as HTMLTextAreaElement
    expect(ideaEl.value).toContain('Garden Tracker')

    await wrapper.get('[data-builder-submit]').trigger('click')
    await flushPromises()

    expect(chat.openPrivateRoom).toHaveBeenCalledWith('agent-1')
    expect(router.currentRoute.value.path).toBe('/rooms/room-private-1/new')
    const draft = takePendingDraft('room-private-1')
    expect(draft?.split('\n')).toHaveLength(2)
    expect(draft).toContain('Build a Meshstead App for me (share with: Personal (Just me)):')
    expect(draft).toContain('Garden Tracker')
    expect(draft).toContain('tool_search("app")')
    expect(draft).not.toContain("connect-src 'none'")
    expect(draft).not.toContain('enterprise CRMs or ERPs')

    wrapper.unmount()
  })

  it('filters apps by Mine, Groups, and Everyone and resets from filtered-empty state', async () => {
    stubApi({
      'GET /api/apps': { status: 200, body: [SAMPLE_APPS[0]!, SAMPLE_APPS[1]!] },
      'GET /api/groups': { status: 200, body: GROUPS },
    })

    const { wrapper } = await mountApps()
    expect(wrapper.findAll('[data-app-card]')).toHaveLength(2)

    await wrapper.get('[data-apps-filter="mine"]').trigger('click')
    expect(wrapper.findAll('[data-app-card]')).toHaveLength(1)
    expect(wrapper.text()).toContain('Garden Tracker')

    await wrapper.get('[data-apps-filter="groups"]').trigger('click')
    expect(wrapper.findAll('[data-app-card]')).toHaveLength(1)
    expect(wrapper.text()).toContain('Household Budget')

    await wrapper.get('[data-apps-filter="everyone"]').trigger('click')
    expect(wrapper.find('[data-apps-filtered-empty]').exists()).toBe(true)

    await wrapper.get('[data-clear-apps-filter]').trigger('click')
    expect(wrapper.findAll('[data-app-card]')).toHaveLength(2)

    wrapper.unmount()
  })

  it('runs an app inside a sandboxed srcdoc iframe with char-0 CSP and no allow-same-origin', async () => {
    stubApi({
      'GET /api/apps': { status: 200, body: SAMPLE_APPS },
      'GET /api/groups': { status: 200, body: GROUPS },
      'GET /api/apps/app-garden': { status: 200, body: GARDEN_DETAIL },
      'GET /api/apps/app-garden/bundle': {
        status: 200,
        body: { html: '<!doctype html><html><body><h1>My Garden</h1></body></html>', version: 2, sha256: 'abc123' },
      },
      'GET /api/apps/app-garden/state': { status: 200, body: { entries: { tomatoes: 12 } } },
    })

    const { wrapper } = await mountApps('/apps/app-garden')
    expect(wrapper.find('[data-apps-scroll-container]').exists()).toBe(false)
    const iframe = wrapper.get('[data-app-iframe]')

    expect(iframe.attributes('sandbox')).toBe('allow-scripts')
    expect(iframe.attributes('referrerpolicy')).toBe('no-referrer')
    const srcdoc = iframe.attributes('srcdoc') ?? ''
    expect(srcdoc.startsWith('<!doctype html><meta http-equiv="Content-Security-Policy" content="')).toBe(true)
    expect(srcdoc).toContain("connect-src 'none'")
    expect(srcdoc).toContain('window.meshstead=Object.freeze(')
    expect(srcdoc).toContain('<h1>My Garden</h1>')

    wrapper.unmount()
  })

  it('edits app settings, rolls back a version, and deletes via ConfirmDialog', async () => {
    const { fetchMock } = stubApi({
      'GET /api/apps': { status: 200, body: SAMPLE_APPS },
      'GET /api/groups': { status: 200, body: GROUPS },
      'GET /api/apps/app-garden': { status: 200, body: GARDEN_DETAIL },
      'GET /api/apps/app-garden/bundle': {
        status: 200,
        body: { html: '<h1>Garden</h1>', version: 2, sha256: 'abc123' },
      },
      'GET /api/apps/app-garden/state': { status: 200, body: { entries: {} } },
      'PUT /api/apps/app-garden': {
        status: 200,
        body: { ...GARDEN_DETAIL, name: 'Kitchen Garden', scopeKind: 'Org' },
      },
      'POST /api/apps/app-garden/rollback': {
        status: 200,
        body: { ...GARDEN_DETAIL, currentVersion: 1 },
      },
      'DELETE /api/apps/app-garden': { status: 204 },
    })

    const { wrapper, router } = await mountApps('/apps/app-garden')

    await wrapper.get('[data-app-runner-settings]').trigger('click')
    await vi.waitFor(() => {
      expect(document.body.querySelector('[data-settings-name]')).not.toBeNull()
    })

    const nameInput = document.body.querySelector('[data-settings-name]') as HTMLInputElement
    nameInput.value = 'Kitchen Garden'
    nameInput.dispatchEvent(new Event('input', { bubbles: true }))
    ;(document.body.querySelector('[data-settings-scope="Org"]') as HTMLButtonElement).click()
    await flushPromises()

    ;(document.body.querySelector('[data-settings-save]') as HTMLButtonElement).click()
    await flushPromises()

    expect(fetchMock).toHaveBeenCalledWith(
      '/api/apps/app-garden',
      expect.objectContaining({
        method: 'PUT',
        body: JSON.stringify({
          name: 'Kitchen Garden',
          description: 'Watering and harvest log.',
          icon: 'sprout',
          scopeKind: 'Org',
          groupIds: [],
        }),
      }),
    )

    // Reopen settings to test rollback and delete confirmation.
    await wrapper.get('[data-app-runner-settings]').trigger('click')
    await flushPromises()

    ;(document.body.querySelector('[data-rollback-version="1"]') as HTMLButtonElement).click()
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith(
      '/api/apps/app-garden/rollback',
      expect.objectContaining({ method: 'POST', body: JSON.stringify({ version: 1 }) }),
    )

    ;(document.body.querySelector('[data-settings-delete]') as HTMLButtonElement).click()
    await flushPromises()

    const confirmBtn = document.body.querySelector('[data-testid="confirm-delete-app"]') as HTMLButtonElement
    expect(confirmBtn).not.toBeNull()
    confirmBtn.click()
    await flushPromises()

    expect(fetchMock).toHaveBeenCalledWith('/api/apps/app-garden', expect.objectContaining({ method: 'DELETE' }))
    expect(router.currentRoute.value.path).toBe('/apps')

    wrapper.unmount()
  })

  it('opens AppEditDialog from Edit with agent and seeds a concise human edit draft', async () => {
    stubApi({
      'GET /api/apps': { status: 200, body: SAMPLE_APPS },
      'GET /api/groups': { status: 200, body: GROUPS },
      'GET /api/apps/app-garden': { status: 200, body: GARDEN_DETAIL },
      'GET /api/apps/app-garden/bundle': {
        status: 200,
        body: { html: '<h1>Garden</h1>', version: 2, sha256: 'abc123' },
      },
      'GET /api/apps/app-garden/state': { status: 200, body: { entries: {} } },
    })

    const { wrapper, router, chat } = await mountApps('/apps/app-garden')

    await wrapper.get('[data-app-edit-chat]').trigger('click')
    await vi.waitFor(() => {
      expect(document.body.querySelector('[data-app-edit-dialog]')).not.toBeNull()
    })

    expect(document.body.textContent).toContain('What would you like to change in Garden Tracker?')
    expect(document.body.querySelectorAll('[data-edit-chip]')).toHaveLength(3)

    ;(document.body.querySelector('[data-edit-chip="Move saved data to SQLite"]') as HTMLButtonElement).click()
    await flushPromises()
    ;(document.body.querySelector('[data-edit-submit]') as HTMLButtonElement).click()
    await flushPromises()

    expect(chat.openPrivateRoom).toHaveBeenCalledWith('agent-1')
    expect(router.currentRoute.value.path).toBe('/rooms/room-private-1/new')
    const draft = takePendingDraft('room-private-1')
    expect(draft).toBe(
      'Update my Meshstead App "Garden Tracker" (slug: garden-tracker): Move saved data to SQLite. Use tool_search("app") to inspect and republish it.',
    )

    wrapper.unmount()
  })
})
