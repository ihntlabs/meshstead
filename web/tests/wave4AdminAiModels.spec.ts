import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import ExternalMemoryCard from '@/features/admin/components/ExternalMemoryCard.vue'
import VoiceCard from '@/features/admin/components/VoiceCard.vue'
import AgentsPage from '@/features/admin/pages/AgentsPage.vue'
import CapabilitiesPage from '@/features/admin/pages/CapabilitiesPage.vue'
import ProvidersPage from '@/features/admin/pages/ProvidersPage.vue'
import RoomsAdminPage from '@/features/admin/pages/RoomsAdminPage.vue'
import { chooseOption, flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('@/shared/realtime/hub', () => ({
  createHub: vi.fn(() => ({
    start: vi.fn(async () => {}),
    join: vi.fn(async () => {}),
    leave: vi.fn(async () => {}),
    stop: vi.fn(async () => {}),
  })),
}))

const mounted: VueWrapper[] = []
function track<T extends VueWrapper>(w: T): T {
  mounted.push(w)
  return w
}

describe('Wave 4 — Admin AI, Capabilities, Providers, Agents & Rooms', () => {
  beforeEach(() => {
    Element.prototype.hasPointerCapture ??= () => false
    Element.prototype.releasePointerCapture ??= () => {}
    Element.prototype.scrollIntoView ??= () => {}
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    vi.spyOn(toast, 'error').mockImplementation(() => '')
  })

  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('CapabilitiesPage renders summary-first cards with zero live forms open on load and normalized Enabled/Off badges', async () => {
    stubApi({
      'GET /api/admin/search': { status: 200, body: { kind: 'brave', url: null, keySet: true, keyLast4: '1234' } },
      'GET /api/admin/gifs': { status: 200, body: { enabled: false, hasKey: false, keyLast4: null } },
      'GET /api/admin/voice': {
        status: 200,
        body: {
          sttEnabled: true,
          sttKind: 'browser',
          sttProvider: null,
          sttBaseUrl: null,
          sttKeySet: false,
          sttKeyLast4: null,
          sttModel: '',
          ttsEnabled: true,
          ttsKind: 'edge',
          ttsProvider: null,
          ttsBaseUrl: null,
          ttsKeySet: false,
          ttsKeyLast4: null,
          ttsModel: '',
          ttsVoice: 'en-US-AriaNeural',
          maxAudioBytes: 25 * 1024 * 1024,
          usingEnvDefaults: false,
          updatedAt: null,
        },
      },
      'GET /api/admin/image-gen': {
        status: 200,
        body: {
          kind: 'off',
          provider: null,
          url: null,
          model: null,
          defaultSize: '1024x1024',
          defaultQuality: 'auto',
          keySet: false,
          keyLast4: null,
          updatedAt: null,
          chatGptAvailable: false,
          usingChatGptDefault: false,
        },
      },
      'GET /api/admin/decision-classifier': {
        status: 200,
        body: {
          kind: 'off',
          provider: null,
          url: null,
          model: null,
          timeoutMs: 1500,
          confidenceThreshold: 0.75,
          triageOptionalTurns: true,
          routeModelComplexity: true,
          gateBackgroundLearners: true,
          keySet: false,
          keyLast4: null,
          updatedAt: null,
        },
      },
      'GET /api/admin/embeddings': { status: 200, body: { enabled: true, provider: 'ollama', model: 'nomic-embed-text', source: 'stored', updatedAt: null } },
      'GET /api/admin/provider-settings': { status: 200, body: [] },
      'GET /api/admin/memory-provider': {
        status: 200,
        body: {
          providerKind: 'None',
          baseUrl: null,
          bankPrefix: null,
          apiKeySet: false,
          apiKeyLast4: null,
          mode: 'Augment',
          timeoutSeconds: 3,
          updatedAt: null,
        },
      },
      'GET /api/admin/memory/reconciliation': { status: 200, body: { cron: '15 3 * * *', lastRun: null } },
    })

    const wrapper = track(
      mount(CapabilitiesPage, {
        global: {
          plugins: [queryPlugin(testQueryClient())],
          stubs: {
            AdminPage: { template: '<div><slot /></div>' },
            MemoryReconciliationCard: { template: '<div />' },
            RouterLink: { template: '<a><slot /></a>' },
          },
        },
        attachTo: document.body,
      }),
    )
    await vi.dynamicImportSettled()
    for (let i = 0; i < 4; i++) await flush()

    // Zero forms or password inputs mounted until the admin clicks Configure / Edit.
    expect(wrapper.findAll('form')).toHaveLength(0)
    expect(wrapper.findAll('input[type="password"]')).toHaveLength(0)

    const statuses = wrapper.findAll('[data-capability-status]').map((b) => b.text().trim())
    expect(statuses).toEqual(['Enabled', 'Off', 'Enabled', 'Off', 'Off', 'Enabled', 'Off'])
    expect(wrapper.get('[data-capability-card="search"] [data-capability-summary]').text()).toContain('Brave Search API')
    expect(wrapper.get('[data-capability-card="voice"] [data-capability-summary]').text()).toContain('Aria (US Female)')
  })

  it('VoiceCard eliminates duplicate Edge voice controls and only shows custom voice input when Custom voice ID is selected', async () => {
    stubApi({
      'GET /api/admin/voice': {
        status: 200,
        body: {
          sttEnabled: false,
          sttKind: 'browser',
          sttProvider: null,
          sttBaseUrl: null,
          sttKeySet: false,
          sttKeyLast4: null,
          sttModel: '',
          ttsEnabled: true,
          ttsKind: 'edge',
          ttsProvider: null,
          ttsBaseUrl: null,
          ttsKeySet: false,
          ttsKeyLast4: null,
          ttsModel: '',
          ttsVoice: 'en-US-AriaNeural',
          maxAudioBytes: 25 * 1024 * 1024,
          usingEnvDefaults: false,
          updatedAt: null,
        },
      },
      'GET /api/admin/provider-settings': { status: 200, body: [] },
    })

    const wrapper = track(
      mount(VoiceCard, {
        global: { plugins: [queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    await wrapper.get('[data-capability-configure]').trigger('click')
    await flush()

    // Preset selected: custom input is hidden (no duplicate dual input).
    expect(wrapper.find('#voice-edge-preset').exists()).toBe(true)
    expect(wrapper.find('#voice-tts-voice').exists()).toBe(false)

    // Selecting "Custom voice ID" reveals the custom voice input.
    await chooseOption(wrapper.get('#voice-edge-preset').element, 'Custom voice ID')
    await flush()
    expect(wrapper.find('#voice-tts-voice').exists()).toBe(true)
    expect(wrapper.get('#voice-tts-voice').attributes('autocorrect')).toBe('off')

    // Switching back to a preset hides the custom input again.
    await chooseOption(wrapper.get('#voice-edge-preset').element, 'Guy (US Male)')
    await flush()
    expect(wrapper.find('#voice-tts-voice').exists()).toBe(false)
  })

  it('ExternalMemoryCard shows summary state when connected and tucks protocol tool args & bank mappings under Advanced tool mapping', async () => {
    stubApi({
      'GET /api/admin/memory-provider': {
        status: 200,
        body: {
          providerKind: 'Hindsight',
          baseUrl: 'https://hindsight.example.com',
          bankPrefix: 'acme',
          apiKeySet: true,
          apiKeyLast4: '4321',
          mode: 'Augment',
          timeoutSeconds: 5,
          updatedAt: '2026-12-05T00:00:00Z',
        },
      },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/admin/rooms': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/groups': { status: 200, body: [] },
      'GET /api/admin/memory-provider/banks': { status: 200, body: { computedBanks: [] } },
    })

    const wrapper = track(
      mount(ExternalMemoryCard, {
        global: {
          plugins: [queryPlugin(testQueryClient())],
          stubs: { RouterLink: { template: '<a><slot /></a>' } },
        },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('form').exists()).toBe(false)
    expect(wrapper.get('[data-capability-status]').text()).toBe('Enabled')
    expect(wrapper.get('[data-capability-summary]').text()).toContain('https://hindsight.example.com')

    await wrapper.get('[data-capability-configure]').trigger('click')
    await flush()

    const details = wrapper.get('details[data-advanced-tool-mapping]').element as HTMLDetailsElement
    expect(details.open).toBe(false)
    expect(details.querySelector('#ext-memory-prefix')).not.toBeNull()
    expect(details.querySelector('#ext-memory-timeout')).not.toBeNull()
    expect(details.querySelector('#ext-mapping-bank-id')).not.toBeNull()
  })

  it('ProvidersPage leads with summary cards, collapses local discovery when providers exist, supports card-level Test, and tucks hosted Base URL under Advanced', async () => {
    const anthropic = {
      name: 'anthropic',
      kind: 'anthropic',
      baseUrl: null,
      source: 'stored',
      keySet: true,
      keyLast4: '9876',
      keyUnreadable: false,
    }
    const stub = stubApi({
      'GET /api/admin/provider-settings': { status: 200, body: [anthropic] },
      'POST /api/admin/providers/test': { status: 200, body: { ok: true, modelCount: 4, error: null } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = track(
      mount(ProvidersPage, {
        global: { plugins: [pinia, queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    // Does NOT auto-open edit mode when ≥ 1 provider is configured.
    expect(wrapper.find('[data-provider-editor]').exists()).toBe(false)
    expect(wrapper.find('[data-provider-card="anthropic"]').exists()).toBe(true)
    // Local discovery card is collapsed when ≥ 1 provider exists.
    expect(wrapper.find('[data-local-discovery-body]').exists()).toBe(false)

    // Card-level Test button works without opening edit mode.
    const testBtn = wrapper.get('[data-provider-card="anthropic"]').findAll('button').find((b) => b.text().trim() === 'Test')!
    await testBtn.trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(stub.calls).toContain('POST /api/admin/providers/test')
    expect(wrapper.get('[data-provider-card-test-result]').text()).toContain('Ok · 4 models')

    // Editing Anthropic resolves its preset cleanly (Test connection stays enabled even when baseUrl is null, and Slug/Base URL are tucked under Advanced).
    await wrapper.get('[data-provider-card="anthropic"] [data-edit-provider]').trigger('click')
    await flush()
    const advanced = wrapper.get('details[data-provider-advanced]').element as HTMLDetailsElement
    expect(advanced.open).toBe(false)
    expect(advanced.querySelector('#provider-base-url')).not.toBeNull()
    const editorTestBtn = wrapper.get('[data-provider-editor]').findAll('button').find((b) => b.text().trim() === 'Test connection')!
    expect(editorTestBtn.attributes('disabled')).toBeUndefined()
  })

  it('ProvidersPage auto-opens Add flow with hosted default preset and expanded local discovery when 0 providers exist', async () => {
    stubApi({
      'GET /api/admin/provider-settings': { status: 200, body: [] },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = track(
      mount(ProvidersPage, {
        global: { plugins: [pinia, queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('[data-provider-editor]').exists()).toBe(true)
    expect(wrapper.get('#provider-kind').text()).toBe('Anthropic')
    expect(wrapper.find('details[data-provider-advanced]').exists()).toBe(true)
    expect(wrapper.find('[data-local-discovery-body]').exists()).toBe(true)
  })

  it('AgentsPage collapses SoulTemplatePicker behind Browse persona templates and tucks secondary knobs under Advanced runtime', async () => {
    stubApi({
      'GET /api/agents': {
        status: 200,
        body: [
          {
            id: 'jules',
            displayName: 'Jules',
            role: 'Helper',
            soul: 'Be concise.',
            provider: 'anthropic',
            model: 'claude-sonnet-4-20250514',
            tools: ['read_file'],
            contextWindow: 64000,
            commandSeconds: 120,
            defaultReasoningEffort: 'Auto',
            memoryScope: 'Conversation',
          },
        ],
      },
      'GET /api/admin/providers': { status: 200, body: ['anthropic'] },
      'GET /api/admin/providers/anthropic/models': { status: 200, body: { models: ['claude-sonnet-4-20250514'] } },
      'GET /api/admin/tools': { status: 200, body: [{ name: 'read_file', description: 'Read a file.', effect: 'Read' }] },
      'GET /api/admin/soul-templates': {
        status: 200,
        body: [{ id: 'coder', title: 'Coder', summary: 'Writes code.', suggestedTools: [], soul: 'You code.' }],
      },
      'GET /api/agents/jules/platform-prompt': {
        status: 200,
        body: { nameLine: 'You are Jules.', blocks: [], tailExample: '', listeningExample: '' },
      },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/admin/sandbox': {
        status: 200,
        body: {
          configured: false,
          reachable: false,
          imagePresent: false,
          warnings: [],
          problem: null,
          network: { on: false, since: null, byName: null },
          machine: null,
        },
      },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = track(
      mount(AgentsPage, {
        global: { plugins: [pinia, queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    // Persona templates are hidden until Browse persona templates is clicked.
    expect(wrapper.find('[data-soul-templates-panel]').exists()).toBe(false)
    expect(wrapper.get('[data-browse-soul-templates]').text()).toContain('Browse persona templates')

    // Secondary runtime knobs live inside a collapsed <details> disclosure.
    const adv = wrapper.get('details[data-agent-advanced-runtime]').element as HTMLDetailsElement
    expect(adv.open).toBe(false)
    expect(adv.querySelector('#agent-context-window')).not.toBeNull()
    expect(adv.querySelector('#agent-command-seconds')).not.toBeNull()
    expect(adv.querySelector('#agent-reasoning-effort')).not.toBeNull()
    expect(adv.querySelector('#agent-tts-voice')).not.toBeNull()
    expect(adv.querySelector('[data-backups]')).not.toBeNull()
    expect(adv.querySelector('[data-containers]')).not.toBeNull()
    expect(adv.querySelector('[data-memory-scope]')).not.toBeNull()
  })

  it('RoomsAdminPage shows existing rooms first and opens New room creation in a viewport-safe Dialog', async () => {
    stubApi({
      'GET /api/admin/rooms': {
        status: 200,
        body: [
          {
            id: 'r1',
            name: 'Engineering',
            kind: 'Shared',
            people: ['p1'],
            agents: [],
            owner: 'p1',
            canManage: true,
            archivedAt: null,
            archivedBy: null,
          },
        ],
      },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Ada', role: 'Admin' }] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/groups': { status: 200, body: [] },
      'GET /api/rooms': { status: 200, body: [] },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = track(
      mount(RoomsAdminPage, {
        global: { plugins: [pinia, queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('[data-room="r1"]').exists()).toBe(true)
    expect(wrapper.find('form').exists()).toBe(false)

    await wrapper.get('[data-new-room]').trigger('click')
    await flush()

    const dialogEl = document.body.querySelector('[data-create-room-dialog]') as HTMLElement | null
    expect(dialogEl).not.toBeNull()
    expect(dialogEl!.className).toContain('max-h-[90dvh]')
    expect(dialogEl!.className).toContain('overflow-y-auto')
    expect(dialogEl!.querySelector('input#room-name')).not.toBeNull()
  })
})
