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

async function mountNav(role: Role, orgName = 'Riverside Workshop', unread: unknown[] = []) {
  stubApi({ 'GET /api/skills/unread': { status: 200, body: unread } })
  const pinia = signIn(role, orgName)
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
  await router.push('/')
  return mount(SettingsNav, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] } })
}

async function mountSidebar(path: string, role: Role) {
  const pinia = createPinia()
  setActivePinia(pinia)
  stubApi({
    'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
    'GET /api/me': {
      status: 200,
      body: { personId: 'p1', displayName: role === 'Admin' ? 'owner' : 'member', role, orgName: 'Riverside Workshop' },
    },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    'GET /api/skills/unread': { status: 200, body: [] },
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
    const hrefs = wrapper.findAll('a').map((a) => a.attributes('href'))
    expect(hrefs).toContain('/settings/approvals')
    expect(hrefs).toContain('/settings/channels')
    expect(hrefs).toContain('/settings/connections')
    expect(hrefs).toContain('/settings/jobs')
    expect(hrefs).not.toContain('/admin/people')
  })

  it('the_skills_entry_shows_how_much_is_new', async () => {
    const nav = await mountNav('Member', 'Riverside Workshop', [{ agent: 'a', agentName: 'A', count: 2 }, { agent: 'b', agentName: 'B', count: 1 }])
    await flush()
    await flush()
    expect(nav.get('[data-unread-skills]').text()).toBe('3')
  })

  it('an_admin_sees_the_org_section_headed_by_its_name_in_order', async () => {
    const wrapper = await mountNav('Admin')
    expect(wrapper.text()).toContain('Riverside Workshop')
    const links = wrapper.get('nav[aria-label="Settings"]').findAll('a')

    expect(links.map((a) => a.attributes('href'))).toEqual([
      '/settings/approvals',
      '/settings/channels',
      '/settings/connections',
      '/settings/jobs',
      '/settings/memory',
      '/settings/network',
      '/settings/notifications',
      '/settings/secrets',
      '/settings/sign-in',
      '/settings/skills',
      '/admin/people',
      '/admin/agents',
      '/admin/channels',
      '/admin/providers',
      '/admin/rooms',
      '/admin/usage',
      '/admin/sandbox',
      '/admin/integrations',
      '/admin/network',
      '/admin/approvals',
    ])
    expect(links.at(-1)!.text()).toContain('Always allowed (everyone)')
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
    expect(back.text()).toContain('Back to chats')
  })

  it('the_sidebar_has_no_settings_links_above_the_user_on_a_chat', async () => {
    const { wrapper } = await mountSidebar('/', 'Admin')
    const hrefs = wrapper.findAll('a').map((a) => a.attributes('href'))

    expect(hrefs).not.toContain('/settings/approvals')
    expect(hrefs.some((h) => h?.startsWith('/admin/'))).toBe(false)
  })
})
