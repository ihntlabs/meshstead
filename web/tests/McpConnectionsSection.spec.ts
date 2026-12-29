import { createPinia } from 'pinia'
import { mount } from '@vue/test-utils'
import { defineComponent, h, nextTick } from 'vue'
import { createMemoryHistory, createRouter } from 'vue-router'
import { describe, expect, it, vi } from 'vitest'
import McpConnectionsSection from '@/features/settings/components/McpConnectionsSection.vue'
import ConnectionsPage from '@/features/settings/pages/ConnectionsPage.vue'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

async function mountSection(responses: Record<string, { status: number; body?: unknown }>) {
  const { fetchMock, calls } = stubApi(responses)
  const qc = testQueryClient()
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/settings/integrations', component: McpConnectionsSection }],
  })
  await router.push('/settings/integrations?tab=connections')
  await router.isReady()

  const wrapper = mount(McpConnectionsSection, {
    global: { plugins: [router, queryPlugin(qc)] },
    attachTo: document.body,
  })
  await flush()
  await nextTick()
  return { wrapper, fetchMock, calls }
}

describe('McpConnectionsSection', () => {
  it('hides_when_org_has_no_oauth_mcp_servers', async () => {
    const { wrapper } = await mountSection({
      'GET /api/me/mcp/oauth': { status: 200, body: [] },
    })
    expect(wrapper.find('[data-mcp-oauth-section]').exists()).toBe(false)
  })

  it('lists_oauth_mcp_servers_and_starts_connect_and_disconnect', async () => {
    const { wrapper, calls } = await mountSection({
      'GET /api/me/mcp/oauth': {
        status: 200,
        body: [
          {
            slug: 'notion',
            name: 'Notion',
            url: 'https://mcp.notion.com/mcp',
            ready: true,
            connected: false,
            connectedAt: null,
            accessTokenExpiresAt: null,
            hasRefreshToken: false,
            grantedScopes: null,
            needsReconnect: false,
          },
          {
            slug: 'linear',
            name: 'Linear',
            url: 'https://mcp.linear.app/mcp',
            ready: true,
            connected: true,
            connectedAt: '2026-12-10T10:00:00Z',
            accessTokenExpiresAt: null,
            hasRefreshToken: true,
            grantedScopes: 'read write',
            needsReconnect: true,
          },
        ],
      },
      'POST /api/oauth/mcp/notion/start': {
        status: 200,
        body: { authorizeUrl: 'https://auth.notion.com/authorize?state=abc' },
      },
      'DELETE /api/me/mcp/oauth/linear': { status: 204 },
    })

    expect(wrapper.get('[data-mcp-oauth-status="notion"]').text()).toBe('Not connected')
    expect(wrapper.get('[data-mcp-oauth-status="linear"]').text()).toBe('Needs reconnect')

    const assignSpy = vi.fn()
    Object.defineProperty(window, 'location', {
      value: { ...window.location, assign: assignSpy },
      writable: true,
    })

    await wrapper.get('[data-mcp-oauth-connect="notion"]').trigger('click')
    await flush()
    expect(calls).toContain('POST /api/oauth/mcp/notion/start')
    expect(assignSpy).toHaveBeenCalledWith('https://auth.notion.com/authorize?state=abc')

    await wrapper.get('[data-mcp-oauth-disconnect="linear"]').trigger('click')
    await flush()
    expect(calls).not.toContain('DELETE /api/me/mcp/oauth/linear')
    const confirmBtn = document.body.querySelector('[data-testid="confirm-disconnect-mcp-oauth"]') as HTMLButtonElement
    expect(confirmBtn).toBeTruthy()
    confirmBtn.click()
    await flush()
    expect(calls).toContain('DELETE /api/me/mcp/oauth/linear')
    wrapper.unmount()
    document.body.innerHTML = ''
  })

  it('clears_oauth_query_params_in_ConnectionsPage', async () => {
    stubApi({
      'GET /api/me/connections/services': { status: 200, body: [] },
      'GET /api/me/mcp/oauth': { status: 200, body: [] },
      'GET /api/me/git/connections': { status: 200, body: [] },
    })
    const qc = testQueryClient()
    const Dummy = defineComponent({ render: () => h(ConnectionsPage) })
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/settings/integrations', component: Dummy }],
    })
    await router.push('/settings/integrations?tab=connections&oauth_connected=mcp%3Anotion')
    await router.isReady()

    mount(Dummy, {
      global: {
        plugins: [createPinia(), router, queryPlugin(qc)],
        stubs: { AdminPage: { template: '<div><slot /></div>' } },
      },
    })
    await flush()
    expect(router.currentRoute.value.query.oauth_connected).toBeUndefined()
  })

  it('shows_reconnect_required_badge_and_last_refresh_error', async () => {
    const { wrapper } = await mountSection({
      'GET /api/me/mcp/oauth': {
        status: 200,
        body: [
          {
            slug: 'slack',
            name: 'Slack',
            url: 'https://mcp.slack.com/mcp',
            ready: true,
            connected: true,
            connectedAt: '2026-12-10T10:00:00Z',
            accessTokenExpiresAt: '2026-12-10T11:00:00Z',
            hasRefreshToken: true,
            grantedScopes: 'read',
            needsReconnect: true,
            reconnectRequired: true,
            lastRefreshError: 'Grant revoked by provider.',
          },
        ],
      },
    })

    const badge = wrapper.get('[data-reconnect-required]')
    expect(badge.text()).toBe('Reconnect required')
    expect(badge.classes()).toEqual(
      expect.arrayContaining(['bg-status-warning/15', 'text-status-warning', 'border-status-warning/40']),
    )
    expect(wrapper.get('[data-refresh-error]').text()).toBe('Grant revoked by provider.')
    expect(wrapper.get('[data-mcp-oauth-connect="slack"]').classes()).toContain('pointer-coarse:min-h-11')
  })

  it('shows_accurate_revocation_copy_in_disconnect_confirm_dialog', async () => {
    const { wrapper } = await mountSection({
      'GET /api/me/mcp/oauth': {
        status: 200,
        body: [
          {
            slug: 'revocable',
            name: 'Revocable MCP',
            url: 'https://mcp.revocable.test/mcp',
            ready: true,
            connected: true,
            connectedAt: '2026-12-10T10:00:00Z',
            accessTokenExpiresAt: null,
            hasRefreshToken: true,
            grantedScopes: 'read',
            needsReconnect: false,
            supportsUpstreamRevocation: true,
          },
          {
            slug: 'local_only',
            name: 'No Revoke MCP',
            url: 'https://mcp.norevoke.test/mcp',
            ready: true,
            connected: true,
            connectedAt: '2026-12-10T10:00:00Z',
            accessTokenExpiresAt: null,
            hasRefreshToken: false,
            grantedScopes: 'read',
            needsReconnect: false,
            supportsUpstreamRevocation: false,
          },
        ],
      },
    })

    await wrapper.get('[data-mcp-oauth-disconnect="revocable"]').trigger('click')
    await flush()
    expect(document.body.textContent).toContain('Meshstead will revoke this grant')
    const cancelBtn = Array.from(document.body.querySelectorAll('button')).find((b) => b.textContent?.includes('Cancel'))
    cancelBtn?.click()
    await flush()

    await wrapper.get('[data-mcp-oauth-disconnect="local_only"]').trigger('click')
    await flush()
    expect(document.body.textContent).toContain('does not advertise an OAuth revocation endpoint')
    wrapper.unmount()
    document.body.innerHTML = ''
  })
})
