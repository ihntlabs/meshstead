import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { useSession } from '@/features/auth/store'
import AgentsModelsUsagePage from '@/features/admin/pages/AgentsModelsUsagePage.vue'
import PeopleRoomsPage from '@/features/admin/pages/PeopleRoomsPage.vue'
import AccountChannelsPage from '@/features/settings/pages/AccountChannelsPage.vue'
import IntegrationsCredentialsPage from '@/features/settings/pages/IntegrationsCredentialsPage.vue'
import MemorySkillsPage from '@/features/settings/pages/MemorySkillsPage.vue'
import SafetyApprovalsPage from '@/features/settings/pages/SafetyApprovalsPage.vue'
import WorkspaceNetworkPage from '@/features/settings/pages/WorkspaceNetworkPage.vue'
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

function signIn(role: 'Member' | 'Admin') {
  const pinia = createPinia()
  setActivePinia(pinia)
  const session = useSession(pinia)
  session.me = { personId: 'p1', displayName: 'Alex', role, orgName: 'Riverside' }
  return pinia
}

async function mountScreen(component: unknown, url: string, role: 'Member' | 'Admin', routes: Record<string, Route>) {
  stubApi({
    'GET /api/skills/unread': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    'GET /api/rooms': { status: 200, body: [] },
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
  await vi.dynamicImportSettled()
  await flush()
  await flush()
  expect(wrapper.findAll('[data-app-shell]')).toHaveLength(1)
  expect(wrapper.findAll('h1')).toHaveLength(1)
  return { wrapper, router }
}

describe('consolidated settings and admin screens', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('workspace_and_network_merges_activity_sandbox_and_network_for_admins_only', async () => {
    const member = await mountScreen(WorkspaceNetworkPage, '/settings/workspace?tab=sandbox', 'Member', {
      'GET /api/network-activity': { status: 200, body: { blocks: [], capped: false } },
    })
    expect(member.wrapper.findAll('[role="tab"]')).toHaveLength(0)
    expect(member.wrapper.text()).toContain('No network activity in the last 30 days')

    const admin = await mountScreen(WorkspaceNetworkPage, '/settings/workspace?tab=sandbox', 'Admin', {
      'GET /api/network-activity': { status: 200, body: { blocks: [], capped: false } },
      'GET /api/admin/sandbox': {
        status: 200,
        body: { configured: true, reachable: true, imagePresent: true, warnings: [], problem: null, network: { on: true, since: null, byName: null } },
      },
      'GET /api/admin/network': { status: 200, body: [] },
    })
    expect(admin.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Network activity', 'Sandbox', 'Network rules'])
    expect(admin.wrapper.text()).toContain('Connected.')

    await admin.wrapper.get('[data-tab="network"]').trigger('click')
    await vi.dynamicImportSettled()
    await flush()
    expect(admin.router.currentRoute.value.query.tab).toBe('network')
    expect(admin.wrapper.text()).toContain('Allow addresses')
  })

  it('integrations_and_credentials_merges_connections_secrets_and_admin_plugins', async () => {
    const member = await mountScreen(IntegrationsCredentialsPage, '/settings/integrations?tab=plugins', 'Member', {
      'GET /api/me/connections': { status: 200, body: [] },
      'GET /api/me/git/connections': { status: 200, body: [] },
      'GET /api/me/secrets': { status: 200, body: { keyConfigured: true, secrets: [] } },
      'GET /api/me/mail-calendar': { status: 200, body: [] },
    })
    expect(member.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Connections', 'Secrets', 'Mail & Calendar'])

    const admin = await mountScreen(IntegrationsCredentialsPage, '/settings/integrations?tab=plugins', 'Admin', {
      'GET /api/me/connections': { status: 200, body: [] },
      'GET /api/me/git/connections': { status: 200, body: [] },
      'GET /api/me/secrets': { status: 200, body: { keyConfigured: true, secrets: [] } },
      'GET /api/me/mail-calendar': { status: 200, body: [] },
      'GET /api/admin/plugins': { status: 200, body: [] },
      'GET /api/admin/mcp': { status: 200, body: [] },
    })
    expect(admin.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Connections', 'Secrets', 'Mail & Calendar', 'Plugins & MCP', 'LAN Bridges', 'OAuth apps', 'Webhooks'])
    expect(admin.wrapper.text()).toContain('Built-in plugins')

    await admin.wrapper.get('[data-tab="secrets"]').trigger('click')
    await vi.dynamicImportSettled()
    await flush()
    expect(admin.wrapper.text()).toContain('No saved secrets yet')

    await admin.wrapper.get('[data-tab="mail-cal"]').trigger('click')
    await vi.dynamicImportSettled()
    await flush()
    expect(admin.router.currentRoute.value.query.tab).toBe('mail-cal')
    expect(admin.wrapper.text()).toContain('No mail or calendar accounts connected')
    expect(admin.wrapper.findAll('[data-app-shell]')).toHaveLength(1)
    expect(admin.wrapper.findAll('h1')).toHaveLength(1)
  })

  it('safety_and_approvals_folds_personal_and_admin_standing_rules', async () => {
    const member = await mountScreen(SafetyApprovalsPage, '/settings/safety?tab=everyone', 'Member', {
      'GET /api/me/standing-approvals': { status: 200, body: { active: [], takenBack: [] } },
    })
    expect(member.wrapper.findAll('[role="tab"]')).toHaveLength(0)
    expect(member.wrapper.text()).toContain('No standing approvals.')

    const admin = await mountScreen(SafetyApprovalsPage, '/settings/safety?tab=everyone', 'Admin', {
      'GET /api/me/standing-approvals': { status: 200, body: { active: [], takenBack: [] } },
      'GET /api/admin/standing-approvals': { status: 200, body: [] },
    })
    expect(admin.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Personal', 'Organization'])
    expect(admin.wrapper.text()).toContain('No standing approvals')
  })

  it('memory_and_skills_people_rooms_agents_models_and_account_tabs_switch_cleanly', async () => {
    const mem = await mountScreen(MemorySkillsPage, '/settings/memory?tab=skills', 'Member', {
      'GET /api/me/memories': { status: 200, body: [] },
      'GET /api/me/learned': { status: 200, body: [] },
    })
    expect(mem.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Knowledge', 'Memory', 'Skills'])

    const acct = await mountScreen(AccountChannelsPage, '/settings/account?tab=notifications', 'Member', {
      'GET /api/me/sign-in': { status: 200, body: { passkey: true, password: false, name: 'alex', suggested: 'alex', recentSignIn: true } },
      'GET /api/me/push': { status: 200, body: { vapidPublicKey: 'k', devices: [] } },
    })
    expect(acct.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Profile', 'Sign-in', 'Notifications', 'Channels', 'API keys'])
    expect(acct.wrapper.text()).toContain('Devices receiving notifications')

    const people = await mountScreen(PeopleRoomsPage, '/admin/people?tab=rooms', 'Admin', {
      'GET /api/people': { status: 200, body: [] },
      'GET /api/admin/rooms': { status: 200, body: [] },
    })
    expect(people.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Members', 'Groups', 'Rooms', 'Single sign-on', 'Org', 'System email', 'Audit log'])
    expect(people.wrapper.text()).toContain('New room')

    const agents = await mountScreen(AgentsModelsUsagePage, '/admin/agents?tab=usage', 'Admin', {
      'GET /api/admin/providers': { status: 200, body: [] },
      'GET /api/admin/provider-settings': { status: 200, body: [] },
      'GET /api/admin/usage': { status: 200, body: [] },
      'GET /api/admin/cost-summary': { status: 200, body: { days: 30, todayUsd: 0, monthToDateUsd: 0, windowUsd: 0, byModel: [], byPerson: [], byDay: [], activeAlerts: [] } },
      'GET /api/admin/cost-governance': { status: 200, body: { dailyOrgCapUsd: null, monthlyOrgCapUsd: null, monthlyPerPersonCapUsd: null, alertThresholdPercent: 80, overrides: [], updatedAt: null, updatedBy: null } },
      'GET /api/jobs': { status: 200, body: { jobsPaused: false, dailyTokens: 100000, jobs: [] } },
      'GET /api/admin/jobs': { status: 200, body: [] },
    })
    expect(agents.wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual(['Agents', 'Providers', 'Capabilities', 'Usage'])

    const capabilities = await mountScreen(AgentsModelsUsagePage, '/admin/agents?tab=capabilities', 'Admin', {
      'GET /api/admin/providers': { status: 200, body: [] },
      'GET /api/admin/provider-settings': { status: 200, body: [] },
      'GET /api/admin/search': { status: 200, body: { kind: 'off', url: null, keySet: false, keyLast4: null } },
      'GET /api/admin/voice': { status: 200, body: {} },
      'GET /api/admin/image-gen': { status: 200, body: { kind: 'off', provider: null, url: null, model: null, defaultSize: '1024x1024', defaultQuality: 'auto', keySet: false, keyLast4: null, updatedAt: null } },
      'GET /api/admin/embeddings': { status: 200, body: { enabled: false, provider: null, model: null, source: 'off', updatedAt: null } },
    })
    expect(capabilities.wrapper.text()).toContain('Web search')
    expect(capabilities.wrapper.find('#embeddings').exists()).toBe(true)
  })
})
