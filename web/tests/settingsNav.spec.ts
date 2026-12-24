import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import AppSidebar from '@/app/AppSidebar.vue'
import { createAppRouter } from '@/app/router'
import SettingsNav from '@/app/SettingsNav.vue'
import { isSettingsPath } from '@/app/settingsNav'
import { useSession } from '@/features/auth/store'
import { flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

// A signed-in person's chat store connects its hub; these specs are about navigation, so the hub is a stand-in.
vi.mock('@/shared/realtime/hub', () => ({
  createHub: vi.fn(() => ({ start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) })),
}))

type Role = 'Member' | 'Admin'

/** A fresh Pinia with the given person already signed in, without any network. */
function signIn(role: Role, orgName: string) {
  const pinia = createPinia()
  setActivePinia(pinia)
  const session = useSession(pinia)
  session.me = {
    personId: 'p1',
    displayName: role === 'Admin' ? 'owner' : 'member',
    role,
    orgName,
  }
  return pinia
}

async function mountNav(role: Role, orgName = 'Riverside Workshop', unread: unknown[] = [], jobsUnread = 0) {
  stubApi({
    'GET /api/skills/unread': { status: 200, body: unread },
    'GET /api/jobs/inbox/unread': { status: 200, body: { count: jobsUnread } },
  })
  const pinia = signIn(role, orgName)
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
  await router.push('/')
  return mount(SettingsNav, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] } })
}

async function mountSidebar(path: string, role: Role, appVersion?: string | null) {
  const pinia = createPinia()
  setActivePinia(pinia)
  stubApi({
    'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
    'GET /api/me': {
      status: 200,
      body: {
        personId: 'p1',
        displayName: role === 'Admin' ? 'owner' : 'member',
        role,
        orgName: 'Riverside Workshop',
        ...(appVersion !== undefined ? { appVersion } : {}),
      },
    },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    'GET /api/skills/unread': { status: 200, body: [] },
    'GET /api/jobs/inbox/unread': { status: 200, body: { count: 0 } },
  } satisfies Record<string, Route>)
  const router = createAppRouter(createMemoryHistory())
  await router.push(path)
  const wrapper = mount(AppSidebar, {
    global: {
      plugins: [pinia, router, queryPlugin(testQueryClient())],
      stubs: { RoomList: { template: '<div data-room-list />' } },
    },
    attachTo: document.body,
  })
  await flush()
  return { wrapper, router }
}

describe('the settings space', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('is_settings_path_matches_settings_and_admin_only', () => {
    expect(isSettingsPath('/settings')).toBe(true)
    expect(isSettingsPath('/settings/')).toBe(true)
    expect(isSettingsPath('/settings/approvals')).toBe(true)
    expect(isSettingsPath('/settings/jobs')).toBe(true)
    expect(isSettingsPath('/admin/people')).toBe(true)
    expect(isSettingsPath('/admin/approvals')).toBe(true)
    expect(isSettingsPath('/')).toBe(false)
    expect(isSettingsPath('/rooms/x')).toBe(false)
    expect(isSettingsPath('/settingsx')).toBe(false)
    expect(isSettingsPath('/administrator')).toBe(false)
  })

  it('a_member_sees_only_their_own_settings', async () => {
    const wrapper = await mountNav('Member')

    expect(wrapper.text()).not.toContain('Riverside Workshop')
    const hrefs = wrapper.get('nav[aria-label="Settings"]').findAll('a').map((a) => a.attributes('href'))
    expect(hrefs).toEqual([
      '/settings/account',
      '/settings/integrations',
      '/settings/credentials',
      '/settings/devices',
      '/settings/memory',
      '/settings/jobs',
    ])
    expect(hrefs).not.toContain('/admin/people')
  })

  it('the_skills_entry_shows_how_much_is_new', async () => {
    const nav = await mountNav('Member', 'Riverside Workshop', [{ agent: 'a', agentName: 'A', count: 2 }, { agent: 'b', agentName: 'B', count: 1 }])
    await flush()
    await flush()
    expect(nav.get('[data-unread-skills]').text()).toBe('3')
  })

  it('the_jobs_entry_shows_unread_inbox_count', async () => {
    const nav = await mountNav('Member', 'Riverside Workshop', [], 4)
    await flush()
    await flush()
    expect(nav.get('[data-unread-jobs]').text()).toBe('4')
  })

  it('an_admin_sees_the_6_personal_and_5_admin_screens_headed_by_org_name', async () => {
    const wrapper = await mountNav('Admin')
    expect(wrapper.text()).toContain('Riverside Workshop')
    const links = wrapper.get('nav[aria-label="Settings"]').findAll('a')

    expect(links.map((a) => a.attributes('href'))).toEqual([
      '/settings/account',
      '/settings/integrations',
      '/settings/credentials',
      '/settings/devices',
      '/settings/memory',
      '/settings/jobs',
      '/admin/org',
      '/admin/people',
      '/admin/agents',
      '/admin/integrations',
      '/admin/infrastructure',
    ])
    expect(links.map((a) => a.text())).toEqual([
      'Account & Security',
      'Connected Accounts',
      'Secrets & API Keys',
      'Devices',
      'Memory & Skills',
      'Jobs & Safety',
      'Organization & Access',
      'Members & Rooms',
      'Agents & Models',
      'Integrations & Bots',
      'Infrastructure & Safety',
    ])
  })

  it('preserves_legacy_settings_and_admin_route_redirects', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 200, body: { personId: 'p1', displayName: 'owner', role: 'Admin', orgName: 'Riverside Workshop' } },
    } satisfies Record<string, Route>)
    const router = createAppRouter(createMemoryHistory())

    const redirects: [string, string][] = [
      ['/settings/approvals', '/settings/jobs?tab=approvals'],
      ['/admin/approvals', '/admin/infrastructure?tab=approvals'],
      ['/settings/connections', '/settings/integrations?tab=connections'],
      ['/settings/secrets', '/settings/credentials?tab=secrets'],
      ['/admin/integrations', '/admin/integrations'],
      ['/settings/network', '/settings/jobs?tab=activity'],
      ['/admin/sandbox', '/admin/infrastructure?tab=sandbox'],
      ['/admin/network', '/admin/infrastructure?tab=network'],
      ['/admin/lan-bridges', '/admin/infrastructure?tab=hosts'],
      ['/admin/webhooks', '/admin/integrations?tab=webhooks'],
      ['/admin/audit', '/admin/org?tab=audit'],
      ['/settings/skills', '/settings/memory?tab=skills'],
      ['/settings/knowledge', '/settings/memory?tab=knowledge'],
      ['/settings/sign-in', '/settings/account?tab=sign-in'],
      ['/settings/notifications', '/settings/account?tab=notifications'],
      ['/settings/profile', '/settings/account?tab=profile'],
      ['/settings/channels', '/settings/integrations?tab=channels'],
      ['/admin/channels', '/admin/integrations?tab=bots'],
      ['/admin/rooms', '/admin/people?tab=rooms'],
      ['/admin/providers', '/admin/agents?tab=providers'],
      ['/admin/usage', '/admin/agents?tab=usage'],
    ]

    for (const [from, expected] of redirects) {
      await router.push(from)
      expect(router.currentRoute.value.fullPath).toBe(expected)
    }
  })

  it('the_org_section_falls_back_to_the_noun_when_the_org_has_no_name', async () => {
    const wrapper = await mountNav('Admin', '')

    expect(wrapper.text()).toContain('Organization')
  })

  it('the_sidebar_shows_rooms_on_a_chat_and_the_settings_menu_on_an_admin_page', async () => {
    const home = await mountSidebar('/', 'Admin')
    expect(home.wrapper.find('nav[aria-label="Settings"]').exists()).toBe(false)
    expect(home.wrapper.find('[data-room-list]').exists()).toBe(true)

    const admin = await mountSidebar('/admin/people', 'Admin')
    expect(admin.wrapper.find('nav[aria-label="Settings"]').exists()).toBe(true)
    expect(admin.wrapper.find('[data-room-list]').exists()).toBe(false)

    const back = admin.wrapper.find('a[href="/"]')
    expect(back.exists()).toBe(true)
    expect(back.text()).toContain('Back to rooms')
  })

  it('the_sidebar_has_no_settings_links_above_the_user_on_a_chat', async () => {
    const { wrapper } = await mountSidebar('/', 'Admin')
    const hrefs = wrapper.findAll('a').map((a) => a.attributes('href'))

    expect(hrefs).not.toContain('/settings/approvals')
    expect(hrefs.some((h) => h?.startsWith('/admin/'))).toBe(false)
  })

  it('shows_app_version_in_sidebar_footer_when_present_and_hides_when_absent', async () => {
    const withVersion = await mountSidebar('/', 'Member', 'v0.1.0 (abc1234)')
    const btn = withVersion.wrapper.find('[data-app-version]')
    expect(btn.exists()).toBe(true)
    expect(btn.text()).toContain('Meshstead v0.1.0 (abc1234)')

    const withoutVersion = await mountSidebar('/', 'Member', null)
    expect(withoutVersion.wrapper.find('[data-app-version]').exists()).toBe(false)
  })
})
