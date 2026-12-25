import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import ExternalHostsTab from '@/features/admin/pages/ExternalHostsTab.vue'
import InfrastructureSafetyPage from '@/features/admin/pages/InfrastructureSafetyPage.vue'
import CredentialsPage from '@/features/settings/pages/CredentialsPage.vue'
import DevicesPage from '@/features/settings/pages/DevicesPage.vue'
import type { AdminSshTargetView, PersonalSshTargetView } from '@/shared/api/sshTargetsApi'
import { flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

function makeRouter(path = '/') {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
  void router.push(path)
  return router
}

const dialogStubs = {
  Dialog: { props: ['open'], template: '<div v-if="open"><slot /></div>' },
  DialogContent: { template: '<div><slot /></div>' },
  DialogHeader: { template: '<div><slot /></div>' },
  DialogTitle: { template: '<h3><slot /></h3>' },
  DialogDescription: { template: '<p><slot /></p>' },
  DialogFooter: { template: '<div><slot /></div>' },
  AlertDialog: { props: ['open'], template: '<div v-if="open"><slot /></div>' },
  AlertDialogContent: { template: '<div><slot /></div>' },
  AlertDialogHeader: { template: '<div><slot /></div>' },
  AlertDialogTitle: { template: '<h3><slot /></h3>' },
  AlertDialogDescription: { template: '<p><slot /></p>' },
  AlertDialogFooter: { template: '<div><slot /></div>' },
  AlertDialogCancel: { template: '<div><slot /></div>' },
  AlertDialogAction: { template: '<div><slot /></div>' },
  ConfirmDialog: {
    props: ['open', 'confirmTestId', 'confirmLabel'],
    emits: ['update:open', 'confirm'],
    template: '<div v-if="open"><button type="button" :data-testid="confirmTestId" @click="$emit(\'confirm\')">{{ confirmLabel }}</button></div>',
  },
}

const adminTarget: AdminSshTargetView = {
  id: 'ssh-1',
  name: 'build-box',
  host: 'build-box.lan',
  port: 22,
  username: 'deploy',
  rootPath: '/srv/meshstead',
  publicKeyLine: 'ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAITestKey meshstead',
  pinnedHostKeyType: 'ssh-ed25519',
  pinnedHostKeyFingerprint: 'SHA256:abc123fingerprint',
  isInternalHost: true,
  allowSelfHost: false,
  scope: {
    roomScope: 'SelectedRooms',
    allowedRoomIds: ['r1', 'r2'],
    allowedBoardIds: [],
    allowScheduledJobs: false,
    allowSubagents: true,
  },
  createdAt: '2026-12-19T10:00:00Z',
  updatedAt: '2026-12-19T10:00:00Z',
  lastVerifiedAt: '2026-12-19T10:05:00Z',
}

const personalTarget: PersonalSshTargetView = {
  id: 'pssh-1',
  name: 'homelab-box',
  host: 'box.example.com',
  port: 2222,
  username: 'jeff',
  rootPath: '/home/jeff/code',
  publicKeyLine: 'ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIPersonalKey meshstead',
  pinnedHostKeyType: 'ssh-ed25519',
  pinnedHostKeyFingerprint: 'SHA256:personal999',
  isInternalHost: false,
  createdAt: '2026-12-19T10:00:00Z',
  updatedAt: '2026-12-19T10:00:00Z',
  lastVerifiedAt: null,
}

const sandboxResponse = {
  configured: true,
  reachable: true,
  imagePresent: true,
  warnings: [],
  problem: null,
  network: { on: true, since: null, byName: null, mode: 'full', presets: [], allowedHosts: [], availablePresets: [] },
  machine: { memoryMb: 2048, totalMemoryMb: 8192, imageHasContainers: false, containersSupported: false, guestCompose: false },
  isolation: 'microvm',
  isolationReason: null,
  machines: { count: 0, reservedMemoryMb: 0 },
}

let mounted: VueWrapper | null = null

async function mountWithRoutes(component: unknown, routes: Record<string, Route>, path = '/') {
  const stub = stubApi({
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/jobs/inbox/unread': { status: 200, body: { count: 0 } },
    'GET /api/skills/unread': { status: 200, body: { byAgent: {}, total: 0 } },
    ...routes,
  })
  const router = makeRouter(path)
  await router.isReady()
  const wrapper = mount(component as never, {
    global: {
      plugins: [createPinia(), router, queryPlugin(testQueryClient())],
      stubs: dialogStubs,
    },
  })
  mounted = wrapper
  for (let i = 0; i < 6; i++) await flush()
  return { wrapper, ...stub }
}

describe('SSH targets UI & tab guards', () => {
  afterEach(() => {
    mounted?.unmount()
    mounted = null
    vi.unstubAllGlobals()
  })

  it('keeps InfrastructureSafetyPage exact 4 tabs and CredentialsPage exact 3 tabs untouched', async () => {
    const infra = await mountWithRoutes(InfrastructureSafetyPage, {
      'GET /api/admin/sandbox': { status: 200, body: sandboxResponse },
      'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: true, hosts: [] } },
      'GET /api/admin/ssh-targets': { status: 200, body: { allowSshWorkspaces: true, allowPersonalSshWorkspaces: true, targets: [] } },
    })
    const infraTabs = infra.wrapper.findAll('[role="tab"]').map((t) => t.text().trim())
    expect(infraTabs).toEqual(['Sandbox', 'Hosts & bridges', 'Network rules', 'Approvals'])
    infra.wrapper.unmount()

    const creds = await mountWithRoutes(CredentialsPage, {
      'GET /api/me/secrets': { status: 200, body: { keyConfigured: true, secrets: [] } },
    })
    const credsTabs = creds.wrapper.findAll('[role="tab"]').map((t) => t.text().trim())
    expect(credsTabs).toEqual(['Secrets', 'API keys', 'Browser profiles'])
  })

  it('renders admin SSH targets in ExternalHostsTab and supports TOFU probe, create, test, and remove', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined)
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })

    const { wrapper, fetchMock, calls } = await mountWithRoutes(ExternalHostsTab, {
      'GET /api/admin/bridges': { status: 200, body: { allowLanBridges: true, bridges: [] } },
      'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: true, hosts: [] } },
      'GET /api/admin/ssh-targets': {
        status: 200,
        body: { allowSshWorkspaces: true, allowPersonalSshWorkspaces: true, targets: [adminTarget] },
      },
      'POST /api/admin/ssh-targets/probe': {
        status: 200,
        body: {
          host: 'new.lan',
          port: 22,
          keyType: 'ssh-ed25519',
          keyBase64: 'AAAAC3NzaC1lZDI1NTE5AAAAIHostKey',
          fingerprint: 'SHA256:newHostFp',
          isInternalHost: true,
          resolvedAddresses: ['192.168.1.50'],
        },
      },
      'POST /api/admin/ssh-targets': {
        status: 201,
        body: { ...adminTarget, id: 'ssh-2', name: 'newbox', host: 'new.lan', lastVerifiedAt: null },
      },
      'POST /api/admin/ssh-targets/ssh-2/test': {
        status: 200,
        body: { ok: true, message: 'Connected successfully.', verifiedAt: '2026-12-19T12:00:00Z' },
      },
      'POST /api/admin/ssh-targets/ssh-1/test': {
        status: 200,
        body: { ok: true, message: 'OK: /srv/meshstead', verifiedAt: '2026-12-19T12:00:00Z' },
      },
      'DELETE /api/admin/ssh-targets/ssh-1': { status: 204 },
    })

    // Existing summary-first row
    const panel = wrapper.get('[data-ssh-targets-panel]')
    expect(panel.text()).toContain('build-box')
    expect(panel.text()).toContain('deploy@build-box.lan:22')
    expect(panel.text()).toContain('SHA256:abc123fingerprint')
    expect(panel.get('[data-ssh-verified-badge="verified"]').text()).toBe('Verified')
    expect(panel.get('[data-ssh-scope-summary]').text()).toBe('Selected rooms (2) · Subagents allowed')

    // Open TOFU add dialog -> Step 1 probe -> Step 2 fingerprint confirm -> Step 3 created + copy + test
    await panel.get('[data-open-add-ssh-target]').trigger('click')
    await flush()
    await wrapper.get('[data-ssh-name]').setValue('newbox')
    await wrapper.get('[data-ssh-host]').setValue('new.lan')
    await wrapper.get('[data-ssh-username]').setValue('deploy')
    await wrapper.get('[data-ssh-root-path]').setValue('/srv/app')
    await wrapper.get('[data-ssh-probe-btn]').trigger('submit')
    await flush()
    await flush()

    expect(wrapper.get('[data-ssh-fingerprint-value]').text()).toBe('SHA256:newHostFp')
    await wrapper.get('[data-ssh-trust-save-btn]').trigger('click')
    await flush()
    await flush()

    const createCall = fetchMock.mock.calls.find(
      ([url, init]) => String(url).endsWith('/api/admin/ssh-targets') && init?.method === 'POST',
    )
    expect(createCall).toBeDefined()
    expect(JSON.parse(String(createCall![1]!.body))).toMatchObject({
      name: 'newbox',
      host: 'new.lan',
      port: 22,
      username: 'deploy',
      rootPath: '/srv/app',
      generateKey: true,
      pinnedHostKeyType: 'ssh-ed25519',
      pinnedHostKeyBase64: 'AAAAC3NzaC1lZDI1NTE5AAAAIHostKey',
    })

    expect(wrapper.get('[data-ssh-public-key-line]').text()).toContain('ssh-ed25519')
    await wrapper.get('[data-ssh-test-created-btn]').trigger('click')
    await flush()
    expect(wrapper.get('[data-ssh-created-test-result]').text()).toContain('Connected successfully.')

    await wrapper.get('[data-ssh-done-btn]').trigger('click')
    await flush()

    // Test & Remove row via ConfirmDialog
    await wrapper.get('[data-ssh-test-btn="ssh-1"]').trigger('click')
    await flush()
    expect(calls).toContain('POST /api/admin/ssh-targets/ssh-1/test')

    await wrapper.get('[data-ssh-remove-btn="ssh-1"]').trigger('click')
    await flush()
    await wrapper.get('[data-testid="confirm-remove-ssh-target"]').trigger('click')
    await flush()
    expect(calls).toContain('DELETE /api/admin/ssh-targets/ssh-1')
  })

  it('renders personal SSH targets in DevicesPage and respects org-disabled banner', async () => {
    const { wrapper, calls } = await mountWithRoutes(DevicesPage, {
      'GET /api/me/devices': { status: 200, body: { allowPersonalDevices: true, devices: [] } },
      'GET /api/me/ssh-targets': {
        status: 200,
        body: { allowSshWorkspaces: true, allowPersonalSshWorkspaces: false, targets: [personalTarget] },
      },
    })

    const panel = wrapper.get('[data-personal-ssh-targets-panel]')
    expect(panel.find('[data-personal-ssh-disabled-banner]').exists()).toBe(true)
    expect(panel.get('[data-open-add-personal-ssh-target]').attributes('disabled')).toBeDefined()
    expect(panel.text()).toContain('homelab-box')
    expect(panel.text()).toContain('jeff@box.example.com:2222')
    expect(panel.get('[data-personal-ssh-verified="unverified"]').text()).toBe('Unverified')
    expect(calls).toContain('GET /api/me/ssh-targets')
  })
})
