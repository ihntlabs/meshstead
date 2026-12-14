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

    const wrapper = mount(App, { props: { transport: mock.transport } })
    await flush()

    expect(wrapper.find('[data-pair-card]').exists()).toBe(true)
    expect(wrapper.find('[data-connection-badge]').text()).toContain('Not paired')

    mock.emitDeepLink('meshstead://pair?server=https%3A%2F%2Fmeshstead.ihnt.dev&code=PAIR99&name=Desk')
    await flush()

    expect(wrapper.find('[data-deeplink-banner]').exists()).toBe(true)
    expect(mock.sentCommands.some((c) => c.type === 'pair')).toBe(false)

    await wrapper.find('form').trigger('submit.prevent')
    await flush()

    expect(mock.sentCommands.find((c) => c.type === 'pair')).toMatchObject({
      type: 'pair',
      serverUrl: 'https://meshstead.ihnt.dev',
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
          serverUrl: 'https://meshstead.ihnt.dev',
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

    const wrapper = mount(App, { props: { transport: mock.transport } })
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
  })
})
