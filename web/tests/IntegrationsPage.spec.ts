import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import IntegrationsPage from '@/features/admin/pages/IntegrationsPage.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []

async function mountPage(extra: Record<string, Route> = {}) {
  const routes = {
    'GET /api/admin/plugins': {
      status: 200,
      body: [
        {
          id: 'home_assistant',
          name: 'Home Assistant',
          description: 'Smart-home control',
          enabled: true,
          toolNames: ['ha_list_entities', 'ha_get_state', 'ha_call_service'],
          connectionKindIds: ['home_assistant'],
        },
        {
          id: 'github',
          name: 'GitHub',
          description: 'GitHub API access',
          enabled: false,
          toolNames: [],
          connectionKindIds: ['github'],
        },
      ],
    },
    'GET /api/admin/mcp': {
      status: 200,
      body: [
        {
          slug: 'playwright',
          name: 'Playwright Browser',
          url: 'http://playwright:8931/mcp',
          enabled: true,
          authKind: 'bearer',
          authHeaderName: null,
          hasSecret: true,
          lastSyncedAt: '2026-12-03T12:00:00Z',
          lastSyncError: null,
          tools: [
            { remoteName: 'navigate', toolName: 'mcp_playwright_navigate', description: 'Navigate browser', effect: 'Write' },
          ],
        },
      ],
    },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    ...extra,
  } satisfies Record<string, Route>

  const stub = stubApi(routes)
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push('/admin/integrations')
  const wrapper = mount(IntegrationsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
  mounted.push(wrapper)
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

const dialog = () => document.querySelector('[role="dialog"]') as HTMLElement | null
const dialogButton = (label: string) => [...dialog()!.querySelectorAll('button')].find((b) => b.textContent?.trim() === label) as HTMLButtonElement

describe('IntegrationsPage', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  it('lists_plugins_and_toggles_enabled_state', async () => {
    const { wrapper, calls, fetchMock } = await mountPage({
      'PUT /api/admin/plugins/home_assistant': {
        status: 200,
        body: {
          id: 'home_assistant',
          name: 'Home Assistant',
          description: 'Smart-home control',
          enabled: false,
          toolNames: ['ha_list_entities', 'ha_get_state', 'ha_call_service'],
          connectionKindIds: ['home_assistant'],
        },
      },
    })

    expect(wrapper.get('[data-plugin-status="home_assistant"]').text()).toBe('Enabled')
    expect(wrapper.get('[data-plugin-status="github"]').text()).toBe('Disabled')

    await wrapper.get('[data-plugin-toggle="home_assistant"]').trigger('click')
    await flush()

    const idx = calls.indexOf('PUT /api/admin/plugins/home_assistant')
    expect(idx).toBeGreaterThanOrEqual(0)
    const init = fetchMock.mock.calls[idx]?.[1] as RequestInit
    expect(JSON.parse(String(init.body))).toEqual({ enabled: false })
  })

  it('adds_an_mcp_server_and_syncs_pauses_and_removes', async () => {
    const { wrapper, calls, fetchMock } = await mountPage({
      'PUT /api/admin/mcp/linear': {
        status: 200,
        body: {
          slug: 'linear',
          name: 'Linear',
          url: 'https://mcp.linear.app/mcp',
          enabled: true,
          authKind: 'none',
          authHeaderName: null,
          hasSecret: false,
          lastSyncedAt: '2026-12-03T12:05:00Z',
          lastSyncError: null,
          tools: [],
        },
      },
      'POST /api/admin/mcp/playwright/sync': {
        status: 200,
        body: {
          slug: 'playwright',
          name: 'Playwright Browser',
          url: 'http://playwright:8931/mcp',
          enabled: true,
          authKind: 'bearer',
          authHeaderName: null,
          hasSecret: true,
          lastSyncedAt: '2026-12-03T12:06:00Z',
          lastSyncError: null,
          tools: [],
        },
      },
      'PUT /api/admin/mcp/playwright/enabled': {
        status: 200,
        body: {
          slug: 'playwright',
          name: 'Playwright Browser',
          url: 'http://playwright:8931/mcp',
          enabled: false,
          authKind: 'bearer',
          authHeaderName: null,
          hasSecret: true,
          lastSyncedAt: '2026-12-03T12:06:00Z',
          lastSyncError: null,
          tools: [],
        },
      },
      'DELETE /api/admin/mcp/playwright': { status: 204 },
    })

    // Sync
    await wrapper.get('[data-mcp-sync="playwright"]').trigger('click')
    await flush()
    expect(calls).toContain('POST /api/admin/mcp/playwright/sync')

    // Pause
    await wrapper.get('[data-mcp-toggle="playwright"]').trigger('click')
    await flush()
    const pauseIdx = calls.indexOf('PUT /api/admin/mcp/playwright/enabled')
    expect(pauseIdx).toBeGreaterThanOrEqual(0)
    expect(JSON.parse(String((fetchMock.mock.calls[pauseIdx]?.[1] as RequestInit).body))).toEqual({ enabled: false })

    // Add server form
    await wrapper.get('[data-add-mcp]').trigger('click')
    await wrapper.get('[data-mcp-slug]').setValue('linear')
    await wrapper.get('[data-mcp-name]').setValue('Linear')
    await wrapper.get('[data-mcp-url]').setValue('https://mcp.linear.app/mcp')
    await wrapper.get('[data-mcp-form] form').trigger('submit.prevent')
    await flush()

    const saveIdx = calls.indexOf('PUT /api/admin/mcp/linear')
    expect(saveIdx).toBeGreaterThanOrEqual(0)
    expect(JSON.parse(String((fetchMock.mock.calls[saveIdx]?.[1] as RequestInit).body)).name).toBe('Linear')

    // Delete confirmation dialog
    await wrapper.get('[data-mcp-delete="playwright"]').trigger('click')
    await flush()
    expect(dialog()).not.toBeNull()
    dialogButton('Remove').click()
    await flush()
    expect(calls).toContain('DELETE /api/admin/mcp/playwright')
  })
})
