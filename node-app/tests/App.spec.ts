import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import App from '@/App.vue'
import { createMockTransport, flush } from './mockTransport'

describe('App.vue', () => {
  it('shows pair card when unpaired and pre-fills deep links without auto-pairing', async () => {
    const mock = createMockTransport({
      latestStatus: {
        type: 'status',
        version: '0.2.0',
        cuaDriverInstalled: false,
        status: {
          connected: false,
          serverUrl: null,
          deviceId: null,
          deviceName: null,
          state: 'unpaired',
          posture: { files: 'Ask', shell: 'Off', allowedRootCount: 0, screen: 'Off', cua: 'Off' },
          pendingApprovals: 0,
        },
      },
    })

    const wrapper = mount(App, { props: { transport: mock.transport }, attachTo: document.body })
    await flush()

    expect(wrapper.find('[data-pair-card]').exists()).toBe(true)
    expect(wrapper.find('[data-connection-badge]').text()).toContain('Not paired')

    mock.emitDeepLink('meshstead://pair?server=https%3A%2F%2Fmeshstead.example.org&code=PAIR99&name=Desk')
    await flush()

    expect(wrapper.find('[data-deeplink-banner]').exists()).toBe(true)
    expect(mock.sentCommands.some((c) => c.type === 'pair')).toBe(false)

    await wrapper.find('form').trigger('submit.prevent')
    await flush()

    expect(mock.sentCommands.find((c) => c.type === 'pair')).toMatchObject({
      type: 'pair',
      serverUrl: 'https://meshstead.example.org',
      code: 'PAIR99',
      deviceName: 'Desk',
    })
  })

  it('renders approval queue, CUA lease banner, and posture controls when paired', async () => {
    const mock = createMockTransport({
      latestStatus: {
        type: 'status',
        version: '0.2.0',
        cuaDriverInstalled: true,
        status: {
          connected: true,
          serverUrl: 'https://meshstead.example.org',
          deviceId: 'dev-1',
          deviceName: 'Workstation',
          state: 'connected',
          posture: { files: 'Ask', shell: 'Off', allowedRootCount: 1, screen: 'Off', cua: 'Lease' },
          pendingApprovals: 1,
          cuaLeaseExpiresAt: new Date(Date.now() + 180_000).toISOString(),
        },
      },
      pendingApprovals: [
        {
          approvalId: 'apr-cua',
          callKey: 'ck-1',
          tool: 'device_cua',
          summary: 'Open Notepad',
          agentName: 'Jules',
          createdAt: new Date().toISOString(),
          expiresAt: new Date(Date.now() + 60_000).toISOString(),
        },
      ],
    })

    const wrapper = mount(App, { props: { transport: mock.transport }, attachTo: document.body })
    await flush()

    expect(wrapper.find('[data-cua-lease-banner]').exists()).toBe(true)
    expect(wrapper.find('[data-approval-queue]').exists()).toBe(true)
    expect(wrapper.find('[data-approval-allow-lease]').text()).toContain('5m lease')

    await wrapper.find('[data-approval-allow-lease]').trigger('click')
    await flush()
    expect(mock.sentCommands.find((c) => c.type === 'decide')).toMatchObject({
      type: 'decide',
      approvalId: 'apr-cua',
      decision: 'AllowOnce',
      leaseMinutes: 5,
    })

    await wrapper.find('[data-revoke-cua-button]').trigger('click')
    await flush()
    expect(mock.sentCommands.some((c) => c.type === 'revoke_cua')).toBe(true)

    await wrapper.find('[data-posture-files="AllowInRoots"]').trigger('click')
    await flush()
    expect(mock.sentCommands.find((c) => c.type === 'update_policy')).toMatchObject({
      type: 'update_policy',
      policy: { files: 'AllowInRoots' },
    })

    wrapper.unmount()
  })

  it('intercepts F5 and Ctrl+R to refresh state without reloading, and guards contextmenu', async () => {
    const mock = createMockTransport()
    const wrapper = mount(App, { props: { transport: mock.transport }, attachTo: document.body })
    await flush()

    const initialSnapshots = (mock.transport.getSnapshot as ReturnType<typeof import('vitest').vi.fn>).mock.calls.length
    const f5 = new KeyboardEvent('keydown', { key: 'F5', cancelable: true })
    window.dispatchEvent(f5)
    await flush()

    expect(f5.defaultPrevented).toBe(true)
    expect(wrapper.find('[data-connection-badge]').text()).toContain('Online')
    expect((mock.transport.getSnapshot as ReturnType<typeof import('vitest').vi.fn>).mock.calls.length).toBe(
      initialSnapshots + 1,
    )
    expect(mock.sentCommands.filter((c) => c.type === 'get_state').length).toBeGreaterThanOrEqual(2)

    const ctrlR = new KeyboardEvent('keydown', { key: 'r', ctrlKey: true, cancelable: true })
    window.dispatchEvent(ctrlR)
    await flush()
    expect(ctrlR.defaultPrevented).toBe(true)
    expect((mock.transport.getSnapshot as ReturnType<typeof import('vitest').vi.fn>).mock.calls.length).toBe(
      initialSnapshots + 2,
    )

    const headerMenu = new MouseEvent('contextmenu', { bubbles: true, cancelable: true })
    wrapper.find('header').element.dispatchEvent(headerMenu)
    expect(headerMenu.defaultPrevented).toBe(true)

    const inputEl = document.createElement('input')
    wrapper.element.appendChild(inputEl)
    const inputMenu = new MouseEvent('contextmenu', { bubbles: true, cancelable: true })
    inputEl.dispatchEvent(inputMenu)
    expect(inputMenu.defaultPrevented).toBe(false)

    wrapper.unmount()
  })
})
