import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import OrgSettingsTab from '@/features/admin/components/OrgSettingsTab.vue'
import { useSession } from '@/features/auth/store'
import DevicesPage from '@/features/settings/pages/DevicesPage.vue'
import { flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

function makePinia(role: 'Member' | 'Admin' = 'Member') {
  const pinia = createPinia()
  setActivePinia(pinia)
  const session = useSession(pinia)
  session.me = { personId: 'p1', displayName: 'Alex', role, orgName: 'Riverside' }
  return pinia
}

async function mountDevices(routes: Record<string, Route>) {
  const { calls } = stubApi({
    'GET /api/skills/unread': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    'GET /api/rooms': { status: 200, body: [] },
    ...routes,
  })
  const pinia = makePinia('Member')
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
  await router.push('/settings/devices')
  const wrapper = mount(DevicesPage, {
    global: {
      plugins: [pinia, router, queryPlugin(testQueryClient())],
      stubs: {
        AppShell: { template: '<div data-app-shell><slot /></div>' },
        Dialog: { props: ['open'], template: '<div v-if="open"><slot /></div>' },
        DialogContent: { template: '<div data-dialog-content><slot /></div>' },
        DialogHeader: { template: '<div><slot /></div>' },
        DialogTitle: { template: '<h2><slot /></h2>' },
        DialogDescription: { template: '<p><slot /></p>' },
        DialogFooter: { template: '<div><slot /></div>' },
        ConfirmDialog: {
          props: ['open', 'title'],
          emits: ['confirm', 'cancel'],
          template: '<div v-if="open" data-confirm-dialog><button data-confirm-yes @click="$emit(\'confirm\')">Yes</button></div>',
        },
      },
    },
  })
  await flush()
  await flush()
  return { wrapper, calls }
}

describe('Settings -> Devices page & Admin AllowPersonalDevices toggle', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('generates a copyable 1-command pairing snippet and renders device posture', async () => {
    const { wrapper, calls } = await mountDevices({
      'GET /api/me/devices': {
        status: 200,
        body: {
          allowPersonalDevices: true,
          devices: [
            {
              id: 'd1',
              name: 'Work Laptop',
              slug: 'work-laptop',
              tokenPrefix: 'msn_abcdef12',
              os: 'Linux 6.6',
              arch: 'Arm64',
              clientVersion: '0.1.0-phase1',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: '2026-12-12T12:00:00Z',
              online: true,
              inGraceWindow: false,
              filesPosture: 'AllowInRoots',
              shellPosture: 'Off',
              screenPosture: 'Ask',
              allowedRootCount: 2,
              connectedAt: '2026-12-12T12:00:00Z',
            },
          ],
        },
      },
      'POST /api/me/devices/pair-codes': {
        status: 200,
        body: {
          code: 'MSN-ABCD-EFGH',
          expiresAt: '2026-12-12T12:05:00Z',
          serverUrl: 'https://meshstead.local',
          command: 'meshstead-node pair https://meshstead.local --code MSN-ABCD-EFGH',
        },
      },
      'PUT /api/me/devices/d1/paused': {
        status: 200,
        body: { id: 'd1', paused: true },
      },
    })

    expect(wrapper.text()).toContain('Work Laptop')
    expect(wrapper.text()).toContain('Online')
    expect(wrapper.get('[data-device-posture]').text()).toContain('Files: Allow in roots (2 allowed roots)')
    expect(wrapper.get('[data-device-posture]').text()).toContain('Shell: Off')
    expect(wrapper.get('[data-device-posture]').text()).toContain('Screen: Ask locally')

    await wrapper.get('[data-toggle-pause-device]').trigger('click')
    await flush()
    expect(calls).toContain('PUT /api/me/devices/d1/paused')

    await wrapper.get('form').trigger('submit')
    await flush()
    expect(wrapper.get('[data-pair-command]').text()).toContain('meshstead-node pair https://meshstead.local --code MSN-ABCD-EFGH')
    expect(calls).toContain('POST /api/me/devices/pair-codes')
  })

  it('renames and revokes a paired device', async () => {
    const { wrapper, calls } = await mountDevices({
      'GET /api/me/devices': {
        status: 200,
        body: {
          allowPersonalDevices: true,
          devices: [
            {
              id: 'd1',
              name: 'Old Name',
              slug: 'old-name',
              tokenPrefix: 'msn_12345678',
              os: 'macOS',
              arch: 'Arm64',
              clientVersion: '0.1.0-phase1',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: null,
              online: false,
              inGraceWindow: false,
              filesPosture: 'Ask',
              shellPosture: 'Off',
              allowedRootCount: 0,
              connectedAt: null,
            },
          ],
        },
      },
      'PATCH /api/me/devices/d1': {
        status: 200,
        body: { id: 'd1', name: 'New Name', slug: 'new-name' },
      },
      'DELETE /api/me/devices/d1': { status: 204 },
    })

    await wrapper.get('[data-rename-device]').trigger('click')
    await flush()
    await wrapper.get('[data-dialog-content] input').setValue('New Name')
    await wrapper.get('[data-dialog-content] form').trigger('submit')
    await flush()
    expect(calls).toContain('PATCH /api/me/devices/d1')

    await wrapper.get('[data-revoke-device]').trigger('click')
    await flush()
    await wrapper.get('[data-confirm-yes]').trigger('click')
    await flush()
    expect(calls).toContain('DELETE /api/me/devices/d1')
  })

  it('shows disabled banner and disables pairing when org disallows personal devices', async () => {
    const { wrapper } = await mountDevices({
      'GET /api/me/devices': {
        status: 200,
        body: { allowPersonalDevices: false, devices: [] },
      },
    })

    expect(wrapper.find('[data-org-disabled-banner]').exists()).toBe(true)
    expect((wrapper.get('[data-generate-pair-code]').element as HTMLButtonElement).disabled).toBe(true)
  })

  it('toggles AllowPersonalDevices from OrgSettingsTab', async () => {
    const { calls } = stubApi({
      'GET /api/admin/org': { status: 200, body: { id: 'org1', name: 'Riverside', allowPersonalDevices: true } },
      'PUT /api/admin/personal-devices': { status: 200, body: { allowPersonalDevices: false } },
    })
    const pinia = makePinia('Admin')
    const wrapper = mount(OrgSettingsTab, {
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
    })
    await flush()
    await flush()

    const checkbox = wrapper.get('[data-allow-personal-devices]')
    expect((checkbox.element as HTMLInputElement).checked).toBe(true)
    await checkbox.setValue(false)
    await flush()
    expect(calls).toContain('PUT /api/admin/personal-devices')
  })
})
