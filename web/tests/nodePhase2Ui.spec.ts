import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import DeviceHeaderPill from '@/features/chat/components/DeviceHeaderPill.vue'
import NodeApprovalBanner from '@/features/chat/components/NodeApprovalBanner.vue'
import { useSession } from '@/features/auth/store'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

function makeRouter() {
  return createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
}

function makePinia() {
  const pinia = createPinia()
  setActivePinia(pinia)
  const session = useSession(pinia)
  session.me = { personId: 'p1', displayName: 'Alex', role: 'Member', orgName: 'Riverside' }
  return pinia
}

describe('Phase 2 Chat Device HUD & Local Approval Banner', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('shows connected device pill in private rooms and toggles pause/resume', async () => {
    const device = {
      id: 'd1',
      name: 'MacBook Pro',
      slug: 'macbook-pro',
      tokenPrefix: 'msn_12345678',
      os: 'macOS 15',
      arch: 'Arm64',
      clientVersion: '0.2.0-phase2',
      createdAt: '2026-12-12T10:00:00Z',
      lastSeenAt: '2026-12-12T12:00:00Z',
      online: true,
      inGraceWindow: false,
      filesPosture: 'AllowInRoots',
      shellPosture: 'Ask',
      allowedRootCount: 1,
      connectedAt: '2026-12-12T12:00:00Z',
      paused: false,
    }
    const calls: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
        const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}`
        calls.push(key)
        if (key === 'GET /api/me/devices') {
          return new Response(JSON.stringify({ allowPersonalDevices: true, devices: [{ ...device }] }), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          })
        }
        if (key === 'PUT /api/me/devices/d1/paused') {
          const body = init?.body ? (JSON.parse(String(init.body)) as { paused?: boolean }) : {}
          device.paused = Boolean(body.paused)
          return new Response(JSON.stringify({ id: 'd1', paused: device.paused }), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          })
        }
        throw new Error(`unexpected fetch: ${key}`)
      }),
    )

    const router = makeRouter()
    const wrapper = mount(DeviceHeaderPill, {
      props: { isPrivateRoom: true },
      global: {
        plugins: [makePinia(), router, queryPlugin(testQueryClient())],
        stubs: {
          Popover: { template: '<div><slot /></div>' },
          PopoverTrigger: { template: '<div><slot /></div>' },
          PopoverContent: { template: '<div data-popover-content><slot /></div>' },
          Sheet: { template: '<div><slot /></div>' },
          SheetContent: { template: '<div data-sheet-content><slot /></div>' },
          SheetHeader: { template: '<div><slot /></div>' },
          SheetTitle: { template: '<h3><slot /></h3>' },
          SheetDescription: { template: '<p><slot /></p>' },
        },
      },
    })

    await flush()
    await flush()

    const pill = wrapper.get('[data-device-header-pill]')
    expect(pill.attributes('aria-label')).toContain('MacBook Pro · Connected')

    await wrapper.get('[data-device-pause-toggle]').trigger('click')
    await flush()
    await flush()

    expect(calls).toContain('PUT /api/me/devices/d1/paused')
    expect(wrapper.get('[data-device-header-pill]').attributes('aria-label')).toContain('MacBook Pro · Paused')
  })

  it('never renders device pill in shared rooms', async () => {
    const { calls } = stubApi({
      'GET /api/me/devices': {
        status: 200,
        body: {
          allowPersonalDevices: true,
          devices: [
            {
              id: 'd1',
              name: 'MacBook Pro',
              slug: 'macbook-pro',
              tokenPrefix: 'msn_12345678',
              os: 'macOS 15',
              arch: 'Arm64',
              clientVersion: '0.2.0-phase2',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: '2026-12-12T12:00:00Z',
              online: true,
              inGraceWindow: false,
              filesPosture: 'AllowInRoots',
              shellPosture: 'Allow',
              allowedRootCount: 1,
              connectedAt: '2026-12-12T12:00:00Z',
              paused: false,
            },
          ],
        },
      },
    })

    const wrapper = mount(DeviceHeaderPill, {
      props: { isPrivateRoom: false },
      global: { plugins: [makePinia(), makeRouter(), queryPlugin(testQueryClient())] },
    })

    await flush()
    expect(wrapper.find('[data-device-header-pill]').exists()).toBe(false)
    expect(calls).not.toContain('GET /api/me/devices')
  })

  it('renders waiting-for-local-approval banner and emits cancel', async () => {
    const banner = {
      threadId: 't1',
      turnId: 'turn1',
      deviceId: 'd1',
      deviceName: 'Dev Laptop',
      callKey: 'turn1:c1',
      tool: 'device_exec',
      summary: 'Run command: npm test',
      state: 'awaiting_approval',
      approvalId: 'abcd1234',
    }

    const wrapper = mount(NodeApprovalBanner, {
      props: {
        approvals: [banner],
        isCancelling: () => false,
      },
    })

    expect(wrapper.get('[data-node-approval-banner]').text()).toContain('Waiting for local approval on Dev Laptop…')
    expect(wrapper.text()).toContain('Run command: npm test')

    await wrapper.get('[data-node-approval-cancel]').trigger('click')
    expect(wrapper.emitted('cancel')?.[0]).toEqual([banner])
  })

  it('surfaces cuaPosture in DeviceHeaderPill when enabled and hides it when Off', async () => {
    stubApi({
      'GET /api/me/devices': {
        status: 200,
        body: {
          allowPersonalDevices: true,
          devices: [
            {
              id: 'd1',
              name: 'MacBook Pro',
              slug: 'macbook-pro',
              tokenPrefix: 'msn_12345678',
              os: 'macOS 15',
              arch: 'Arm64',
              clientVersion: '0.4.0',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: '2026-12-12T12:00:00Z',
              online: true,
              inGraceWindow: false,
              filesPosture: 'AllowInRoots',
              shellPosture: 'Ask',
              cuaPosture: 'Lease',
              allowedRootCount: 1,
              connectedAt: '2026-12-12T12:00:00Z',
              paused: false,
            },
            {
              id: 'd2',
              name: 'Linux Box',
              slug: 'linux-box',
              tokenPrefix: 'msn_87654321',
              os: 'Linux',
              arch: 'X64',
              clientVersion: '0.4.0',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: '2026-12-12T12:00:00Z',
              online: true,
              inGraceWindow: false,
              filesPosture: 'Ask',
              shellPosture: 'Off',
              cuaPosture: 'Off',
              allowedRootCount: 0,
              connectedAt: '2026-12-12T12:00:00Z',
              paused: false,
            },
          ],
        },
      },
    })

    const wrapper = mount(DeviceHeaderPill, {
      props: { isPrivateRoom: true },
      global: {
        plugins: [makePinia(), makeRouter(), queryPlugin(testQueryClient())],
        stubs: {
          Popover: { template: '<div><slot /></div>' },
          PopoverTrigger: { template: '<div><slot /></div>' },
          PopoverContent: { template: '<div data-popover-content><slot /></div>' },
          Sheet: { template: '<div><slot /></div>' },
          SheetContent: { template: '<div data-sheet-content><slot /></div>' },
          SheetHeader: { template: '<div><slot /></div>' },
          SheetTitle: { template: '<h3><slot /></h3>' },
          SheetDescription: { template: '<p><slot /></p>' },
        },
      },
    })

    await flush()
    await flush()

    expect(wrapper.get('[data-device-hud-item="d1"]').text()).toContain('CUA: Lease')
    expect(wrapper.get('[data-device-hud-item="d2"]').text()).not.toContain('CUA:')
  })
})
