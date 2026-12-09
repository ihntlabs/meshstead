import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import MemoryReconciliationCard from '@/features/admin/components/MemoryReconciliationCard.vue'

vi.mock('vue-sonner', () => ({
  toast: {
    info: vi.fn(),
    success: vi.fn(),
    error: vi.fn(),
  },
}))

describe('MemoryReconciliationCard', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('renders schedule, last run summary, and triggers Tidy now', async () => {
    let postCalls = 0
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input)
        if (url.endsWith('/api/admin/memory/reconciliation') && (!init?.method || init.method === 'GET')) {
          return new Response(
            JSON.stringify({
              scheduleName: 'memory-reconcile',
              cron: '15 3 * * *',
              lastRun: {
                lastRunAt: '2026-12-07T03:15:00Z',
                status: 'Succeeded',
                trigger: postCalls > 0 ? 'Manual' : 'Scheduled',
                notesDeduplicated: 3,
                learnedDeduplicated: 2,
                learnedSuperseded: 4,
                externalBanksConsolidated: 5,
                agentsProcessed: 2,
                error: null,
              },
            }),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.endsWith('/api/admin/memory/reconciliation/run') && init?.method === 'POST') {
          postCalls++
          return new Response(
            JSON.stringify({ queued: true, scheduledAt: '2026-12-07T12:00:00Z' }),
            { status: 202, headers: { 'content-type': 'application/json' } },
          )
        }
        return new Response(JSON.stringify({}), { status: 404 })
      }),
    )

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false } },
    })

    const wrapper = mount(MemoryReconciliationCard, {
      global: { plugins: [[VueQueryPlugin, { queryClient }]] },
    })

    await flushPromises()

    expect(wrapper.text()).toContain('Memory maintenance')
    expect(wrapper.text()).toContain('15 3 * * *')
    expect(wrapper.text()).toContain('Succeeded')
    expect(wrapper.text()).toContain('Scheduled')
    expect(wrapper.text()).toContain('Notes deduped:3')
    expect(wrapper.text()).toContain('Learned deduped:2')
    expect(wrapper.text()).toContain('Superseded:4')
    expect(wrapper.text()).toContain('Banks consolidated:5')

    const tidyBtn = wrapper.findAll('button').find((b) => b.text().includes('Run now'))
    expect(tidyBtn).toBeDefined()
    await tidyBtn!.trigger('click')
    await flushPromises()

    expect(postCalls).toBe(1)
    expect(wrapper.text()).toContain('Manual')
  })

  it('renders empty state when no run is recorded', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () =>
        new Response(
          JSON.stringify({
            scheduleName: 'memory-reconcile',
            cron: '15 3 * * *',
            lastRun: null,
          }),
          { status: 200, headers: { 'content-type': 'application/json' } },
        ),
      ),
    )

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false } },
    })

    const wrapper = mount(MemoryReconciliationCard, {
      global: { plugins: [[VueQueryPlugin, { queryClient }]] },
    })

    await flushPromises()

    expect(wrapper.text()).toContain('15 3 * * *')
    expect(wrapper.text()).toContain('No maintenance run recorded yet.')
  })
})
