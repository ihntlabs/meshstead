import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import RoomsAdminPage from '@/features/admin/pages/RoomsAdminPage.vue'
import MessageView from '@/features/chat/components/MessageView.vue'
import NewRoomDialog from '@/features/chat/components/NewRoomDialog.vue'
import ShareExcerptDialog from '@/features/chat/components/ShareExcerptDialog.vue'
import { useChat } from '@/features/chat/store'
import { useSession } from '@/features/auth/store'
import type { ChatMessage } from '@/features/chat/types'
import type { Job, JobRows } from '@/features/settings/jobsApi'
import type { MailCalAccountView } from '@/features/settings/mailCalTypes'
import JobsPage from '@/features/settings/pages/JobsPage.vue'
import { chooseOption, flush, openedMenu, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []

vi.mock('@/shared/realtime/hub', () => ({
  createHub: () => ({
    start: vi.fn().mockResolvedValue(undefined),
    stop: vi.fn().mockResolvedValue(undefined),
    on: vi.fn(),
    off: vi.fn(),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    invoke: vi.fn(),
    send: vi.fn(),
    state: 'Disconnected',
  }),
}))

afterEach(() => {
  while (mounted.length) mounted.pop()!.unmount()
  document.body.innerHTML = ''
  vi.unstubAllGlobals()
})

function setupPiniaAndRouter() {
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  return { pinia, router }
}

const msg = (text = 'Draft summary'): ChatMessage => ({
  messageId: 'm1',
  threadId: 't1',
  authorKind: 'Agent',
  authorId: 'a1',
  authorName: 'Jules',
  text,
  at: '2030-11-27T12:00:00Z',
  turnId: null,
})

describe('Phase 4d multi-room & excerpt sharing UX', () => {
  it('NewRoomDialog creates an Everyone-in-org shared room and omits manual people', async () => {
    const { fetchMock } = stubApi({
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'POST /api/rooms': { status: 200, body: { roomId: 'room-open' } },
    } satisfies Record<string, Route>)

    const { pinia, router } = setupPiniaAndRouter()
    const chat = useChat()
    chat.people = [
      { id: 'p1', displayName: 'Alice', role: 'Admin' },
      { id: 'p2', displayName: 'Bob', role: 'Member' },
    ]
    chat.agents = [{ id: 'a1', displayName: 'Jules' }]

    const wrapper = mount(NewRoomDialog, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    await flush()

    const dialog = document.querySelector('[role="dialog"]')!
    const input = dialog.querySelector('input[type="text"]') as HTMLInputElement
    input.value = 'Town Square'
    input.dispatchEvent(new Event('input'))

    const checkboxes = [...dialog.querySelectorAll('[role="checkbox"]')] as HTMLButtonElement[]
    // First checkbox is "Everyone in org"; clicking it hides the individual People list.
    checkboxes[0]!.click()
    await flush()
    expect(dialog.textContent).not.toContain('Bob')

    const submit = [...dialog.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Create room')!
    submit.click()
    for (let i = 0; i < 4; i++) await flush()

    const post = fetchMock.mock.calls.find(([url, init]) => String(url).endsWith('/api/rooms') && (init?.method ?? 'GET') === 'POST')
    expect(post).toBeDefined()
    expect(JSON.parse(post![1]!.body as string)).toEqual({ name: 'Town Square', people: [], agents: [], openToOrg: true })
  })

  it('RoomsAdminPage shows Everyone-in-org badge on org-wide rooms', async () => {
    stubApi({
      'GET /api/admin/rooms': {
        status: 200,
        body: [
          {
            id: 'r-org',
            kind: 'Shared',
            name: 'All Hands',
            agents: ['a1'],
            people: ['p1', 'p2'],
            owner: 'p1',
            canManage: true,
            archivedAt: null,
            archivedBy: null,
            openToOrg: true,
          },
        ],
      },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Alice', role: 'Admin' }] },
      'GET /api/agents': { status: 200, body: [{ id: 'a1', displayName: 'Jules' }] },
      'GET /api/rooms': { status: 200, body: [] },
    })

    const { pinia, router } = setupPiniaAndRouter()
    const wrapper = mount(RoomsAdminPage, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-open-to-org]').text()).toBe('Everyone in organization')
  })

  it('MessageView shows Share button only when canShare is true and emits messageId', async () => {
    const hidden = mount(MessageView, { props: { message: msg() } })
    mounted.push(hidden)
    expect(hidden.find('[data-more-actions]').exists()).toBe(false)
    expect(hidden.find('[data-share-message]').exists()).toBe(false)

    const shown = mount(MessageView, { props: { message: msg(), canShare: true } })
    mounted.push(shown)
    await shown.get('[data-more-actions]').trigger('click')
    await shown.get('[data-share-message]').trigger('click')
    expect(shown.emitted('share')).toEqual([['m1']])
  })

  it('ShareExcerptDialog previews, lets user edit excerpt/title, and shares to chosen shared room', async () => {
    const { fetchMock } = stubApi({
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'POST /api/threads/t1/share/preview': {
        status: 200,
        body: {
          suggestedTitle: 'Weekly launch notes',
          excerpt: '**Jules**: Key blockers cleared.',
          messageCount: 1,
          truncated: false,
          targetRooms: [
            { id: 'r-shared', name: 'Engineering', openToOrg: false },
            { id: 'r-org', name: 'All Hands', openToOrg: true },
          ],
        },
      },
      'GET /api/rooms/r-shared/threads': { status: 200, body: [] },
      'GET /api/rooms/r-org/threads': { status: 200, body: [] },
      'POST /api/threads/t1/share': {
        status: 200,
        body: { roomId: 'r-org', threadId: 't-shared', messageId: 'm-shared' },
      },
    })

    const { pinia, router } = setupPiniaAndRouter()
    const wrapper = mount(ShareExcerptDialog, {
      props: { threadId: 't1', messageIds: ['m1'] },
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    for (let i = 0; i < 6; i++) await flush()

    const dialog = document.querySelector('[role="dialog"]')!
    expect(dialog.querySelector('[data-share-preview-notice]')?.textContent).toContain('Preview (1 message selected)')
    expect(dialog.querySelector('[data-share-rendered-preview]')?.innerHTML).toContain('<strong>Jules</strong>')

    await chooseOption(dialog.querySelector('[data-share-target-room]')!, 'All Hands (Everyone in organization)')
    await flush()

    const title = dialog.querySelector('[data-share-title]') as HTMLInputElement
    title.value = 'Edited launch notes'
    title.dispatchEvent(new Event('input'))

    const textarea = dialog.querySelector('[data-share-excerpt]') as HTMLTextAreaElement
    textarea.value = 'Trimmed excerpt only.'
    textarea.dispatchEvent(new Event('input'))
    await flush()

    expect(dialog.querySelector('[data-share-rendered-preview]')?.textContent).toContain('Trimmed excerpt only.')

    const submit = [...dialog.querySelectorAll('button')].find((b) => b.textContent?.includes('Share to room'))!
    submit.click()
    for (let i = 0; i < 6; i++) await flush()

    const post = fetchMock.mock.calls.find(([url, init]) => String(url).endsWith('/api/threads/t1/share') && (init?.method ?? 'GET') === 'POST')
    expect(post).toBeDefined()
    expect(JSON.parse(post![1]!.body as string)).toEqual({
      targetRoomId: 'r-org',
      targetThreadId: null,
      title: 'Edited launch notes',
      excerpt: 'Trimmed excerpt only.',
    })
    expect(wrapper.emitted('shared')).toEqual([[{ roomId: 'r-org', threadId: 't-shared' }]])
  })

  it('JobsPage creates and updates mail/calendar arrival triggers and hides arrival trigger on shared-room jobs', async () => {
    const account: MailCalAccountView = {
      id: 'mc-1',
      label: 'fastmail',
      scope: 'personal',
      agentId: null,
      allowInSharedRoomsWithApproval: false,
      kind: 'jmap',
      accountAddress: 'alice@fastmail.com',
      endpoint: 'https://api.fastmail.com:443',
      useTls: true,
      smtpEndpoint: null,
      smtpUseTls: true,
      defaultCalendarId: null,
      supportsMail: true,
      supportsCalendar: false,
      connectedAt: '2026-12-01T10:00:00Z',
      updatedAt: '2026-12-01T10:00:00Z',
    }
    const baseJob = (over: Partial<Job> = {}): Job => ({
      id: 'j1',
      name: 'Morning brief',
      agent: 'a1',
      schedule: 'Every day at 8:00 · America/New_York',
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

    const createdJob = baseJob({
      id: 'j-arr',
      name: 'Invoice watcher',
      schedule: 'On mail arrival (every 5 min) · America/New_York',
      arrival: {
        source: 'Mail',
        mode: 'OnArrival',
        accountId: 'mc-1',
        folder: 'INBOX',
        fromFilter: 'billing@vendor.com',
        subjectFilter: 'Invoice',
        unreadOnly: true,
        lookaheadHours: 24,
        pollIntervalMinutes: 5,
      },
    })

    const jobsRoute: Route = {
      status: 200,
      body: {
        jobsPaused: false,
        dailyTokens: 100_000,
        jobs: [
          baseJob({ id: 'j-priv', name: 'Private digest' }),
          baseJob({ id: 'j-shared', name: 'Shared digest', targetRoomId: 'r-shared', targetRoomName: 'Engineering' }),
        ],
      } satisfies JobRows,
    }

    const { fetchMock } = stubApi({
      'GET /api/jobs': jobsRoute,
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [{ id: 'a1', displayName: 'Jules' }] },
      'GET /api/me/secrets': { status: 200, body: { keyConfigured: true, secrets: [] } },
      'GET /api/me/mail-calendar': { status: 200, body: [account] },
      'GET /api/mail-calendar/shared': { status: 200, body: [] },
      'POST /api/jobs/arrival': { status: 200, body: createdJob },
      'PUT /api/jobs/j-priv/arrival': { status: 204 },
    })

    const { pinia, router } = setupPiniaAndRouter()
    useSession(pinia).me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Home', enabledPlugins: ['mail_calendar'] }
    const wrapper = mount(JobsPage, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    // Personal job shows arrival trigger item in its actions menu; shared-room job hides it.
    const privMenu = await openedMenu(async () => {
      await wrapper.get('[data-job="j-priv"] [data-job-actions-menu]').trigger('click')
      await flushPromises()
    })
    expect(privMenu.querySelector('[data-job-arrival]')).not.toBeNull()
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flushPromises()

    const sharedMenu = await openedMenu(async () => {
      await wrapper.get('[data-job="j-shared"] [data-job-actions-menu]').trigger('click')
      await flushPromises()
    })
    expect(sharedMenu.querySelector('[data-job-arrival]')).toBeNull()
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flushPromises()

    // Create a new arrival job via POST /api/jobs/arrival.
    await wrapper.get('[data-new-arrival-job]').trigger('click')
    await flushPromises()

    const createDialog = document.querySelector('[role="dialog"]')!
    const nameInput = createDialog.querySelector<HTMLInputElement>('[data-arrival-job-name]')!
    nameInput.value = 'Invoice watcher'
    nameInput.dispatchEvent(new Event('input'))

    const folderInput = createDialog.querySelector<HTMLInputElement>('[data-arrival-folder]')!
    folderInput.value = 'INBOX'
    folderInput.dispatchEvent(new Event('input'))

    const fromInput = createDialog.querySelector<HTMLInputElement>('[data-arrival-from]')!
    fromInput.value = 'billing@vendor.com'
    fromInput.dispatchEvent(new Event('input'))

    const subjectInput = createDialog.querySelector<HTMLInputElement>('[data-arrival-subject]')!
    subjectInput.value = 'Invoice'
    subjectInput.dispatchEvent(new Event('input'))
    await flushPromises()

    jobsRoute.body = {
      jobsPaused: false,
      dailyTokens: 100_000,
      jobs: [
        baseJob({ id: 'j-priv', name: 'Private digest' }),
        baseJob({ id: 'j-shared', name: 'Shared digest', targetRoomId: 'r-shared', targetRoomName: 'Engineering' }),
        createdJob,
      ],
    }

    createDialog.querySelector<HTMLButtonElement>('[data-arrival-save]')!.click()
    for (let i = 0; i < 6; i++) await flush()

    const postArrival = fetchMock.mock.calls.find(([url, init]) => String(url).endsWith('/api/jobs/arrival') && (init?.method ?? 'GET') === 'POST')
    expect(postArrival).toBeDefined()
    expect(JSON.parse(postArrival![1]!.body as string)).toEqual({
      name: 'Invoice watcher',
      agent: 'a1',
      cron: null,
      instruction: null,
      arrival: {
        source: 'Mail',
        mode: 'OnArrival',
        accountId: 'mc-1',
        folder: 'INBOX',
        fromFilter: 'billing@vendor.com',
        subjectFilter: 'Invoice',
        unreadOnly: true,
        lookaheadHours: 24,
        pollIntervalMinutes: 5,
      },
    })
    expect(wrapper.get('[data-job="j-arr"] [data-job-arrival-pill]').text()).toBe('Mail arrival')

    // Update an existing private job's arrival trigger via PUT /api/jobs/j-priv/arrival.
    const editPrivMenu = await openedMenu(async () => {
      await wrapper.get('[data-job="j-priv"] [data-job-actions-menu]').trigger('click')
      await flushPromises()
    })
    editPrivMenu.querySelector<HTMLElement>('[data-job-arrival]')!.click()
    await flushPromises()

    const editDialog = document.querySelector('[role="dialog"]')!
    await chooseOption(editDialog.querySelector('[data-arrival-source]')!, 'Mail & Calendar')
    await flushPromises()

    await chooseOption(editDialog.querySelector('[data-arrival-mode]')!, 'Always include fresh context')
    await flushPromises()

    const lookaheadInput = editDialog.querySelector<HTMLInputElement>('[data-arrival-lookahead]')!
    lookaheadInput.value = '48'
    lookaheadInput.dispatchEvent(new Event('input'))

    const pollInput = editDialog.querySelector<HTMLInputElement>('[data-arrival-poll-minutes]')!
    pollInput.value = '15'
    pollInput.dispatchEvent(new Event('input'))
    await flushPromises()

    editDialog.querySelector<HTMLButtonElement>('[data-arrival-save]')!.click()
    for (let i = 0; i < 6; i++) await flush()

    const putArrival = fetchMock.mock.calls.find(([url, init]) => String(url).endsWith('/api/jobs/j-priv/arrival') && (init?.method ?? 'GET') === 'PUT')
    expect(putArrival).toBeDefined()
    expect(JSON.parse(putArrival![1]!.body as string)).toMatchObject({
      source: 'MailAndCalendar',
      mode: 'Always',
      accountId: null,
      lookaheadHours: 48,
      pollIntervalMinutes: 15,
    })
  })
})
