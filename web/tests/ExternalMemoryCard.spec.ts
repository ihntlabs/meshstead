import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import CapabilitiesPage from '@/features/admin/pages/CapabilitiesPage.vue'
import ExternalMemoryCard from '@/features/admin/components/ExternalMemoryCard.vue'
import { useSession } from '@/features/auth/store'
import MemorySkillsPage from '@/features/settings/pages/MemorySkillsPage.vue'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

const GET = 'GET /api/admin/memory-provider'
const PUT = 'PUT /api/admin/memory-provider'
const DELETE = 'DELETE /api/admin/memory-provider'
const TEST = 'POST /api/admin/memory-provider/test'

const noneView = {
  providerKind: 'None',
  baseUrl: null,
  bankPrefix: null,
  apiKeySet: false,
  apiKeyLast4: null,
  mode: 'Augment',
  timeoutSeconds: 3,
  updatedAt: null,
}

const hindsightView = {
  providerKind: 'Hindsight',
  baseUrl: 'https://hindsight.example.com',
  bankPrefix: 'acme',
  apiKeySet: true,
  apiKeyLast4: '7890',
  mode: 'ReplaceRecall',
  timeoutSeconds: 5,
  updatedAt: '2026-12-05T00:00:00Z',
}

async function settle() {
  await flush()
}

function pointerEvent(type: string, at = 0): Event {
  const e = new MouseEvent(type, { bubbles: true, cancelable: true, button: 0, clientX: at, clientY: at })
  Object.defineProperty(e, 'pointerType', { value: 'mouse' })
  return e
}

async function choose(wrapper: ReturnType<typeof mount>, triggerSelector: string, label: string) {
  const trigger = wrapper.get(triggerSelector).element
  trigger.dispatchEvent(pointerEvent('pointerdown'))
  await settle()
  const option = [...document.querySelectorAll<HTMLElement>('[role="option"]')].find((o) => o.textContent?.trim() === label)
  if (!option) throw new Error(`no option "${label}"`)
  document.dispatchEvent(pointerEvent('pointermove', 50))
  option.dispatchEvent(pointerEvent('pointerdown', 50))
  option.dispatchEvent(pointerEvent('pointerup', 50))
  await settle()
}

async function mountCard(view: unknown, routes: Parameters<typeof stubApi>[0] = {}) {
  const stub = stubApi({
    [GET]: { status: 200, body: view },
    [PUT]: { status: 204 },
    [DELETE]: { status: 204 },
    [TEST]: { status: 200, body: { configured: true, reachable: true, statusCode: 200, latencyMs: 42 } },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/admin/rooms': { status: 200, body: [] },
    'GET /api/admin/agents': { status: 200, body: [] },
    'GET /api/admin/groups': { status: 200, body: [] },
    'GET /api/admin/memory-provider/banks': { status: 200, body: { computedBanks: [] } },
    'GET /api/admin/mcp': {
      status: 200,
      body: [
        {
          id: 'mcp-1',
          slug: 'mem0',
          name: 'Mem0 Memory',
          transport: 'stdio',
          url: '',
          enabled: true,
          authKind: 'none',
          authHeaderName: null,
          command: 'npx',
          args: [],
          envKeys: [],
          plainEnv: {},
          tools: [
            {
              remoteName: 'search_memory',
              toolName: 'mcp_mem0_search_memory',
              description: 'Search memories',
              effect: 'Read',
            },
            {
              remoteName: 'add_memory',
              toolName: 'mcp_mem0_add_memory',
              description: 'Save memory',
              effect: 'Write',
            },
          ],
          lastSyncedAt: null,
          lastSyncError: null,
        },
      ],
    },
    ...routes,
  })
  const client = testQueryClient()
  const wrapper = mount(ExternalMemoryCard, {
    global: {
      plugins: [queryPlugin(client)],
      stubs: { RouterLink: { template: '<a><slot /></a>' } },
    },
    attachTo: document.body,
  })
  await settle()
  return { wrapper, client, ...stub }
}

const button = (wrapper: ReturnType<typeof mount>, label: string) =>
  wrapper.findAll('button').find((b) => b.text() === label)

describe('ExternalMemoryCard', () => {
  beforeEach(() => {
    Element.prototype.hasPointerCapture ??= () => false
    Element.prototype.scrollIntoView ??= () => {}
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    vi.spyOn(toast, 'error').mockImplementation(() => '')
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('loads existing config with masked key placeholder and never populates the input value', async () => {
    const { wrapper } = await mountCard(hindsightView)
    await wrapper.get('[data-capability-configure]').trigger('click')
    await settle()
    expect((wrapper.get('#ext-memory-url').element as HTMLInputElement).value).toBe('https://hindsight.example.com')
    expect((wrapper.get('#ext-memory-prefix').element as HTMLInputElement).value).toBe('acme')
    const keyEl = wrapper.get('#ext-memory-key').element as HTMLInputElement
    expect(keyEl.value).toBe('')
    expect(keyEl.placeholder).toBe('•••• 7890')
    expect((wrapper.get('#ext-memory-timeout').element as HTMLInputElement).value).toBe('5')
    wrapper.unmount()
  })

  it('saves Hindsight configuration with URL, bank prefix, key, mode, and timeout', async () => {
    const { wrapper, fetchMock } = await mountCard(noneView)
    await wrapper.get('[data-capability-configure]').trigger('click')
    await settle()
    await choose(wrapper, '#ext-memory-provider', 'Hindsight (native)')
    await wrapper.get('#ext-memory-url').setValue('https://hindsight.local:8888')
    await wrapper.get('#ext-memory-prefix').setValue('team-a')
    await wrapper.get('#ext-memory-key').setValue('secret-ext-key-123456')
    await choose(wrapper, '#ext-memory-mode', 'Replace recall (fallback on error)')
    await wrapper.get('#ext-memory-timeout').setValue('7')

    await wrapper.get('form').trigger('submit')
    await settle()

    const puts = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')
    expect(puts.length).toBe(1)
    expect(JSON.parse(puts[0]![1]!.body as string)).toEqual({
      providerKind: 'Hindsight',
      baseUrl: 'https://hindsight.local:8888',
      bankPrefix: 'team-a',
      apiKey: 'secret-ext-key-123456',
      mode: 'ReplaceRecall',
      timeoutSeconds: 7,
      isolatePrivateByAgent: false,
      bankMappings: [],
      mcpServerSlug: null,
      mcpRecallTool: null,
      mcpRecallQueryArg: null,
      mcpRetainTool: null,
      mcpRetainTextArg: null,
      mcpScopeArg: null,
      mcpForgetTool: null,
      mcpForgetIdArg: null,
    })
    expect(toast.success).toHaveBeenCalledWith('External memory provider saved.')
    wrapper.unmount()
  })

  it('shows 400 validation refusal inline', async () => {
    const { wrapper } = await mountCard(noneView, {
      [PUT]: { status: 400, body: { detail: 'Base URL must be a full http or https address.' } },
    })
    await wrapper.get('[data-capability-configure]').trigger('click')
    await settle()
    await choose(wrapper, '#ext-memory-provider', 'Hindsight (native)')
    await wrapper.get('#ext-memory-url').setValue('not-a-url')
    await wrapper.get('form').trigger('submit')
    await settle()
    await settle()

    expect(wrapper.get('[role="alert"]').text()).toContain('Base URL must be a full http or https address.')
    wrapper.unmount()
  })

  it('tests connection and displays reachable status and latency', async () => {
    const { wrapper, fetchMock } = await mountCard(hindsightView)
    await wrapper.get('[data-capability-configure]').trigger('click')
    await settle()
    await button(wrapper, 'Test connection')!.trigger('click')
    await settle()

    const posts = fetchMock.mock.calls.filter(([url, init]) => String(url).endsWith('/test') && init?.method === 'POST')
    expect(posts.length).toBe(1)
    const result = wrapper.get('[data-testid="ext-memory-test-result"]').text()
    expect(result).toContain('Reachable')
    expect(result).toContain('HTTP 200')
    expect(result).toContain('42 ms')
    wrapper.unmount()
  })

  it('deletes configuration when Remove is clicked', async () => {
    const { wrapper, fetchMock } = await mountCard(hindsightView)
    await button(wrapper, 'Remove')!.trigger('click')
    await settle()
    const confirmBtn = document.body.querySelector('[data-testid="confirm-remove-ext-memory"]') as HTMLButtonElement | null
    expect(confirmBtn).not.toBeNull()
    confirmBtn!.click()
    await settle()

    const deletes = fetchMock.mock.calls.filter(([, init]) => init?.method === 'DELETE')
    expect(deletes.length).toBe(1)
    expect(toast.success).toHaveBeenCalledWith('External memory provider removed.')
    wrapper.unmount()
  })

  it('configures an MCP server memory hook with auto-suggested tool and argument names', async () => {
    const { wrapper, fetchMock } = await mountCard(noneView)
    await wrapper.get('[data-capability-configure]').trigger('click')
    await settle()
    await choose(wrapper, '#ext-memory-provider', 'MCP server (plugin hook)')
    await settle()

    await choose(wrapper, '#ext-memory-mcp-server', 'Mem0 Memory (mem0)')
    await settle()

    expect((wrapper.get('#ext-memory-mcp-recall-arg').element as HTMLInputElement).value).toBe('query')
    expect((wrapper.get('#ext-memory-mcp-retain-arg').element as HTMLInputElement).value).toBe('content')
    expect(wrapper.find('[data-forget-unsupported-notice]').exists()).toBe(true)
    await wrapper.get('#ext-memory-mcp-scope-arg').setValue('user_id')

    await wrapper.get('form').trigger('submit')
    await settle()

    const puts = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')
    expect(puts.length).toBe(1)
    expect(JSON.parse(puts[0]![1]!.body as string)).toMatchObject({
      providerKind: 'Mcp',
      baseUrl: null,
      apiKey: null,
      mcpServerSlug: 'mem0',
      mcpRecallTool: 'search_memory',
      mcpRecallQueryArg: 'query',
      mcpRetainTool: 'add_memory',
      mcpRetainTextArg: 'content',
      mcpScopeArg: 'user_id',
    })
    wrapper.unmount()
  })
})

describe('External memory lives in Admin Capabilities (never in personal MemorySkillsPage)', () => {
  it('hides External memory from MemorySkillsPage for both Admin and Member, and renders it in CapabilitiesPage', async () => {
    setActivePinia(createPinia())
    const session = useSession()
    session.me = { personId: 'p1', name: 'Admin', role: 'Admin', orgId: 'o1', orgName: 'Org', hasPassword: true, hasPasskey: false } as never

    stubApi({
      'GET /api/memories': { status: 200, body: [] },
      'GET /api/memories/learned': { status: 200, body: [] },
      'GET /api/skills': { status: 200, body: [] },
      'GET /api/skills/unread': { status: 200, body: [] },
      'GET /api/admin/search': { status: 200, body: { kind: 'off', url: null, keySet: false, keyLast4: null } },
      'GET /api/admin/gif': { status: 200, body: { kind: 'off', keySet: false, keyLast4: null } },
      'GET /api/admin/voice': { status: 200, body: {} },
      'GET /api/admin/image-gen': { status: 200, body: { kind: 'off', provider: null, url: null, model: null, defaultSize: '1024x1024', defaultQuality: 'auto', keySet: false, keyLast4: null, updatedAt: null } },
      'GET /api/admin/decision-classifier': { status: 200, body: { kind: 'off', provider: null, url: null, model: null, timeoutMs: 1500, confidenceThreshold: 0.75, triageOptionalTurns: true, routeModelComplexity: true, gateBackgroundLearners: true, keySet: false, keyLast4: null, updatedAt: null } },
      'GET /api/admin/embeddings': { status: 200, body: { enabled: false, provider: null, model: null, source: 'off', updatedAt: null } },
      'GET /api/admin/memory/reconciliation': { status: 200, body: { cron: '15 3 * * *', lastRun: null } },
      [GET]: { status: 200, body: noneView },
    })

    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:all(.*)*', component: { template: '<div />' } }] })
    await router.push('/settings/memory')
    await router.isReady()

    const adminWrapper = mount(MemorySkillsPage, {
      global: {
        plugins: [queryPlugin(testQueryClient()), router],
        stubs: {
          AdminPage: { template: '<div><slot /></div>' },
          MemoriesPage: { template: '<div />' },
          SkillsPage: { template: '<div />' },
          KnowledgePage: { template: '<div />' },
        },
      },
    })
    await settle()
    expect(adminWrapper.text()).not.toContain('External memory')
    adminWrapper.unmount()

    session.me = { personId: 'p2', name: 'Member', role: 'Member', orgId: 'o1', orgName: 'Org', hasPassword: true, hasPasskey: false } as never
    const memberWrapper = mount(MemorySkillsPage, {
      global: {
        plugins: [queryPlugin(testQueryClient()), router],
        stubs: {
          AdminPage: { template: '<div><slot /></div>' },
          MemoriesPage: { template: '<div />' },
          SkillsPage: { template: '<div />' },
          KnowledgePage: { template: '<div />' },
        },
      },
    })
    await settle()
    expect(memberWrapper.text()).not.toContain('External memory')
    memberWrapper.unmount()

    const capWrapper = mount(CapabilitiesPage, {
      global: {
        plugins: [queryPlugin(testQueryClient()), router],
        stubs: {
          AdminPage: { template: '<div><slot /></div>' },
          SearchCard: { template: '<div />' },
          GifCard: { template: '<div />' },
          VoiceCard: { template: '<div />' },
          ImageGenCard: { template: '<div />' },
          EmbeddingsCard: { template: '<div id="embeddings" />' },
        },
      },
    })
    await vi.dynamicImportSettled()
    await settle()
    expect(capWrapper.text()).toContain('Memory & external providers')
    expect(capWrapper.text()).toContain('External memory provider')
    capWrapper.unmount()
  })
})

describe('ExternalMemoryCard isolation & bank mappings', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('renders isolation toggle, bank mappings with human names, and computed bank IDs with copy', async () => {
    const putPayloads: unknown[] = []
    const execCommand = vi.fn(() => true)
    Object.assign(document, { execCommand })

    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input)
        if (url.endsWith('/api/admin/memory-provider') && (!init?.method || init.method === 'GET')) {
          return new Response(
            JSON.stringify({
              providerKind: 'Hindsight',
              baseUrl: 'https://memory.example.com',
              bankPrefix: 'prod',
              apiKeySet: true,
              apiKeyLast4: '1234',
              mode: 'Augment',
              timeoutSeconds: 5,
              updatedAt: '2026-12-01T00:00:00Z',
              isolatePrivateByAgent: true,
              bankMappings: [
                {
                  id: 'm1',
                  targetKind: 'private',
                  targetId: 'p1',
                  agentId: 'jules',
                  bankId: 'legacy-alice-jules',
                  readOnly: true,
                },
              ],
            }),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.endsWith('/api/admin/memory-provider') && init?.method === 'PUT') {
          putPayloads.push(JSON.parse(String(init.body)))
          return new Response(null, { status: 204 })
        }
        if (url.endsWith('/api/people')) {
          return new Response(
            JSON.stringify([{ id: 'p1', displayName: 'Alice', role: 'Admin', disabledAt: null }]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.endsWith('/api/admin/rooms')) {
          return new Response(
            JSON.stringify([{ id: 'r1', name: 'Engineering', kind: 'Shared' }]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.endsWith('/api/agents')) {
          return new Response(
            JSON.stringify([{ id: 'jules', displayName: 'Jules' }]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.endsWith('/api/admin/memory-provider/banks')) {
          return new Response(
            JSON.stringify({
              isolatePrivateByAgent: true,
              computedBanks: [
                {
                  targetKind: 'private',
                  targetId: 'p1',
                  targetName: 'Alice',
                  agentId: 'jules',
                  agentName: 'Jules',
                  bankId: 'prod:org:1111:private:p1:agent:jules',
                },
              ],
              mappings: [],
            }),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        return new Response(JSON.stringify([]), { status: 200, headers: { 'content-type': 'application/json' } })
      }),
    )

    const wrapper = mount(ExternalMemoryCard, {
      global: {
        plugins: [queryPlugin(testQueryClient())],
      },
    })
    await flushPromises()
    await wrapper.get('[data-capability-configure]').trigger('click')
    await flushPromises()

    expect(wrapper.text()).toContain('Separate private memory banks per agent')
    expect(wrapper.text()).toContain('Alice')
    expect(wrapper.text()).toContain('Jules')
    expect(wrapper.text()).toContain('legacy-alice-jules')
    expect(wrapper.text()).toContain('Read-only')

    const bankInput = wrapper.get('#ext-mapping-bank-id')
    await bankInput.setValue('legacy-alice-shared')
    const addBtn = wrapper.findAll('button').find((b) => b.text().includes('Add mapping'))
    expect(addBtn).toBeDefined()
    await addBtn!.trigger('click')
    expect(wrapper.text()).toContain('legacy-alice-shared')

    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(putPayloads.length).toBe(1)
    expect((putPayloads[0] as { isolatePrivateByAgent: boolean }).isolatePrivateByAgent).toBe(true)
    expect((putPayloads[0] as { bankMappings: { bankId: string }[] }).bankMappings.map((m) => m.bankId)).toEqual([
      'legacy-alice-jules',
      'legacy-alice-shared',
    ])

    await wrapper.get('[data-capability-configure]').trigger('click')
    await flushPromises()

    const toggleBtn = wrapper.findAll('button').find((b) => b.text().includes('Computed bank IDs'))
    expect(toggleBtn).toBeDefined()
    await toggleBtn!.trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('prod:org:1111:private:p1:agent:jules')

    const copyBtn = wrapper.findAll('button').find((b) => b.text().includes('Copy'))
    expect(copyBtn).toBeDefined()
    await copyBtn!.trigger('click')
    await flushPromises()
    expect(execCommand).toHaveBeenCalledWith('copy')
    expect(copyBtn!.text()).toContain('Copied')

    expect(wrapper.find('#ext-mapping-exclude-private').exists()).toBe(false)
    await wrapper.get('#ext-mapping-readonly').trigger('click')
    await flushPromises()
    expect(wrapper.find('#ext-mapping-exclude-private').exists()).toBe(true)
    expect(wrapper.text()).toContain('Exclude private chat writes')
  })
})
