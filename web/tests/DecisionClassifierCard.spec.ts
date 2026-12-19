import { mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import DecisionClassifierCard from '@/features/admin/components/DecisionClassifierCard.vue'
import { chooseOption, flush, queryPlugin, stubApi, stubApiDeferred, testQueryClient } from './helpers'

function makeRouter() {
  return createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:all(.*)*', component: { template: '<div />' } }],
  })
}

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
      autoAdjustReasoningEffort: true,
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

    const router = makeRouter()
    await router.push('/admin/agents?tab=capabilities')
    await router.isReady()

    const wrapper = track(
      mount(DecisionClassifierCard, {
        global: { plugins: [queryPlugin(testQueryClient()), router] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('form').exists()).toBe(false)
    expect(wrapper.get('[data-capability-status]').text()).toBe('Off')

    await wrapper.get('[data-capability-configure]').trigger('click')
    await flush()

    // Opening Configure from Off pre-selects the first configured Gemini provider
    expect(wrapper.find('form').exists()).toBe(true)
    const combos = wrapper.findAll('button[role="combobox"]')
    expect(combos[0]!.text()).toContain('Reuse configured Gemini provider')
    expect(combos[1]!.text()).toContain('google')
    const advanced = wrapper.get('details[data-classifier-advanced]').element as HTMLDetailsElement
    expect(advanced.open).toBe(false)

    const testBtn = wrapper.findAll('button').find((b) => b.text().trim() === 'Test')!
    await testBtn.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(stub.calls).toContain('POST /api/admin/decision-classifier/test')
    const testResultText = wrapper.get('[data-decision-classifier-test-result]').text()
    expect(testResultText).toBe('Connected (gemini-decision-2) in 118 ms.')
    expect(testResultText).not.toContain('p=')
    expect(testResultText).not.toContain('confidence=')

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
            autoAdjustReasoningEffort: true,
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

    const router = makeRouter()
    await router.push('/admin/agents?tab=capabilities')
    await router.isReady()

    const wrapper = track(
      mount(DecisionClassifierCard, {
        global: { plugins: [queryPlugin(testQueryClient()), router] },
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

    // Only one Turn off button exists (in the card header, never duplicated in the form footer)
    const turnOffButtons = wrapper.findAll('button').filter((b) => b.text().trim() === 'Turn off')
    expect(turnOffButtons).toHaveLength(1)
    expect(wrapper.get('form').findAll('button').filter((b) => b.text().trim() === 'Turn off')).toHaveLength(0)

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

  it('links to Providers and disables Save/Test when no Gemini provider is configured, and shows range hints', async () => {
    stubApi({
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
      'GET /api/admin/provider-settings': { status: 200, body: [] },
    })

    const router = makeRouter()
    await router.push('/admin/agents?tab=capabilities')
    await router.isReady()

    const wrapper = track(
      mount(DecisionClassifierCard, {
        global: { plugins: [queryPlugin(testQueryClient()), router] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    await wrapper.get('[data-capability-configure]').trigger('click')
    await flush()

    await chooseOption(wrapper.get('button[role="combobox"]').element, 'Reuse configured Gemini provider')
    await flush()

    const link = wrapper.get('[data-classifier-providers-link]')
    expect(link.attributes('href')).toBe('/admin/agents?tab=providers')
    expect(wrapper.get('button[type="submit"]').attributes('disabled')).toBeDefined()
    const testBtn = wrapper.findAll('button').find((b) => b.text().trim() === 'Test')!
    expect(testBtn.attributes('disabled')).toBeDefined()

    const text = wrapper.text()
    expect(text).toContain('250 to 10000 ms (default 1500).')
    expect(text).toContain('0.50 to 0.99 (default 0.75).')
  })

  it('toggles autoAdjustReasoningEffort and lazily loads recent decisions panel', async () => {
    const recentRows = [
      {
        id: 'd1',
        at: new Date(Date.now() - 120_000).toISOString(),
        purpose: 'complexity',
        provider: 'google',
        model: 'gemini-decision-2',
        succeeded: true,
        fault: null,
        verdict: 'complex',
        confidence: 0.92,
        latencyMs: 142,
      },
      {
        id: 'd2',
        at: new Date(Date.now() - 60_000).toISOString(),
        purpose: 'triage',
        provider: 'google',
        model: 'gemini-decision-2',
        succeeded: false,
        fault: 'Timeout',
        verdict: null,
        confidence: null,
        latencyMs: 1501,
      },
    ]

    const stub = stubApi({
      'GET /api/admin/decision-classifier': {
        status: 200,
        body: {
          kind: 'gemini-provider',
          provider: 'google',
          url: null,
          model: 'gemini-decision-2',
          timeoutMs: 1500,
          confidenceThreshold: 0.75,
          triageOptionalTurns: true,
          routeModelComplexity: true,
          autoAdjustReasoningEffort: true,
          gateBackgroundLearners: true,
          keySet: true,
          keyLast4: null,
          updatedAt: '2026-12-18T00:00:00Z',
        },
      },
      'GET /api/admin/provider-settings': {
        status: 200,
        body: [{ name: 'google', kind: 'gemini', baseUrl: null, source: 'stored', keySet: true, keyLast4: '1111', keyUnreadable: false }],
      },
      'GET /api/admin/decision-classifier/recent': { status: 200, body: recentRows },
      'PUT /api/admin/decision-classifier': { status: 204 },
    })

    const router = makeRouter()
    await router.push('/admin/agents?tab=capabilities')
    await router.isReady()

    const wrapper = track(
      mount(DecisionClassifierCard, {
        global: { plugins: [queryPlugin(testQueryClient()), router] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    // Not fetched until opened.
    expect(stub.calls).not.toContain('GET /api/admin/decision-classifier/recent')

    const details = wrapper.get('[data-recent-decisions]')
    ;(details.element as HTMLDetailsElement).open = true
    await details.trigger('toggle')
    for (let i = 0; i < 4; i++) await flush()

    expect(stub.calls).toContain('GET /api/admin/decision-classifier/recent')
    const rows = wrapper.findAll('[data-decision-row]')
    expect(rows).toHaveLength(2)
    expect(rows[0]!.text()).toContain('Pass')
    expect(rows[0]!.text()).toContain('complexity')
    expect(rows[0]!.text()).toContain('complex · 92%')
    expect(rows[0]!.text()).toContain('142 ms')
    expect(rows[1]!.text()).toContain('Fault')
    expect(rows[1]!.text()).toContain('Timeout')

    // Refresh refetches.
    await wrapper.get('[data-refresh-decisions]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(stub.calls.filter((c) => c === 'GET /api/admin/decision-classifier/recent').length).toBeGreaterThanOrEqual(2)

    // Toggle autoAdjustReasoningEffort off and verify PUT payload.
    await wrapper.get('[data-capability-configure]').trigger('click')
    await flush()
    await wrapper.get('[data-classifier-effort]').trigger('click')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const putCall = stub.fetchMock.mock.calls.find(([u, init]) => String(u).includes('/api/admin/decision-classifier') && init?.method === 'PUT')
    expect(JSON.parse(putCall![1]!.body as string).autoAdjustReasoningEffort).toBe(false)
  })
})
