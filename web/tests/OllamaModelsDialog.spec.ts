import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import type { ProviderSetting } from '@/features/admin/api'
import OllamaModelsDialog from '@/features/admin/components/OllamaModelsDialog.vue'
import {
  formatModelBytes,
  type InstalledOllamaModel,
  normalizeOllamaModelInput,
  ollamaModelsEquivalent,
  type OllamaCatalogView,
  type OllamaModelPull,
} from '@/features/admin/ollamaApi'
import ProvidersPage from '@/features/admin/pages/ProvidersPage.vue'
import { isOllamaCandidateProvider, presetFor } from '@/features/admin/providerPresets'
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

const ollamaProvider: ProviderSetting = {
  name: 'ollama',
  kind: 'openai-compatible',
  baseUrl: 'http://localhost:11434/v1',
  source: 'stored',
  keySet: false,
  keyLast4: null,
  keyUnreadable: false,
}

const ollamaGpuProvider: ProviderSetting = {
  name: 'ollama-gpu',
  kind: 'openai-compatible',
  baseUrl: 'http://192.168.1.50:11434/v1',
  source: 'config',
  keySet: false,
  keyLast4: null,
  keyUnreadable: false,
}

function makeModel(overrides: Partial<InstalledOllamaModel> = {}): InstalledOllamaModel {
  return {
    model: 'llama3.2:3b',
    sizeBytes: 2_019_393_189,
    digest: 'sha256:a80c4f17acd55265feec403c7aef86be0c25983ab279d83f3bcd3abbcb5b8b72',
    modifiedAt: '2026-12-01T10:00:00Z',
    family: 'llama',
    parameterSize: '3.2B',
    quantizationLevel: 'Q4_K_M',
    referencedByAgents: [],
    referencedByCapabilities: [],
    ...overrides,
  }
}

function makePull(overrides: Partial<OllamaModelPull> = {}): OllamaModelPull {
  return {
    id: 'pull-1',
    provider: 'ollama',
    model: 'qwen2.5-coder:7b',
    status: 'Running',
    phase: 'downloading sha256:abcd',
    currentDigest: 'sha256:abcdef1234567890',
    completedBytes: 2_000_000_000,
    totalBytes: 4_000_000_000,
    percent: 50,
    error: null,
    startedAt: '2026-12-10T10:00:00Z',
    updatedAt: '2026-12-10T10:00:05Z',
    completedAt: null,
    ...overrides,
  }
}

const mounted: VueWrapper[] = []
function track<T extends VueWrapper>(w: T): T {
  mounted.push(w)
  return w
}

function stubMatchMedia(finePointer: boolean) {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => ({
    matches: query.includes('pointer: fine') ? finePointer : false,
    media: query,
    onchange: null,
    addListener: vi.fn(),
    removeListener: vi.fn(),
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    dispatchEvent: vi.fn(),
  })))
}

describe('Ollama candidate helpers and formatting', () => {
  it('filters hosted presets, LM Studio, unreadable keys, and malformed URLs safely', () => {
    expect(isOllamaCandidateProvider(ollamaProvider)).toBe(true)
    expect(isOllamaCandidateProvider(ollamaGpuProvider)).toBe(true)
    expect(isOllamaCandidateProvider({
      ...ollamaProvider,
      name: 'proxy-ollama',
      baseUrl: 'https://ollama.example.lan/ollama/v1/',
    })).toBe(true)
    expect(isOllamaCandidateProvider({
      ...ollamaProvider,
      name: 'ollama-1234',
      baseUrl: 'http://192.168.1.9:1234/v1',
    })).toBe(true)
    expect(isOllamaCandidateProvider({
      ...ollamaProvider,
      name: 'ollama-1234',
      baseUrl: 'http://localhost:1234/v1',
    })).toBe(false)
    expect(isOllamaCandidateProvider({
      ...ollamaProvider,
      name: 'custom-1234',
      baseUrl: 'http://localhost:1234/ollama/v1',
    })).toBe(true)

    expect(isOllamaCandidateProvider({ ...ollamaProvider, kind: 'anthropic', baseUrl: 'https://api.anthropic.com' })).toBe(false)
    expect(isOllamaCandidateProvider({ ...ollamaProvider, keyUnreadable: true })).toBe(false)
    expect(isOllamaCandidateProvider({ ...ollamaProvider, baseUrl: null })).toBe(false)
    expect(isOllamaCandidateProvider({ ...ollamaProvider, baseUrl: 'not a url' })).toBe(false)
    expect(isOllamaCandidateProvider({ ...ollamaProvider, baseUrl: 'ftp://localhost:11434/v1' })).toBe(false)
    expect(isOllamaCandidateProvider({ ...ollamaProvider, baseUrl: 'https://API.OPENAI.COM/v1/' })).toBe(false)
    expect(isOllamaCandidateProvider({ ...ollamaProvider, baseUrl: 'https://api.deepseek.com/v1/custom' })).toBe(false)
    expect(isOllamaCandidateProvider({ ...ollamaProvider, name: 'lmstudio', baseUrl: 'http://localhost:1234/v1' })).toBe(false)
    expect(isOllamaCandidateProvider({ ...ollamaProvider, name: 'local-lm', baseUrl: 'http://192.168.1.9:1234/v1' })).toBe(false)

    expect(presetFor('https://API.OPENAI.COM/v1/')?.id).toBe('openai')
    expect(presetFor('not a url')).toBeNull()
  })

  it('formats decimal SI bytes and normalizes CLI prefixes deterministically', () => {
    expect(formatModelBytes(0)).toBe('0 B')
    expect(formatModelBytes(-5)).toBe('0 B')
    expect(formatModelBytes(Number.NaN)).toBe('0 B')
    expect(formatModelBytes(512)).toBe('512 B')
    expect(formatModelBytes(1_500)).toBe('1.5 KB')
    expect(formatModelBytes(4_200_000)).toBe('4.2 MB')
    expect(formatModelBytes(7_900_000_000)).toBe('7.9 GB')

    expect(normalizeOllamaModelInput('  ollama   pull  llama3.2:3b ')).toBe('llama3.2:3b')
    expect(normalizeOllamaModelInput('OLLAMA RUN nomic-embed-text')).toBe('nomic-embed-text')
    expect(ollamaModelsEquivalent('llama3.2', 'llama3.2:latest')).toBe(true)
    expect(ollamaModelsEquivalent('library/llama3.2', 'llama3.2:latest')).toBe(true)
    expect(ollamaModelsEquivalent('huggingface.co/bartowski/Llama-3.2-3B-GGUF:Q4_K_M', 'hf.co/bartowski/Llama-3.2-3B-GGUF:Q4_K_M')).toBe(true)
    expect(ollamaModelsEquivalent('HuggingFace.co/Owner/Repo:Q8_0', 'HF.CO/owner/repo:q8_0')).toBe(true)
    expect(ollamaModelsEquivalent('llama3.2:3b', 'llama3.2:7b')).toBe(false)
  })
})

describe('OllamaModelsDialog and ProvidersPage integration', () => {
  beforeEach(() => {
    Element.prototype.hasPointerCapture ??= () => false
    Element.prototype.releasePointerCapture ??= () => {}
    Element.prototype.scrollIntoView ??= () => {}
    stubMatchMedia(true)
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    vi.spyOn(toast, 'error').mockImplementation(() => '')
  })

  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.useRealTimers()
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('fires zero /ollama fetches on ProvidersPage mount and loads lazily when Models is clicked', async () => {
    const stub = stubApi({
      'GET /api/admin/provider-settings': {
        status: 200,
        body: [
          ollamaProvider,
          { ...ollamaProvider, name: 'openai', baseUrl: 'https://API.OPENAI.COM/v1/' },
        ],
      },
      'GET /api/admin/providers/ollama/ollama/models': {
        status: 200,
        body: { provider: 'ollama', status: 'Ok', models: [makeModel()], error: null } satisfies OllamaCatalogView,
      },
      'GET /api/admin/providers/ollama/ollama/pulls': {
        status: 200,
        body: [],
      },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = track(mount(ProvidersPage, {
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    }))
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('[data-provider-card="ollama"] [data-manage-ollama-models]').exists()).toBe(true)
    expect(wrapper.find('[data-provider-card="openai"] [data-manage-ollama-models]').exists()).toBe(false)
    expect(stub.calls.some((c) => c.includes('/ollama/'))).toBe(false)

    await wrapper.get('[data-provider-card="ollama"] [data-manage-ollama-models]').trigger('click')
    await vi.dynamicImportSettled()
    for (let i = 0; i < 6; i++) await flush()

    expect(stub.calls).toContain('GET /api/admin/providers/ollama/ollama/models')
    expect(stub.calls).toContain('GET /api/admin/providers/ollama/ollama/pulls')
    expect(document.body.textContent).toContain('llama3.2:3b')
  })

  it('refetches on reopen (staleTime: 0) and resets state on provider switch', async () => {
    const modelsCount = { ollama: 1, 'ollama-gpu': 1 }
    const stub = stubApi({
      get 'GET /api/admin/providers/ollama/ollama/models'() {
        return {
          status: 200,
          body: {
            provider: 'ollama',
            status: 'Ok',
            models: Array.from({ length: modelsCount.ollama }, (_, i) => makeModel({ model: `m-${i}:latest` })),
            error: null,
          },
        }
      },
      'GET /api/admin/providers/ollama/ollama/pulls': { status: 200, body: [] },
      'GET /api/admin/providers/ollama-gpu/ollama/models': {
        status: 200,
        body: { provider: 'ollama-gpu', status: 'Ok', models: [makeModel({ model: 'qwen2.5:14b' })], error: null },
      },
      'GET /api/admin/providers/ollama-gpu/ollama/pulls': { status: 200, body: [] },
    })

    const wrapper = track(mount(OllamaModelsDialog, {
      props: { provider: ollamaProvider, open: false },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    }))
    for (let i = 0; i < 3; i++) await flush()
    expect(stub.calls).toEqual([])

    await wrapper.setProps({ open: true })
    for (let i = 0; i < 5; i++) await flush()
    expect(stub.calls.filter((c) => c.includes('/ollama/ollama/models'))).toHaveLength(1)

    const input = document.body.querySelector('[data-ollama-pull-input]') as HTMLInputElement
    input.value = 'stale-input'
    input.dispatchEvent(new Event('input'))
    await flush()

    await wrapper.setProps({ open: false })
    await flush()
    modelsCount.ollama = 2
    await wrapper.setProps({ open: true })
    for (let i = 0; i < 5; i++) await flush()
    expect(stub.calls.filter((c) => c.includes('/ollama/ollama/models'))).toHaveLength(2)

    await wrapper.setProps({ provider: ollamaGpuProvider })
    for (let i = 0; i < 5; i++) await flush()
    expect((document.body.querySelector('[data-ollama-pull-input]') as HTMLInputElement).value).toBe('')
    expect(document.body.textContent).toContain('qwen2.5:14b')
  })

  it('starts pulls with CLI prefix stripped, polls on active pulls and errors, and invalidates shared models key once on completion', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval'] })
    let pullsResponse: OllamaModelPull[] = []
    let pullsShouldFail = false
    const client = testQueryClient()
    const invalidateSpy = vi.spyOn(client, 'invalidateQueries')

    const stub = stubApi({
      'GET /api/admin/providers/ollama/ollama/models': {
        status: 200,
        body: { provider: 'ollama', status: 'Ok', models: [], error: null },
      },
      get 'GET /api/admin/providers/ollama/ollama/pulls'() {
        if (pullsShouldFail) return { status: 500, body: { title: 'Temporary blip' } }
        return { status: 200, body: pullsResponse }
      },
      'POST /api/admin/providers/ollama/ollama/pulls': {
        status: 202,
        body: {
          id: 'pull-new',
          provider: 'ollama',
          model: 'qwen2.5-coder:7b',
          status: 'Queued',
          phase: 'Queued',
          startedAt: '2026-12-10T10:00:00Z',
          url: '/api/admin/providers/ollama/ollama/pulls',
        },
      },
    })

    track(mount(OllamaModelsDialog, {
      props: { provider: ollamaProvider, open: true },
      global: { plugins: [queryPlugin(client)] },
      attachTo: document.body,
    }))
    for (let i = 0; i < 5; i++) await flush()

    const input = document.body.querySelector('[data-ollama-pull-input]') as HTMLInputElement
    input.value = 'ollama pull qwen2.5-coder:7b'
    input.dispatchEvent(new Event('input'))
    await flush()

    pullsResponse = [makePull({ id: 'pull-new', status: 'Running', percent: 40 })]
    document.body.querySelector('[data-ollama-pull-form]')!.dispatchEvent(new Event('submit', { cancelable: true }))
    for (let i = 0; i < 6; i++) await flush()

    const postCall = stub.fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')
    expect(JSON.parse(postCall![1]!.body as string)).toEqual({ model: 'qwen2.5-coder:7b' })

    const bar = document.body.querySelector('[role="progressbar"]')!
    expect(bar.getAttribute('aria-valuemin')).toBe('0')
    expect(bar.getAttribute('aria-valuemax')).toBe('100')
    expect(bar.getAttribute('aria-valuenow')).toBe('40')

    // Error-state backoff polling continues at 2500ms while a pull is active.
    pullsShouldFail = true
    const callsBeforeError = stub.calls.filter((c) => c === 'GET /api/admin/providers/ollama/ollama/pulls').length
    await vi.advanceTimersByTimeAsync(1250)
    for (let i = 0; i < 5; i++) await flush()
    const callsAfterError = stub.calls.filter((c) => c === 'GET /api/admin/providers/ollama/ollama/pulls').length
    expect(callsAfterError).toBeGreaterThan(callsBeforeError)

    pullsShouldFail = false
    pullsResponse = [makePull({ id: 'pull-new', status: 'Succeeded', phase: 'Completed', percent: 100 })]
    invalidateSpy.mockClear()
    await vi.advanceTimersByTimeAsync(2600)
    for (let i = 0; i < 6; i++) await flush()

    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.providers.models('ollama') })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.providers.ollamaModels('ollama') })
    expect(toast.success).toHaveBeenCalledTimes(1)

    // Subsequent identical poll must not fire toast again.
    vi.mocked(toast.success).mockClear()
    await vi.advanceTimersByTimeAsync(3000)
    for (let i = 0; i < 4; i++) await flush()
    expect(toast.success).not.toHaveBeenCalled()
  })

  it('renders indeterminate progressbar without aria-valuenow and cancels active pulls on unreachable server', async () => {
    const stub = stubApi({
      'GET /api/admin/providers/ollama/ollama/models': {
        status: 200,
        body: { provider: 'ollama', status: 'Unreachable', models: [], error: 'Ollama did not respond within 10 seconds.' },
      },
      'GET /api/admin/providers/ollama/ollama/pulls': {
        status: 200,
        body: [makePull({ id: 'pull-stuck', status: 'Queued', phase: 'Queued', totalBytes: 0, completedBytes: 0, percent: null })],
      },
      'DELETE /api/admin/providers/ollama/ollama/pulls/pull-stuck': { status: 204 },
    })

    track(mount(OllamaModelsDialog, {
      props: { provider: ollamaProvider, open: true },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    }))
    for (let i = 0; i < 5; i++) await flush()

    expect(document.body.querySelector('[data-ollama-status-error]')?.textContent).toContain('did not respond within 10 seconds')
    expect(document.body.querySelector('[data-ollama-pull-form]')).toBeNull()

    const bar = document.body.querySelector('[role="progressbar"]')!
    expect(bar.hasAttribute('aria-valuenow')).toBe(false)
    expect(bar.hasAttribute('aria-valuemin')).toBe(false)
    expect(bar.hasAttribute('aria-valuemax')).toBe(false)

    ;(document.body.querySelector('[data-cancel-pull="pull-stuck"]') as HTMLButtonElement).click()
    for (let i = 0; i < 5; i++) await flush()
    expect(stub.calls).toContain('DELETE /api/admin/providers/ollama/ollama/pulls/pull-stuck')
  })

  it('renders NotOllama neutral notice without pull form', async () => {
    stubApi({
      'GET /api/admin/providers/ollama/ollama/models': {
        status: 200,
        body: {
          provider: 'ollama',
          status: 'NotOllama',
          models: [],
          error: 'This provider did not respond to the Ollama model API (/api/tags).',
        },
      },
      'GET /api/admin/providers/ollama/ollama/pulls': { status: 200, body: [] },
    })

    track(mount(OllamaModelsDialog, {
      props: { provider: ollamaProvider, open: true },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    }))
    for (let i = 0; i < 5; i++) await flush()

    expect(document.body.querySelector('[data-ollama-not-ollama]')?.textContent).toContain('/api/tags')
    expect(document.body.querySelector('[data-ollama-pull-form]')).toBeNull()
  })

  it('supports filtering at >= 5 models with filtered-empty Clear filter and ConfirmDialog blast radius', async () => {
    const models = [
      makeModel({
        model: 'llama3.2:latest',
        referencedByAgents: ['Jules'],
        referencedByCapabilities: ['Skill review model', 'Semantic embeddings'],
      }),
      makeModel({ model: 'qwen2.5:7b' }),
      makeModel({ model: 'mistral:7b' }),
      makeModel({ model: 'phi4:14b' }),
      makeModel({ model: 'gemma3:4b' }),
    ]
    const client = testQueryClient()
    const invalidateSpy = vi.spyOn(client, 'invalidateQueries')

    const stub = stubApi({
      'GET /api/admin/providers/ollama/ollama/models': {
        status: 200,
        body: { provider: 'ollama', status: 'Ok', models, error: null },
      },
      'GET /api/admin/providers/ollama/ollama/pulls': { status: 200, body: [] },
      'DELETE /api/admin/providers/ollama/ollama/models': { status: 204 },
    })

    track(mount(OllamaModelsDialog, {
      props: { provider: ollamaProvider, open: true },
      global: { plugins: [queryPlugin(client)] },
      attachTo: document.body,
    }))
    for (let i = 0; i < 5; i++) await flush()

    const filter = document.body.querySelector('[data-ollama-filter-input]') as HTMLInputElement
    expect(filter).not.toBeNull()
    filter.value = 'does-not-exist'
    filter.dispatchEvent(new Event('input'))
    await flush()

    expect(document.body.querySelector('[data-ollama-filtered-empty]')?.textContent).toContain('does-not-exist')
    ;(document.body.querySelector('[data-ollama-clear-filter]') as HTMLButtonElement).click()
    await flush()
    expect(document.body.querySelectorAll('[data-ollama-model-row]')).toHaveLength(5)

    // Remove button opens ConfirmDialog naming referencing agents and capabilities.
    ;(document.body.querySelector('[data-remove-ollama-model="llama3.2:latest"]') as HTMLButtonElement).click()
    for (let i = 0; i < 4; i++) await flush()

    const confirmDialogText = document.body.textContent ?? ''
    expect(confirmDialogText).toContain('Jules')
    expect(confirmDialogText).toContain('Skill review model')
    expect(confirmDialogText).toContain('Semantic embeddings')
    expect(confirmDialogText).toContain('Requests using this model will fail')

    ;(document.body.querySelector('[data-testid="confirm-remove-ollama-model"]') as HTMLButtonElement).click()
    for (let i = 0; i < 5; i++) await flush()
    expect(stub.calls).toContain('DELETE /api/admin/providers/ollama/ollama/models')
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.providers.models('ollama') })
  })

  it('prevents auto-focus on coarse pointer (touch) devices', async () => {
    stubMatchMedia(false)
    stubApi({
      'GET /api/admin/providers/ollama/ollama/models': {
        status: 200,
        body: { provider: 'ollama', status: 'Ok', models: [], error: null },
      },
      'GET /api/admin/providers/ollama/ollama/pulls': { status: 200, body: [] },
    })

    track(mount(OllamaModelsDialog, {
      props: { provider: ollamaProvider, open: true },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    }))
    for (let i = 0; i < 5; i++) await flush()

    const input = document.body.querySelector('[data-ollama-pull-input]') as HTMLInputElement
    expect(document.activeElement).not.toBe(input)
  })

  it('shows unreferenced ConfirmDialog copy without agent or capability warning', async () => {
    stubApi({
      'GET /api/admin/providers/ollama/ollama/models': {
        status: 200,
        body: { provider: 'ollama', status: 'Ok', models: [makeModel({ model: 'tinyllama:latest' })], error: null },
      },
      'GET /api/admin/providers/ollama/ollama/pulls': { status: 200, body: [] },
    })

    track(mount(OllamaModelsDialog, {
      props: { provider: ollamaProvider, open: true },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    }))
    for (let i = 0; i < 5; i++) await flush()

    ;(document.body.querySelector('[data-remove-ollama-model="tinyllama:latest"]') as HTMLButtonElement).click()
    for (let i = 0; i < 4; i++) await flush()

    const text = document.body.textContent ?? ''
    expect(text).toContain('You can pull it again later if needed.')
    expect(text).not.toContain('Requests using this model will fail')
  })

  it('retries failed pulls via POST and re-arms polling', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval'] })
    let pullsResponse: OllamaModelPull[] = [
      makePull({ id: 'pull-failed', model: 'mistral:7b', status: 'Failed', phase: 'Failed', error: 'Registry timeout' }),
    ]
    const stub = stubApi({
      'GET /api/admin/providers/ollama/ollama/models': {
        status: 200,
        body: { provider: 'ollama', status: 'Ok', models: [], error: null },
      },
      get 'GET /api/admin/providers/ollama/ollama/pulls'() {
        return { status: 200, body: pullsResponse }
      },
      'POST /api/admin/providers/ollama/ollama/pulls': {
        status: 202,
        body: {
          id: 'pull-retry',
          provider: 'ollama',
          model: 'mistral:7b',
          status: 'Queued',
          phase: 'Queued',
          startedAt: '2026-12-10T10:05:00Z',
          url: '/api/admin/providers/ollama/ollama/pulls',
        },
      },
    })

    track(mount(OllamaModelsDialog, {
      props: { provider: ollamaProvider, open: true },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    }))
    for (let i = 0; i < 5; i++) await flush()

    const callsBeforeRetry = stub.calls.filter((c) => c === 'GET /api/admin/providers/ollama/ollama/pulls').length
    ;(document.body.querySelector('[data-retry-pull="pull-failed"]') as HTMLButtonElement).click()
    for (let i = 0; i < 5; i++) await flush()

    const postCall = stub.fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')
    expect(JSON.parse(postCall![1]!.body as string)).toEqual({ model: 'mistral:7b' })

    pullsResponse = [makePull({ id: 'pull-retry', model: 'mistral:7b', status: 'Running', percent: 15 })]
    await vi.advanceTimersByTimeAsync(1300)
    for (let i = 0; i < 5; i++) await flush()
    expect(stub.calls.filter((c) => c === 'GET /api/admin/providers/ollama/ollama/pulls').length).toBeGreaterThan(callsBeforeRetry)
  })

  it('retains filter query across a models refetch', async () => {
    const models = [
      makeModel({ model: 'llama3.2:3b' }),
      makeModel({ model: 'qwen2.5:7b' }),
      makeModel({ model: 'mistral:7b' }),
      makeModel({ model: 'phi4:14b' }),
      makeModel({ model: 'gemma3:4b' }),
    ]
    stubApi({
      'GET /api/admin/providers/ollama/ollama/models': {
        status: 200,
        body: { provider: 'ollama', status: 'Ok', models, error: null },
      },
      'GET /api/admin/providers/ollama/ollama/pulls': { status: 200, body: [] },
    })

    track(mount(OllamaModelsDialog, {
      props: { provider: ollamaProvider, open: true },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    }))
    for (let i = 0; i < 5; i++) await flush()

    const filter = document.body.querySelector('[data-ollama-filter-input]') as HTMLInputElement
    filter.value = 'qwen'
    filter.dispatchEvent(new Event('input'))
    await flush()
    expect(document.body.querySelectorAll('[data-ollama-model-row]')).toHaveLength(1)

    ;(document.body.querySelector('[data-ollama-refresh]') as HTMLButtonElement).click()
    for (let i = 0; i < 5; i++) await flush()
    expect((document.body.querySelector('[data-ollama-filter-input]') as HTMLInputElement).value).toBe('qwen')
    expect(document.body.querySelectorAll('[data-ollama-model-row]')).toHaveLength(1)
  })

  it('keeps polling with backoff when initial GET /pulls fails and recovers', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval'] })
    let failInitial = true
    const stub = stubApi({
      'GET /api/admin/providers/ollama/ollama/models': {
        status: 200,
        body: { provider: 'ollama', status: 'Ok', models: [], error: null },
      },
      get 'GET /api/admin/providers/ollama/ollama/pulls'() {
        if (failInitial) return { status: 500, body: { title: 'Temporary outage' } }
        return { status: 200, body: [makePull({ id: 'pull-recovered', status: 'Running', percent: 30 })] }
      },
    })

    track(mount(OllamaModelsDialog, {
      props: { provider: ollamaProvider, open: true },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    }))
    for (let i = 0; i < 5; i++) await flush()

    expect(stub.calls.filter((c) => c === 'GET /api/admin/providers/ollama/ollama/pulls')).toHaveLength(1)
    failInitial = false
    await vi.advanceTimersByTimeAsync(2600)
    for (let i = 0; i < 5; i++) await flush()

    expect(stub.calls.filter((c) => c === 'GET /api/admin/providers/ollama/ollama/pulls').length).toBeGreaterThanOrEqual(2)
    expect(document.body.querySelector('[data-ollama-pull-row="pull-recovered"]')).not.toBeNull()
  })
})
