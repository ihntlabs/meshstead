import { mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import MyUsageTab from '@/features/settings/components/MyUsageTab.vue'
import type { MyUsageSummary } from '@/features/settings/usageApi'
import { flush, queryPlugin, type Route, stubApi, stubApiDeferred, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []

function makeSummary(over: Partial<MyUsageSummary> = {}): MyUsageSummary {
  return {
    days: 30,
    todayUsd: 0.42,
    monthToDateUsd: 6.5,
    windowUsd: 8.25,
    totalCalls: 14,
    inputTokens: 100_000,
    outputTokens: 20_000,
    cachedInputTokens: 40_000,
    personalCap: {
      capUsd: 10,
      alertThresholdPercent: 80,
      currentUsd: 6.5,
      remainingUsd: 3.5,
      percentUsed: 65,
      tier: 'ok',
      enforced: false,
      resetsAtUtc: '2027-01-01T00:00:00Z',
    },
    orgCapBlocked: false,
    orgCapMessage: null,
    byModel: [
      {
        provider: 'anthropic',
        model: 'claude-sonnet-4',
        calls: 10,
        inputTokens: 80_000,
        outputTokens: 15_000,
        cachedInputTokens: 40_000,
        estimatedUsd: 7.5,
      },
      {
        provider: 'ollama',
        model: 'llama3.2',
        calls: 4,
        inputTokens: 20_000,
        outputTokens: 5_000,
        cachedInputTokens: 0,
        estimatedUsd: 0,
      },
    ],
    byDay: [
      {
        day: '2026-12-30',
        calls: 6,
        inputTokens: 50_000,
        outputTokens: 10_000,
        cachedInputTokens: 20_000,
        estimatedUsd: 4.1,
      },
    ],
    ...over,
  }
}

async function mountTab(url = '/settings/account?tab=usage', routes: Record<string, Route> = {}) {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
  await router.push(url)
  const stub = stubApi({
    'GET /api/me/usage': { status: 200, body: makeSummary() },
    ...routes,
  })
  const wrapper = mount(MyUsageTab, {
    global: { plugins: [router, queryPlugin(testQueryClient())] },
  })
  mounted.push(wrapper)
  await flush()
  await flush()
  return { wrapper, router, ...stub }
}

describe('MyUsageTab', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    vi.unstubAllGlobals()
  })

  it('shows loading skeleton while the usage query is pending', async () => {
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
    })
    await router.push('/settings/account?tab=usage')
    const { release } = stubApiDeferred({}, 'GET /api/me/usage')
    const wrapper = mount(MyUsageTab, {
      global: { plugins: [router, queryPlugin(testQueryClient())] },
    })
    mounted.push(wrapper)
    await flush()

    expect(wrapper.find('[data-my-usage-loading]').exists()).toBe(true)
    expect(wrapper.get('[data-my-usage-loading]').attributes('aria-busy')).toBe('true')

    release({ status: 200, body: makeSummary() })
    await flush()
    await flush()
    expect(wrapper.find('[data-my-usage-loading]').exists()).toBe(false)
    expect(wrapper.find('[data-my-cost-today]').exists()).toBe(true)
  })

  it('shows destructive error alert and retries on Try again', async () => {
    const routes: Record<string, Route> = {
      'GET /api/me/usage': { status: 500, body: { title: 'Could not read usage.' } },
    }
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
    })
    await router.push('/settings/account?tab=usage')
    const stub = stubApi(routes)
    const wrapper = mount(MyUsageTab, {
      global: { plugins: [router, queryPlugin(testQueryClient())] },
    })
    mounted.push(wrapper)
    await flush()
    await flush()

    const alert = wrapper.get('[data-my-usage-error]')
    expect(alert.text()).toContain('Could not read usage.')
    expect(wrapper.find('[data-my-usage-empty]').exists()).toBe(false)

    routes['GET /api/me/usage'] = { status: 200, body: makeSummary() }
    await alert.get('button').trigger('click')
    await flush()
    await flush()

    expect(stub.calls.filter((c) => c === 'GET /api/me/usage')).toHaveLength(2)
    expect(wrapper.find('[data-my-usage-error]').exists()).toBe(false)
    expect(wrapper.get('[data-my-cost-today]').text()).toBe('$0.42')
  })

  it('renders true-empty state when totalCalls is 0', async () => {
    const { wrapper } = await mountTab('/settings/account?tab=usage', {
      'GET /api/me/usage': {
        status: 200,
        body: makeSummary({ totalCalls: 0, inputTokens: 0, outputTokens: 0, cachedInputTokens: 0, byModel: [], byDay: [] }),
      },
    })

    expect(wrapper.get('[data-my-usage-empty]').text()).toContain('No model usage in the last 30 days')
    expect(wrapper.find('[data-my-usage-by-model]').exists()).toBe(false)
    expect(wrapper.find('[data-my-usage-by-day]').exists()).toBe(false)
  })

  it('renders KPIs and Wall-1-clean byModel and byDay tables inside overflow-safe containers', async () => {
    const { wrapper } = await mountTab()

    expect(wrapper.get('[data-my-cost-today]').text()).toBe('$0.42')
    expect(wrapper.get('[data-my-cost-mtd]').text()).toBe('$6.50')
    expect(wrapper.get('[data-my-cost-window]').text()).toBe('$8.25')
    expect(wrapper.get('[data-my-cache-rate]').text()).toBe('40%')

    const modelCard = wrapper.get('[data-my-usage-by-model]')
    const modelHeaders = modelCard.findAll('thead th').map((t) => t.text())
    expect(modelHeaders).toEqual(['Provider / Model', 'Calls', 'Input', 'Cached', 'Output', 'Est. USD'])
    expect(modelHeaders).not.toContain('Pricing')
    expect(modelCard.text()).not.toContain('rateSource')
    expect(modelCard.text()).not.toContain('override')
    expect(modelCard.get('[role="region"]').classes()).toEqual(
      expect.arrayContaining(['max-w-full', 'overflow-x-auto']),
    )

    const dayCard = wrapper.get('[data-my-usage-by-day]')
    expect(dayCard.findAll('thead th').map((t) => t.text())).toEqual([
      'Day (UTC)',
      'Calls',
      'Input',
      'Output',
      'Cached',
      'Est. USD',
    ])
    expect(dayCard.text()).toContain('2026-12-30')
    expect(dayCard.get('[role="region"]').classes()).toEqual(
      expect.arrayContaining(['max-w-full', 'overflow-x-auto']),
    )
  })

  it('initializes days from route.query.days and updates URL when switching windows', async () => {
    const { wrapper, router, fetchMock } = await mountTab('/settings/account?tab=usage&days=90')

    expect(fetchMock.mock.calls.some(([url]) => String(url).endsWith('/api/me/usage?days=90'))).toBe(true)
    expect(wrapper.get('[data-usage-days="90"]').attributes('aria-pressed')).toBe('true')
    expect(wrapper.get('[data-usage-days="7"]').classes()).toContain('pointer-coarse:min-h-11')

    await wrapper.get('[data-usage-days="7"]').trigger('click')
    await flush()
    await flush()
    expect(router.currentRoute.value.query).toEqual({ tab: 'usage', days: '7' })
    expect(fetchMock.mock.calls.some(([url]) => String(url).endsWith('/api/me/usage?days=7'))).toBe(true)

    await wrapper.get('[data-usage-days="30"]').trigger('click')
    await flush()
    await flush()
    expect(router.currentRoute.value.query).toEqual({ tab: 'usage' })
  })

  it('renders PersonalCapCard across none, ok, threshold, soft-exceeded, hard-exceeded, and orgCapBlocked states', async () => {
    const cases: { name: string; body: Partial<MyUsageSummary>; expectedBadge?: string; expectedText: string }[] = [
      {
        name: 'none',
        body: { personalCap: { capUsd: null, alertThresholdPercent: 80, currentUsd: 0, remainingUsd: null, percentUsed: null, tier: 'none', enforced: false, resetsAtUtc: '2027-01-01T00:00:00Z' } },
        expectedText: 'No per-member monthly cap is set for your account.',
      },
      {
        name: 'ok soft',
        body: { personalCap: { capUsd: 10, alertThresholdPercent: 80, currentUsd: 5, remainingUsd: 5, percentUsed: 50, tier: 'ok', enforced: false, resetsAtUtc: '2027-01-01T00:00:00Z' } },
        expectedBadge: 'Within budget',
        expectedText: '$5.00 used of $10.00',
      },
      {
        name: 'ok hard',
        body: { personalCap: { capUsd: 10, alertThresholdPercent: 80, currentUsd: 5, remainingUsd: 5, percentUsed: 50, tier: 'ok', enforced: true, resetsAtUtc: '2027-01-01T00:00:00Z' } },
        expectedBadge: 'Hard cap active',
        expectedText: 'Resets Jan 1, 2027 UTC',
      },
      {
        name: 'threshold',
        body: { personalCap: { capUsd: 10, alertThresholdPercent: 80, currentUsd: 8.5, remainingUsd: 1.5, percentUsed: 85, tier: 'threshold', enforced: false, resetsAtUtc: '2027-01-01T00:00:00Z' } },
        expectedBadge: 'Approaching cap (85%)',
        expectedText: '$8.50 used of $10.00',
      },
      {
        name: 'exceeded soft',
        body: { personalCap: { capUsd: 10, alertThresholdPercent: 80, currentUsd: 12, remainingUsd: 0, percentUsed: 120, tier: 'exceeded', enforced: false, resetsAtUtc: '2027-01-01T00:00:00Z' } },
        expectedBadge: 'Over soft cap · Alert only',
        expectedText: '$0.00 remaining',
      },
      {
        name: 'exceeded hard',
        body: { personalCap: { capUsd: 10, alertThresholdPercent: 80, currentUsd: 10, remainingUsd: 0, percentUsed: 100, tier: 'exceeded', enforced: true, resetsAtUtc: '2027-01-01T00:00:00Z' } },
        expectedBadge: 'Cap reached · Paid models paused',
        expectedText: 'Free local models (Ollama, LM Studio, localhost/LAN URLs) and linked ChatGPT accounts remain available.',
      },
    ]

    for (const c of cases) {
      const { wrapper } = await mountTab('/settings/account?tab=usage', {
        'GET /api/me/usage': { status: 200, body: makeSummary(c.body) },
      })
      const card = wrapper.get('[data-personal-cap-card]')
      if (c.expectedBadge) {
        expect(card.get('[data-personal-cap-badge]').text(), c.name).toBe(c.expectedBadge)
      } else {
        expect(card.find('[data-personal-cap-badge]').exists(), c.name).toBe(false)
      }
      expect(card.text(), c.name).toContain(c.expectedText)
      expect(wrapper.find('[data-org-cap-banner]').exists(), c.name).toBe(false)
    }

    const blocked = await mountTab('/settings/account?tab=usage', {
      'GET /api/me/usage': {
        status: 200,
        body: makeSummary({
          orgCapBlocked: true,
          orgCapMessage: "Paid models are paused because the organization's daily spend cap has been reached (resets at 00:00 UTC tomorrow). Free local models remain available.",
        }),
      },
    })
    expect(blocked.wrapper.get('[data-org-cap-banner]').text()).toContain("organization's daily spend cap has been reached")

    const blockedFallback = await mountTab('/settings/account?tab=usage', {
      'GET /api/me/usage': {
        status: 200,
        body: makeSummary({
          orgCapBlocked: true,
          orgCapMessage: null,
        }),
      },
    })
    expect(blockedFallback.wrapper.get('[data-org-cap-banner]').text()).toBe(
      'Paid models are paused because an organization spend cap has been reached. Free local models remain available.',
    )
  })
})
