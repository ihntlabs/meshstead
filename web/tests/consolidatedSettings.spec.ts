import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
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

function signIn(role: 'Member' | 'Admin', enabledPlugins: string[] = ['mail_calendar']) {
  const pinia = createPinia()
  setActivePinia(pinia)
  const session = useSession(pinia)
  session.me = { personId: 'p1', displayName: 'Alex', role, orgName: 'Riverside', enabledPlugins }
  return pinia
}

async function mountScreen(
  component: unknown,
  url: string,
  role: 'Member' | 'Admin',
  routes: Record<string, Route>,
  enabledPlugins: string[] = ['mail_calendar'],
) {
  stubApi({
    'GET /api/skills/unread': { status: 200, body: [] },
    'GET /api/jobs/inbox/unread': { status: 200, body: { count: 0 } },
    'GET /api/agents': { status: 200, body: [] },
    'GET /api/rooms': { status: 200, body: [] },
    ...routes,
  })
  const pinia = signIn(role, enabledPlugins)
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
  await vi.dynamicImportSettled()
  await flush()
  await flush()
  expect(wrapper.findAll('[data-app-shell]')).toHaveLength(1)
  expect(wrapper.findAll('h1')).toHaveLength(1)
  return { wrapper, router }
}

describe('consolidated settings and admin screens', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('personal_screens_expose_only_personal_tabs_with_zero_admin_tabs', async () => {
    const acct = await mountScreen(AccountChannelsPage, '/settings/account?tab=notifications', 'Admin', {
      'GET /api/me/sign-in': { status: 200, body: { passkey: true, password: false, name: 'alex', suggested: 'alex', recentSignIn: true } },
      'GET /api/me/push': { status: 200, body: { vapidPublicKey: 'k', devices: [] } },
      'GET /api/me/email-digest': { status: 200, body: { enabled: false, emailSet: false, systemEmailConfigured: false } },
    })
    expect(acct.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Profile', 'Sign-in', 'Notifications', 'Usage'])
    expect(acct.wrapper.text()).toContain('Devices receiving notifications')

    const connected = await mountScreen(IntegrationsCredentialsPage, '/settings/integrations?tab=mail-cal', 'Admin', {
      'GET /api/me/connections': { status: 200, body: [] },
      'GET /api/me/git/connections': { status: 200, body: [] },
      'GET /api/me/channels': { status: 200, body: [] },
      'GET /api/me/mail-calendar': { status: 200, body: [] },
      'GET /api/me/mail-calendar/shared': { status: 200, body: [] },
      'GET /api/oauth-clients/available': { status: 200, body: [] },
    })
    expect(connected.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Connections', 'Channels', 'Mail & Calendar'])
    expect(connected.wrapper.text()).toContain('No mail or calendar accounts connected')

    const creds = await mountScreen(CredentialsPage, '/settings/credentials?tab=secrets', 'Admin', {
      'GET /api/me/secrets': { status: 200, body: { keyConfigured: true, secrets: [] } },
      'GET /api/me/api-keys': { status: 200, body: [] },
    })
    expect(creds.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Secrets', 'API keys', 'Browser profiles'])
    expect(creds.wrapper.text()).toContain('No saved secrets yet')

    await creds.wrapper.get('[data-tab="api-keys"]').trigger('click')
    await vi.dynamicImportSettled()
    await flush()
    expect(creds.router.currentRoute.value.query.tab).toBe('api-keys')
    expect(creds.wrapper.text()).toContain('Personal API keys')

    const mem = await mountScreen(MemorySkillsPage, '/settings/memory?tab=skills', 'Admin', {
      'GET /api/me/memories': { status: 200, body: [] },
      'GET /api/me/learned': { status: 200, body: [] },
    })
    expect(mem.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Knowledge', 'Memory', 'Skills'])

    const jobs = await mountScreen(JobsSafetyPage, '/settings/jobs?tab=activity', 'Admin', {
      'GET /api/jobs': { status: 200, body: { jobsPaused: false, dailyTokens: 100000, jobs: [] } },
      'GET /api/jobs/inbox': { status: 200, body: [] },
      'GET /api/me/standing-approvals': { status: 200, body: { active: [], takenBack: [] } },
      'GET /api/network-activity': { status: 200, body: { blocks: [], capped: false } },
    })
    expect(jobs.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Jobs', 'Approvals', 'Network activity'])
    expect(jobs.wrapper.text()).toContain('No network activity in the last 30 days')

    await jobs.wrapper.get('[data-tab="approvals"]').trigger('click')
    await vi.dynamicImportSettled()
    await flush()
    expect(jobs.router.currentRoute.value.query.tab).toBe('approvals')
    expect(jobs.wrapper.text()).toContain('No standing approvals.')
  })

  it('admin_screens_stay_at_most_4_tabs_and_switch_cleanly', async () => {
    const org = await mountScreen(OrganizationAccessPage, '/admin/org?tab=audit', 'Admin', {
      'GET /api/admin/org': { status: 200, body: { name: 'Riverside', allowPersonalDevices: true, skillReviewModel: null } },
      'GET /api/admin/audit-log': { status: 200, body: [] },
    })
    expect(org.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['General', 'Single sign-on', 'System email', 'Audit log'])

    const people = await mountScreen(PeopleRoomsPage, '/admin/people?tab=rooms', 'Admin', {
      'GET /api/people': { status: 200, body: [] },
      'GET /api/admin/rooms': { status: 200, body: [] },
    })
    expect(people.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Members', 'Groups', 'Rooms'])
    expect(people.wrapper.text()).toContain('New room')

    const integrations = await mountScreen(AdminIntegrationsPage, '/admin/integrations?tab=plugins', 'Admin', {
      'GET /api/admin/plugins': { status: 200, body: [] },
      'GET /api/admin/mcp': { status: 200, body: [] },
    })
    expect(integrations.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Plugins & MCP', 'Messaging bots', 'OAuth apps', 'Webhooks'])
    expect(integrations.wrapper.text()).toContain('Built-in modules')

    const infra = await mountScreen(InfrastructureSafetyPage, '/admin/infrastructure?tab=sandbox', 'Admin', {
      'GET /api/admin/sandbox': {
        status: 200,
        body: { configured: true, reachable: true, imagePresent: true, warnings: [], problem: null, network: { on: true, since: null, byName: null } },
      },
      'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: true, hosts: [] } },
      'GET /api/admin/network': { status: 200, body: [] },
      'GET /api/admin/standing-approvals': { status: 200, body: [] },
    })
    expect(infra.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Sandbox', 'Hosts & bridges', 'Network rules', 'Approvals'])
    expect(infra.wrapper.text()).toContain('Connected.')

    await infra.wrapper.get('[data-tab="network"]').trigger('click')
    await vi.dynamicImportSettled()
    await flush()
    expect(infra.router.currentRoute.value.query.tab).toBe('network')
    expect(infra.wrapper.text()).toContain('Allow addresses')

    await infra.wrapper.get('[data-tab="approvals"]').trigger('click')
    await vi.dynamicImportSettled()
    await flush()
    expect(infra.router.currentRoute.value.query.tab).toBe('approvals')
    expect(infra.wrapper.text()).toContain('No standing approvals')

    const agents = await mountScreen(AgentsModelsUsagePage, '/admin/agents?tab=usage', 'Admin', {
      'GET /api/admin/providers': { status: 200, body: [] },
      'GET /api/admin/provider-settings': { status: 200, body: [] },
      'GET /api/admin/usage': { status: 200, body: [] },
      'GET /api/admin/cost-summary': { status: 200, body: { days: 30, todayUsd: 0, monthToDateUsd: 0, windowUsd: 0, byModel: [], byPerson: [], byDay: [], activeAlerts: [] } },
      'GET /api/admin/cost-governance': { status: 200, body: { dailyOrgCapUsd: null, monthlyOrgCapUsd: null, monthlyPerPersonCapUsd: null, alertThresholdPercent: 80, overrides: [], updatedAt: null, updatedBy: null, enforceHardCaps: false } },
      'GET /api/jobs': { status: 200, body: { jobsPaused: false, dailyTokens: 100000, jobs: [] } },
      'GET /api/admin/jobs': { status: 200, body: [] },
    })
    expect(agents.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Agents', 'Providers', 'Capabilities', 'Usage'])

    const capabilities = await mountScreen(AgentsModelsUsagePage, '/admin/agents?tab=capabilities', 'Admin', {
      'GET /api/admin/providers': { status: 200, body: [] },
      'GET /api/admin/provider-settings': { status: 200, body: [] },
      'GET /api/admin/search': { status: 200, body: { kind: 'off', url: null, keySet: false, keyLast4: null } },
      'GET /api/admin/gif': { status: 200, body: { kind: 'off', keySet: false, keyLast4: null } },
      'GET /api/admin/voice': { status: 200, body: {} },
      'GET /api/admin/image-gen': { status: 200, body: { kind: 'off', provider: null, url: null, model: null, defaultSize: '1024x1024', defaultQuality: 'auto', keySet: false, keyLast4: null, updatedAt: null } },
      'GET /api/admin/decision-classifier': { status: 200, body: { kind: 'off', provider: null, url: null, model: null, timeoutMs: 1500, confidenceThreshold: 0.75, triageOptionalTurns: true, routeModelComplexity: true, gateBackgroundLearners: true, keySet: false, keyLast4: null, updatedAt: null } },
      'GET /api/admin/embeddings': { status: 200, body: { enabled: false, provider: null, model: null, source: 'off', updatedAt: null } },
      'GET /api/admin/external-memory': { status: 200, body: { orgId: 'o1', providerKind: 'None', baseUrl: '', bankPrefix: '', apiKeySet: false, mode: 'Augment', timeoutSeconds: 3, isolatePrivateByAgent: false, bankMappings: [] } },
      'GET /api/admin/memory/reconciliation': { status: 200, body: { cron: '15 3 * * *', lastRun: null } },
    })
    expect(capabilities.wrapper.text()).toContain('Web search')
    expect(capabilities.wrapper.text()).toContain('Memory & external providers')
    expect(capabilities.wrapper.text()).toContain('External memory provider')
    expect(capabilities.wrapper.text()).toContain('Memory maintenance')
    expect(capabilities.wrapper.find('#embeddings').exists()).toBe(true)
  })

  it('hides_mail_calendar_tab_and_shows_oauth_empty_state_when_opt_in_modules_are_disabled', async () => {
    const connected = await mountScreen(
      IntegrationsCredentialsPage,
      '/settings/integrations?tab=mail-cal',
      'Member',
      {
        'GET /api/me/connections': { status: 200, body: [] },
        'GET /api/me/git/connections': { status: 200, body: [] },
        'GET /api/me/mcp/oauth': { status: 200, body: [] },
      },
      [],
    )
    expect(connected.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Connections', 'Channels'])
    expect(connected.wrapper.text()).toContain('No personal connections are enabled yet')

    const oauth = await mountScreen(
      AdminIntegrationsPage,
      '/admin/integrations?tab=oauth',
      'Admin',
      {
        'GET /api/admin/oauth-clients': { status: 200, body: [] },
      },
      [],
    )
    expect(oauth.wrapper.find('[data-oauth-empty]').exists()).toBe(true)
    expect(oauth.wrapper.text()).toContain('No OAuth apps available')
  })
})
