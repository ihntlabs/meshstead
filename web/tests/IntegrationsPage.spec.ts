import { DOMWrapper, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { formatMcpArgs, parseMcpArgs, parseMcpJsonSnippet, slugifyMcpName } from '@/features/admin/mcpPresets'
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
          category: 'Smart Home',
          enabled: true,
          toolNames: ['ha_list_entities', 'ha_get_state', 'ha_call_service'],
          connectionKindIds: ['home_assistant'],
          oauthAppIds: [],
        },
        {
          id: 'github',
          name: 'GitHub',
          description: 'GitHub API access',
          category: 'Developer',
          enabled: false,
          toolNames: [],
          connectionKindIds: ['github'],
          oauthAppIds: ['github'],
        },
      ],
    },
    'GET /api/admin/extension-packs': { status: 200, body: [] },
    'GET /api/admin/extension-packs/catalog': { status: 200, body: [] },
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

const dialog = () => document.querySelector('[role="alertdialog"], [role="dialog"]') as HTMLElement | null
const dialogButton = (label: string) => [...dialog()!.querySelectorAll('button')].find((b) => b.textContent?.trim() === label) as HTMLButtonElement

describe('slugifyMcpName', () => {
  it('derives_clean_unique_lowercase_slugs', () => {
    expect(slugifyMcpName('Microsoft Learn')).toBe('microsoft_learn')
    expect(slugifyMcpName('Linear')).toBe('linear')
    expect(slugifyMcpName('99 Bottles')).toBe('s_99_bottles')
    expect(slugifyMcpName('Linear', ['linear'])).toBe('linear_2')
  })
})

describe('parseMcpJsonSnippet', () => {
  it('parses_claude_desktop_stdio_and_remote_http_snippets', () => {
    const stdio = parseMcpJsonSnippet(JSON.stringify({
      mcpServers: {
        'github-local': {
          command: 'npx',
          args: ['-y', '@modelcontextprotocol/server-github'],
          env: { GITHUB_PERSONAL_ACCESS_TOKEN: 'ghp_xxx' },
        },
      },
    }))
    expect(stdio).toEqual({
      ok: true,
      transport: 'stdio',
      name: 'Github Local',
      command: 'npx',
      args: ['-y', '@modelcontextprotocol/server-github'],
      env: [{ key: 'GITHUB_PERSONAL_ACCESS_TOKEN', value: 'ghp_xxx' }],
    })

    const http = parseMcpJsonSnippet(JSON.stringify({
      url: 'https://mcp.example.com/mcp',
      headers: { Authorization: 'Bearer tok-123' },
    }))
    expect(http).toEqual({
      ok: true,
      transport: 'http',
      name: '',
      url: 'https://mcp.example.com/mcp',
      authKind: 'bearer',
      authHeaderName: undefined,
      secret: 'tok-123',
    })
  })
})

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

    expect(wrapper.get('[data-plugin-category="home_assistant"]').text()).toBe('Smart Home')
    expect(wrapper.get('[data-plugin-status="home_assistant"]').text()).toBe('Enabled')
    expect(wrapper.get('[data-plugin-status="github"]').text()).toBe('Disabled')

    await wrapper.get('[data-plugin-toggle="home_assistant"]').trigger('click')
    await flush()

    const idx = calls.indexOf('PUT /api/admin/plugins/home_assistant')
    expect(idx).toBeGreaterThanOrEqual(0)
    const init = fetchMock.mock.calls[idx]?.[1] as RequestInit
    expect(JSON.parse(String(init.body))).toEqual({ enabled: false })
  })

  it('auto_derives_slug_from_name_shows_next_step_banner_and_manages_servers', async () => {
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

    // Add server using only name + URL (slug is auto-derived without opening Customize)
    await wrapper.get('[data-add-mcp]').trigger('click')
    await flush()
    const body = new DOMWrapper(document.body)
    expect(body.find('[data-mcp-slug]').exists()).toBe(false)
    await body.get('[data-mcp-name]').setValue('Linear')
    expect(body.get('[data-mcp-effective-prefix]').text()).toBe('mcp_linear_*')
    await body.get('[data-mcp-url]').setValue('https://mcp.linear.app/mcp')
    const selects = wrapper.findAllComponents({ name: 'Select' })
    const trustSelect = selects.find((s) => s.html().includes('data-mcp-trust'))!
    // Save disabled until explicit trust is selected
    expect((body.get('[data-mcp-save]').element as HTMLButtonElement).disabled).toBe(true)
    trustSelect.vm.$emit('update:modelValue', 'untrusted')
    await flush()
    expect((body.get('[data-mcp-save]').element as HTMLButtonElement).disabled).toBe(false)
    await body.get('[data-mcp-form] form').trigger('submit.prevent')
    await flush()

    const saveIdx = calls.indexOf('PUT /api/admin/mcp/linear')
    expect(saveIdx).toBeGreaterThanOrEqual(0)
    expect(JSON.parse(String((fetchMock.mock.calls[saveIdx]?.[1] as RequestInit).body)).name).toBe('Linear')
    expect(wrapper.find('[data-mcp-next-step]').exists()).toBe(true)
    expect(wrapper.get('[data-mcp-go-agents]').attributes('href')).toBe('/admin/agents')

    // Delete confirmation dialog
    await wrapper.get('[data-mcp-delete="playwright"]').trigger('click')
    await flush()
    expect(dialog()).not.toBeNull()
    dialogButton('Remove').click()
    await flush()
    expect(calls).toContain('DELETE /api/admin/mcp/playwright')
  })

  it('fills_mslearn_from_empty_state_button_and_allows_custom_slug_override', async () => {
    const { wrapper, calls } = await mountPage({
      'GET /api/admin/mcp': { status: 200, body: [] },
      'PUT /api/admin/mcp/docs': {
        status: 200,
        body: {
          slug: 'docs',
          name: 'Microsoft Learn',
          url: 'https://learn.microsoft.com/api/mcp',
          enabled: true,
          authKind: 'none',
          authHeaderName: null,
          hasSecret: false,
          lastSyncedAt: '2026-12-03T12:07:00Z',
          lastSyncError: null,
          tools: [],
        },
      },
    })

    await wrapper.get('[data-add-mcp-empty]').trigger('click')
    await flush()
    const body = new DOMWrapper(document.body)
    await body.get('[data-mcp-preset="mslearn"]').trigger('click')
    expect((body.get('[data-mcp-name]').element as HTMLInputElement).value).toBe('Microsoft Learn')
    expect((body.get('[data-mcp-url]').element as HTMLInputElement).value).toBe('https://learn.microsoft.com/api/mcp')
    expect(body.get('[data-mcp-effective-prefix]').text()).toBe('mcp_mslearn_*')

    await body.get('[data-mcp-customize-slug]').trigger('click')
    await body.get('[data-mcp-slug]').setValue('docs')
    expect(body.get('[data-mcp-effective-prefix]').text()).toBe('mcp_docs_*')

    const trustSelect = wrapper.findAllComponents({ name: 'Select' }).find((s) => s.html().includes('data-mcp-trust'))!
    expect((body.get('[data-mcp-save]').element as HTMLButtonElement).disabled).toBe(true)
    trustSelect.vm.$emit('update:modelValue', 'trusted')
    await flush()
    expect(body.find('[data-mcp-trust-downgrade-note]').exists()).toBe(true)

    await body.get('[data-mcp-form] form').trigger('submit.prevent')
    await flush()
    expect(calls).toContain('PUT /api/admin/mcp/docs')
  })

  it('imports_claude_desktop_json_and_saves_sandboxed_stdio_server', async () => {
    const { wrapper, calls, fetchMock } = await mountPage({
      'GET /api/admin/mcp': { status: 200, body: [] },
      'PUT /api/admin/mcp/proxmox_mcp': {
        status: 200,
        body: {
          slug: 'proxmox_mcp',
          name: 'Proxmox Mcp',
          transport: 'stdio',
          url: '',
          enabled: true,
          authKind: 'none',
          authHeaderName: null,
          hasSecret: true,
          command: 'uvx',
          args: ['proxmox-mcp'],
          envKeys: ['PROXMOX_TOKEN'],
          lastSyncedAt: '2026-12-03T12:08:00Z',
          lastSyncError: null,
          tools: [],
        },
      },
    })

    await wrapper.get('[data-mcp-import-json]').trigger('click')
    await flush()
    const body = new DOMWrapper(document.body)
    await body.get('[data-mcp-json-input]').setValue(JSON.stringify({
      mcpServers: {
        proxmox_mcp: {
          command: 'uvx',
          args: ['proxmox-mcp'],
          env: { PROXMOX_TOKEN: 'secret-999' },
        },
      },
    }))
    await body.get('[data-mcp-json-apply]').trigger('click')

    expect((body.get('[data-mcp-name]').element as HTMLInputElement).value).toBe('Proxmox Mcp')
    expect((body.get('[data-mcp-command]').element as HTMLInputElement).value).toBe('uvx')
    expect((body.get('[data-mcp-args]').element as HTMLTextAreaElement).value).toBe('proxmox-mcp')

    const trustSelect = wrapper.findAllComponents({ name: 'Select' }).find((s) => s.html().includes('data-mcp-trust'))!
    expect((body.get('[data-mcp-save]').element as HTMLButtonElement).disabled).toBe(true)
    trustSelect.vm.$emit('update:modelValue', 'untrusted')
    await flush()

    await body.get('[data-mcp-form] form').trigger('submit.prevent')
    await flush()

    const saveIdx = calls.indexOf('PUT /api/admin/mcp/proxmox_mcp')
    expect(saveIdx).toBeGreaterThanOrEqual(0)
    const sent = JSON.parse(String((fetchMock.mock.calls[saveIdx]?.[1] as RequestInit).body))
    expect(sent).toMatchObject({
      name: 'Proxmox Mcp',
      transport: 'stdio',
      command: 'uvx',
      args: ['proxmox-mcp'],
      env: { PROXMOX_TOKEN: 'secret-999' },
    })
  })

  it('browses_mcp_catalog_searches_and_prefills_install_form', async () => {
    const { wrapper, fetchMock } = await mountPage({
      'GET /api/admin/mcp': { status: 200, body: [] },
      'GET /api/admin/mcp/registry': { status: 200, body: { warning: null, items: [] } },
    })

    const requestedUrls: string[] = []
    const origImpl = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
      const rawUrl = typeof input === 'string' ? input : input.toString()
      requestedUrls.push(rawUrl)
      if (rawUrl.startsWith('/api/admin/mcp/registry')) {
        const isGithub = rawUrl.includes('q=github')
        const body = isGithub
          ? {
              warning: 'Showing offline fallback',
              items: [
                {
                  id: 'io.github/github-mcp',
                  name: 'GitHub Stdio',
                  slug: 'github_stdio',
                  description: 'GitHub MCP server via npx.',
                  transport: 'stdio',
                  url: null,
                  command: 'npx',
                  args: ['-y', '@modelcontextprotocol/server-github'],
                  authKind: 'none',
                  authHeaderName: null,
                  envKeys: ['GITHUB_PERSONAL_ACCESS_TOKEN'],
                  repositoryUrl: 'https://github.com/modelcontextprotocol/servers',
                  source: 'registry',
                },
              ],
            }
          : {
              warning: null,
              items: [
                {
                  id: 'curated:mslearn',
                  name: 'Microsoft Learn',
                  slug: 'mslearn',
                  description: 'Official Microsoft & .NET docs.',
                  transport: 'http',
                  url: 'https://learn.microsoft.com/api/mcp',
                  command: null,
                  args: [],
                  authKind: 'none',
                  authHeaderName: null,
                  envKeys: [],
                  repositoryUrl: 'https://github.com/MicrosoftDocs/mcp',
                  source: 'curated',
                },
              ],
            }
        return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      return origImpl(input, init)
    })

    await wrapper.get('[data-mcp-catalog-toggle]').trigger('click')
    await flush()
    expect(requestedUrls.some((u) => u === '/api/admin/mcp/registry')).toBe(true)
    expect(wrapper.find('[data-mcp-catalog-item="mslearn"]').exists()).toBe(true)

    await wrapper.get('[data-mcp-catalog-search]').setValue('github')
    await wrapper.get('[data-mcp-catalog] form').trigger('submit.prevent')
    await flush()
    expect(requestedUrls.some((u) => u === '/api/admin/mcp/registry?q=github')).toBe(true)
    expect(wrapper.get('[data-mcp-catalog-warning]').text()).toContain('offline fallback')

    await wrapper.get('[data-mcp-catalog-item="github_stdio"] [data-mcp-catalog-install]').trigger('click')
    await flush()
    const body = new DOMWrapper(document.body)
    expect(wrapper.find('[data-mcp-catalog]').exists()).toBe(false)
    expect(body.find('[data-mcp-form]').exists()).toBe(true)
    expect((body.get('[data-mcp-name]').element as HTMLInputElement).value).toBe('GitHub Stdio')
    expect((body.get('[data-mcp-command]').element as HTMLInputElement).value).toBe('npx')
    expect((body.get('[data-mcp-args]').element as HTMLTextAreaElement).value).toContain('@modelcontextprotocol/server-github')
    expect(body.get('[data-mcp-effective-prefix]').text()).toBe('mcp_github_stdio_*')
    expect(body.find('[data-mcp-env-key]').exists()).toBe(true)
    expect((body.get('[data-mcp-env-key]').element as HTMLInputElement).value).toBe('GITHUB_PERSONAL_ACCESS_TOKEN')
    expect((body.get('[data-mcp-env-val]').element as HTMLInputElement).type).toBe('password')
  })

  it('supports_plain_and_secret_stdio_env_vars_with_per_row_toggle', async () => {
    const { wrapper, fetchMock } = await mountPage({
      'GET /api/admin/mcp': { status: 200, body: [] },
      'GET /api/admin/mcp/registry': { status: 200, body: { warning: null, items: [] } },
      'PUT /api/admin/mcp/sqlite': {
        status: 200,
        body: {
          slug: 'sqlite',
          name: 'SQLite',
          transport: 'stdio',
          url: '',
          enabled: true,
          authKind: 'none',
          authHeaderName: null,
          hasSecret: false,
          command: 'npx',
          args: ['-y', '@database-mcp/sqlite'],
          envKeys: ['API_TOKEN'],
          envEntries: [
            { key: 'API_TOKEN', value: null, isSecret: true },
            { key: 'SQLITE_PATH', value: '/workspace/app.db', isSecret: false },
          ],
          lastSyncedAt: '2026-12-03T12:10:00Z',
          lastSyncError: null,
          tools: [],
        },
      },
    })

    const origImpl = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
      const rawUrl = typeof input === 'string' ? input : input.toString()
      if (rawUrl.startsWith('/api/admin/mcp/registry')) {
        return new Response(
          JSON.stringify({
            warning: null,
            items: [
              {
                id: 'sqlite',
                name: 'SQLite',
                slug: 'sqlite',
                description: 'SQLite MCP',
                transport: 'stdio',
                url: null,
                command: 'npx',
                args: ['-y', '@database-mcp/sqlite'],
                authKind: 'none',
                authHeaderName: null,
      envKeys: ['SQLITE_PATH', 'API_TOKEN'],
                envVars: [
                  { key: 'SQLITE_PATH', isSecret: false, isRequired: true, description: 'Path inside /workspace', defaultValue: '/workspace/app.db' },
                  { key: 'API_TOKEN', isSecret: true, isRequired: false, description: 'Optional bearer token' },
                ],
                repositoryUrl: 'https://github.com/example/sqlite',
                websiteUrl: 'https://sqlite-mcp.example.com',
                source: 'registry',
              },
            ],
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        )
      }
      return origImpl(input, init)
    })

    await wrapper.get('[data-mcp-catalog-toggle]').trigger('click')
    await flush()
    expect(wrapper.get('[data-mcp-catalog-scope-note]').text()).toContain('Remote HTTP')
    expect(wrapper.get('[data-mcp-catalog-compat-note]').text()).toContain('Remote HTTP')
    expect(wrapper.get('[data-mcp-catalog-readiness]').text()).toBe('API key')
    expect(wrapper.get('[data-mcp-catalog-docs]').attributes('href')).toBe('https://sqlite-mcp.example.com')

    await wrapper.get('[data-mcp-catalog-item="sqlite"] [data-mcp-catalog-install]').trigger('click')
    await flush()
    const body = new DOMWrapper(document.body)
    expect(body.find('[data-mcp-catalog-context]').exists()).toBe(true)
    expect(body.get('[data-mcp-context-docs]').attributes('href')).toBe('https://sqlite-mcp.example.com')
    expect(body.get('[data-mcp-stdio-hint]').text()).toContain('Remote HTTP')

    // Metadata labels & default value populated cleanly; typing args on one line splits cleanly and previews!
    expect(body.findAll('[data-mcp-env-meta]')[0].text()).toContain('Required')
    expect(body.findAll('[data-mcp-env-meta]')[0].text()).toContain('Path inside /workspace')
    await body.get('[data-mcp-args]').setValue('-y\n@database-mcp/sqlite --allow-write')
    expect(body.get('[data-mcp-command-preview]').text()).toContain('--allow-write')

    const valInputs = body.findAll('[data-mcp-env-val]')
    expect((valInputs[0].element as HTMLInputElement).type).toBe('text')
    expect((valInputs[0].element as HTMLInputElement).value).toBe('/workspace/app.db')
    expect((valInputs[1].element as HTMLInputElement).type).toBe('password')

    await valInputs[1].setValue('tok-abc')

    // Flipping API_TOKEN to Plain changes input type to text, then back to Secret restores password
    const toggles = body.findAll('[data-mcp-env-secret]')
    await toggles[1].trigger('click')
    expect((body.findAll('[data-mcp-env-val]')[1].element as HTMLInputElement).type).toBe('text')
    await toggles[1].trigger('click')
    expect((body.findAll('[data-mcp-env-val]')[1].element as HTMLInputElement).type).toBe('password')

    const trustSelect = wrapper.findAllComponents({ name: 'Select' }).find((s) => s.html().includes('data-mcp-trust'))!
    trustSelect.vm.$emit('update:modelValue', 'untrusted')
    await flush()

    await body.get('[data-mcp-form] form').trigger('submit.prevent')
    await flush()

    const saveCall = fetchMock.mock.calls.find(
      ([url, init]) => String(url) === '/api/admin/mcp/sqlite' && (init as RequestInit | undefined)?.method === 'PUT',
    )
    expect(saveCall).toBeDefined()
    const sent = JSON.parse(String((saveCall![1] as RequestInit).body))
    expect(sent).toMatchObject({
      args: ['-y', '@database-mcp/sqlite', '--allow-write'],
      plainEnv: { SQLITE_PATH: '/workspace/app.db' },
      env: { API_TOKEN: 'tok-abc' },
    })
  })

  it('parses_forgiving_stdio_args_and_renders_actionable_sqlite_error_hint', async () => {
    expect(parseMcpArgs('-y\n@database-mcp/sqlite --allow-write')).toEqual(['-y', '@database-mcp/sqlite', '--allow-write'])
    expect(parseMcpArgs('--dsn "/workspace/my db.sqlite" --read-only')).toEqual(['--dsn', '/workspace/my db.sqlite', '--read-only'])
    expect(formatMcpArgs(['-y', '--dsn', '/workspace/my db.sqlite'])).toBe('-y\n--dsn\n"/workspace/my db.sqlite"')

    const { wrapper } = await mountPage({
      'GET /api/admin/mcp': { status: 200, body: [] },
      'PUT /api/admin/mcp/sqlite': {
        status: 400,
        body: { detail: 'Could not start or query MCP server: connection failed: unable to open database file' },
      },
    })

    await wrapper.get('[data-add-mcp-empty]').trigger('click')
    await flush()
    const body = new DOMWrapper(document.body)
    await body.get('[data-mcp-transport-stdio]').trigger('click')
    await body.get('[data-mcp-preset="playwright"]').trigger('click')
    await body.get('[data-mcp-name]').setValue('SQLite')
    await body.get('[data-mcp-args]').setValue('-y @database-mcp/sqlite')
    const trustSelect = wrapper.findAllComponents({ name: 'Select' }).find((s) => s.html().includes('data-mcp-trust'))!
    trustSelect.vm.$emit('update:modelValue', 'untrusted')
    await flush()
    await body.get('[data-mcp-form] form').trigger('submit.prevent')
    await flush()

    expect(body.get('[data-mcp-error]').text()).toContain('unable to open database file')
    expect(body.get('[data-mcp-error-hint]').text()).toContain('--allow-write')
  })

  it('supports_untrusted_trust_badge_live_per_tool_toggles_and_health_reconnect', async () => {
    const serverState = {
      slug: 'ext_srv',
      name: 'External Server',
      transport: 'http',
      url: 'https://mcp.example.com/mcp',
      enabled: true,
      trust: 'untrusted',
      authKind: 'none',
      authHeaderName: null,
      hasSecret: false,
      command: null,
      args: [],
      envKeys: [],
      lastSyncedAt: '2026-12-10T12:00:00Z',
      lastSyncError: null,
      health: {
        status: 'open',
        consecutiveTrips: 2,
        recentFailures: 0,
        nextRetryAt: '2026-12-10T12:05:00Z',
        lastError: 'The MCP server returned HTTP 503.',
        lastSuccessAt: null,
      },
      tools: [
        { remoteName: 'read_item', toolName: 'mcp_ext_srv_read_item', description: 'Reads item', effect: 'Read', enabled: true },
        { remoteName: 'write_item', toolName: 'mcp_ext_srv_write_item', description: 'Writes item', effect: 'Write', enabled: false },
      ],
    }

    const { wrapper, calls } = await mountPage({
      'GET /api/admin/mcp': { status: 200, body: [serverState] },
      'PUT /api/admin/mcp/ext_srv/tools/enabled': {
        status: 200,
        body: {
          ...serverState,
          tools: [
            { remoteName: 'read_item', toolName: 'mcp_ext_srv_read_item', description: 'Reads item', effect: 'Read', enabled: false },
            { remoteName: 'write_item', toolName: 'mcp_ext_srv_write_item', description: 'Writes item', effect: 'Write', enabled: false },
          ],
        },
      },
      'POST /api/admin/mcp/ext_srv/reconnect': {
        status: 200,
        body: {
          ...serverState,
          health: { status: 'healthy', consecutiveTrips: 0, recentFailures: 0, nextRetryAt: null, lastError: null, lastSuccessAt: null },
        },
      },
    })

    expect(wrapper.get('[data-mcp-trust-badge="untrusted"]').text()).toContain('Untrusted')
    expect(wrapper.get('[data-mcp-health-badge="ext_srv"]').text()).toContain('Backoff active')
    expect(wrapper.get('[data-mcp-server="ext_srv"]').text()).toContain('1 / 2 tools active')

    await wrapper.get('[data-mcp-tools-toggle="ext_srv"]').trigger('click')
    expect(wrapper.get('[data-mcp-tool-row="ext_srv:read_item"]').text()).toContain('Untrusted · asks every time')

    await wrapper.get('[data-mcp-tool-toggle="ext_srv:read_item"]').trigger('click')
    await flush()
    expect(calls).toContain('PUT /api/admin/mcp/ext_srv/tools/enabled')

    await wrapper.get('[data-mcp-tools-enable-all="ext_srv"]').trigger('click')
    await flush()
    expect(calls.filter((c) => c === 'PUT /api/admin/mcp/ext_srv/tools/enabled').length).toBe(2)

    await wrapper.get('[data-mcp-reconnect="ext_srv"]').trigger('click')
    await flush()
    expect(calls).toContain('POST /api/admin/mcp/ext_srv/reconnect')
  })

  it('supports_oauth_auth_kind_in_admin_mcp_form_with_callback_url', async () => {
    const { wrapper, calls } = await mountPage({
      'GET /api/admin/mcp': { status: 200, body: [] },
      'PUT /api/admin/mcp/notion_mcp': {
        status: 200,
        body: {
          slug: 'notion_mcp',
          name: 'Notion MCP',
          transport: 'http',
          url: 'https://mcp.notion.com/mcp',
          enabled: true,
          trust: 'trusted',
          authKind: 'oauth',
          authHeaderName: null,
          hasSecret: false,
          command: null,
          args: [],
          envKeys: [],
          lastSyncedAt: null,
          lastSyncError: null,
          tools: [],
          oauth: { issuer: 'https://mcp.notion.com', clientId: 'dyn-1', scopes: 'read', hasClientSecret: false, dynamicallyRegistered: true },
        },
      },
    })

    await wrapper.get('[data-add-mcp-empty]').trigger('click')
    await flush()
    const body = new DOMWrapper(document.body)
    await body.get('[data-mcp-name]').setValue('Notion MCP')
    await body.get('[data-mcp-url]').setValue('https://mcp.notion.com/mcp')
    const selects = wrapper.findAllComponents({ name: 'Select' })
    const authSelect = selects.find((s) => s.find('[data-mcp-auth-kind]').exists() || Boolean(document.body.querySelector('[data-mcp-auth-kind]')))!
    authSelect.vm.$emit('update:modelValue', 'oauth')
    await flush()

    expect(body.get('[data-mcp-oauth-callback]').text()).toContain('/api/oauth/mcp/callback')
    const trustSelect = selects.find((s) => s.html().includes('data-mcp-trust'))!
    trustSelect.vm.$emit('update:modelValue', 'untrusted')
    await flush()
    await body.get('[data-mcp-form] form').trigger('submit.prevent')
    await flush()

    expect(calls).toContain('PUT /api/admin/mcp/notion_mcp')
  })

  it('requires_explicit_trust_selection_and_displays_downgraded_destructive_badges', async () => {
    const { wrapper } = await mountPage({
      'GET /api/admin/mcp': {
        status: 200,
        body: [
          {
            slug: 'billing',
            name: 'Billing',
            transport: 'http',
            url: 'https://mcp.billing.example/mcp',
            enabled: true,
            trust: 'trusted',
            authKind: 'none',
            authHeaderName: null,
            hasSecret: false,
            command: null,
            args: [],
            envKeys: [],
            lastSyncedAt: '2026-12-10T12:00:00Z',
            lastSyncError: null,
            tools: [
              {
                remoteName: 'send_invoice',
                toolName: 'mcp_billing_send_invoice',
                description: 'Sends an invoice',
                effect: 'Write',
                enabled: true,
                destructiveHint: true,
                downgradedFromDestructive: true,
              },
              {
                remoteName: 'delete_invoice',
                toolName: 'mcp_billing_delete_invoice',
                description: 'Deletes an invoice',
                effect: 'Destructive',
                enabled: true,
                destructiveHint: true,
                downgradedFromDestructive: false,
              },
            ],
          },
        ],
      },
    })

    // Card-level and tool-level downgraded-destructive warning badges render clearly
    expect(wrapper.get('[data-mcp-downgraded-summary]').text()).toContain('1 downgraded destructive')
    await wrapper.get('[data-mcp-tools-toggle="billing"]').trigger('click')
    expect(wrapper.get('[data-mcp-tool-row="billing:send_invoice"] [data-mcp-tool-downgraded]').text()).toContain('Downgraded: Destructive → Write')
    expect(wrapper.find('[data-mcp-tool-row="billing:delete_invoice"] [data-mcp-tool-downgraded]').exists()).toBe(false)

    // Trust field is visible outside collapsed Advanced options and blocks submit until chosen
    await wrapper.get('[data-add-mcp]').trigger('click')
    await flush()
    const body = new DOMWrapper(document.body)
    expect(body.find('[data-mcp-advanced] [data-mcp-trust]').exists()).toBe(false)
    expect(body.find('[data-mcp-trust]').exists()).toBe(true)

    await body.get('[data-mcp-name]').setValue('Acme')
    await body.get('[data-mcp-url]').setValue('https://mcp.acme.example/mcp')
    await flush()
    expect((body.get('[data-mcp-save]').element as HTMLButtonElement).disabled).toBe(true)

    await body.get('[data-mcp-form] form').trigger('submit.prevent')
    await flush()
    expect(body.get('[data-mcp-error]').text()).toContain('Choose a trust level before saving.')
  })
})
