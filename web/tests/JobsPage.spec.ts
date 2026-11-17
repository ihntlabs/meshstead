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
  state: 'on',
  pausedWhy: null,
  running: false,
  nextRunAt: '2030-12-02T13:00:00Z',
  last: null,
  tokensToday: 0,
  canPause: true,
  canResume: false,
  canRunNow: true,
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
        job({ id: 'spent', name: 'D spent', state: 'paused', pausedWhy: 'Paused on the Jobs page.', canPause: false, canResume: false, canRunNow: false, schedule: 'Once, on 20 Nov 2030 at 8:00 · America/New_York' }),
        job({ id: 'done', name: 'E done', state: 'done', nextRunAt: null, canPause: false, canRunNow: false }),
      ]),
    )

    const pill = (id: string) => rowOf(wrapper, id).get('[data-pill]').text()
    expect(['on', 'running', 'paused', 'spent', 'done'].map(pill)).toEqual(['On', 'Running', 'Paused', 'Paused', 'Done'])

    expect(labels(rowOf(wrapper, 'on'))).toEqual(['Pause', 'Run now', 'Edit in chat', 'Delete'])
    expect(labels(rowOf(wrapper, 'running'))).toEqual(['Pause', 'Edit in chat', 'Delete'])
    expect(labels(rowOf(wrapper, 'paused'))).toEqual(['Resume', 'Edit in chat', 'Delete'])
    expect(labels(rowOf(wrapper, 'spent'))).toEqual(['Edit in chat', 'Delete'])
    expect(labels(rowOf(wrapper, 'done'))).toEqual(['Edit in chat', 'Delete'])

    const text = rowOf(wrapper, 'on').text()
    expect(text).toContain('Helper')
    expect(text).toContain('Mondays at 8:00 · America/New_York')
    expect(rowOf(wrapper, 'paused').text()).toContain('Paused on the Jobs page.')
    expect(rowOf(wrapper, 'done').text()).not.toContain('Next run')
  })

  it('shows_what_really_happened_on_the_last_run', async () => {
    const { wrapper } = await mountPage(
      rows(
        [
          job({ id: 'never', name: 'A never' }),
          job({ id: 'posted', name: 'B posted', last: { outcome: 'posted', ranAt: '2030-11-25T13:06:00Z', lateSeconds: 360, reason: null }, tokensToday: 1234 }),
          job({ id: 'quiet', name: 'C quiet', last: { outcome: 'nothing-new', ranAt: '2030-11-27T11:30:00Z', lateSeconds: 0, reason: null } }),
          job({ id: 'failed', name: 'D failed', last: { outcome: 'failed', ranAt: '2030-11-27T11:30:00Z', lateSeconds: 60, reason: "The run didn't finish. The job runs again at its next time." } }),
          job({ id: 'budget', name: 'E budget', last: { outcome: 'over-budget', ranAt: '2030-11-27T11:30:00Z', lateSeconds: 0, reason: "It's over today's budget of 100,000 tokens, so this run was skipped." } }),
        ],
        { dailyTokens: 100_000 },
      ),
    )

    const last = (id: string) => rowOf(wrapper, id).get('[data-last]').text()
    expect(last('never')).toBe("It hasn't run yet.")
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

  it('says_so_when_there_are_no_jobs_and_what_to_do', async () => {
    const { wrapper } = await mountPage(rows([]))

    expect(wrapper.get('[data-empty]').text()).toContain('No jobs yet.')
    expect(wrapper.get('[data-empty]').text()).toContain('Ask an agent in a private chat')
    expect(wrapper.findAll('[data-job]')).toHaveLength(0)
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

  it('delete_asks_before_it_deletes', async () => {
    const { wrapper, calls } = await mountPage(rows([job()]), { 'DELETE /api/jobs/j1': { status: 204 } })

    await rowOf(wrapper, 'j1').findAll('button').find((b) => b.text() === 'Delete')!.trigger('click')
    await flushPromises()

    // The question is on screen, names the job, and nothing has been deleted.
    expect(dialog()).not.toBeNull()
    expect(dialog()!.textContent).toContain("Delete 'Weekly summary'?")
    expect(dialog()!.textContent).toContain("It stops running and can't be brought back.")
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
})
