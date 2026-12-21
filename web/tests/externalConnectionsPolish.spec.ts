import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import ExternalHostsTab from '@/features/admin/pages/ExternalHostsTab.vue'
import InfrastructureSafetyPage from '@/features/admin/pages/InfrastructureSafetyPage.vue'
import DevicesPage from '@/features/settings/pages/DevicesPage.vue'
import { useSession } from '@/features/auth/store'
import { flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

const dialogStubs = {
  Dialog: { props: ['open'], template: '<div v-if="open"><slot /></div>' },
  DialogContent: { template: '<div><slot /></div>' },
  DialogHeader: { template: '<div><slot /></div>' },
  DialogTitle: { template: '<h3><slot /></h3>' },
  DialogDescription: { template: '<p><slot /></p>' },
  DialogFooter: { template: '<div><slot /></div>' },
  RouterLink: { props: ['to'], template: '<a :href="String(to)"><slot /></a>' },
}

const mounted: VueWrapper[] = []

function mountWithRoutes(component: object, routes: Record<string, Route>) {
  const stub = stubApi(routes)
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(component, {
    global: {
      plugins: [pinia, queryPlugin(testQueryClient())],
      stubs: dialogStubs,
    },
    attachTo: document.body,
  })
  mounted.push(wrapper)
  return { wrapper, ...stub }
}

describe('External connections polish', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()?.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  it('InfrastructureSafetyPage aliases ?tab=lan-bridges to Hosts & bridges tab', async () => {
    stubApi({
      'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: true, hosts: [] } },
      'GET /api/admin/ssh-targets': { status: 200, body: { allowSshWorkspaces: true, allowPersonalSshWorkspaces: true, targets: [] } },
      'GET /api/admin/bridges': { status: 200, body: { allowLanBridges: true, bridges: [] } },
      'GET /api/rooms': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    useSession(pinia).me = { personId: 'p1', displayName: 'Ada', role: 'Admin', orgName: 'Riverside' }
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
    })
    await router.push('/admin/infrastructure?tab=lan-bridges')
    const wrapper = mount(InfrastructureSafetyPage, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: { AppShell: { template: '<div><slot /></div>' } },
      },
    })
    mounted.push(wrapper)
    await vi.dynamicImportSettled()
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-tab="hosts"]').attributes('aria-selected')).toBe('true')
    expect(wrapper.find('[data-open-connect-host]').exists()).toBe(true)
  })

  it('ExternalHostsTab Connect host chooser opens Workspace Host, SSH Server, and LAN Bridge dialogs', async () => {
    const { wrapper } = mountWithRoutes(ExternalHostsTab, {
      'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: true, hosts: [] } },
      'GET /api/admin/ssh-targets': { status: 200, body: { allowSshWorkspaces: true, allowPersonalSshWorkspaces: true, targets: [] } },
      'GET /api/admin/bridges': { status: 200, body: { allowLanBridges: true, bridges: [] } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    for (let i = 0; i < 4; i++) await flush()

    await wrapper.get('[data-open-connect-host]').trigger('click')
    await flush()
    expect(wrapper.find('[data-testid="choose-workspace-host"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="choose-ssh-server"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="choose-lan-bridge"]').exists()).toBe(true)

    await wrapper.get('[data-testid="choose-workspace-host"]').trigger('click')
    await flush()
    expect(wrapper.text()).toContain('Pair workspace host')

    await wrapper.get('[data-open-connect-host]').trigger('click')
    await flush()
    await wrapper.get('[data-testid="choose-ssh-server"]').trigger('click')
    await flush()
    expect(wrapper.find('[data-ssh-probe-btn]').exists()).toBe(true)

    await wrapper.get('[data-open-connect-host]').trigger('click')
    await flush()
    await wrapper.get('[data-testid="choose-lan-bridge"]').trigger('click')
    await flush()
    expect(wrapper.find('[data-generate-lan-bridge-code]').exists()).toBe(true)
  })

  it('DevicesPage Connect machine chooser opens pairing wizard or personal SSH dialog', async () => {
    const { wrapper } = mountWithRoutes(DevicesPage, {
      'GET /api/me/devices': {
        status: 200,
        body: {
          allowPersonalDevices: true,
          devices: [
            {
              id: 'd1',
              name: 'Laptop',
              slug: 'laptop',
              tokenPrefix: 'msn_1234',
              os: 'Linux',
              arch: 'X64',
              clientVersion: '0.5.0',
              createdAt: '2026-12-19T00:00:00Z',
              lastSeenAt: '2026-12-19T01:00:00Z',
              online: true,
              inGraceWindow: false,
              paused: false,
              filesPosture: 'AllowInRoots',
              shellPosture: 'Allow',
              allowedRootCount: 1,
              connectedAt: '2026-12-19T01:00:00Z',
            },
          ],
        },
      },
      'GET /api/me/ssh-targets': { status: 200, body: { allowSshWorkspaces: true, allowPersonalSshWorkspaces: true, targets: [] } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('[data-device-pair-panel]').exists()).toBe(false)
    await wrapper.get('[data-open-connect-machine]').trigger('click')
    await flush()
    expect(wrapper.find('[data-testid="choose-personal-node"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="choose-personal-ssh"]').exists()).toBe(true)

    await wrapper.get('[data-testid="choose-personal-node"]').trigger('click')
    await flush()
    expect(wrapper.find('[data-device-pair-panel]').exists()).toBe(true)

    await wrapper.get('[data-open-connect-machine]').trigger('click')
    await flush()
    await wrapper.get('[data-testid="choose-personal-ssh"]').trigger('click')
    await flush()
    expect(wrapper.find('[data-ssh-probe-btn]').exists()).toBe(true)
  })
})
