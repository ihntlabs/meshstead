import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { takePendingDraft } from '@/features/chat/lib/pendingDraft'
import type { Job, JobRows } from '@/features/settings/jobsApi'
import JobsPage from '@/features/settings/pages/JobsPage.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

const NOW = new Date('2030-11-27T12:00:00Z')

const job = (over: Partial<Job> = {}): Job => ({
  id: 'j1',
  name: 'Weekly summary',
  agent: 'helper',
  schedule: 'Mondays at 8:00 · America/New_York',
  timeZone: 'America/New_York',
  state: 'on',
  pausedWhy: null,
  running: false,
  nextRunAt: '2030-12-02T13:00:00Z',
  last: null,
  tokensToday: 0,
  canPause: true,
  canResume: false,
  resumeRefusal: null,
  canRunNow: true,
  notify: true,
  yolo: false,
  denyAndCarryOn: false,
  targetRoomId: null,
  targetRoomName: null,
  waitingForApprovalSince: null,
  waitingRoomId: null,
  waitingThreadId: null,
  ...over,
})

const rows = (jobs: Job[], over: Partial<JobRows> = {}): JobRows => ({ jobsPaused: false, dailyTokens: 100_000, jobs, ...over })

const mounted: VueWrapper[] = []

async function mountPage(data: JobRows, extra: Record<string, Route> = {}) {
  const stub = stubApi({
    'GET /api/jobs': { status: 200, body: data },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [{ id: 'helper', displayName: 'Helper', provider: 'echo', tools: [] }] },
    ...extra,
  } satisfies Record<string, Route>)
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push('/settings/jobs')
  const wrapper = mount(JobsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
  mounted.push(wrapper)
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, router, ...stub }
}

const rowOf = (wrapper: VueWrapper, id: string) => wrapper.get(`[data-job="${id}"]`)
const labels = (row: ReturnType<typeof rowOf>) => row.findAll('button').map((b) => b.text())
const dialog = () => document.querySelector('[role="dialog"]') as HTMLElement | null
const dialogButton = (label: string) => [...dialog()!.querySelectorAll('button')].find((b) => b.textContent?.trim() === label) as HTMLButtonElement

describe('JobsPage', () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(NOW)
  })
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.useRealTimers()
    vi.unstubAllGlobals()
  })

  it('jobs_page_shows_the_state_pill_and_actions', async () => {
    const { wrapper } = await mountPage(
      rows([
        job({ id: 'on', name: 'A on' }),
        job({ id: 'running', name: 'B running', running: true, canRunNow: false }),
        job({ id: 'paused', name: 'C paused', state: 'paused', pausedWhy: 'Paused on the Jobs page.', canPause: false, canResume: true, canRunNow: false }),
        // A paused one-shot whose time has passed: the server says it cannot be resumed, so there is no Resume.
        job({ id: 'spent', name: 'D spent', state: 'paused', pausedWhy: 'Paused on the Jobs page.', canPause: false, canResume: false, resumeRefusal: 'The server says why, in its own words.', canRunNow: false, schedule: 'Once, on 20 Nov 2030 at 8:00 · America/New_York' }),
        job({ id: 'done', name: 'E done', state: 'done', nextRunAt: null, canPause: false, canRunNow: false }),
      ]),
    )

    const pill = (id: string) => rowOf(wrapper, id).get('[data-pill]').text()
    expect(['on', 'running', 'paused', 'spent', 'done'].map(pill)).toEqual(['On', 'Running', 'Paused', 'Paused', 'Done'])

    expect(labels(rowOf(wrapper, 'on'))).toEqual(['Pause', 'Run now', 'Notify: On', 'Auto-approve: Off', 'On approval needed: Wait', 'Code-ship: Guarded', 'Details', 'Edit', 'Edit in chat', 'Delete'])
    expect(labels(rowOf(wrapper, 'running'))).toEqual(['Pause', 'Notify: On', 'Auto-approve: Off', 'On approval needed: Wait', 'Code-ship: Guarded', 'Details', 'Edit', 'Edit in chat', 'Delete'])
    expect(labels(rowOf(wrapper, 'paused'))).toEqual(['Resume', 'Notify: On', 'Auto-approve: Off', 'On approval needed: Wait', 'Code-ship: Guarded', 'Details', 'Edit', 'Edit in chat', 'Delete'])
    expect(labels(rowOf(wrapper, 'spent'))).toEqual(['Notify: On', 'Auto-approve: Off', 'On approval needed: Wait', 'Code-ship: Guarded', 'Details', 'Edit', 'Edit in chat', 'Delete'])
    expect(labels(rowOf(wrapper, 'done'))).toEqual(['Notify: On', 'Auto-approve: Off', 'On approval needed: Wait', 'Code-ship: Guarded', 'Details', 'Edit', 'Edit in chat', 'Delete'])

    const text = rowOf(wrapper, 'on').text()
    expect(text).toContain('Helper')
    expect(text).toContain('Mondays at 8:00 · America/New_York')
    expect(rowOf(wrapper, 'paused').text()).toContain('Paused on the Jobs page.')
    expect(rowOf(wrapper, 'done').text()).not.toContain('Next run')
    expect(rowOf(wrapper, 'running').get('[data-next]').text()).toBe('Running now.')
    // What cannot be resumed, and why, is the server's own sentence: the page holds none of its own.
    expect(rowOf(wrapper, 'spent').get('[data-next]').text()).toBe('The server says why, in its own words.')
    expect(rowOf(wrapper, 'paused').get('[data-next]').text()).toBe('Paused until resumed.')
  })

  it('shows_what_really_happened_on_the_last_run', async () => {
    const { wrapper } = await mountPage(
      rows(
        [
          job({ id: 'never', name: 'A never' }),
          job({ id: 'posted', name: 'B posted', last: { outcome: 'posted', ranAt: '2030-11-25T13:06:00Z', lateSeconds: 360, reason: null, roomId: 'room-1', threadId: 'thread-1', messageId: 'msg-1' }, tokensToday: 1234 }),
          job({ id: 'quiet', name: 'C quiet', last: { outcome: 'nothing-new', ranAt: '2030-11-27T11:30:00Z', lateSeconds: 0, reason: null } }),
          job({ id: 'failed', name: 'D failed', last: { outcome: 'failed', ranAt: '2030-11-27T11:30:00Z', lateSeconds: 60, reason: "The run didn't finish. The job runs again at its next time." } }),
          job({ id: 'budget', name: 'E budget', last: { outcome: 'over-budget', ranAt: '2030-11-27T11:30:00Z', lateSeconds: 0, reason: "It's over today's budget of 100,000 tokens, so this run was skipped." } }),
        ],
        { dailyTokens: 100_000 },
      ),
    )

    const last = (id: string) => rowOf(wrapper, id).get('[data-last]').text()
    expect(last('never')).toBe('Never run.')
    expect(last('posted')).toContain('Posted')
    expect(last('posted')).toContain('6 minutes late')
    expect(last('quiet')).toContain('Nothing new, so nothing was posted')
    expect(last('quiet')).not.toContain('late')
    expect(last('failed')).toContain('Failed')
    expect(last('failed')).toContain("The run didn't finish. The job runs again at its next time.")
    expect(last('failed')).not.toContain('late')
    expect(last('budget')).toContain('Skipped')
    expect(last('budget')).toContain("It's over today's budget of 100,000 tokens, so this run was skipped.")
    expect(rowOf(wrapper, 'posted').get('[data-tokens]').text()).toBe('1,234 of 100,000 tokens used today')
  })

  it('a_run_that_was_given_back_shows_on_with_the_time_it_was_due_and_says_why_it_waits', async () => {
    const dueEarlier = '2030-11-26T13:00:00Z'
    const paused = await mountPage(rows([job({ nextRunAt: dueEarlier, canRunNow: false })], { jobsPaused: true }))

    const banner = paused.wrapper.get('[data-jobs-paused]').text()
    expect(banner).toContain('Jobs are paused for everyone.')
    expect(banner).toContain('Nothing runs until an admin turns them back on.')
    const row = rowOf(paused.wrapper, 'j1')
    expect(row.get('[data-pill]').text()).toBe('On')
    expect(row.get('[data-next]').text()).toContain('Was due')
    expect(row.get('[data-next]').text()).toContain('Runs once jobs are turned back on.')
    expect(labels(row)).not.toContain('Run now')
    mounted.pop()!.unmount()

    // Control: with the switch off a job that is simply due says so, and there is no banner.
    const live = await mountPage(rows([job({ nextRunAt: dueEarlier })]))
    expect(live.wrapper.find('[data-jobs-paused]').exists()).toBe(false)
    expect(rowOf(live.wrapper, 'j1').get('[data-next]').text()).toContain('Due now')
    expect(labels(rowOf(live.wrapper, 'j1'))).toContain('Run now')
  })

  it('times_are_shown_in_the_zone_the_schedule_is_in_with_its_name', async () => {
    const { wrapper } = await mountPage(
      rows([
        job({ id: 'ny', name: 'A ny' }),
        job({ id: 'tokyo', name: 'B tokyo', timeZone: 'Asia/Tokyo', schedule: 'Every day at 22:00 · Asia/Tokyo', nextRunAt: '2030-12-02T13:00:00Z' }),
      ]),
    )

    // 13:00 UTC is 8:00 in New York and 22:00 in Tokyo: each next to its own schedule, whatever zone the viewer is in.
    expect(rowOf(wrapper, 'ny').get('[data-next]').text()).toContain('8:00 AM EST')
    expect(rowOf(wrapper, 'tokyo').get('[data-next]').text()).toContain('10:00 PM GMT+9')
  })

  it('a_zone_the_browser_does_not_know_still_shows_the_time_with_a_zone_name', async () => {
    const { wrapper } = await mountPage(rows([job({ id: 'mars', name: 'A mars', timeZone: 'Mars/Olympus', nextRunAt: '2030-12-02T13:00:00Z' })]))

    // The viewer's own zone, named, rather than a page that fails to draw.
    expect(rowOf(wrapper, 'mars').get('[data-next]').text()).toMatch(/^Next run: \w{3}, Dec 2, \d{1,2}:\d{2} [AP]M \S+$/)
  })

  it('each_button_names_its_job', async () => {
    const { wrapper } = await mountPage(rows([job({ name: 'Weekly summary' })]))

    expect(rowOf(wrapper, 'j1').findAll('button').map((b) => b.attributes('aria-label'))).toEqual([
      'Pause Weekly summary',
      'Run now Weekly summary',
      'Notify Weekly summary',
      'Auto-approve Weekly summary',
      'On approval needed Weekly summary',
      'Allow code ship Weekly summary',
      'Details Weekly summary',
      'Edit Weekly summary',
      'Edit in chat Weekly summary',
      'Delete Weekly summary',
    ])
  })

  it('says_so_when_there_are_no_jobs_and_what_to_do', async () => {
    const { wrapper } = await mountPage(rows([]))

    expect(wrapper.get('[data-empty]').text()).toContain('No jobs yet')
    expect(wrapper.get('[data-empty]').text()).toContain('Ask an agent to run a recurring task')
    expect(wrapper.findAll('[data-job]')).toHaveLength(0)
  })

  it('a job paused by an admin says so and offers resume', async () => {
    const { wrapper, calls } = await mountPage(
      rows([job({ state: 'paused', pausedWhy: 'Paused by an admin.', canPause: false, canResume: true, canRunNow: false })]),
      { 'POST /api/jobs/j1/resume': { status: 204 } },
    )

    expect(rowOf(wrapper, 'j1').get('[data-paused-why]').text()).toBe('Paused by an admin.')
    expect(labels(rowOf(wrapper, 'j1'))).toEqual(['Resume', 'Notify: On', 'Auto-approve: Off', 'On approval needed: Wait', 'Code-ship: Guarded', 'Details', 'Edit', 'Edit in chat', 'Delete'])
    await rowOf(wrapper, 'j1').findAll('button').find((b) => b.text() === 'Resume')!.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(calls.filter((c) => c.startsWith('POST'))).toEqual(['POST /api/jobs/j1/resume'])
  })

  it('pause_resume_and_run_now_call_their_routes_and_read_the_list_again', async () => {
    const { wrapper, calls } = await mountPage(
      rows([job({ id: 'on', name: 'A on' }), job({ id: 'off', name: 'B off', state: 'paused', canPause: false, canResume: true, canRunNow: false })]),
      {
        'POST /api/jobs/on/pause': { status: 204 },
        'POST /api/jobs/on/run': { status: 202, body: { jobId: 'on', url: '/api/jobs' } },
        'POST /api/jobs/off/resume': { status: 204 },
      },
    )

    const click = async (id: string, label: string) => {
      await rowOf(wrapper, id).findAll('button').find((b) => b.text() === label)!.trigger('click')
      for (let i = 0; i < 4; i++) await flush()
    }
    await click('on', 'Pause')
    await click('off', 'Resume')
    await click('on', 'Run now')

    expect(calls.filter((c) => c.startsWith('POST'))).toEqual(['POST /api/jobs/on/pause', 'POST /api/jobs/off/resume', 'POST /api/jobs/on/run'])
    expect(calls.filter((c) => c === 'GET /api/jobs')).toHaveLength(4)
  })

  it('a_refused_action_shows_the_servers_sentence_as_it_is_and_reads_the_list_again', async () => {
    const { wrapper, calls } = await mountPage(rows([job()]), {
      'POST /api/jobs/j1/run': { status: 409, body: { title: "It's already running." } },
    })

    await rowOf(wrapper, 'j1').findAll('button').find((b) => b.text() === 'Run now')!.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-error]').text()).toBe("It's already running.")
    expect(calls.filter((c) => c === 'GET /api/jobs')).toHaveLength(2)
  })

  it('a_lost_race_with_the_engine_is_a_plain_sentence_not_the_servers_internal_message', async () => {
    const { wrapper } = await mountPage(rows([job()]), {
      'POST /api/jobs/j1/pause': {
        status: 409,
        body: { title: 'Conflict', status: 409, detail: 'This changed while it was being saved. Reload and try again.' },
      },
    })

    await rowOf(wrapper, 'j1').findAll('button').find((b) => b.text() === 'Pause')!.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-error]').text()).toBe('This job was modified elsewhere. The list has been refreshed; try again.')
    expect(wrapper.get('[data-error]').text()).not.toContain('changed while it was being saved')
  })

  it('focus_goes_to_the_card_after_an_action_and_to_the_list_after_a_delete', async () => {
    const { wrapper } = await mountPage(rows([job({ id: 'on', name: 'A on' }), job({ id: 'two', name: 'B two' })]), {
      'POST /api/jobs/on/pause': { status: 204 },
      'DELETE /api/jobs/two': { status: 204 },
    })

    await rowOf(wrapper, 'on').findAll('button').find((b) => b.text() === 'Pause')!.trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(document.activeElement).toBe(rowOf(wrapper, 'on').element)

    await rowOf(wrapper, 'two').findAll('button').find((b) => b.text() === 'Delete')!.trigger('click')
    await flushPromises()
    dialogButton('Delete job').click()
    for (let i = 0; i < 4; i++) await flush()
    expect(document.activeElement).toBe(wrapper.get('[data-jobs-region]').element)
  })

  it('delete_asks_before_it_deletes', async () => {
    const { wrapper, calls } = await mountPage(rows([job()]), { 'DELETE /api/jobs/j1': { status: 204 } })

    await rowOf(wrapper, 'j1').findAll('button').find((b) => b.text() === 'Delete')!.trigger('click')
    await flushPromises()

    // The question is on screen, names the job, and nothing has been deleted.
    expect(dialog()).not.toBeNull()
    expect(dialog()!.textContent).toContain("Delete 'Weekly summary'?")
    expect(dialog()!.textContent).toContain('This cannot be undone. Active runs will finish before removal.')
    expect(calls.some((c) => c.startsWith('DELETE'))).toBe(false)

    // Cancel leaves it as it was.
    dialogButton('Cancel').click()
    await flushPromises()
    expect(dialog()).toBeNull()
    expect(calls.some((c) => c.startsWith('DELETE'))).toBe(false)

    // Asked again and confirmed, it is deleted and the list is read again.
    await rowOf(wrapper, 'j1').findAll('button').find((b) => b.text() === 'Delete')!.trigger('click')
    await flushPromises()
    dialogButton('Delete job').click()
    for (let i = 0; i < 4; i++) await flush()
    expect(calls.filter((c) => c.startsWith('DELETE'))).toEqual(['DELETE /api/jobs/j1'])
    expect(calls.filter((c) => c === 'GET /api/jobs')).toHaveLength(2)
  })

  it('edit_in_chat_opens_a_new_chat_in_the_private_room_with_the_start_of_the_sentence_typed', async () => {
    const { wrapper, router } = await mountPage(rows([job({ name: 'Weekly summary' })]), {
      'POST /api/agents/helper/private-room': { status: 200, body: { roomId: 'room-1' } },
    })

    await rowOf(wrapper, 'j1').findAll('button').find((b) => b.text() === 'Edit in chat')!.trigger('click')
    for (let i = 0; i < 6; i++) await flush()

    expect(router.currentRoute.value.fullPath).toBe('/rooms/room-1/new')
    expect(takePendingDraft('room-1')).toBe("Change the job 'Weekly summary': ")
    // It is handed over once, and only to its own room.
    expect(takePendingDraft('room-1')).toBeNull()
  })

  it('a_failed_first_load_shows_why_and_no_empty_state', async () => {
    stubApi({
      'GET /api/jobs': { status: 403, body: { title: 'Forbidden' } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push('/settings/jobs')
    const wrapper = mount(JobsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-error]').text()).toBe('Forbidden')
    expect(wrapper.find('[data-empty]').exists()).toBe(false)
  })

  it('toggles_notify_and_shows_waiting_for_approval_link', async () => {
    const { wrapper, calls } = await mountPage(
      rows([
        job({
          id: 'w1',
          notify: true,
          waitingForApprovalSince: '2030-11-27T11:30:00Z',
          waitingRoomId: 'r1',
          waitingThreadId: 't1',
        }),
      ]),
      { 'PUT /api/jobs/w1/notify': { status: 204 } },
    )

    const row = rowOf(wrapper, 'w1')
    const waiting = row.get('[data-waiting-approval]')
    expect(waiting.text()).toContain('Waiting for you since')
    expect(waiting.get('a').attributes('href')).toBe('/rooms/r1/threads/t1')

    await row.get('[data-notify]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('PUT /api/jobs/w1/notify')
  })

  it('toggles_job_yolo_with_confirm_dialog_and_shows_yolo_pill', async () => {
    const getJobsRoute: Route = { status: 200, body: rows([job({ id: 'y1', name: 'Nightly', yolo: false })]) }
    const { wrapper, calls } = await mountPage(
      rows([job({ id: 'y1', name: 'Nightly', yolo: false })]),
      {
        'GET /api/jobs': getJobsRoute,
        'PUT /api/jobs/y1/yolo': { status: 204 },
      },
    )

    expect(rowOf(wrapper, 'y1').find('[data-yolo-pill]').exists()).toBe(false)
    await rowOf(wrapper, 'y1').get('[data-yolo]').trigger('click')
    await flushPromises()
    expect(dialog()!.textContent).toContain("Enable auto-approve for 'Nightly'?")
    expect(calls.some((c) => c.startsWith('PUT'))).toBe(false)

    getJobsRoute.body = rows([job({ id: 'y1', name: 'Nightly', yolo: true })])
    dialogButton('Enable auto-approve').click()
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('PUT /api/jobs/y1/yolo')
    expect(rowOf(wrapper, 'y1').get('[data-yolo-pill]').text()).toBe('Auto-approve')
    expect(rowOf(wrapper, 'y1').get('[data-yolo]').text()).toBe('Auto-approve: On')

    // Turning off goes straight through without a dialog.
    getJobsRoute.body = rows([job({ id: 'y1', name: 'Nightly', yolo: false })])
    await rowOf(wrapper, 'y1').get('[data-yolo]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(dialog()).toBeNull()
    expect(rowOf(wrapper, 'y1').find('[data-yolo-pill]').exists()).toBe(false)
    expect(rowOf(wrapper, 'y1').get('[data-yolo]').text()).toBe('Auto-approve: Off')
  })

  it('configures_job_secrets_and_shows_bound_secret_badges', async () => {
    const savedSecrets = {
      keyConfigured: true,
      secrets: [
        { name: 'PAPERLESS_TOKEN', kind: 'token', description: 'Paperless API', username: null, envVars: ['PAPERLESS_TOKEN'], updatedAt: '2026-12-03T12:00:00Z' },
        { name: 'NAS_LOGIN', kind: 'login', description: 'NAS account', username: 'jeff', envVars: ['NAS_LOGIN_USERNAME', 'NAS_LOGIN_PASSWORD'], updatedAt: '2026-12-03T12:00:00Z' },
      ],
    }
    const getJobsRoute: Route = { status: 200, body: rows([job({ id: 's1', name: 'Sweep receipts', secrets: [] })]) }
    const { wrapper, fetchMock } = await mountPage(rows([job({ id: 's1', name: 'Sweep receipts', secrets: [] })]), {
      'GET /api/jobs': getJobsRoute,
      'GET /api/me/secrets': { status: 200, body: savedSecrets },
      'PUT /api/jobs/s1/secrets': { status: 204 },
    })

    expect(rowOf(wrapper, 's1').findAll('[data-job-secret-pill]')).toHaveLength(0)
    await rowOf(wrapper, 's1').get('[data-job-secrets]').trigger('click')
    await flushPromises()

    const checkbox = dialog()!.querySelector<HTMLInputElement>('[data-job-secret-option="PAPERLESS_TOKEN"]')!
    checkbox.checked = true
    checkbox.dispatchEvent(new Event('change'))
    await flushPromises()

    getJobsRoute.body = rows([job({ id: 's1', name: 'Sweep receipts', secrets: ['PAPERLESS_TOKEN'] })])
    dialogButton('Save secrets').click()
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/jobs/s1/secrets'))
    expect(put).toBeDefined()
    expect(JSON.parse(put![1]!.body as string)).toEqual({ secrets: ['PAPERLESS_TOKEN'] })
    expect(rowOf(wrapper, 's1').findAll('[data-job-secret-pill]').map((b) => b.text())).toEqual(['PAPERLESS_TOKEN'])
  })

  it('toggles_deny_and_carry_on_and_shows_shared_room_badge_without_secrets_button', async () => {
    const savedSecrets = {
      keyConfigured: true,
      secrets: [
        { name: 'PAPERLESS_TOKEN', kind: 'token', description: 'Paperless API', username: null, envVars: ['PAPERLESS_TOKEN'], updatedAt: '2026-12-03T12:00:00Z' },
      ],
    }
    const getJobsRoute: Route = {
      status: 200,
      body: rows([
        job({ id: 'sr1', name: 'Morning team brief', targetRoomId: 'room-shared', targetRoomName: 'Ops Team', denyAndCarryOn: false }),
      ]),
    }
    const { wrapper, fetchMock } = await mountPage(getJobsRoute.body as JobRows, {
      'GET /api/jobs': getJobsRoute,
      'GET /api/me/secrets': { status: 200, body: savedSecrets },
      'PUT /api/jobs/sr1/deny-and-carry-on': { status: 204 },
    })

    const row = rowOf(wrapper, 'sr1')
    expect(row.get('[data-target-room-pill]').text()).toContain('Ops Team')
    expect(row.find('[data-job-secrets]').exists()).toBe(false)
    expect(row.find('[data-deny-carry-on-pill]').exists()).toBe(false)

    getJobsRoute.body = rows([
      job({ id: 'sr1', name: 'Morning team brief', targetRoomId: 'room-shared', targetRoomName: 'Ops Team', denyAndCarryOn: true }),
    ])
    await row.get('[data-deny-carry-on]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/jobs/sr1/deny-and-carry-on'))
    expect(put).toBeDefined()
    expect(JSON.parse(put![1]!.body as string)).toEqual({ denyAndCarryOn: true })
    expect(rowOf(wrapper, 'sr1').get('[data-deny-carry-on-pill]').text()).toBe('Deny & continue')
    expect(rowOf(wrapper, 'sr1').get('[data-deny-carry-on]').text()).toContain('On approval needed: Deny & continue')
  })

  it('toggles_code_ship_and_shows_pill', async () => {
    const getJobsRoute: Route = { status: 200, body: rows([job({ id: 'j1', allowCodeShip: false })]) }
    const { wrapper, fetchMock } = await mountPage(getJobsRoute.body as JobRows, {
      'GET /api/jobs': getJobsRoute,
      'PUT /api/jobs/j1/code-ship': { status: 204 },
    })

    expect(rowOf(wrapper, 'j1').find('[data-code-ship-pill]').exists()).toBe(false)
    await rowOf(wrapper, 'j1').get('[data-code-ship]').trigger('click')
    await flush()

    const confirmBtn = Array.from(document.body.querySelectorAll('button')).find((b) => b.textContent?.trim() === 'Allow code-ship') as HTMLButtonElement | undefined
    expect(confirmBtn).toBeDefined()
    getJobsRoute.body = rows([job({ id: 'j1', allowCodeShip: true })])
    confirmBtn!.click()
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/jobs/j1/code-ship'))
    expect(put).toBeDefined()
    expect(JSON.parse(put![1]!.body as string)).toEqual({ allowCodeShip: true })
    expect(rowOf(wrapper, 'j1').get('[data-code-ship-pill]').text()).toBe('Code-ship enabled')
  })

  it('renders_webhook_arrival_pill_and_hides_code_ship_button', async () => {
    const { wrapper } = await mountPage(
      rows([
        job({
          id: 'whj1',
          name: 'CI Watcher',
          schedule: 'On inbound webhook (push) · America/New_York',
          nextRunAt: null,
          canRunNow: false,
          arrival: {
            source: 'Webhook',
            mode: 'OnArrival',
            accountId: null,
            folder: null,
            fromFilter: null,
            subjectFilter: null,
            unreadOnly: true,
            lookaheadHours: 24,
            pollIntervalMinutes: 5,
            webhookId: 'wh-1',
            webhookName: 'GitHub CI',
            eventFilter: 'push',
          },
        }),
      ]),
    )

    const row = rowOf(wrapper, 'whj1')
    expect(row.get('[data-job-arrival-pill]').text()).toContain('Webhook: GitHub CI')
    expect(row.find('[data-code-ship]').exists()).toBe(false)
  })

  it('renders_jobs_inbox_filters_marks_read_and_replies_in_chat', async () => {
    const inboxRoute: Route = {
      status: 200,
      body: {
        unreadCount: 1,
        items: [
          {
            jobId: 'j1',
            jobName: 'Weekly summary',
            agent: 'helper',
            timeZone: 'America/New_York',
            runId: 'run-1',
            startedAt: '2030-11-27T11:00:00Z',
            endedAt: '2030-11-27T11:01:00Z',
            outcome: 'posted',
            unread: true,
            roomId: 'room-1',
            threadId: 'briefs-1',
            messageId: 'msg-1',
            tokensUsed: 420,
            error: null,
            excerpt: 'Overnight deploy finished with zero errors.',
          },
          {
            jobId: 'j1',
            jobName: 'Weekly summary',
            agent: 'helper',
            timeZone: 'America/New_York',
            runId: 'run-0',
            startedAt: '2030-11-26T11:00:00Z',
            endedAt: '2030-11-26T11:01:00Z',
            outcome: 'failed',
            unread: false,
            roomId: 'room-1',
            threadId: 'briefs-1',
            messageId: null,
            tokensUsed: 90,
            error: 'Provider timed out.',
            excerpt: null,
          },
        ],
      },
    }

    const { wrapper, router, fetchMock } = await mountPage(rows([job()]), {
      'GET /api/jobs/inbox': inboxRoute,
      'POST /api/jobs/inbox/read': { status: 200, body: { count: 0 } },
      'POST /api/jobs/j1/runs/run-1/continue': { status: 200, body: { roomId: 'room-1', threadId: 'followup-99' } },
    })

    const inbox = wrapper.get('[data-jobs-inbox]')
    expect(inbox.get('[data-inbox-unread-count]').text()).toContain('1 unread')
    expect(inbox.findAll('[data-inbox-item]')).toHaveLength(1)
    expect(inbox.text()).toContain('Overnight deploy finished with zero errors.')

    // Switching to All reveals previously read runs too.
    await inbox.get('[data-inbox-filter-all]').trigger('click')
    expect(inbox.findAll('[data-inbox-item]')).toHaveLength(2)
    expect(inbox.text()).toContain('Provider timed out.')

    // Clicking Reply in chat calls continue endpoint and navigates straight to the new follow-up thread.
    await inbox.get('[data-inbox-item="run-1"] [data-inbox-reply]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(fetchMock.mock.calls.some(([url, init]) =>
      String(url).endsWith('/api/jobs/j1/runs/run-1/continue') && (init?.method ?? 'GET') === 'POST',
    )).toBe(true)
    expect(router.currentRoute.value.fullPath).toBe('/rooms/room-1/threads/followup-99')
  })
})
