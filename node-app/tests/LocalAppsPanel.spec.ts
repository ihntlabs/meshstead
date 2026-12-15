import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import LocalAppsPanel from '@/components/LocalAppsPanel.vue'
import type { LocalMcpServerConfig } from '@/lib/bridgeTypes'

describe('LocalAppsPanel', () => {
  const sampleServer: LocalMcpServerConfig = {
    slug: 'blender',
    name: 'Blender',
    preset: 'blender',
    transport: 'Stdio',
    command: 'uvx',
    args: ['blender-mcp'],
    env: { BLENDER_HOST: 'localhost', BLENDER_PORT: '9876' },
    posture: 'Lease',
    leaseMinutes: 10,
    visionOnly: false,
    disabledTools: [],
    allowedTools: [],
  }

  it('emits addPreset when Blender preset is clicked', async () => {
    const wrapper = mount(LocalAppsPanel, {
      props: {
        configuredServers: [],
        advertisedServers: [],
        presets: [],
        doctorResults: {},
        leaseExpiries: {},
        busyAction: null,
      },
    })

    await wrapper.get('[data-add-preset="blender"]').trigger('click')
    expect(wrapper.emitted('addPreset')).toEqual([['blender']])
  })

  it('supports posture change, visionOnly toggle, doctor, lease revoke, and remove', async () => {
    const future = new Date(Date.now() + 300_000).toISOString()
    const wrapper = mount(LocalAppsPanel, {
      props: {
        configuredServers: [sampleServer],
        advertisedServers: [
          {
            slug: 'blender',
            name: 'Blender',
            posture: 'Lease',
            visionOnly: false,
            healthy: true,
            tools: [{ remoteName: 'get_scene_info', description: 'Scene info' }],
          },
        ],
        presets: [],
        doctorResults: {},
        leaseExpiries: { blender: future },
        busyAction: null,
      },
    })

    expect(wrapper.find('[data-app-lease-active="blender"]').exists()).toBe(true)

    await wrapper.get('[data-mcp-posture="blender:Allow"]').trigger('click')
    expect(wrapper.emitted('updateServer')?.[0]?.[0]).toMatchObject({ slug: 'blender', posture: 'Allow' })

    await wrapper.get('[data-mcp-vision-only="blender"]').trigger('click')
    expect(wrapper.emitted('updateServer')?.[1]?.[0]).toMatchObject({ slug: 'blender', visionOnly: true })

    await wrapper.get('[data-mcp-doctor="blender"]').trigger('click')
    expect(wrapper.emitted('runDoctor')).toEqual([['blender']])

    await wrapper.get('[data-app-revoke-lease="blender"]').trigger('click')
    expect(wrapper.emitted('revokeLease')).toEqual([['blender']])

    await wrapper.get('[data-remove-mcp="blender"]').trigger('click')
    expect(wrapper.emitted('removeServer')).toEqual([['blender']])
  })
})
