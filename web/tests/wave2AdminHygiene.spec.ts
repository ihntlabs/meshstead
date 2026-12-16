import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import AgentGroupsPicker from '@/features/admin/components/AgentGroupsPicker.vue'
import GifCard from '@/features/admin/components/GifCard.vue'
import VoiceCard from '@/features/admin/components/VoiceCard.vue'
import PeoplePage from '@/features/admin/pages/PeoplePage.vue'
import { flush, queryPlugin, stubApi, stubApiDeferred, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []

function track<T extends VueWrapper>(wrapper: T): T {
  mounted.push(wrapper)
  return wrapper
}

afterEach(() => {
  while (mounted.length) mounted.pop()!.unmount()
  document.body.innerHTML = ''
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('Wave 2 Admin Hygiene', () => {
  it('GifCard removes glass class, shows Skeleton while loading, alert on error, and toggles SecretInput', async () => {
    const { release } = stubApiDeferred({}, 'GET /api/admin/gifs')
    const loadingWrapper = track(
      mount(GifCard, {
        global: { plugins: [queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    await flush()

    expect(loadingWrapper.classes()).not.toContain('glass')
    expect(loadingWrapper.find('[aria-busy="true"]').exists()).toBe(true)

    release({ status: 200, body: { enabled: true, hasKey: true, keyLast4: '1234' } })
    for (let i = 0; i < 4; i++) await flush()

    await loadingWrapper.get('[data-capability-configure]').trigger('click')
    await flush()

    const keyInput = loadingWrapper.get('#klipy-app-key')
    expect(keyInput.attributes('type')).toBe('password')
    const toggle = loadingWrapper.get('[data-secret-toggle]')
    await toggle.trigger('click')
    expect(loadingWrapper.get('#klipy-app-key').attributes('type')).toBe('text')
    await toggle.trigger('click')
    expect(loadingWrapper.get('#klipy-app-key').attributes('type')).toBe('password')

    loadingWrapper.unmount()

    stubApi({ 'GET /api/admin/gifs': { status: 500, body: { title: 'Unavailable' } } })
    const errorWrapper = track(
      mount(GifCard, {
        global: { plugins: [queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()
    expect(errorWrapper.get('[data-error][role="alert"]').text()).toContain('Could not load KLIPY GIF settings.')
  })

  it('AgentGroupsPicker uses RadioGroup and Checkbox to manage access scope and groups', async () => {
    stubApi({
      'GET /api/groups': {
        status: 200,
        body: [
          { id: 'g-1', name: 'Engineering', slug: 'engineering', description: '', members: [], managers: [], externalClaim: null, createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z' },
          { id: 'g-2', name: 'Design', slug: 'design', description: '', members: [], managers: [], externalClaim: null, createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z' },
        ],
      },
    })

    const wrapper = track(
      mount(AgentGroupsPicker, {
        props: { modelValue: [] },
        global: { plugins: [queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    const radios = wrapper.findAll('button[role="radio"]')
    expect(radios).toHaveLength(2)
    expect(radios[0]!.attributes('aria-checked')).toBe('true')
    expect(radios[1]!.attributes('aria-checked')).toBe('false')

    await radios[1]!.trigger('click')
    await flush()

    const checkboxes = wrapper.findAll('button[role="checkbox"]')
    expect(checkboxes).toHaveLength(2)
    await checkboxes[0]!.trigger('click')
    await flush()

    expect(wrapper.emitted('update:modelValue')?.at(-1)).toEqual([['g-1']])
  })

  it('VoiceCard sets type="url" on base URL inputs and provides independent SecretInput toggles', async () => {
    stubApi({
      'GET /api/admin/voice': {
        status: 200,
        body: {
          sttEnabled: true,
          sttKind: 'openai-custom',
          sttProvider: null,
          sttBaseUrl: 'http://10.0.0.10:8000/v1',
          sttKeySet: true,
          sttKeyLast4: '1111',
          sttModel: 'whisper-1',
          ttsEnabled: true,
          ttsKind: 'openai-custom',
          ttsProvider: null,
          ttsBaseUrl: 'http://10.0.0.10:8880/v1',
          ttsKeySet: true,
          ttsKeyLast4: '2222',
          ttsModel: 'tts-1',
          ttsVoice: 'alloy',
          maxAudioBytes: 25 * 1024 * 1024,
          usingEnvDefaults: false,
        },
      },
      'GET /api/admin/providers/settings': { status: 200, body: [] },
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

    expect(wrapper.get('#voice-stt-baseurl').attributes('type')).toBe('url')
    expect(wrapper.get('#voice-tts-baseurl').attributes('type')).toBe('url')

    const toggles = wrapper.findAll('[data-secret-toggle]')
    expect(toggles).toHaveLength(2)
    await toggles[0]!.trigger('click')
    expect(wrapper.get('#voice-stt-apikey').attributes('type')).toBe('text')
    expect(wrapper.get('#voice-tts-apikey').attributes('type')).toBe('password')
  })

  it('PeoplePage gates deactivate behind ConfirmDialog with busy state', async () => {
    const { calls, release } = stubApiDeferred(
      {
        'GET /api/people': {
          status: 200,
          body: [{ id: 'p-1', displayName: 'Ada', role: 'Member', disabledAt: null }],
        },
        'GET /api/admin/sign-ins': { status: 200, body: [] },
        'GET /api/rooms': { status: 200, body: [] },
        'GET /api/agents': { status: 200, body: [] },
      },
      'POST /api/admin/people/p-1/deactivate',
    )

    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = track(
      mount(PeoplePage, {
        global: { plugins: [pinia, queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    const deactivateBtn = wrapper.findAll('button').find((b) => b.text().trim() === 'Deactivate')!
    await deactivateBtn.trigger('click')
    await flush()

    const confirmBtn = document.body.querySelector('[data-testid="confirm-deactivate-person"]') as HTMLButtonElement | null
    expect(confirmBtn).not.toBeNull()
    expect(document.body.textContent).toContain('Deactivate Ada?')

    confirmBtn!.click()
    await flush()

    expect(calls).toContain('POST /api/admin/people/p-1/deactivate')
    expect(confirmBtn!.disabled).toBe(true)
    expect(confirmBtn!.textContent?.trim()).toBe('Deactivating…')

    release({ status: 204 })
    for (let i = 0; i < 4; i++) await flush()
    expect(document.body.querySelector('[data-testid="confirm-deactivate-person"]')).toBeNull()
  })
})
