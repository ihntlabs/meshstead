import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import QuickJumpDialog from '@/app/QuickJumpDialog.vue'
import { createAppRouter } from '@/app/router'
import SettingsNav from '@/app/SettingsNav.vue'
import { orgLinks, personalLinks } from '@/app/settingsNav'
import { useQuickJump } from '@/app/useQuickJump'
import AdminIntegrationsPage from '@/features/admin/pages/AdminIntegrationsPage.vue'
import AgentsModelsUsagePage from '@/features/admin/pages/AgentsModelsUsagePage.vue'
import InfrastructureSafetyPage from '@/features/admin/pages/InfrastructureSafetyPage.vue'
import OrganizationAccessPage from '@/features/admin/pages/OrganizationAccessPage.vue'
import PeopleRoomsPage from '@/features/admin/pages/PeopleRoomsPage.vue'
import { useSession } from '@/features/auth/store'
import AccountChannelsPage from '@/features/settings/pages/AccountChannelsPage.vue'
import CredentialsPage from '@/features/settings/pages/CredentialsPage.vue'
import IntegrationsCredentialsPage from '@/features/settings/pages/IntegrationsCredentialsPage.vue'
import JobsSafetyPage from '@/features/settings/pages/JobsSafetyPage.vue'
import MemorySkillsPage from '@/features/settings/pages/MemorySkillsPage.vue'
import { flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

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

function signIn(role: 'Member' | 'Admin') {
  const pinia = createPinia()
  setActivePinia(pinia)
  const session = useSession(pinia)
  session.me = { personId: 'p1', displayName: 'Alex', role, orgName: 'Riverside', enabledPlugins: ['mail_calendar'] }
  return pinia
}

async function mountPage(component: unknown, url: string, role: 'Member' | 'Admin', routes: Record<string, Route> = {}) {
  stubApi({
    'GET /api/skills/unread': { status: 200, body: [] },
    'GET /api/jobs/inbox/unread': { status: 200, body: { count: 0 } },
    'GET /api/agents': { status: 200, body: [] },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/me/profile': { status: 200, body: { displayName: 'Alex', email: '', about: '', timezone: 'UTC' } },
    'GET /api/me/usage': {
      status: 200,
      body: {
        days: 30,
        todayUsd: 0,
        monthToDateUsd: 0,
        windowUsd: 0,
        totalCalls: 0,
        inputTokens: 0,
        outputTokens: 0,
        cachedInputTokens: 0,
        personalCap: {
          capUsd: null,
          alertThresholdPercent: 80,
          currentUsd: 0,
          remainingUsd: null,
          percentUsed: null,
          tier: 'none',
          enforced: false,
          resetsAtUtc: '2027-01-01T00:00:00Z',
        },
        orgCapBlocked: false,
        orgCapMessage: null,
        byModel: [],
        byDay: [],
      },
    },
    'GET /api/me/sign-in': { status: 200, body: { passkey: true, password: false, name: 'alex', suggested: 'alex', recentSignIn: true } },
    'GET /api/me/connections': { status: 200, body: [] },
    'GET /api/me/git/connections': { status: 200, body: [] },
    'GET /api/me/secrets': { status: 200, body: { keyConfigured: true, secrets: [] } },
    'GET /api/me/api-keys': { status: 200, body: [] },
    'GET /api/me/memories': { status: 200, body: [] },
    'GET /api/me/learned': { status: 200, body: [] },
    'GET /api/knowledge/collections': { status: 200, body: [] },
    'GET /api/jobs': { status: 200, body: { jobsPaused: false, dailyTokens: 100000, jobs: [] } },
    'GET /api/jobs/inbox': { status: 200, body: [] },
    'GET /api/me/standing-approvals': { status: 200, body: { active: [], takenBack: [] } },
    'GET /api/network-activity': { status: 200, body: { blocks: [], capped: false } },
    'GET /api/admin/org': { status: 200, body: { name: 'Riverside', allowPersonalDevices: true, skillReviewModel: null } },
    'GET /api/admin/plugins': { status: 200, body: [] },
    'GET /api/admin/mcp': { status: 200, body: [] },
    'GET /api/admin/sandbox': { status: 200, body: { configured: true, reachable: true, imagePresent: true, warnings: [], problem: null, network: { on: true, since: null, byName: null } } },
    'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: true, hosts: [] } },
    'GET /api/admin/providers': { status: 200, body: [] },
    'GET /api/admin/provider-settings': { status: 200, body: [] },
    ...routes,
  })
  const pinia = signIn(role)
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
  await router.push(url)
  const wrapper = mount(component as never, {
    global: {
      plugins: [pinia, router, queryPlugin(testQueryClient())],
      stubs: { AppShell: { template: '<div data-app-shell><slot /></div>' } },
    },
  })
  mounted.push(wrapper)
  await vi.dynamicImportSettled()
  await flush()
  await flush()
  return { wrapper, router }
}

function makeAuthedAppRouter(role: 'Member' | 'Admin') {
  const pinia = createPinia()
  setActivePinia(pinia)
  stubApi({
    'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
    'GET /api/me': { status: 200, body: { personId: 'p1', displayName: 'Alex', role, orgName: 'Riverside' } },
  })
  return createAppRouter(createMemoryHistory())
}

describe('wave 3 strict personal vs organization admin settings IA', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('separates_6_personal_and_5_admin_nav_items_and_enforces_4_tab_cap_with_zero_admin_leaks', async () => {
    expect(personalLinks).toHaveLength(6)
    expect(orgLinks).toHaveLength(5)
    expect(personalLinks.every((l) => l.to.startsWith('/settings/'))).toBe(true)
    expect(orgLinks.every((l) => l.to.startsWith('/admin/'))).toBe(true)

    stubApi({
      'GET /api/skills/unread': { status: 200, body: [] },
      'GET /api/jobs/inbox/unread': { status: 200, body: { count: 0 } },
    })
    const memberPinia = signIn('Member')
    const memberRouter = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
    })
    await memberRouter.push('/')
    const memberNav = mount(SettingsNav, {
      global: { plugins: [memberPinia, memberRouter, queryPlugin(testQueryClient())] },
    })
    mounted.push(memberNav)
    await flush()
    const memberHrefs = memberNav.get('nav[aria-label="Settings"]').findAll('a').map((a) => a.attributes('href'))
    expect(memberHrefs).toHaveLength(6)
    expect(memberHrefs.some((h) => h?.startsWith('/admin/'))).toBe(false)

    const personalPages = [
      { component: AccountChannelsPage, path: '/settings/account', expectedTabs: ['Profile', 'Sign-in', 'Notifications', 'Usage'] },
      { component: IntegrationsCredentialsPage, path: '/settings/integrations', expectedTabs: ['Connections', 'Channels', 'Mail & Calendar'] },
      { component: CredentialsPage, path: '/settings/credentials', expectedTabs: ['Secrets', 'API keys', 'Browser profiles'] },
      { component: MemorySkillsPage, path: '/settings/memory', expectedTabs: ['Knowledge', 'Memory', 'Skills'] },
      { component: JobsSafetyPage, path: '/settings/jobs', expectedTabs: ['Jobs', 'Approvals', 'Network activity'] },
    ]

    const forbiddenAdminCopy = [
      'Organization bots',
      'Plugins & MCP',
      'Hosts & bridges',
      'OAuth apps',
      'Webhooks',
      'External memory',
      'Sandbox',
      'Network rules',
      'Organization approvals',
    ]

    for (const page of personalPages) {
      for (const role of ['Member', 'Admin'] as const) {
        const { wrapper } = await mountPage(page.component, page.path, role)
        const tabLabels = wrapper.findAll('[role="tab"]').map((t) => t.text().trim())
        expect(tabLabels).toEqual(page.expectedTabs)
        expect(tabLabels.length).toBeLessThanOrEqual(4)
        const headerAndTabsText = `${wrapper.get('header').text()} ${wrapper.get('[role="tablist"]').text()}`
        for (const forbidden of forbiddenAdminCopy) {
          expect(headerAndTabsText).not.toContain(forbidden)
        }
      }
    }

    const adminPages = [
      { component: OrganizationAccessPage, path: '/admin/org', expectedTabs: ['General', 'Single sign-on', 'System email', 'Audit log'] },
      { component: PeopleRoomsPage, path: '/admin/people', expectedTabs: ['Members', 'Groups', 'Rooms'] },
      { component: AgentsModelsUsagePage, path: '/admin/agents', expectedTabs: ['Agents', 'Providers', 'Capabilities', 'Usage'] },
      { component: AdminIntegrationsPage, path: '/admin/integrations', expectedTabs: ['Plugins & MCP', 'Messaging bots', 'OAuth apps', 'Webhooks'] },
      { component: InfrastructureSafetyPage, path: '/admin/infrastructure', expectedTabs: ['Sandbox', 'Hosts & bridges', 'Network rules', 'Approvals'] },
    ]

    for (const page of adminPages) {
      const { wrapper } = await mountPage(page.component, page.path, 'Admin')
      const tabLabels = wrapper.findAll('[role="tab"]').map((t) => t.text().trim())
      expect(tabLabels).toEqual(page.expectedTabs)
      expect(tabLabels.length).toBeLessThanOrEqual(4)
    }
  })

  it('renders_live_per_tab_unread_badges_on_memory_skills_and_jobs_safety', async () => {
    const withSkills = await mountPage(MemorySkillsPage, '/settings/memory?tab=knowledge', 'Member', {
      'GET /api/skills/unread': {
        status: 200,
        body: [
          { agent: 'a1', agentName: 'Researcher', count: 2 },
          { agent: 'a2', agentName: 'Coder', count: 3 },
        ],
      },
    })
    expect(withSkills.wrapper.get('[data-tab="skills"] [data-tab-badge]').text()).toBe('5')

    const noSkills = await mountPage(MemorySkillsPage, '/settings/memory?tab=knowledge', 'Member', {
      'GET /api/skills/unread': { status: 200, body: [] },
    })
    expect(noSkills.wrapper.find('[data-tab="skills"] [data-tab-badge]').exists()).toBe(false)

    const withJobs = await mountPage(JobsSafetyPage, '/settings/jobs?tab=approvals', 'Member', {
      'GET /api/jobs/inbox/unread': { status: 200, body: { count: 7 } },
    })
    expect(withJobs.wrapper.get('[data-tab="jobs"] [data-tab-badge]').text()).toBe('7')

    const noJobs = await mountPage(JobsSafetyPage, '/settings/jobs?tab=approvals', 'Member', {
      'GET /api/jobs/inbox/unread': { status: 200, body: { count: 0 } },
    })
    expect(noJobs.wrapper.find('[data-tab="jobs"] [data-tab-badge]').exists()).toBe(false)
  })

  it('remaps_all_legacy_routes_and_tabs_while_preserving_oauth_callback_query_params', async () => {
    const router = makeAuthedAppRouter('Admin')

    // Direct OAuth callback routes stay untouched with query params preserved.
    await router.push('/settings/integrations?tab=connections&oauth_connected=github&status=ok')
    expect(router.currentRoute.value.path).toBe('/settings/integrations')
    expect(router.currentRoute.value.query).toEqual({
      tab: 'connections',
      oauth_connected: 'github',
      status: 'ok',
    })

    await router.push('/settings/integrations?tab=mail-cal&connected=google&error=access_denied')
    expect(router.currentRoute.value.path).toBe('/settings/integrations')
    expect(router.currentRoute.value.query).toEqual({
      tab: 'mail-cal',
      connected: 'google',
      error: 'access_denied',
    })

    const cases: { from: string; expectedPath: string; expectedQuery: Record<string, string> }[] = [
      // Moved tabs from /settings/account
      { from: '/settings/account?tab=channels&status=ok', expectedPath: '/settings/integrations', expectedQuery: { tab: 'channels', status: 'ok' } },
      { from: '/settings/account?tab=api-keys&connected=1', expectedPath: '/settings/credentials', expectedQuery: { tab: 'api-keys', connected: '1' } },
      { from: '/settings/account?tab=org-channels&status=ok', expectedPath: '/admin/integrations', expectedQuery: { tab: 'bots', status: 'ok' } },
      // Moved tabs from /settings/integrations
      { from: '/settings/integrations?tab=secrets&from=job', expectedPath: '/settings/credentials', expectedQuery: { tab: 'secrets', from: 'job' } },
      { from: '/settings/integrations?tab=plugins&status=saved', expectedPath: '/admin/integrations', expectedQuery: { tab: 'plugins', status: 'saved' } },
      { from: '/settings/integrations?tab=oauth&connected=google', expectedPath: '/admin/integrations', expectedQuery: { tab: 'oauth', connected: 'google' } },
      { from: '/settings/integrations?tab=webhooks&status=ok', expectedPath: '/admin/integrations', expectedQuery: { tab: 'webhooks', status: 'ok' } },
      { from: '/settings/integrations?tab=lan-bridges&status=ok', expectedPath: '/admin/infrastructure', expectedQuery: { tab: 'hosts', status: 'ok' } },
      // Moved tab from /settings/memory
      { from: '/settings/memory?tab=external-memory&error=timeout', expectedPath: '/admin/agents', expectedQuery: { tab: 'capabilities', error: 'timeout' } },
      // Superseded /settings/workspace and /settings/safety
      { from: '/settings/workspace?tab=sandbox&status=ok', expectedPath: '/admin/infrastructure', expectedQuery: { tab: 'sandbox', status: 'ok' } },
      { from: '/settings/workspace?tab=network&status=ok', expectedPath: '/admin/infrastructure', expectedQuery: { tab: 'network', status: 'ok' } },
      { from: '/settings/workspace?from=log', expectedPath: '/settings/jobs', expectedQuery: { tab: 'activity', from: 'log' } },
      { from: '/settings/safety?tab=everyone&from=nav', expectedPath: '/admin/infrastructure', expectedQuery: { tab: 'approvals', from: 'nav' } },
      { from: '/settings/safety?from=nav', expectedPath: '/settings/jobs', expectedQuery: { tab: 'approvals', from: 'nav' } },
      // Moved tabs from /admin/people
      { from: '/admin/people?tab=sso&error=bad_state', expectedPath: '/admin/org', expectedQuery: { tab: 'sso', error: 'bad_state' } },
      { from: '/admin/people?tab=org&saved=1', expectedPath: '/admin/org', expectedQuery: { tab: 'general', saved: '1' } },
      { from: '/admin/people?tab=system-email&status=sent', expectedPath: '/admin/org', expectedQuery: { tab: 'system-email', status: 'sent' } },
      { from: '/admin/people?tab=audit&category=auth', expectedPath: '/admin/org', expectedQuery: { tab: 'audit', category: 'auth' } },
      // Flat legacy redirects preserving extra params
      { from: '/settings/connections?connected=github&status=ok', expectedPath: '/settings/integrations', expectedQuery: { tab: 'connections', connected: 'github', status: 'ok' } },
      { from: '/settings/channels?status=linked', expectedPath: '/settings/integrations', expectedQuery: { tab: 'channels', status: 'linked' } },
      { from: '/settings/secrets?from=job', expectedPath: '/settings/credentials', expectedQuery: { tab: 'secrets', from: 'job' } },
      { from: '/settings/approvals?from=card', expectedPath: '/settings/jobs', expectedQuery: { tab: 'approvals', from: 'card' } },
      { from: '/settings/network?from=card', expectedPath: '/settings/jobs', expectedQuery: { tab: 'activity', from: 'card' } },
      { from: '/settings/usage?days=90', expectedPath: '/settings/account', expectedQuery: { tab: 'usage', days: '90' } },
      { from: '/admin/channels?status=ok', expectedPath: '/admin/integrations', expectedQuery: { tab: 'bots', status: 'ok' } },
      { from: '/admin/audit?from=alert', expectedPath: '/admin/org', expectedQuery: { tab: 'audit', from: 'alert' } },
    ]

    for (const c of cases) {
      await router.push(c.from)
      expect(router.currentRoute.value.path, c.from).toBe(c.expectedPath)
      expect(router.currentRoute.value.query, c.from).toEqual(c.expectedQuery)
    }

    // Same-route query transition on /settings/account still remaps cleanly!
    await router.push('/settings/account?tab=profile')
    expect(router.currentRoute.value.path).toBe('/settings/account')
    await router.push('/settings/account?tab=api-keys&source=banner')
    expect(router.currentRoute.value.path).toBe('/settings/credentials')
    expect(router.currentRoute.value.query).toEqual({ tab: 'api-keys', source: 'banner' })

    // Redirected /settings/usage?days=90 initializes the 90-day usage window on AccountChannelsPage.
    const { wrapper: usageWrapper } = await mountPage(AccountChannelsPage, '/settings/account?tab=usage&days=90', 'Member')
    expect(usageWrapper.get('[data-usage-days="90"]').attributes('aria-pressed')).toBe('true')
  })

  it('blocks_non_admins_when_legacy_settings_tabs_redirect_to_admin_routes', async () => {
    const router = makeAuthedAppRouter('Member')

    const adminTargets = [
      '/settings/account?tab=org-channels',
      '/settings/integrations?tab=plugins',
      '/settings/integrations?tab=oauth',
      '/settings/integrations?tab=webhooks',
      '/settings/integrations?tab=lan-bridges',
      '/settings/memory?tab=external-memory',
      '/settings/workspace?tab=sandbox',
      '/settings/workspace?tab=network',
      '/settings/safety?tab=everyone',
      '/admin/org',
      '/admin/integrations',
      '/admin/infrastructure',
    ]

    for (const path of adminTargets) {
      await router.push(path)
      expect(router.currentRoute.value.path, path).toBe('/')
    }
  })

  it('quick_jump_routes_external_memory_to_admin_agents_capabilities', async () => {
    stubApi({
      'GET /api/boards': { status: 200, body: { boards: [], assignees: [], sharedRooms: [] } },
      'GET /api/lists': { status: 200, body: [] },
    })
    const pinia = signIn('Admin')
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
    })
    await router.push('/')
    const wrapper = mount(QuickJumpDialog, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    try {
      useQuickJump().openQuickJump()
      await flush()
      const input = document.body.querySelector('input[aria-label="Quick jump search"]') as HTMLInputElement
      input.value = 'External memory'
      input.dispatchEvent(new Event('input', { bubbles: true }))
      await flush()
      input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))
      await flush()
      expect(router.currentRoute.value.fullPath).toBe('/admin/agents?tab=capabilities')
    } finally {
      wrapper.unmount()
    }
  })
})
