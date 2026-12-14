import { mount } from '@vue/test-utils'
import { defineComponent } from 'vue'
import { describe, expect, it } from 'vitest'
import { useNodeBridge } from '@/composables/useNodeBridge'
import { createMockTransport, flush } from './mockTransport'

describe('useNodeBridge', () => {
  it('hydrates from snapshot and handles approval, folder, cua_doctor, and revoke_cua events', async () => {
    const mock = createMockTransport()
    let api!: ReturnType<typeof useNodeBridge>

    const Host = defineComponent({
      setup() {
        api = useNodeBridge(mock.transport)
        return {}
      },
      template: '<div />',
    })

    mount(Host)
    await flush()

    expect(api.isPaired.value).toBe(true)
    expect(api.isConnected.value).toBe(true)
    expect(api.status.value?.deviceName).toBe('Personal Laptop')
    expect(api.policy.value?.allowInRoots).toEqual(['C:\\Projects'])

    mock.emitBridgeEvent({
      type: 'approval_requested',
      approval: {
        approvalId: 'apr-1',
        callKey: 'call-1',
        tool: 'device_cua',
        summary: 'Click Word',
        agentName: 'Jules',
        createdAt: new Date().toISOString(),
        expiresAt: new Date(Date.now() + 60_000).toISOString(),
      },
    })
    expect(api.pendingApprovals.value).toHaveLength(1)

    await api.decideApproval('apr-1', 'AllowOnce', 5)
    expect(mock.sentCommands.at(-1)).toMatchObject({
      type: 'decide',
      approvalId: 'apr-1',
      decision: 'AllowOnce',
      leaseMinutes: 5,
    })

    mock.emitBridgeEvent({
      type: 'approval_resolved',
      approvalId: 'apr-1',
      decision: 'AllowOnce',
    })
    expect(api.pendingApprovals.value).toHaveLength(0)

    await api.addAllowedFolder()
    expect(mock.sentCommands.at(-1)).toMatchObject({
      type: 'update_policy',
      policy: {
        allowInRoots: ['C:\\Projects', 'C:\\Users\\jeff\\Documents'],
      },
    })

    await api.revokeCua()
    expect(mock.sentCommands.at(-1)).toMatchObject({ type: 'revoke_cua' })

    mock.emitBridgeEvent({
      type: 'cua_doctor',
      ok: true,
      cuaDriverInstalled: true,
      doctorTools: ['list_windows', 'get_window_state'],
      message: 'Healthy',
    })
    expect(api.cuaDoctor.value?.tools).toEqual(['list_windows', 'get_window_state'])
  })
})
