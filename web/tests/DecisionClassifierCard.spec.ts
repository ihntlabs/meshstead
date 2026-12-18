import { mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import DecisionClassifierCard from '@/features/admin/components/DecisionClassifierCard.vue'
import { chooseOption, flush, queryPlugin, stubApi, stubApiDeferred, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []
function track<T extends VueWrapper>(w: T): T {
  mounted.push(w)
  return w
}

describe('DecisionClassifierCard', () => {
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

  it('renders summary-first collapsed state, supports save & test, and confirms before turning off', async () => {
    const view = {
      kind: 'off',
      provider: null as string | null,
      url: null as string | null,
      model: null as string | null,
      timeoutMs: 1500,
      confidenceThreshold: 0.75,
      triageOptionalTurns: true,
      routeModelComplexity: true,
      gateBackgroundLearners: true,
      keySet: false,
      keyLast4: null as string | null,
      updatedAt: null as string | null,
    }

    const stub = stubApi({
      'GET /api/admin/decision-classifier': { status: 200, body: view },
      'GET /api/admin/provider-settings': {
        status: 200,
        body: [{ name: 'google', kind: 'gemini', baseUrl: 'https://generativelanguage.googleapis.com/v1beta', source: 'stored', keySet: true, keyLast4: '9876', keyUnreadable: false }],
      },
      'PUT /api/admin/decision-classifier': { status: 204 },
      'POST /api/admin/decision-classifier/test': {
        status: 200,
        body: { ok: true, statusCode: 200, latencyMs: 118, model: 'gemini-decision-2', sampleProbability: 0.94, sampleConfidence: 0.96, error: null },
      },
    })

    const wrapper = track(
      mount(DecisionClassifierCard, {
        global: { plugins: [queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('form').exists()).toBe(false)
    expect(wrapper.get('[data-capability-status]').text()).toBe('Off')

    await wrapper.get('[data-capability-configure]').trigger('click')
    await flush()

    await chooseOption(wrapper.get('button[role="combobox"]').element, 'Reuse configured Gemini provider')
    await flush()
    const advanced = wrapper.get('details[data-classifier-advanced]').element as HTMLDetailsElement
    expect(advanced.open).toBe(false)
    const combos = wrapper.findAll('button[role="combobox"]')
    await chooseOption(combos[1]!.element, 'google')
    await flush()

    const testBtn = wrapper.findAll('button').find((b) => b.text().trim() === 'Test')!
    await testBtn.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(stub.calls).toContain('POST /api/admin/decision-classifier/test')
    expect(wrapper.get('[data-decision-classifier-test-result]').text()).toContain('Connected (gemini-decision-2) in 118 ms')

    view.kind = 'gemini-provider'
    view.provider = 'google'
    view.model = 'gemini-decision-2'
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(stub.calls).toContain('PUT /api/admin/decision-classifier')
    expect(wrapper.get('[data-capability-status]').text()).toBe('Enabled')
    expect(wrapper.get('[data-capability-summary]').text()).toContain('Gemini (google)')

    // Turning off opens ConfirmDialog before issuing PUT off.
    const turnOffBtn = wrapper.findAll('button').find((b) => b.text().trim() === 'Turn off')!
    await turnOffBtn.trigger('click')
    await flush()

    view.kind = 'off'
    view.provider = null
    const confirmBtn = Array.from(document.body.querySelectorAll('[role="alertdialog"] button')).find((b) => b.textContent?.trim() === 'Turn off') as HTMLButtonElement
    confirmBtn.click()
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-capability-status]').text()).toBe('Off')
  })

  it('clears credentials/URL on service switch, discards stale in-flight test results, and discloses key deletion', async () => {
    const { release } = stubApiDeferred(
      {
        'GET /api/admin/decision-classifier': {
          status: 200,
          body: {
            kind: 'jev',
            provider: null,
            url: 'https://custom.jev.example/v1',
            model: 'jev-latest',
            timeoutMs: 1500,
            confidenceThreshold: 0.75,
            triageOptionalTurns: true,
            routeModelComplexity: true,
            gateBackgroundLearners: true,
            keySet: true,
            keyLast4: '4321',
            updatedAt: '2026-12-18T00:00:00Z',
          },
        },
        'GET /api/admin/provider-settings': { status: 200, body: [] },
      },
      'POST /api/admin/decision-classifier/test',
    )

    const wrapper = track(
      mount(DecisionClassifierCard, {
        global: { plugins: [queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    // Turning off when keySet is true discloses API key deletion in ConfirmDialog
    const turnOffBtn = wrapper.findAll('button').find((b) => b.text().trim() === 'Turn off')!
    await turnOffBtn.trigger('click')
    await flush()
    expect(document.body.querySelector('[role="alertdialog"]')?.textContent).toContain('deletes the stored API key')
    const cancelDialog = Array.from(document.body.querySelectorAll('[role="alertdialog"] button')).find((b) => b.textContent?.trim() === 'Cancel') as HTMLButtonElement
    cancelDialog.click()
    await flush()

    // Open Edit, start a test, then switch service before the test resolves -> clears URL/key and discards stale result
    await wrapper.get('[data-capability-configure]').trigger('click')
    await flush()

    const keyInput = wrapper.get('input[type="password"]')
    await keyInput.setValue('ts_temp_secret_123456')

    const testBtn = wrapper.findAll('button').find((b) => b.text().trim() === 'Test')!
    await testBtn.trigger('click')
    await flush()

    await chooseOption(wrapper.get('button[role="combobox"]').element, 'Google Gemini Decisions API (standalone key)')
    await flush()

    release({
      status: 200,
      body: { ok: true, statusCode: 200, latencyMs: 50, model: 'jev-latest', sampleProbability: 0.9, sampleConfidence: 0.9, error: null },
    })
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('[data-decision-classifier-test-result]').exists()).toBe(false)
    expect((wrapper.get('input[type="password"]').element as HTMLInputElement).value).toBe('')
    expect((wrapper.get('input[type="url"]').element as HTMLInputElement).value).toBe('')
  })
})
