import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it } from 'vitest'
import ExtensionPacksSection from '@/features/admin/components/ExtensionPacksSection.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []

const catalogItem = {
  slug: 'linear',
  name: 'Linear',
  version: '1.0.0',
  description: 'Linear MCP + triage skill',
  author: 'Meshstead',
  homepage: 'https://linear.app/docs/mcp',
  category: 'Developer',
  installed: false,
  mcpServers: [
    {
      slug: 'linear',
      name: 'Linear',
      transport: 'http',
      url: 'https://mcp.linear.app/mcp',
      command: null,
      args: [],
      authKind: 'oauth',
      authHeaderName: null,
      secretEnvKeys: [],
      requiresAuthSecret: false,
      plainEnv: [],
      alreadyExists: false,
    },
  ],
  skills: [
    {
      name: 'linear-triage',
      description: 'Triage Linear issues',
      fileCount: 0,
      hasScripts: false,
      scriptPaths: [],
      dropped: [],
      alreadyExists: false,
    },
  ],
  capabilities: {
    hasStdioCommands: false,
    hasSkillScripts: false,
    networkHosts: ['mcp.linear.app'],
    requiredSecretKeys: [],
    scriptPaths: [],
  },
  warnings: [],
}

const installedPack = {
  slug: 'linear',
  name: 'Linear',
  version: '1.0.0',
  description: 'Linear MCP + triage skill',
  author: 'Meshstead',
  homepage: 'https://linear.app/docs/mcp',
  category: 'Developer',
  sourceKind: 'curated',
  enabled: true,
  mcpServerSlugs: ['linear'],
  toolCount: 4,
  mcpAppCount: 1,
  skillIds: ['11111111-1111-1111-1111-111111111111'],
  skillNames: ['linear-triage'],
  capabilities: catalogItem.capabilities,
  installedAt: '2026-12-16T12:00:00Z',
  updatedAt: '2026-12-16T12:00:00Z',
}

function mountSection(extra: Record<string, Route> = {}) {
  setActivePinia(createPinia())
  const client = testQueryClient()
  const stub = stubApi({
    'GET /api/admin/extension-packs': { status: 200, body: [] },
    'GET /api/admin/extension-packs/catalog': { status: 200, body: [catalogItem] },
    ...extra,
  })
  const wrapper = mount(ExtensionPacksSection, {
    global: { plugins: [queryPlugin(client)] },
    attachTo: document.body,
  })
  mounted.push(wrapper)
  return { wrapper, ...stub }
}

afterEach(() => {
  while (mounted.length) mounted.pop()!.unmount()
  document.body.innerHTML = ''
})

describe('ExtensionPacksSection', () => {
  it('renders empty state, previews and installs a curated pack, toggles enabled, and removes it', async () => {
    const packsRoute: Route = { status: 200, body: [] }
    const { wrapper, calls, fetchMock } = mountSection({
      'GET /api/admin/extension-packs': packsRoute,
      'POST /api/admin/extension-packs/preview': {
        status: 200,
        body: {
          ...catalogItem,
          sourceKind: 'curated',
          packAlreadyInstalled: false,
        },
      },
      'POST /api/admin/extension-packs/install': { status: 200, body: installedPack },
      'PUT /api/admin/extension-packs/linear/enabled': { status: 200, body: { ...installedPack, enabled: false } },
      'DELETE /api/admin/extension-packs/linear': { status: 204 },
    })
    const origImpl = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (input, init) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}`
      if (key === 'POST /api/admin/extension-packs/install') packsRoute.body = [installedPack]
      if (key === 'PUT /api/admin/extension-packs/linear/enabled') packsRoute.body = [{ ...installedPack, enabled: false }]
      if (key === 'DELETE /api/admin/extension-packs/linear') packsRoute.body = []
      return origImpl(input, init)
    })
    await flush()

    expect(wrapper.find('[data-extension-packs-empty]').exists()).toBe(true)

    await wrapper.get('[data-ext-open-install]').trigger('click')
    await flush()

    const catalogBtn = document.body.querySelector('[data-ext-catalog-item="linear"]') as HTMLButtonElement
    expect(catalogBtn).not.toBeNull()
    catalogBtn.click()
    await flush()

    expect(document.body.querySelector('[data-ext-preview]')).not.toBeNull()
    const installBtn = document.body.querySelector('[data-ext-confirm-install]') as HTMLButtonElement
    installBtn.click()
    await flush()

    expect(calls).toContain('POST /api/admin/extension-packs/install')
    expect(wrapper.find('[data-extension-pack="linear"]').exists()).toBe(true)
    expect(wrapper.text()).toContain('1 mcp-app')

    await wrapper.get('[data-extension-pack-toggle="linear"]').trigger('click')
    await flush()
    expect(calls).toContain('PUT /api/admin/extension-packs/linear/enabled')

    await wrapper.get('[data-extension-pack-remove="linear"]').trigger('click')
    await flush()
    const confirmDelete = document.body.querySelector('[data-testid="confirm-remove-extension-pack"]') as HTMLButtonElement
    expect(confirmDelete).not.toBeNull()
    confirmDelete.click()
    await flush()

    expect(calls).toContain('DELETE /api/admin/extension-packs/linear')
  })
})
