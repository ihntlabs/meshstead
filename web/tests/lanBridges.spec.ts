import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import LanBridgesTab from '@/features/admin/pages/LanBridgesTab.vue'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

describe('LanBridgesTab', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('renders paired bridges, generates pairing code, and toggles kill-switch', async () => {
    const { calls } = stubApi({
      'GET /api/admin/bridges': {
        status: 200,
        body: {
          allowLanBridges: true,
          bridges: [
            {
              id: 'b1',
              name: 'Living Room Pi',
              slug: 'living-room-pi',
              tokenPrefix: 'msn_abc',
              os: 'Linux',
              arch: 'Arm64',
              clientVersion: '0.4.0',
              createdAt: '2026-12-14T00:00:00Z',
              lastSeenAt: '2026-12-14T01:00:00Z',
              online: true,
              inGraceWindow: false,
              paused: false,
              connectedAt: '2026-12-14T01:00:00Z',
              scope: {
                roomScope: 'AllOrgRooms',
                allowedRoomIds: [],
                allowScheduledJobs: true,
                allowExternalChannels: true,
                allowSubagents: false,
              },
              services: [
                {
                  type: 'home_assistant',
                  slug: 'home_assistant',
                  name: 'Home',
                  healthy: true,
                  readOnly: false,
                  error: null,
                },
              ],
              mcpServers: [
                {
                  slug: 'zigbee',
                  name: 'Zigbee2MQTT',
                  posture: 'Allow',
                  visionOnly: false,
                  healthy: true,
                  error: null,
                  toolCount: 4,
                },
              ],
            },
          ],
        },
      },
      'GET /api/rooms': { status: 200, body: [] },
      'POST /api/admin/bridges/pair-codes': {
        status: 200,
        body: {
          code: 'MSN-1234-ABCD',
          expiresAt: '2026-12-14T02:00:00Z',
          serverUrl: 'https://meshstead.example.com',
          cliCommand: 'meshstead-node pair https://meshstead.example.com --code MSN-1234-ABCD --profile lan-bridge',
          dockerComposeYaml: 'services:\n  meshstead-bridge:\n    build:\n      context: .\n      dockerfile: deploy/bridge/Dockerfile',
          haAddonConfigSnippet: 'server_url: "https://meshstead.example.com"\npair_code: "MSN-1234-ABCD"',
        },
      },
      'PUT /api/admin/lan-bridges': {
        status: 200,
        body: { allowLanBridges: false },
      },
    })

    const pinia = createPinia()
    setActivePinia(pinia)

    const wrapper = mount(LanBridgesTab, {
      global: {
        plugins: [pinia, queryPlugin(testQueryClient())],
      },
    })

    await flush()
    await flush()

    expect(wrapper.text()).toContain('Living Room Pi')
    expect(wrapper.text()).toContain('Online')
    expect(wrapper.text()).toContain('Home')
    expect(wrapper.text()).toContain('Zigbee2MQTT (4 tools)')

    const pairBtn = wrapper.get('[data-open-pair-lan-bridge]')
    await pairBtn.trigger('click')
    await flush()

    const genBtn = document.querySelector<HTMLButtonElement>('[data-generate-lan-bridge-code]')!
    genBtn.click()
    await flush()
    await flush()

    expect(document.body.textContent).toContain('MSN-1234-ABCD')
    expect(document.body.textContent).toContain('dockerfile: deploy/bridge/Dockerfile')

    const toggleBtn = wrapper.get('[data-lan-bridges-toggle]')
    await toggleBtn.trigger('click')
    await flush()

    expect(calls).toContain('PUT /api/admin/lan-bridges')
  })
})
