import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { queryPlugin, testQueryClient } from './helpers'

// Signing in makes the chat store open a hub connection; this spec is about a date, so the hub is a stand-in.
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => ({ start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) })) }))

describe('the archived banner reads the date in the viewer’s own time zone', () => {
  const zone = process.env.TZ
  afterEach(() => {
    // The suite pins UTC (vite config); put it back for whatever runs next in this worker.
    if (zone === undefined) delete process.env.TZ
    else process.env.TZ = zone
    vi.resetModules()
  })

  it('a_late_evening_in_utc_is_the_next_day_for_someone_in_auckland', { timeout: 30_000 }, async () => {
    // 20:00 UTC on the 11th is 09:00 on the 12th in Auckland (UTC+13 in November). The formatter is made when the banner is
    // loaded, so the zone is set before it is.
    process.env.TZ = 'Pacific/Auckland'
    vi.resetModules()
    const { default: ArchivedBanner } = await import('@/features/chat/components/ArchivedBanner.vue')
    const pinia = createPinia()
    setActivePinia(pinia)
    const room = { id: 'r1', kind: 'Shared' as const, name: 'Garden', agents: [], people: [], owner: null, canManage: false, archivedAt: '2026-11-11T20:00:00Z', archivedBy: null }

    const w = mount(ArchivedBanner, { props: { room }, global: { plugins: [pinia, queryPlugin(testQueryClient())] } })

    expect(w.text()).toContain('Archived by Someone on November 12. Read-only.')
    w.unmount()
  })
})
