import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import UsagePage from '@/features/admin/pages/UsagePage.vue'
import { flush, queryPlugin, type Route, stubApi, stubApiDeferred, testQueryClient } from './helpers'

const jobRows = (jobsPaused: boolean) => ({ jobsPaused, dailyTokens: 100_000, jobs: [] })

/** One row of the admin's job table. The server sends no name: there is nothing here to show one from. */
const adminJob = (over: Record<string, unknown> = {}) => ({
  id: 'j1',
  owner: 'p1',
  ownerName: 'Member A',
  agent: 'helper',
  state: 'on',
  running: false,
  schedule: 'Mondays at 8:00 · America/New_York',
  timeZone: 'America/New_York',
  nextRunAt: '2030-12-02T13:00:00Z',
  last: { outcome: 'posted', ranAt: '2030-11-25T13:03:00Z', lateSeconds: 180 },
  tokensToday: 1200,
  canPause: true,
  ...over,
})

async function mountPage(rows: unknown, jobsPaused = false, put: Route = { status: 204 }, adminJobs: unknown[] = [], extra: Record<string, Route> = {}) {
  const stub = stubApi({
    'GET /api/admin/usage': { status: 200, body: rows },
    // The admin's switch for scheduled jobs reads the org's state from the jobs list.
    'GET /api/jobs': { status: 200, body: jobRows(jobsPaused) },
    'PUT /api/admin/jobs-paused': put,
    // Every job of the org, for the table under the switch.
    'GET /api/admin/jobs': { status: 200, body: adminJobs },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [{ id: 'helper', displayName: 'Helper', provider: 'echo', tools: [] }] },
    ...extra,
  } satisfies Record<string, Route>)
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(UsagePage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

/** Clicks the Pause button of the row for job `id`, and lets what it set going settle. */
async function pauseRow(wrapper: Awaited<ReturnType<typeof mountPage>>['wrapper'], id: string) {
  await wrapper.get(`[data-job-row="${id}"] [data-pause]`).trigger('click')
  for (let i = 0; i < 4; i++) await flush()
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
      'GET /api/admin/jobs': { status: 200, body: [] },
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
      'GET /api/admin/jobs': { status: 200, body: [] },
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
  it('the jobs card lists owner, agent, state, schedule, next run, last run and tokens today', async () => {
    const { wrapper } = await mountPage([], false, { status: 204 }, [
      adminJob(),
      adminJob({ id: 'j2', ownerName: 'Member B', state: 'paused', canPause: false, tokensToday: 0, last: null, nextRunAt: null }),
    ])

    const card = wrapper.get('[data-jobs-table]')
    expect(card.get('h3, [data-slot=card-title]').text()).toBe('Jobs')
    expect(card.text()).toContain('What a job does stays with its owner.')
    expect(card.findAll('thead th').map((c) => c.text())).toEqual(['Owner', 'Agent', 'State', 'Schedule', 'Next run', 'Last run', 'Tokens today', 'Pause'])
    const first = card.findAll('tbody tr')[0]!.findAll('td').map((c) => c.text())
    // The last-run line is the owner's card words: outcome, when it ran in the job's zone, how late.
    expect(first).toEqual([
      'Member A',
      'Helper',
      'On',
      'Mondays at 8:00 · America/New_York',
      'Mon, Dec 2, 8:00 AM EST',
      'Posted · Mon, Nov 25, 8:03 AM EST · 3 minutes late',
      '1,200',
      'Pause',
    ])
    const second = card.findAll('tbody tr')[1]!.findAll('td').map((c) => c.text())
    expect(second.slice(0, 3)).toEqual(['Member B', 'Helper', 'Paused'])
    expect(second[4]).toBe('—')
    expect(second[5]).toBe("It hasn't run yet.")
  })

  it('a job with a run under way says so', async () => {
    const { wrapper } = await mountPage([], false, { status: 204 }, [adminJob({ running: true })])

    const cells = wrapper.get('[data-job-row="j1"]').findAll('td').map((c) => c.text())
    expect(cells[2]).toBe('Running')
    expect(cells[4]).toBe('Running now.')
  })

  it('it has no column for a job\'s name', async () => {
    const { wrapper } = await mountPage([], false, { status: 204 }, [adminJob({ name: 'NAMEMARK', instruction: 'INSTRUCTIONMARK' })])

    const headers = wrapper.get('[data-jobs-table]').findAll('thead th').map((c) => c.text())
    expect(headers).not.toContain('Name')
    expect(headers).not.toContain('Job')
    // Whatever else a response carried, the table shows only its columns.
    expect(wrapper.get('[data-jobs-table]').text()).not.toContain('NAMEMARK')
    expect(wrapper.get('[data-jobs-table]').text()).not.toContain('INSTRUCTIONMARK')
  })

  it('it says so when there are no jobs', async () => {
    const { wrapper } = await mountPage([])

    const card = wrapper.get('[data-jobs-table]')
    expect(card.text()).toContain('No jobs yet.')
    expect(card.text()).toContain('When someone sets up a scheduled job, it is listed here.')
    expect(card.find('table').exists()).toBe(false)
  })

  it('a failed read of the jobs says so and offers to try again', async () => {
    const routes: Record<string, Route> = {
      'GET /api/admin/usage': { status: 200, body: [] },
      'GET /api/jobs': { status: 200, body: jobRows(false) },
      'GET /api/admin/jobs': { status: 500, body: { title: 'Broke.' } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    }
    const stub = stubApi(routes)
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(UsagePage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-jobs-error]').text()).toContain('The jobs could not be loaded.')
    expect(wrapper.find('[data-jobs-switch]').exists()).toBe(true)
    // The stub reads its table on every call: the second read succeeds.
    routes['GET /api/admin/jobs'] = { status: 200, body: [adminJob()] }
    await wrapper.get('[data-jobs-error] button').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(stub.calls.filter((c) => c === 'GET /api/admin/jobs')).toHaveLength(2)
    expect(wrapper.find('[data-jobs-error]').exists()).toBe(false)
    expect(wrapper.find('[data-job-row="j1"]').exists()).toBe(true)
  })

  it('turning the switch reads the jobs table again', async () => {
    const { wrapper, calls } = await mountPage([], false, { status: 204 }, [adminJob()])

    await wrapper.get('[data-jobs-switch] button[role=checkbox]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(calls.filter((c) => c === 'GET /api/admin/jobs')).toHaveLength(2)
  })
  it('a next run that has passed is worded as the owner\'s page words it, under both states of the switch', async () => {
    const past = adminJob({ nextRunAt: '2020-01-06T13:00:00Z' })

    const off = await mountPage([], false, { status: 204 }, [past])
    expect(off.wrapper.get('[data-job-row="j1"] [data-next]').text()).toBe('Due now.')
    off.wrapper.unmount()

    const on = await mountPage([], true, { status: 204 }, [past])
    expect(on.wrapper.get('[data-job-row="j1"] [data-next]').text()).toBe('Was due Mon, Jan 6, 8:00 AM EST. Runs once jobs are turned back on.')
    // A time that is still to come is only the time: the column is headed "Next run".
    on.wrapper.unmount()
    const coming = await mountPage([], true, { status: 204 }, [adminJob()])
    expect(coming.wrapper.get('[data-job-row="j1"] [data-next]').text()).toBe('Mon, Dec 2, 8:00 AM EST')
  })

  it('a failed re-read of the jobs says so and leaves the older list on screen', async () => {
    const routes: Record<string, Route> = {
      'GET /api/admin/usage': { status: 200, body: [] },
      'GET /api/jobs': { status: 200, body: jobRows(false) },
      'GET /api/admin/jobs': { status: 200, body: [adminJob()] },
      'PUT /api/admin/jobs-paused': { status: 204 },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    }
    stubApi(routes)
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(UsagePage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()
    expect(wrapper.find('[data-jobs-error]').exists()).toBe(false)

    // Turning the switch re-reads the table; that read fails.
    routes['GET /api/admin/jobs'] = { status: 500, body: { title: 'Broke.' } }
    await wrapper.get('[data-jobs-switch] button[role=checkbox]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-jobs-error]').text()).toContain('The jobs could not be loaded.')
    expect(wrapper.find('[data-job-row="j1"]').exists()).toBe(true)
  })

  it('pause sends the row\'s id and refreshes the list', async () => {
    const success = vi.spyOn(toast, 'success').mockImplementation(() => '')
    const { wrapper, calls } = await mountPage([], false, { status: 204 }, [adminJob(), adminJob({ id: 'j2', ownerName: 'Member B' })], {
      'POST /api/admin/jobs/j2/pause': { status: 204 },
    })

    const button = wrapper.get('[data-job-row="j2"] [data-pause]')
    expect(button.text()).toBe('Pause')
    expect(button.attributes('aria-label')).toBe('Pause this job of Member B')
    await pauseRow(wrapper, 'j2')

    expect(calls.filter((c) => c.startsWith('POST'))).toEqual(['POST /api/admin/jobs/j2/pause'])
    expect(success).toHaveBeenCalledWith('Paused.')
    expect(calls.filter((c) => c === 'GET /api/admin/jobs')).toHaveLength(2)
  })

  it('a pause that is under way disables the pause buttons until it is answered', async () => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    const { calls, release } = stubApiDeferred({
      'GET /api/admin/usage': { status: 200, body: [] },
      'GET /api/jobs': { status: 200, body: jobRows(false) },
      'GET /api/admin/jobs': { status: 200, body: [adminJob(), adminJob({ id: 'j2', ownerName: 'Member B' })] },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    }, 'POST /api/admin/jobs/j1/pause')
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(UsagePage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()
    expect(wrapper.get('[data-job-row="j1"] [data-pause]').attributes('disabled')).toBeUndefined()

    await pauseRow(wrapper, 'j1')
    expect(calls).toContain('POST /api/admin/jobs/j1/pause')
    expect(wrapper.get('[data-job-row="j1"] [data-pause]').attributes('disabled')).toBeDefined()
    expect(wrapper.get('[data-job-row="j2"] [data-pause]').attributes('disabled')).toBeDefined()

    release({ status: 204 })
    for (let i = 0; i < 4; i++) await flush()
    expect(wrapper.get('[data-job-row="j1"] [data-pause]').attributes('disabled')).toBeUndefined()
  })

  it('a long owner name is cut short, with all of it in its title', async () => {
    const long = 'Member B with a much longer display name than fits'
    const { wrapper } = await mountPage([], false, { status: 204 }, [adminJob({ ownerName: long })])

    const owner = wrapper.get('[data-job-row="j1"] [data-owner]')
    expect(owner.attributes('title')).toBe(long)
    expect(owner.classes()).toContain('truncate')
  })

  it('a paused or done job offers no pause', async () => {
    const { wrapper } = await mountPage([], false, { status: 204 }, [
      adminJob(),
      adminJob({ id: 'paused', state: 'paused', canPause: false }),
      adminJob({ id: 'done', state: 'done', canPause: false, nextRunAt: null }),
    ])

    expect(wrapper.find('[data-job-row="j1"] [data-pause]').exists()).toBe(true)
    expect(wrapper.find('[data-job-row="paused"] [data-pause]').exists()).toBe(false)
    expect(wrapper.find('[data-job-row="done"] [data-pause]').exists()).toBe(false)
  })

  it('a pause answered 409 says so and refreshes', async () => {
    const error = vi.spyOn(toast, 'error').mockImplementation(() => '')
    const { wrapper, calls } = await mountPage([], false, { status: 204 }, [adminJob()], {
      'POST /api/admin/jobs/j1/pause': { status: 409, body: { title: 'Conflict', status: 409, detail: 'This changed while it was being saved. Reload and try again.' } },
    })

    await pauseRow(wrapper, 'j1')

    expect(error).toHaveBeenCalledWith("It couldn't be paused just now: it may have just started a run, or already be paused. The list now shows where it stands.")
    expect(calls.filter((c) => c === 'GET /api/admin/jobs')).toHaveLength(2)
  })

  it('a pause answered 404 says so and refreshes', async () => {
    const error = vi.spyOn(toast, 'error').mockImplementation(() => '')
    const { wrapper, calls } = await mountPage([], false, { status: 204 }, [adminJob()], {
      'POST /api/admin/jobs/j1/pause': { status: 404, body: { title: 'Not Found', status: 404 } },
    })

    await pauseRow(wrapper, 'j1')

    expect(error).toHaveBeenCalledWith('That job is no longer there. The list has been updated.')
    expect(calls.filter((c) => c === 'GET /api/admin/jobs')).toHaveLength(2)
  })
})
