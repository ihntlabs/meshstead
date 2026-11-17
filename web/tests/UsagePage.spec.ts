import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import UsagePage from '@/features/admin/pages/UsagePage.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

const jobRows = (jobsPaused: boolean) => ({ jobsPaused, dailyTokens: 100_000, jobs: [] })

async function mountPage(rows: unknown, jobsPaused = false, put: Route = { status: 204 }) {
  const stub = stubApi({
    'GET /api/admin/usage': { status: 200, body: rows },
    // The admin's switch for scheduled jobs reads the org's state from the jobs list.
    'GET /api/jobs': { status: 200, body: jobRows(jobsPaused) },
    'PUT /api/admin/jobs-paused': put,
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
  } satisfies Record<string, Route>)
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(UsagePage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

describe('UsagePage', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('shows_each_row_and_a_total', async () => {
    const { wrapper } = await mountPage([
      { day: '2026-11-10', agent: 'jules', provider: 'deepseek', model: 'deepseek-flash', calls: 3, inputTokens: 1200, outputTokens: 300, cachedInputTokens: 1000 },
      { day: '2026-11-09', agent: 'jules', provider: 'deepseek', model: 'deepseek-flash', calls: 2, inputTokens: 300, outputTokens: 50, cachedInputTokens: 0 },
    ])

    expect(wrapper.findAll('tr[data-row]')).toHaveLength(2)
    const first = wrapper.findAll('tr[data-row]')[0]!.text()
    expect(first).toContain('2026-11-10')
    expect(first).toContain('deepseek / deepseek-flash')
    expect(first).toContain('1,200')
    expect(wrapper.get('tr[data-total]').findAll('td').map((c) => c.text())).toEqual(['Total', '5', '1,500', '350', '1,000'])
  })

  it('says_so_when_there_is_nothing', async () => {
    const { wrapper } = await mountPage([])

    expect(wrapper.text()).toContain('No model calls in the last 30 days.')
    expect(wrapper.find('table').exists()).toBe(false)
  })

  it('a_failed_first_load_shows_why_and_no_empty_state', async () => {
    stubApi({
      'GET /api/admin/usage': { status: 500, body: { title: 'The counts could not be read.' } },
      'GET /api/jobs': { status: 200, body: jobRows(false) },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    } satisfies Record<string, Route>)
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(UsagePage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-error]').text()).toBe('The counts could not be read.')
    expect(wrapper.text()).not.toContain('No model calls in the last 30 days.')
  })
  it('the_jobs_switch_shows_the_orgs_state_and_a_change_is_saved_and_read_back', async () => {
    const { wrapper, calls, fetchMock } = await mountPage([])

    const card = wrapper.get('[data-jobs-switch]')
    expect(card.text()).toContain('Pause all scheduled jobs')
    expect(card.text()).toContain('While this is on, no job runs for anyone.')
    const box = card.get('button[role=checkbox]')
    expect(box.attributes('data-state')).toBe('unchecked')

    await box.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([input, init]) => init?.method === 'PUT' && String(input).endsWith('/api/admin/jobs-paused'))
    expect(JSON.parse(put![1]!.body as string)).toEqual({ paused: true })
    // Read again after the save, so the box shows what the server holds.
    expect(calls.filter((c) => c === 'GET /api/jobs')).toHaveLength(2)
  })

  it('the_jobs_switch_shows_on_when_jobs_are_paused_and_turns_them_back_on', async () => {
    const { wrapper, fetchMock } = await mountPage([], true)

    const box = wrapper.get('[data-jobs-switch] button[role=checkbox]')
    expect(box.attributes('data-state')).toBe('checked')

    await box.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([input, init]) => init?.method === 'PUT' && String(input).endsWith('/api/admin/jobs-paused'))
    expect(JSON.parse(put![1]!.body as string)).toEqual({ paused: false })
  })
  it('a_switch_save_that_lost_a_race_shows_the_servers_plain_sentence_and_nothing_internal', async () => {
    vi.spyOn(toast, 'error').mockImplementation(() => '')
    const { wrapper } = await mountPage([], false, {
      status: 409,
      body: { title: 'Conflict', status: 409, detail: 'This changed while it was being saved. Reload and try again.' },
    })

    await wrapper.get('[data-jobs-switch] button[role=checkbox]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(toast.error).toHaveBeenCalledWith('This changed while it was being saved. Reload and try again.')
  })

  it('a_failed_read_of_the_jobs_switch_says_so_and_offers_to_try_again', async () => {
    let attempts = 0
    const stub = stubApi({
      'GET /api/admin/usage': { status: 200, body: [] },
      'GET /api/jobs': { status: 500, body: { title: 'The jobs could not be read.' } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    } satisfies Record<string, Route>)
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(UsagePage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()

    // The switch does not vanish: its place says what happened, and the usage table is still there.
    expect(wrapper.find('[data-jobs-switch]').exists()).toBe(false)
    expect(wrapper.get('[data-jobs-switch-error]').text()).toContain('The setting for scheduled jobs could not be loaded.')
    expect(wrapper.text()).toContain('No model calls in the last 30 days.')

    const retry = wrapper.get('[data-jobs-switch-error] button')
    expect(retry.text()).toBe('Try again')
    await retry.trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    attempts = stub.calls.filter((c) => c === 'GET /api/jobs').length
    expect(attempts).toBe(2)
  })
})
