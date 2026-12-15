import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h } from 'vue'
import { createMemoryHistory, createRouter } from 'vue-router'
import QuickJumpDialog from '@/app/QuickJumpDialog.vue'
import { createAppRouter } from '@/app/router'
import { useQuickJump } from '@/app/useQuickJump'
import { useSession } from '@/features/auth/store'
import { useChat } from '@/features/chat/store'
import GitConnectionsSection from '@/features/settings/components/GitConnectionsSection.vue'
import MailCalAccountForm from '@/features/settings/components/MailCalAccountForm.vue'
import McpConnectionsSection from '@/features/settings/components/McpConnectionsSection.vue'
import MemoryImportDialog from '@/features/settings/components/MemoryImportDialog.vue'
import ServiceConnectionsSection from '@/features/settings/components/ServiceConnectionsSection.vue'
import SkillDetailDialog from '@/features/settings/components/SkillDetailDialog.vue'
import ApiKeysPage from '@/features/settings/pages/ApiKeysPage.vue'
import ChannelsPage from '@/features/settings/pages/ChannelsPage.vue'
import DevicesPage from '@/features/settings/pages/DevicesPage.vue'
import NotificationsPage from '@/features/settings/pages/NotificationsPage.vue'
import SettingsIndexPage from '@/features/settings/pages/SettingsIndexPage.vue'
import { flush, queryPlugin, stubApi, stubApiDeferred, testQueryClient, type Route } from './helpers'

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

const mounted: VueWrapper[] = []

function makePinia(role: 'Member' | 'Admin' = 'Member') {
  const pinia = createPinia()
  setActivePinia(pinia)
  const session = useSession(pinia)
  session.me = { personId: 'p1', displayName: 'Alex', role, orgName: 'Riverside' }
  return pinia
}

function makeSimpleRouter(path = '/') {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
  return { router, ready: router.push(path) }
}

function mockMatchMedia(matches: boolean) {
  Object.defineProperty(window, 'matchMedia', {
    configurable: true,
    value: vi.fn((query: string) => ({
      matches,
      media: query,
      onchange: null,
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      addListener: vi.fn(),
      removeListener: vi.fn(),
      dispatchEvent: vi.fn(),
    })),
  })
}

describe('Wave 1 Settings & App UX fixes', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
    vi.useRealTimers()
  })

  it('DevicesPage ConfirmDialog closes on Cancel and Escape without revoking', async () => {
    const { calls } = stubApi({
      'GET /api/skills/unread': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/me/devices': {
        status: 200,
        body: {
          allowPersonalDevices: true,
          devices: [
            {
              id: 'd1',
              name: 'Work Laptop',
              slug: 'work-laptop',
              tokenPrefix: 'msn_12345678',
              os: 'Linux',
              arch: 'X64',
              clientVersion: '0.4.0',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: '2026-12-12T12:00:00Z',
              online: true,
              inGraceWindow: false,
              filesPosture: 'Ask',
              shellPosture: 'Off',
              allowedRootCount: 0,
              connectedAt: '2026-12-12T12:00:00Z',
            },
          ],
        },
      },
      'DELETE /api/me/devices/d1': { status: 204 },
    })

    const pinia = makePinia('Member')
    const { router, ready } = makeSimpleRouter('/settings/devices')
    await ready

    const wrapper = mount(DevicesPage, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: { AppShell: { template: '<div><slot /></div>' } },
      },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    await flush()
    await flush()

    // Open confirm dialog -> click Cancel -> closes cleanly without DELETE
    await wrapper.get('[data-revoke-device]').trigger('click')
    await flush()
    const cancelBtn = document.body.querySelector('[data-confirm-cancel]') as HTMLButtonElement
    expect(cancelBtn).not.toBeNull()
    cancelBtn.click()
    await flush()
    expect(document.body.querySelector('[data-confirm-cancel]')).toBeNull()
    expect(calls).not.toContain('DELETE /api/me/devices/d1')

    // Reopen -> press Escape -> closes cleanly without DELETE
    await wrapper.get('[data-revoke-device]').trigger('click')
    await flush()
    expect(document.body.querySelector('[data-confirm-cancel]')).not.toBeNull()
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flush()
    expect(document.body.querySelector('[data-confirm-cancel]')).toBeNull()
    expect(calls).not.toContain('DELETE /api/me/devices/d1')
  })

  it('redirects /settings/profile to /settings/account?tab=profile and NotificationsPage links & confirms device removal', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 200, body: { personId: 'p1', displayName: 'Alex', role: 'Member', orgName: 'Riverside' } },
    })
    const appRouter = createAppRouter(createMemoryHistory())
    await appRouter.push('/settings/profile')
    expect(appRouter.currentRoute.value.fullPath).toBe('/settings/account?tab=profile')

    // NotificationsPage link + ConfirmDialog gating
    const { calls } = stubApi({
      'GET /api/me/push': {
        status: 200,
        body: {
          vapidPublicKey: 'pk',
          devices: [
            { id: 'd1', label: 'Firefox on Linux', addedAt: '2026-12-12T10:00:00Z', lastSeenAt: '2026-12-12T12:00:00Z', lastPushedAt: null },
          ],
        },
      },
      'GET /api/me/email-digest': {
        status: 200,
        body: { enabled: false, emailSet: false, systemEmailConfigured: true },
      },
      'DELETE /api/me/push/devices/d1': { status: 204 },
    })
    const { router, ready } = makeSimpleRouter('/settings/account?tab=notifications')
    await ready
    const wrapper = mount(NotificationsPage, {
      global: {
        plugins: [makePinia('Member'), router, queryPlugin(testQueryClient())],
        stubs: { AdminPage: { template: '<div><slot /></div>' } },
      },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    await flush()
    await flush()

    expect(wrapper.get('[data-digest-email-hint] a').attributes('href')).toBe('/settings/account?tab=profile')

    // Click Remove -> Cancel does not DELETE
    await wrapper.get('[data-device="d1"] button').trigger('click')
    await flush()
    expect(calls).not.toContain('DELETE /api/me/push/devices/d1')
    ;(document.body.querySelector('[data-confirm-cancel]') as HTMLButtonElement).click()
    await flush()
    expect(calls).not.toContain('DELETE /api/me/push/devices/d1')

    // Click Remove -> Confirm executes DELETE
    await wrapper.get('[data-device="d1"] button').trigger('click')
    await flush()
    ;(document.body.querySelector('[data-testid="confirm-remove-push-device"]') as HTMLButtonElement).click()
    await flush()
    expect(calls).toContain('DELETE /api/me/push/devices/d1')
  })

  it('SettingsIndexPage redirects to /settings/account on desktop and renders nav on mobile', async () => {
    stubApi({
      'GET /api/skills/unread': { status: 200, body: [] },
      'GET /api/jobs/inbox/unread': { status: 200, body: { count: 0 } },
    })

    // Desktop (>= 1024px) redirects immediately
    mockMatchMedia(true)
    const desktopNav = makeSimpleRouter('/settings')
    await desktopNav.ready
    const desktopWrapper = mount(SettingsIndexPage, {
      global: {
        plugins: [makePinia('Member'), desktopNav.router, queryPlugin(testQueryClient())],
        stubs: { AdminPage: { template: '<div data-admin-page><slot /></div>' } },
      },
    })
    mounted.push(desktopWrapper)
    await flush()
    expect(desktopNav.router.currentRoute.value.fullPath).toBe('/settings/account')
    expect(desktopWrapper.find('nav[aria-label="Settings"]').exists()).toBe(false)

    // Mobile (< 1024px) stays on /settings and renders SettingsNav
    mockMatchMedia(false)
    const mobileNav = makeSimpleRouter('/settings')
    await mobileNav.ready
    const mobileWrapper = mount(SettingsIndexPage, {
      global: {
        plugins: [makePinia('Member'), mobileNav.router, queryPlugin(testQueryClient())],
        stubs: { AdminPage: { template: '<div data-admin-page><slot /></div>' } },
      },
    })
    mounted.push(mobileWrapper)
    await flush()
    expect(mobileNav.router.currentRoute.value.fullPath).toBe('/settings')
    expect(mobileWrapper.find('nav[aria-label="Settings"]').exists()).toBe(true)
  })

  it('QuickJumpDialog keyboard arrow order matches visual DOM order and includes Devices, Webhooks, OAuth apps, and Audit log', async () => {
    vi.useFakeTimers()
    stubApi({
      'GET /api/boards': { status: 200, body: { boards: [], assignees: [], sharedRooms: [] } },
      'GET /api/lists': { status: 200, body: [] },
      'GET /api/chat/search': {
        status: 200,
        body: {
          threads: [
            {
              threadId: 't-audit',
              roomId: 'r1',
              roomName: 'General',
              roomKind: 'Shared',
              title: 'Audit checklist',
              lastActivityAt: '2026-12-01T00:00:00Z',
            },
          ],
          messages: [
            {
              messageId: 'm-audit',
              threadId: 't-audit',
              roomId: 'r1',
              roomName: 'General',
              roomKind: 'Shared',
              threadTitle: 'Audit checklist',
              authorKind: 'Person',
              authorId: 'p1',
              authorName: 'Alex',
              snippet: 'Audit report ready',
              at: '2026-12-01T00:00:00Z',
            },
          ],
        },
      },
    })

    const scrollIntoViewMock = vi.fn()
    Element.prototype.scrollIntoView = scrollIntoViewMock

    const pinia = makePinia('Admin')
    const chat = useChat(pinia)
    chat.rooms = []
    chat.agents = []
    chat.people = []

    const { router, ready } = makeSimpleRouter('/')
    await ready

    const wrapper = mount(QuickJumpDialog, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    await flush()

    useQuickJump().openQuickJump()
    await flush()

    // Verify all 4 new destinations exist for Admin
    const allText = document.body.textContent ?? ''
    expect(allText).toContain('Devices')
    expect(allText).toContain('Webhooks')
    expect(allText).toContain('OAuth apps')
    expect(allText).toContain('Audit log')

    // Search "audit": matches Thread ("Audit checklist"), Message ("Audit report ready"), and Settings ("Audit log")
    // Visual order is Threads -> Messages -> Settings. ArrowDown must step through them in exact visual order!
    const input = document.body.querySelector('input[aria-label="Quick jump search"]') as HTMLInputElement
    input.value = 'audit'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    await vi.advanceTimersByTimeAsync(250)
    await flush()

    const options = [...document.body.querySelectorAll<HTMLElement>('[role="option"]')]
    expect(options.map((el) => el.textContent)).toEqual([
      expect.stringContaining('Audit checklist'),
      expect.stringContaining('Audit report ready'),
      expect.stringContaining('Audit log'),
    ])
    expect(options[0]!.getAttribute('data-active')).toBe('true')

    // First ArrowDown highlights Message (index 1) and scrolls it into view
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true }))
    await flush()
    expect(options[1]!.getAttribute('data-active')).toBe('true')
    expect(scrollIntoViewMock).toHaveBeenCalledWith({ block: 'nearest' })

    // Second ArrowDown highlights Settings -> Audit log (index 2), Enter navigates to /admin/people?tab=audit
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true }))
    await flush()
    expect(options[2]!.getAttribute('data-active')).toBe('true')

    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))
    await flush()
    expect(router.currentRoute.value.fullPath).toBe('/admin/people?tab=audit')
  })

  it('MailCalAccountForm generates unique DOM IDs across two simultaneous instances', () => {
    const DualForms = defineComponent({
      render() {
        return h('div', [
          h(MailCalAccountForm, { mode: 'personal', editing: null, busy: false, error: null, resetSeq: 0 }),
          h(MailCalAccountForm, {
            mode: 'admin',
            agents: [{ id: 'a1', displayName: 'Bill' }],
            editing: null,
            busy: false,
            error: null,
            resetSeq: 0,
          }),
        ])
      },
    })

    const wrapper = mount(DualForms, {
      global: { stubs: { RouterLink: { props: ['to'], template: '<a :href="to"><slot /></a>' } } },
    })
    mounted.push(wrapper)

    const ids = wrapper.findAll('[id]').map((el) => el.attributes('id')!)
    expect(ids.length).toBeGreaterThan(6)
    expect(new Set(ids).size).toBe(ids.length)

    // Every label[for] points to a matching input/select ID inside the same form
    for (const card of wrapper.findAll('[data-mail-cal-form-card]')) {
      for (const label of card.findAll('label[for]')) {
        const targetId = label.attributes('for')!
        expect(card.find(`[id="${targetId}"]`).exists()).toBe(true)
      }
    }
  })

  it('ApiKeysPage renders destructive Alert on error and resolves defaultAgentId to displayName', async () => {
    // Error branch must not masquerade as "No API keys yet"
    stubApi({
      'GET /api/me/api-keys': { status: 500, body: { title: 'Database offline' } },
      'GET /api/agents': { status: 200, body: [] },
    })
    const errWrapper = mount(ApiKeysPage, {
      global: { plugins: [makePinia('Member'), queryPlugin(testQueryClient())] },
    })
    mounted.push(errWrapper)
    await flush()
    await flush()
    expect(errWrapper.get('[data-api-keys-error]').text()).toContain('Database offline')
    expect(errWrapper.text()).not.toContain('No API keys yet')

    // Resolved agent displayName + fallback for unknown agent ID
    stubApi({
      'GET /api/me/api-keys': {
        status: 200,
        body: [
          {
            id: 'k1',
            name: 'CLI Key',
            keyPrefix: 'msk_1234',
            defaultAgentId: 'bill-id',
            scopes: ['chat'],
            createdAt: '2026-01-01T00:00:00Z',
            lastUsedAt: null,
          },
          {
            id: 'k2',
            name: 'Legacy Key',
            keyPrefix: 'msk_5678',
            defaultAgentId: 'removed-agent',
            scopes: ['chat'],
            createdAt: '2026-01-01T00:00:00Z',
            lastUsedAt: null,
          },
        ],
      },
      'GET /api/agents': {
        status: 200,
        body: [{ id: 'bill-id', displayName: 'Bill Assistant' }],
      },
    })
    const okWrapper = mount(ApiKeysPage, {
      global: { plugins: [makePinia('Member'), queryPlugin(testQueryClient())] },
    })
    mounted.push(okWrapper)
    await flush()
    await flush()

    const badges = okWrapper.findAll('[data-api-key-agent]').map((b) => b.text())
    expect(badges).toEqual(['Agent: Bill Assistant', 'Agent: removed-agent'])
  })

  it('ServiceConnectionsSection, GitConnectionsSection, and McpConnectionsSection gate removal behind ConfirmDialog', async () => {
    // 1. ServiceConnectionsSection
    const svc = stubApi({
      'GET /api/me/connections': {
        status: 200,
        body: [
          {
            id: 'ha-1',
            kind: 'home_assistant',
            displayName: 'Home Assistant',
            secretLabel: 'Token',
            secretHelp: 'Help',
            helpUrl: null,
            addressLabel: 'Address',
            addressHelp: null,
            address: 'http://10.0.0.20:8123',
            account: 'Homelab',
            connectedAt: '2026-12-01T00:00:00Z',
          },
        ],
      },
      'DELETE /api/me/connections/ha-1': { status: 204 },
    })
    const svcWrapper = mount(ServiceConnectionsSection, {
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(svcWrapper)
    await flush()
    await svcWrapper.get('[data-remove]').trigger('click')
    await flush()
    expect(svc.calls).not.toContain('DELETE /api/me/connections/ha-1')
    ;(document.body.querySelector('[data-confirm-cancel]') as HTMLButtonElement).click()
    await flush()
    expect(svc.calls).not.toContain('DELETE /api/me/connections/ha-1')

    await svcWrapper.get('[data-remove]').trigger('click')
    await flush()
    ;(document.body.querySelector('[data-testid="confirm-remove-service-connection"]') as HTMLButtonElement).click()
    await flush()
    expect(svc.calls).toContain('DELETE /api/me/connections/ha-1')
    svcWrapper.unmount()
    document.body.innerHTML = ''

    // 2. GitConnectionsSection
    const git = stubApi({
      'GET /api/me/git/connections': {
        status: 200,
        body: [
          {
            id: 'g1',
            kind: 'github',
            displayName: 'GitHub',
            secretLabel: 'Token',
            secretHelp: 'Help',
            helpUrl: null,
            account: 'alice',
            connectedAt: '2026-12-01T00:00:00Z',
          },
        ],
      },
      'DELETE /api/me/git/connections/g1': { status: 204 },
    })
    const gitWrapper = mount(GitConnectionsSection, {
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(gitWrapper)
    await flush()
    await gitWrapper.get('[data-remove]').trigger('click')
    await flush()
    expect(git.calls).not.toContain('DELETE /api/me/git/connections/g1')
    ;(document.body.querySelector('[data-confirm-cancel]') as HTMLButtonElement).click()
    await flush()
    expect(git.calls).not.toContain('DELETE /api/me/git/connections/g1')

    await gitWrapper.get('[data-remove]').trigger('click')
    await flush()
    ;(document.body.querySelector('[data-testid="confirm-remove-git-connection"]') as HTMLButtonElement).click()
    await flush()
    expect(git.calls).toContain('DELETE /api/me/git/connections/g1')
    gitWrapper.unmount()
    document.body.innerHTML = ''

    // 3. McpConnectionsSection
    const mcp = stubApi({
      'GET /api/me/mcp/oauth': {
        status: 200,
        body: [
          {
            slug: 'linear',
            name: 'Linear',
            url: 'https://mcp.linear.app/mcp',
            ready: true,
            connected: true,
            connectedAt: '2026-12-10T10:00:00Z',
            accessTokenExpiresAt: null,
            hasRefreshToken: true,
            grantedScopes: 'read',
            needsReconnect: false,
          },
        ],
      },
      'DELETE /api/me/mcp/oauth/linear': { status: 204 },
    })
    const mcpWrapper = mount(McpConnectionsSection, {
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(mcpWrapper)
    await flush()
    await mcpWrapper.get('[data-mcp-oauth-disconnect="linear"]').trigger('click')
    await flush()
    expect(mcp.calls).not.toContain('DELETE /api/me/mcp/oauth/linear')
    ;(document.body.querySelector('[data-confirm-cancel]') as HTMLButtonElement).click()
    await flush()
    expect(mcp.calls).not.toContain('DELETE /api/me/mcp/oauth/linear')

    await mcpWrapper.get('[data-mcp-oauth-disconnect="linear"]').trigger('click')
    await flush()
    ;(document.body.querySelector('[data-testid="confirm-disconnect-mcp-oauth"]') as HTMLButtonElement).click()
    await flush()
    expect(mcp.calls).toContain('DELETE /api/me/mcp/oauth/linear')
  })

  it('ChannelsPage renders actionable linking flow for non-Telegram/Discord/Slack channels', async () => {
    const { calls } = stubApi({
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/me/channels': {
        status: 200,
        body: [
          {
            channelId: 'matrix',
            displayName: 'Matrix',
            configured: true,
            botHandle: 'meshstead:matrix.org',
            threadedMode: false,
            linked: false,
            deliveryEnabled: false,
            externalDisplay: null,
            linkedAt: null,
            lastDeliveredAt: null,
            activeAgentId: null,
            activeRoomName: null,
            activeThreadTitle: null,
            agentBots: [],
          },
        ],
      },
      'POST /api/me/channels/matrix/link-code': {
        status: 200,
        body: { code: 'MATX-1234', deepLinkUrl: '', expiresAt: '2030-11-27T12:10:00Z' },
      },
    })

    const { router, ready } = makeSimpleRouter('/settings/channels')
    await ready
    const wrapper = mount(ChannelsPage, {
      global: {
        plugins: [makePinia('Member'), router, queryPlugin(testQueryClient())],
        stubs: { AdminPage: { template: '<div><slot /></div>' } },
      },
    })
    mounted.push(wrapper)
    await flush()
    await flush()

    await wrapper.get('[data-generic-channel-link-button]').trigger('click')
    await flush()
    expect(calls).toContain('POST /api/me/channels/matrix/link-code')
    expect(wrapper.get('[data-generic-channel-link-code]').text()).toContain('MATX-1234')
  })

  it('MemoryImportDialog keeps DialogContent viewport-clamped and scrollable', async () => {
    const wrapper = mount(MemoryImportDialog, {
      props: { open: true, agents: [] },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    await flush()

    const dialog = document.body.querySelector('[role="dialog"]') as HTMLElement
    expect(dialog).not.toBeNull()
    expect(dialog.className).toContain('max-h-[90dvh]')
    expect(dialog.className).toContain('overflow-y-auto')
  })

  it('SkillDetailDialog shows loading Skeleton while pending and destructive Alert on non-403/404 API errors', async () => {
    const deferred = stubApiDeferred({} as Record<string, Route>, 'GET /api/skills/s1')
    const wrapper = mount(SkillDetailDialog, {
      props: {
        openId: 's1',
        groupRows: [],
        agentName: 'Bill',
        agents: [],
      },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    await flush()

    // While pending: skeleton is visible
    expect(document.body.querySelector('[data-skill-loading]')).not.toBeNull()
    expect(document.body.querySelector('[data-skill-load-error]')).toBeNull()

    // On 500 error: generic destructive Alert appears instead of a blank modal
    deferred.release({ status: 500, body: { title: 'Skill store unavailable' } })
    await flush()
    await flush()
    expect(document.body.querySelector('[data-skill-loading]')).toBeNull()
    const alert = document.body.querySelector('[data-skill-load-error]')
    expect(alert).not.toBeNull()
    expect(alert!.textContent).toContain('Skill store unavailable')
    expect(wrapper.emitted('close')).toBeUndefined()
  })
})
