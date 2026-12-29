import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import type { MailCalAccountView } from '@/features/settings/mailCalTypes'
import MailCalPage from '@/features/settings/pages/MailCalPage.vue'
import { Select } from '@/shared/ui/select'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

vi.mock('@/shared/realtime/hub', () => ({
  createHub: vi.fn(() => ({
    start: vi.fn(async () => {}),
    stop: vi.fn(async () => {}),
    join: vi.fn(async () => {}),
    leave: vi.fn(async () => {}),
  })),
}))

const mounted: VueWrapper[] = []

const TOKEN = 'ztk-mailcal-bearer-9Kx3Wv7Lm2'
const PASSWORD = 'ztk-mailcal-password-4Mn8Bv2'
const REFRESH = 'ztk-mailcal-refresh-7Pq4Rx1'
const CLIENT_SECRET = 'ztk-mailcal-csec-2Yz9Kl5'

const jmapAccount = (over: Partial<MailCalAccountView> = {}): MailCalAccountView => ({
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
  ...over,
})

async function mountMailCal(accounts: MailCalAccountView[], extra: Record<string, Route> = {}) {
  const stub = stubApi({
    'GET /api/me/mail-calendar': { status: 200, body: accounts },
    'GET /api/mail-calendar/shared': { status: 200, body: [] },
    'GET /api/admin/mail-calendar': { status: 200, body: [] },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [{ id: 'bill', displayName: 'Bill' }] },
    ...extra,
  } satisfies Record<string, Route>)
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push('/settings/integrations?tab=mail-cal')
  const client = testQueryClient()
  const wrapper = mount(MailCalPage, { global: { plugins: [pinia, router, queryPlugin(client)] }, attachTo: document.body })
  mounted.push(wrapper)
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, client, ...stub }
}

const dialog = () => document.querySelector('[role="dialog"], [role="alertdialog"]') as HTMLElement | null
const dialogButton = (label: string) => [...dialog()!.querySelectorAll('button')].find((b) => b.textContent?.trim() === label) as HTMLButtonElement

describe('MailCalPage', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  it('shows_empty_state_when_no_accounts_are_connected', async () => {
    const { wrapper } = await mountMailCal([])
    expect(wrapper.get('[data-empty]').text()).toContain('No mail or calendar accounts connected')
  })

  it('connects_jmap_account_clears_secret_and_keeps_token_out_of_caches', async () => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    const saved = jmapAccount()
    const listRoute: Route = { status: 200, body: [] }
    const { wrapper, fetchMock, client } = await mountMailCal([], {
      'GET /api/me/mail-calendar': listRoute,
      'PUT /api/me/mail-calendar/fastmail': { status: 200, body: saved },
    })

    listRoute.body = [saved]

    await wrapper.get('[data-mail-cal-provider="fastmail"]').trigger('click')
    const bearerInput = wrapper.get('[data-mail-cal-bearer-token]')
    expect(bearerInput.attributes('type')).toBe('password')
    expect(bearerInput.attributes('autocomplete')).toBe('off')

    await wrapper.get('[data-mail-cal-label]').setValue('fastmail')
    await wrapper.get('[data-mail-cal-address]').setValue('alice@fastmail.com')
    await wrapper.get('[data-mail-cal-endpoint]').setValue('https://api.fastmail.com')
    await bearerInput.setValue(TOKEN)
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/me/mail-calendar/fastmail'))
    expect(put).toBeDefined()
    expect(JSON.parse(put![1]!.body as string)).toMatchObject({
      kind: 'jmap',
      accountAddress: 'alice@fastmail.com',
      endpoint: 'https://api.fastmail.com',
      bearerToken: TOKEN,
    })

    const cached = [
      ...client.getQueryCache().getAll().map((q) => JSON.stringify(q.state.data)),
      ...client.getMutationCache().getAll().map((m) => JSON.stringify(m.state.variables)),
      ...client.getMutationCache().getAll().map((m) => JSON.stringify(m.state.data)),
    ].join('\n')
    expect(cached).not.toContain(TOKEN)
    expect(wrapper.html()).not.toContain(TOKEN)
    expect(wrapper.get('[data-mail-cal-account="mc-1"]').text()).toContain('fastmail')
    expect(wrapper.get('[data-mail-cal-account="mc-1"]').text()).toContain('Mail')
  })

  it('connects_imap_smtp_account_with_tls_toggles', async () => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    const imapSaved = jmapAccount({
      id: 'mc-imap',
      label: 'workmail',
      kind: 'imap',
      accountAddress: 'alice@corp.test',
      endpoint: 'imap.corp.test:143',
      useTls: false,
      smtpEndpoint: 'smtp.corp.test:587',
      smtpUseTls: false,
    })
    const { wrapper, fetchMock } = await mountMailCal([], {
      'PUT /api/me/mail-calendar/workmail': { status: 200, body: imapSaved },
    })

    await wrapper.get('[data-mail-cal-provider="custom"]').trigger('click')
    await wrapper.get('[data-mail-cal-kind="imap"]').trigger('click')
    await wrapper.get('[data-mail-cal-label]').setValue('workmail')
    await wrapper.get('[data-mail-cal-address]').setValue('alice@corp.test')
    await wrapper.get('[data-mail-cal-endpoint]').setValue('imap.corp.test:143')
    await wrapper.get('[data-mail-cal-use-tls]').trigger('click')
    await wrapper.get('[data-mail-cal-username]').setValue('alice')
    await wrapper.get('[data-mail-cal-password]').setValue(PASSWORD)
    await wrapper.get('[data-mail-cal-smtp-endpoint]').setValue('smtp.corp.test:587')
    await wrapper.get('[data-mail-cal-smtp-use-tls]').trigger('click')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/me/mail-calendar/workmail'))
    expect(put).toBeDefined()
    expect(JSON.parse(put![1]!.body as string)).toMatchObject({
      kind: 'imap',
      accountAddress: 'alice@corp.test',
      endpoint: 'imap.corp.test:143',
      useTls: false,
      username: 'alice',
      password: PASSWORD,
      smtpEndpoint: 'smtp.corp.test:587',
      smtpUseTls: false,
    })
  })

  it('connects_caldav_and_google_accounts', async () => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    const calSaved = jmapAccount({
      id: 'mc-cal',
      label: 'workcal',
      kind: 'caldav',
      endpoint: 'https://caldav.corp.test:443',
      defaultCalendarId: '/calendars/alice/work/',
      supportsMail: false,
      supportsCalendar: true,
    })
    const googleSaved = jmapAccount({
      id: 'mc-goog',
      label: 'gmail',
      kind: 'google',
      accountAddress: 'alice@gmail.com',
      endpoint: 'https://gmail.googleapis.com:443',
      defaultCalendarId: 'primary',
      supportsMail: true,
      supportsCalendar: true,
    })
    const { wrapper, fetchMock } = await mountMailCal([], {
      'PUT /api/me/mail-calendar/workcal': { status: 200, body: calSaved },
      'PUT /api/me/mail-calendar/gmail': { status: 200, body: googleSaved },
    })

    // CalDAV
    await wrapper.get('[data-mail-cal-provider="custom"]').trigger('click')
    await wrapper.get('[data-mail-cal-kind="caldav"]').trigger('click')
    await wrapper.get('[data-mail-cal-label]').setValue('workcal')
    await wrapper.get('[data-mail-cal-address]').setValue('alice@corp.test')
    await wrapper.get('[data-mail-cal-endpoint]').setValue('https://caldav.corp.test')
    await wrapper.get('[data-mail-cal-password]').setValue(PASSWORD)
    await wrapper.get('[data-mail-cal-default-calendar]').setValue('/calendars/alice/work/')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const calPut = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/me/mail-calendar/workcal'))
    expect(JSON.parse(calPut![1]!.body as string)).toMatchObject({
      kind: 'caldav',
      defaultCalendarId: '/calendars/alice/work/',
      password: PASSWORD,
    })

    // Google (no custom endpoint field; manual OAuth sits inside collapsed details)
    await wrapper.get('[data-mail-cal-provider="google"]').trigger('click')
    expect(wrapper.find('[data-mail-cal-endpoint]').exists()).toBe(false)
    expect(wrapper.get('[data-mail-cal-client-secret]').attributes('type')).toBe('password')
    expect(wrapper.get('[data-mail-cal-refresh-token]').attributes('type')).toBe('password')

    await wrapper.get('[data-mail-cal-label]').setValue('gmail')
    await wrapper.get('[data-mail-cal-address]').setValue('alice@gmail.com')
    await wrapper.get('[data-mail-cal-client-id]').setValue('client-123')
    await wrapper.get('[data-mail-cal-client-secret]').setValue(CLIENT_SECRET)
    await wrapper.get('[data-mail-cal-refresh-token]').setValue(REFRESH)
    await wrapper.get('[data-mail-cal-default-calendar]').setValue('primary')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const googPut = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/me/mail-calendar/gmail'))
    expect(JSON.parse(googPut![1]!.body as string)).toMatchObject({
      kind: 'google',
      accountAddress: 'alice@gmail.com',
      endpoint: null,
      clientId: 'client-123',
      clientSecret: CLIENT_SECRET,
      refreshToken: REFRESH,
      defaultCalendarId: 'primary',
    })
  })

  it('tests_connection_and_renders_success_or_failure_inline', async () => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    const checkRoute: Route = { status: 200, body: { ok: true, accountDisplay: 'alice@fastmail.com', error: null } }
    const { wrapper, calls } = await mountMailCal([jmapAccount()], {
      'POST /api/me/mail-calendar/mc-1/check': checkRoute,
    })

    await wrapper.get('[data-mail-cal-test="mc-1"]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('POST /api/me/mail-calendar/mc-1/check')
    expect(wrapper.get('[data-mail-cal-check-result]').text()).toContain('Connection verified (alice@fastmail.com)')

    checkRoute.body = { ok: false, accountDisplay: null, error: 'Authentication failed.' }
    await wrapper.get('[data-mail-cal-test="mc-1"]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-mail-cal-check-result]').text()).toContain('Authentication failed.')
  })

  it('edits_existing_account_with_locked_label_and_deletes_with_confirmation', async () => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    const existing = jmapAccount()
    const listRoute: Route = { status: 200, body: [existing] }
    const { wrapper, calls } = await mountMailCal([existing], {
      'GET /api/me/mail-calendar': listRoute,
      'PUT /api/me/mail-calendar/fastmail': { status: 200, body: existing },
      'DELETE /api/me/mail-calendar/mc-1': { status: 204 },
    })

    await wrapper.get('[data-mail-cal-edit="mc-1"]').trigger('click')
    await flush()

    expect(wrapper.get('[data-mail-cal-edit-note]').text()).toContain('write-only')
    expect(wrapper.get('[data-mail-cal-label]').attributes('disabled')).toBeDefined()
    expect((wrapper.get('[data-mail-cal-address]').element as HTMLInputElement).value).toBe('alice@fastmail.com')

    await wrapper.get('[data-mail-cal-bearer-token]').setValue(TOKEN)
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('PUT /api/me/mail-calendar/fastmail')

    // Delete asks before deleting.
    await wrapper.get('[data-mail-cal-delete="mc-1"]').trigger('click')
    await flushPromises()
    expect(dialog()?.textContent).toContain("Delete 'fastmail'?")
    expect(calls.some((c) => c.startsWith('DELETE'))).toBe(false)

    dialogButton('Cancel').click()
    await flushPromises()
    expect(dialog()).toBeNull()
    expect(calls.some((c) => c.startsWith('DELETE'))).toBe(false)

    listRoute.body = []
    await wrapper.get('[data-mail-cal-delete="mc-1"]').trigger('click')
    await flushPromises()
    dialogButton('Delete account').click()
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('DELETE /api/me/mail-calendar/mc-1')
    expect(wrapper.get('[data-empty]').text()).toContain('No mail or calendar accounts connected')
  })

  it('shows_server_error_when_save_is_refused', async () => {
    const { wrapper } = await mountMailCal([], {
      'PUT /api/me/mail-calendar/fastmail': { status: 400, body: { title: 'Could not verify the mail/calendar credentials.' } },
    })

    await wrapper.get('[data-mail-cal-provider="fastmail"]').trigger('click')
    await wrapper.get('[data-mail-cal-label]').setValue('fastmail')
    await wrapper.get('[data-mail-cal-address]').setValue('alice@fastmail.com')
    await wrapper.get('[data-mail-cal-endpoint]').setValue('https://api.fastmail.com')
    await wrapper.get('[data-mail-cal-bearer-token]').setValue(TOKEN)
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-mail-cal-error]').text()).toBe('Could not verify the mail/calendar credentials.')
  })

  it('clears_hidden_secrets_on_protocol_switch_allows_plain_username_and_resets_errors_cleanly', async () => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    const existing = jmapAccount()
    const { wrapper, calls, fetchMock } = await mountMailCal([existing], {
      'PUT /api/me/mail-calendar/cal': { status: 200, body: jmapAccount({ id: 'mc-cal', label: 'cal', kind: 'caldav', accountAddress: 'jeff', supportsMail: false, supportsCalendar: true }) },
      'DELETE /api/me/mail-calendar/mc-1': { status: 500, body: { title: 'Delete failed.' } },
    })

    // Open the collapsed add form when an existing account is present, then select custom JMAP.
    await wrapper.get('[data-mail-cal-add-toggle]').trigger('click')
    await wrapper.get('[data-mail-cal-provider="custom"]').trigger('click')
    await wrapper.get('[data-mail-cal-kind="jmap"]').trigger('click')

    // Address field accepts plain usernames (type="text").
    expect(wrapper.get('[data-mail-cal-address]').attributes('type')).toBe('text')

    // Typing a JMAP bearer token then switching to IMAP clears the hidden token and requires an IMAP password.
    await wrapper.get('[data-mail-cal-label]').setValue('work')
    await wrapper.get('[data-mail-cal-address]').setValue('jeff')
    await wrapper.get('[data-mail-cal-endpoint]').setValue('imap.example.com:993')
    await wrapper.get('[data-mail-cal-bearer-token]').setValue(TOKEN)
    await wrapper.get('[data-mail-cal-kind="imap"]').trigger('click')
    await wrapper.get('form').trigger('submit')
    await flush()

    expect(wrapper.get('[data-mail-cal-error]').text()).toBe('Provide a password.')
    expect(calls.some((c) => c.startsWith('PUT'))).toBe(false)

    // CalDAV with plain username sends only CalDAV fields (no stale bearerToken).
    await wrapper.get('[data-mail-cal-kind="caldav"]').trigger('click')
    await wrapper.get('[data-mail-cal-label]').setValue('cal')
    await wrapper.get('[data-mail-cal-address]').setValue('jeff')
    await wrapper.get('[data-mail-cal-endpoint]').setValue('https://cal.example.com')
    await wrapper.get('[data-mail-cal-password]').setValue(PASSWORD)
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const calPut = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/me/mail-calendar/cal'))
    expect(calPut).toBeDefined()
    expect(JSON.parse(calPut![1]!.body as string)).toMatchObject({
      kind: 'caldav',
      accountAddress: 'jeff',
      password: PASSWORD,
      bearerToken: null,
    })

    // Failed delete closes confirmation dialog and surfaces error, and clicking Edit clears it.
    await wrapper.get('[data-mail-cal-delete="mc-1"]').trigger('click')
    await flushPromises()
    dialogButton('Delete account').click()
    for (let i = 0; i < 4; i++) await flush()

    expect(dialog()).toBeNull()
    expect(wrapper.get('[data-mail-cal-error]').text()).toBe('Delete failed.')

    await wrapper.get('[data-mail-cal-edit="mc-1"]').trigger('click')
    await flush()
    expect(wrapper.find('[data-mail-cal-error]').exists()).toBe(false)
  })

  it('toggles_shared_room_approval_on_personal_account_without_credentials', async () => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    const initial = jmapAccount({ allowInSharedRoomsWithApproval: false })
    const updated = jmapAccount({ allowInSharedRoomsWithApproval: true })
    const listRoute: Route = { status: 200, body: [initial] }
    const { wrapper, fetchMock } = await mountMailCal([initial], {
      'GET /api/me/mail-calendar': listRoute,
      'PUT /api/me/mail-calendar/mc-1/shared-rooms': { status: 200, body: updated },
    })

    listRoute.body = [updated]
    const toggle = wrapper.get('[data-mail-cal-toggle-shared="mc-1"]')
    expect(toggle.attributes('data-state')).toBe('unchecked')
    await toggle.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([input, init]) =>
      (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/me/mail-calendar/mc-1/shared-rooms'))
    expect(put).toBeDefined()
    expect(JSON.parse(put![1]!.body as string)).toEqual({ allowInSharedRoomsWithApproval: true })
    expect(wrapper.get('[data-mail-cal-toggle-shared="mc-1"]').attributes('data-state')).toBe('checked')
  })

  it('shows_readonly_shared_org_and_agent_accounts_for_non_admins', async () => {
    const family = jmapAccount({
      id: 'mc-org',
      label: 'family',
      scope: 'org',
      kind: 'caldav',
      accountAddress: 'family@home.test',
      supportsMail: false,
      supportsCalendar: true,
    })
    const { wrapper } = await mountMailCal([], {
      'GET /api/mail-calendar/shared': { status: 200, body: [family] },
    })

    const sharedSection = wrapper.get('[data-mail-cal-shared-section]')
    expect(sharedSection.text()).toContain('family')
    expect(sharedSection.text()).toContain('Organization')
    expect(sharedSection.find('[data-mail-cal-scope="org"]').exists()).toBe(false)
    expect(sharedSection.find('[data-mail-cal-delete="mc-org"]').exists()).toBe(false)
  })

  it('admin_creates_tests_and_deletes_org_and_agent_accounts_keeping_secrets_out_of_caches', async () => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    const orgSaved = jmapAccount({
      id: 'mc-org',
      label: 'family',
      scope: 'org',
      accountAddress: 'family@fastmail.com',
    })
    const agentSaved = jmapAccount({
      id: 'mc-agent',
      label: 'inbox',
      scope: 'agent',
      agentId: 'bill',
      accountAddress: 'bill@fastmail.com',
    })
    const adminListRoute: Route = { status: 200, body: [] }

    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession()
    session.me = { personId: 'p-1', orgId: 'o-1', displayName: 'Jeff', role: 'Admin', timeZone: 'UTC' } as never

    const stub = stubApi({
      'GET /api/me/mail-calendar': { status: 200, body: [] },
      'GET /api/admin/mail-calendar': adminListRoute,
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [{ id: 'bill', displayName: 'Bill' }] },
      'PUT /api/admin/mail-calendar/family': { status: 200, body: orgSaved },
      'PUT /api/admin/mail-calendar/inbox': { status: 200, body: agentSaved },
      'POST /api/admin/mail-calendar/mc-org/check': { status: 200, body: { ok: true, accountDisplay: 'family@fastmail.com', error: null } },
      'DELETE /api/admin/mail-calendar/mc-org': { status: 204 },
    })
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push('/settings/integrations?tab=mail-cal')
    const client = testQueryClient()
    const wrapper = mount(MailCalPage, { global: { plugins: [pinia, router, queryPlugin(client)] }, attachTo: document.body })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    const adminSection = wrapper.get('[data-mail-cal-shared-section]')
    adminListRoute.body = [orgSaved]

    // 1. Admin creates Org account
    await adminSection.get('[data-mail-cal-provider="fastmail"]').trigger('click')
    await adminSection.get('[data-mail-cal-label]').setValue('family')
    await adminSection.get('[data-mail-cal-address]').setValue('family@fastmail.com')
    await adminSection.get('[data-mail-cal-endpoint]').setValue('https://api.fastmail.com')
    await adminSection.get('[data-mail-cal-bearer-token]').setValue(TOKEN)
    await adminSection.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const orgPut = stub.fetchMock.mock.calls.find(([input, init]) =>
      (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/admin/mail-calendar/family'))
    expect(orgPut).toBeDefined()
    expect(JSON.parse(orgPut![1]!.body as string)).toMatchObject({
      scope: 'org',
      kind: 'jmap',
      accountAddress: 'family@fastmail.com',
      bearerToken: TOKEN,
    })

    // 2. Admin creates Agent account for 'bill' (re-open collapsed admin add form)
    adminListRoute.body = [orgSaved, agentSaved]
    await adminSection.get('[data-mail-cal-admin-add-toggle]').trigger('click')
    await adminSection.get('[data-mail-cal-scope="agent"]').trigger('click')
    await adminSection.get('[data-mail-cal-provider="fastmail"]').trigger('click')
    const agentSelect = wrapper.findAllComponents(Select).find((s) => s.find('[data-mail-cal-agent-select]').exists())
    expect(agentSelect).toBeDefined()
    agentSelect!.vm.$emit('update:modelValue', 'bill')
    await flush()
    await adminSection.get('[data-mail-cal-label]').setValue('inbox')
    await adminSection.get('[data-mail-cal-address]').setValue('bill@fastmail.com')
    await adminSection.get('[data-mail-cal-endpoint]').setValue('https://api.fastmail.com')
    await adminSection.get('[data-mail-cal-bearer-token]').setValue(TOKEN)
    await adminSection.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const agentPut = stub.fetchMock.mock.calls.find(([input, init]) =>
      (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/admin/mail-calendar/inbox'))
    expect(agentPut).toBeDefined()
    expect(JSON.parse(agentPut![1]!.body as string)).toMatchObject({
      scope: 'agent',
      agentId: 'bill',
      kind: 'jmap',
      accountAddress: 'bill@fastmail.com',
      bearerToken: TOKEN,
    })

    // 3. Test & delete org account
    await adminSection.get('[data-mail-cal-test="mc-org"]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(stub.calls).toContain('POST /api/admin/mail-calendar/mc-org/check')

    adminListRoute.body = [agentSaved]
    await adminSection.get('[data-mail-cal-delete="mc-org"]').trigger('click')
    await flushPromises()
    dialogButton('Delete account').click()
    for (let i = 0; i < 4; i++) await flush()
    expect(stub.calls).toContain('DELETE /api/admin/mail-calendar/mc-org')

    // 4. Token never enters caches or DOM
    const cached = [
      ...client.getQueryCache().getAll().map((q) => JSON.stringify(q.state.data)),
      ...client.getMutationCache().getAll().map((m) => JSON.stringify(m.state.variables)),
      ...client.getMutationCache().getAll().map((m) => JSON.stringify(m.state.data)),
    ].join('\n')
    expect(cached).not.toContain(TOKEN)
    expect(wrapper.html()).not.toContain(TOKEN)
  })

  it('shows_google_access_link_and_revocation_copy_on_google_mail_delete', async () => {
    const googleAcct: MailCalAccountView = {
      ...jmapAccount(),
      id: 'mc-google',
      label: 'gmail',
      kind: 'google',
      accountAddress: 'alice@gmail.com',
      endpoint: 'https://gmail.googleapis.com:443',
      supportsUpstreamRevocation: true,
      connectedAppsUrl: 'https://myaccount.google.com/permissions',
    }
    const { wrapper } = await mountMailCal([googleAcct, jmapAccount()])

    const googleCard = wrapper.get('[data-mail-cal-account="mc-google"]')
    const accessLink = googleCard.get('a[data-connected-apps-link]')
    expect(accessLink.attributes('href')).toBe('https://myaccount.google.com/permissions')
    expect(accessLink.attributes('target')).toBe('_blank')
    expect(accessLink.attributes('rel')).toContain('noopener')
    expect(accessLink.text()).toContain('Manage Google access')

    const jmapCard = wrapper.get('[data-mail-cal-account="mc-1"]')
    expect(jmapCard.find('a[data-connected-apps-link]').exists()).toBe(false)

    await googleCard.get('[data-mail-cal-delete="mc-google"]').trigger('click')
    await flushPromises()
    expect(dialog()?.textContent).toContain('revoke this Google OAuth grant')
    dialogButton('Cancel').click()
    await flushPromises()

    await jmapCard.get('[data-mail-cal-delete="mc-1"]').trigger('click')
    await flushPromises()
    expect(dialog()?.textContent).not.toContain('revoke this Google OAuth grant')
  })
})
