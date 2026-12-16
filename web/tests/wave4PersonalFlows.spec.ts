import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import GitConnectionsSection from '@/features/settings/components/GitConnectionsSection.vue'
import JobArrivalDialog from '@/features/settings/components/JobArrivalDialog.vue'
import JobEditorDialog from '@/features/settings/components/JobEditorDialog.vue'
import MailCalAccountForm from '@/features/settings/components/MailCalAccountForm.vue'
import ServiceConnectionCard from '@/features/settings/components/ServiceConnectionCard.vue'
import type { Job } from '@/features/settings/jobsApi'
import type { MailCalAccountView } from '@/features/settings/mailCalTypes'
import DevicesPage from '@/features/settings/pages/DevicesPage.vue'
import MailCalPage from '@/features/settings/pages/MailCalPage.vue'
import ProfileSettingsPage from '@/features/settings/pages/ProfileSettingsPage.vue'
import SecretsPage from '@/features/settings/pages/SecretsPage.vue'
import SignInSettingsPage from '@/features/settings/pages/SignInSettingsPage.vue'
import { flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

vi.mock('@/shared/realtime/hub', () => ({
  createHub: vi.fn(() => ({
    start: vi.fn(async () => {}),
    stop: vi.fn(async () => {}),
    join: vi.fn(async () => {}),
    leave: vi.fn(async () => {}),
  })),
}))

const mounted: VueWrapper[] = []

function makeRouter(path = '/settings') {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
  return { router, ready: router.push(path) }
}

function makeAccount(over: Partial<MailCalAccountView> = {}): MailCalAccountView {
  return {
    id: 'mc-1',
    label: 'fastmail',
    scope: 'personal',
    agentId: null,
    allowInSharedRoomsWithApproval: false,
    kind: 'jmap',
    accountAddress: 'alice@fastmail.com',
    endpoint: 'https://api.fastmail.com/jmap/session',
    useTls: true,
    smtpEndpoint: null,
    smtpUseTls: true,
    defaultCalendarId: null,
    supportsMail: true,
    supportsCalendar: false,
    mailAccessMode: 'full',
    connectedAt: '2026-12-01T10:00:00Z',
    updatedAt: '2026-12-01T10:00:00Z',
    ...over,
  }
}

function makeJob(over: Partial<Job> = {}): Job {
  return {
    id: 'j1',
    name: 'Morning brief',
    agent: 'helper',
    schedule: 'Daily at 8:00 · America/New_York',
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
  }
}

describe('Wave 4 personal task-first flows', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  it('MailCalAccountForm leads with real provider presets, fixes Google OAuth trap, shows non-admin notice, and preserves username on edit', async () => {
    // 1. Google + googleOAuthEnabled hides ignored address & bottom manual Connect button
    const googleOAuthWrapper = mount(MailCalAccountForm, {
      props: { editing: null, busy: false, error: null, resetSeq: 0, googleOAuthEnabled: true, isAdmin: false },
      global: { stubs: { RouterLink: { template: '<a><slot /></a>' } } },
    })
    mounted.push(googleOAuthWrapper)

    expect(googleOAuthWrapper.find('[data-google-oauth-connect]').exists()).toBe(true)
    expect(googleOAuthWrapper.find('[data-mail-cal-address]').exists()).toBe(false)
    expect(googleOAuthWrapper.find('[data-mail-cal-save]').exists()).toBe(false)

    // 2. Google + !googleOAuthEnabled shows non-admin notice and keeps raw OAuth inputs collapsed in <details>
    const nonAdminWrapper = mount(MailCalAccountForm, {
      props: { editing: null, busy: false, error: null, resetSeq: 0, googleOAuthEnabled: false, isAdmin: false },
      global: { stubs: { RouterLink: { template: '<a><slot /></a>' } } },
    })
    mounted.push(nonAdminWrapper)

    expect(nonAdminWrapper.get('[data-google-oauth-notice]').text()).toContain('Organization → Integrations & Bots → OAuth apps')
    expect(nonAdminWrapper.get('[data-google-manual-oauth]').attributes('open')).toBeUndefined()

    // 3. Fastmail, iCloud, and Outlook presets genuinely prefill endpoints & collapse server settings in <details>
    await nonAdminWrapper.get('[data-mail-cal-provider="fastmail"]').trigger('click')
    expect((nonAdminWrapper.get('[data-mail-cal-endpoint]').element as HTMLInputElement).value).toBe('https://api.fastmail.com/jmap/session')
    expect(nonAdminWrapper.get('[data-mail-cal-server-details]').attributes('open')).toBeUndefined()

    await nonAdminWrapper.get('[data-mail-cal-provider="icloud"]').trigger('click')
    expect((nonAdminWrapper.get('[data-mail-cal-endpoint]').element as HTMLInputElement).value).toBe('imap.mail.me.com:993')
    expect((nonAdminWrapper.get('[data-mail-cal-smtp-endpoint]').element as HTMLInputElement).value).toBe('smtp.mail.me.com:587')
    expect((nonAdminWrapper.get('[data-mail-cal-default-calendar]').element as HTMLInputElement).value).toBe('caldav.icloud.com')
    expect(nonAdminWrapper.get('[data-mail-cal-server-details]').attributes('open')).toBeUndefined()

    await nonAdminWrapper.get('[data-mail-cal-provider="outlook"]').trigger('click')
    expect((nonAdminWrapper.get('[data-mail-cal-endpoint]').element as HTMLInputElement).value).toBe('outlook.office365.com:993')
    expect((nonAdminWrapper.get('[data-mail-cal-smtp-endpoint]').element as HTMLInputElement).value).toBe('smtp.office365.com:587')

    // 4. Editing an existing IMAP account preserves username instead of wiping it to empty string
    const imapAcct = makeAccount({
      id: 'mc-imap',
      label: 'workmail',
      kind: 'imap',
      accountAddress: 'alice@corp.test',
      endpoint: 'imap.corp.test:993',
      smtpEndpoint: 'smtp.corp.test:587',
    })
    await nonAdminWrapper.setProps({ editing: imapAcct })
    expect((nonAdminWrapper.get('[data-mail-cal-username]').element as HTMLInputElement).value).toBe('alice@corp.test')
    await nonAdminWrapper.get('[data-mail-cal-username]').setValue('alice-custom')
    await nonAdminWrapper.setProps({ editing: { ...imapAcct, mailAccessMode: 'read_only' } })
    expect((nonAdminWrapper.get('[data-mail-cal-username]').element as HTMLInputElement).value).toBe('alice-custom')
  })

  it('MailCalPage shows existing accounts first and collapses the add form behind Add account toggle', async () => {
    stubApi({
      'GET /api/me/mail-calendar': { status: 200, body: [makeAccount()] },
      'GET /api/mail-calendar/shared': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/me/oauth-clients/availability': { status: 200, body: { google: true } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const { router, ready } = makeRouter('/settings/integrations?tab=mail-cal')
    await ready

    const wrapper = mount(MailCalPage, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
    })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('[data-mail-cal-account="mc-1"]').exists()).toBe(true)
    expect(wrapper.find('[data-mail-cal-form-card]').exists()).toBe(false)

    await wrapper.get('[data-mail-cal-add-toggle]').trigger('click')
    expect(wrapper.find('[data-mail-cal-form-card]').exists()).toBe(true)
  })

  it('SignInSettingsPage never mounts simultaneous current-password inputs on load', async () => {
    stubApi({
      'GET /api/me/sign-in': {
        status: 200,
        body: { name: 'jeff', passkey: true, password: true, suggested: '', recentSignIn: true, canRemovePassword: true },
      },
      'GET /api/me/passkeys': { status: 200, body: { passkeys: [], canRemoveLast: true } },
      'GET /api/me/sessions': { status: 200, body: [] },
      'GET /api/me/oidc': { status: 200, body: { providerEnabled: false, linked: false, canUnlink: false } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const { router, ready } = makeRouter('/settings/account?tab=sign-in')
    await ready

    const wrapper = mount(SignInSettingsPage, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
    })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    // Zero current-password inputs on initial load
    expect(wrapper.findAll('input[autocomplete="current-password"]')).toHaveLength(0)

    await wrapper.get('[data-open-change-password]').trigger('click')
    expect(wrapper.findAll('input[autocomplete="current-password"]')).toHaveLength(1)

    await wrapper.get('[data-open-rename]').trigger('click')
    expect(wrapper.findAll('input[autocomplete="current-password"]')).toHaveLength(1)
    expect(wrapper.find('form[data-form="change"]').exists()).toBe(false)
    expect(wrapper.find('form[data-form="rename"]').exists()).toBe(true)
  })

  it('ServiceConnectionCard and GitConnectionsSection collapse connected token forms behind Update credentials', async () => {
    const svcWrapper = mount(ServiceConnectionCard, {
      props: {
        card: {
          id: 'ha-1',
          kind: 'home_assistant',
          displayName: 'Home Assistant',
          secretLabel: 'Token',
          secretHelp: 'Help',
          helpUrl: null,
          addressLabel: 'Address',
          addressHelp: null,
          address: 'http://10.0.0.20:8123',
          account: 'Homelab',
          connectedAt: '2026-12-01T10:00:00Z',
        },
        busy: false,
        error: null,
        address: 'http://10.0.0.20:8123',
        secret: '',
      },
    })
    mounted.push(svcWrapper)
    expect(svcWrapper.find('input[type="password"]').exists()).toBe(false)
    await svcWrapper.get('[data-update-credentials]').trigger('click')
    expect(svcWrapper.find('input[type="password"]').exists()).toBe(true)

    stubApi({
      'GET /api/me/git/connections': {
        status: 200,
        body: [
          {
            id: 'g-1',
            kind: 'github',
            displayName: 'GitHub',
            secretLabel: 'Token',
            secretHelp: 'Help',
            helpUrl: null,
            account: 'alice',
            connectedAt: '2026-12-01T10:00:00Z',
          },
        ],
      },
    })
    const gitWrapper = mount(GitConnectionsSection, {
      global: { plugins: [queryPlugin(testQueryClient())] },
    })
    mounted.push(gitWrapper)
    for (let i = 0; i < 4; i++) await flush()

    expect(gitWrapper.find('input[type="password"]').exists()).toBe(false)
    await gitWrapper.get('[data-update-credentials]').trigger('click')
    expect(gitWrapper.find('input[type="password"]').exists()).toBe(true)
  })

  it('DevicesPage shows paired devices first and collapses pairing wizard when devices exist, but expands on empty state', async () => {
    const deviceRoutes: Record<string, Route> = {
      'GET /api/skills/unread': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/me/devices': {
        status: 200,
        body: {
          allowPersonalDevices: true,
          devices: [
            {
              id: 'd1',
              name: 'Work Laptop',
              slug: 'work-laptop',
              tokenPrefix: 'msn_12345678',
              os: 'Linux',
              arch: 'X64',
              clientVersion: '0.4.0',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: '2026-12-12T12:00:00Z',
              online: true,
              inGraceWindow: false,
              filesPosture: 'Ask',
              shellPosture: 'Off',
              allowedRootCount: 0,
              connectedAt: '2026-12-12T12:00:00Z',
            },
          ],
        },
      },
    }
    stubApi(deviceRoutes)
    const pinia = createPinia()
    setActivePinia(pinia)
    const { router, ready } = makeRouter('/settings/devices')
    await ready

    const withDevices = mount(DevicesPage, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: { AppShell: { template: '<div><slot /></div>' } },
      },
    })
    mounted.push(withDevices)
    for (let i = 0; i < 4; i++) await flush()

    expect(withDevices.find('[data-devices-list]').exists()).toBe(true)
    expect(withDevices.find('[data-device-pair-panel]').exists()).toBe(false)
    await withDevices.get('[data-toggle-pair-panel]').trigger('click')
    expect(withDevices.find('[data-device-pair-panel]').exists()).toBe(true)

    // Empty state automatically expands pairing wizard
    deviceRoutes['GET /api/me/devices'] = { status: 200, body: { allowPersonalDevices: true, devices: [] } }
    stubApi(deviceRoutes)
    const emptyWrapper = mount(DevicesPage, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: { AppShell: { template: '<div><slot /></div>' } },
      },
    })
    mounted.push(emptyWrapper)
    for (let i = 0; i < 4; i++) await flush()
    expect(emptyWrapper.find('[data-device-pair-panel]').exists()).toBe(true)
  })

  it('SecretsPage shows existing secrets first, disables Save/Generate consistently when name is blank, and locks Type on edit', async () => {
    stubApi({
      'GET /api/me/secrets': {
        status: 200,
        body: {
          keyConfigured: true,
          secrets: [
            {
              name: 'PAPERLESS_TOKEN',
              kind: 'token',
              description: 'Paperless API',
              username: null,
              envVars: ['PAPERLESS_TOKEN'],
              updatedAt: '2026-12-03T12:00:00Z',
            },
          ],
        },
      },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const { router, ready } = makeRouter('/settings/secrets')
    await ready

    const wrapper = mount(SecretsPage, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
    })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    // Secrets list shown first; create form collapsed behind toggle
    expect(wrapper.find('[data-secrets-list]').exists()).toBe(true)
    expect(wrapper.find('[data-secret-form-card]').exists()).toBe(false)

    // Open New secret -> SSH key: both Save & Generate disabled while name is blank
    await wrapper.get('[data-toggle-secret-form]').trigger('click')
    await wrapper.get('[data-secret-kind-ssh-key]').trigger('click')
    expect((wrapper.get('[data-secret-save]').element as HTMLButtonElement).disabled).toBe(true)
    expect((wrapper.get('[data-secret-generate-ssh-key]').element as HTMLButtonElement).disabled).toBe(true)

    // Edit existing secret -> Type buttons are locked
    await wrapper.get('[data-secret-edit="PAPERLESS_TOKEN"]').trigger('click')
    expect((wrapper.get('[data-secret-kind-token]').element as HTMLButtonElement).disabled).toBe(true)
    expect((wrapper.get('[data-secret-kind-login]').element as HTMLButtonElement).disabled).toBe(true)
    expect((wrapper.get('[data-secret-kind-ssh-key]').element as HTMLButtonElement).disabled).toBe(true)
    expect((wrapper.get('[data-secret-save]').element as HTMLButtonElement).disabled).toBe(false)
  })

  it('JobEditorDialog reverse-parses daily, weekly, interval, and hourly cron expressions and collapses advanced options', async () => {
    const cases: Array<{ cron: string; expectedPreset: string; expectedTime?: string }> = [
      { cron: '0 8 * * *', expectedPreset: 'daily', expectedTime: '08:00' },
      { cron: '30 9 * * 1', expectedPreset: 'weekly', expectedTime: '09:30' },
      { cron: '*/15 * * * *', expectedPreset: 'interval' },
      { cron: '0 * * * *', expectedPreset: 'hourly' },
    ]

    for (const tc of cases) {
      const detailRoute: Route = {
        status: 200,
        body: { id: 'j1', name: 'Morning brief', agent: 'helper', cron: tc.cron, once: null, instruction: 'Summarize.', check: null },
      }
      stubApi({
        'GET /api/jobs/j1': detailRoute,
        'POST /api/jobs/preview': { status: 200, body: { valid: true, description: tc.cron, nextRuns: [] } },
      })
      const pinia = createPinia()
      setActivePinia(pinia)
      const wrapper = mount(JobEditorDialog, {
        props: {
          open: true,
          mode: 'edit',
          job: makeJob(),
          agents: [{ id: 'helper', displayName: 'Helper' }],
          busy: false,
          error: null,
        },
        global: {
          plugins: [pinia, queryPlugin(testQueryClient())],
          stubs: {
            Dialog: { props: ['open'], template: '<div v-if="open"><slot /></div>' },
            DialogContent: { template: '<div><slot /></div>' },
            DialogHeader: { template: '<div><slot /></div>' },
            DialogTitle: { template: '<h2><slot /></h2>' },
            DialogDescription: { template: '<p><slot /></p>' },
            DialogFooter: { template: '<div><slot /></div>' },
          },
        },
      })
      mounted.push(wrapper)
      for (let i = 0; i < 4; i++) await flush()

      expect(wrapper.find('[data-schedule-custom-cron]').exists()).toBe(false)
      expect(wrapper.get(`[data-schedule-preset="${tc.expectedPreset}"]`).attributes('data-variant')).toBe('default')
      if (tc.expectedTime) {
        expect((wrapper.get('[data-schedule-time]').element as HTMLInputElement).value).toBe(tc.expectedTime)
      }
      expect(wrapper.get('[data-job-editor-advanced]').attributes('open')).toBeUndefined()
      wrapper.unmount()
      mounted.pop()
    }

    // JobArrivalDialog collapses secondary filters/polling into Advanced options
    const arrivalWrapper = mount(JobArrivalDialog, {
      props: {
        open: true,
        mode: 'create',
        job: null,
        agents: [{ id: 'helper', displayName: 'Helper' }],
        accounts: [makeAccount()],
        busy: false,
        error: null,
      },
      global: {
        stubs: {
          RouterLink: { template: '<a><slot /></a>' },
          Dialog: { props: ['open'], template: '<div v-if="open"><slot /></div>' },
          DialogContent: { template: '<div><slot /></div>' },
          DialogHeader: { template: '<div><slot /></div>' },
          DialogTitle: { template: '<h2><slot /></h2>' },
          DialogDescription: { template: '<p><slot /></p>' },
          DialogFooter: { template: '<div><slot /></div>' },
        },
      },
    })
    mounted.push(arrivalWrapper)
    expect(arrivalWrapper.get('[data-arrival-advanced]').attributes('open')).toBeUndefined()
    expect(arrivalWrapper.find('[data-arrival-advanced] [data-arrival-poll-minutes]').exists()).toBe(true)
  })

  it('ProfileSettingsPage searchable timezone popover filters New York and Tokyo and saves chosen zone', async () => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    setActivePinia(createPinia())
    const stub = stubApi({
      'GET /api/me/profile': {
        status: 200,
        body: { displayName: 'Jeff', timeZone: 'UTC', location: null, units: 'Auto', about: null },
      },
      'GET /api/me/email': {
        status: 200,
        body: { email: null, pendingEmail: null, emailVerified: false, systemEmailConfigured: false },
      },
      'PUT /api/me/profile': {
        status: 200,
        body: { displayName: 'Jeff', timeZone: 'Asia/Tokyo', location: null, units: 'Auto', about: null },
      },
    })

    const wrapper = mount(ProfileSettingsPage, {
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    await wrapper.get('[data-timezone-trigger]').trigger('click')
    await flushPromises()

    const search = document.body.querySelector<HTMLInputElement>('[data-timezone-search]')!
    expect(search).not.toBeNull()

    // Search "New York" matches America/New_York
    search.value = 'New York'
    search.dispatchEvent(new Event('input', { bubbles: true }))
    await flushPromises()
    expect(document.body.querySelector('[data-timezone-option="America/New_York"]')).not.toBeNull()
    expect(document.body.querySelector('[data-timezone-option="Asia/Tokyo"]')).toBeNull()

    // Search "Tokyo" matches Asia/Tokyo and selecting it updates trigger & saves
    search.value = 'Tokyo'
    search.dispatchEvent(new Event('input', { bubbles: true }))
    await flushPromises()
    const tokyo = document.body.querySelector<HTMLButtonElement>('[data-timezone-option="Asia/Tokyo"]')!
    expect(tokyo).not.toBeNull()
    tokyo.click()
    await flushPromises()

    expect(wrapper.get('#profile-timezone').text()).toContain('Asia/Tokyo')
    await wrapper.get('form').trigger('submit')
    await flush()

    const put = stub.fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(JSON.parse(put![1]!.body as string)).toMatchObject({ timeZone: 'Asia/Tokyo' })
  })
})
