import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory } from 'vue-router'
import { toast } from 'vue-sonner'
import { createAppRouter } from '@/app/router'
import OnboardingChecklist from '@/features/admin/components/OnboardingChecklist.vue'
import SignInChooser from '@/features/auth/components/SignInChooser.vue'
import SignInPage from '@/features/auth/pages/SignInPage.vue'
import VerifyEmailPage from '@/features/auth/pages/VerifyEmailPage.vue'
import { useSession } from '@/features/auth/store'
import NotificationsPage from '@/features/settings/pages/NotificationsPage.vue'
import ProfileSettingsPage from '@/features/settings/pages/ProfileSettingsPage.vue'
import SetupPage from '@/features/setup/pages/SetupPage.vue'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('@simplewebauthn/browser', () => ({
  startRegistration: vi.fn(async () => ({ id: 'cred' })),
  startAuthentication: vi.fn(async () => ({ id: 'cred' })),
  browserSupportsWebAuthn: () => true,
}))

describe('Wave 2C User & Onboarding UI', () => {
  beforeEach(() => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    vi.spyOn(toast, 'error').mockImplementation(() => '')
    window.location.hash = ''
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
    window.location.hash = ''
  })

  describe('OnboardingChecklist', () => {
    it('does not render for non-admin users', async () => {
      const pinia = createPinia()
      setActivePinia(pinia)
      const session = useSession()
      session.me = { personId: 'p1', displayName: 'Member', role: 'Member', orgName: 'Meshstead' }
      const router = createAppRouter(createMemoryHistory())

      const { fetchMock } = stubApi({
        'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
        'GET /api/me': { status: 200, body: session.me },
      })
      const wrapper = mount(OnboardingChecklist, {
        global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      })
      await flush()

      expect(wrapper.find('[data-onboarding-checklist]').exists()).toBe(false)
      expect(fetchMock.mock.calls.some(([url]) => String(url).includes('/api/admin/onboarding'))).toBe(false)
    })

    it('renders steps for admin with incomplete checklist and dismisses on click', async () => {
      const pinia = createPinia()
      setActivePinia(pinia)
      const session = useSession()
      session.me = { personId: 'p1', displayName: 'Admin', role: 'Admin', orgName: 'Meshstead' }
      const router = createAppRouter(createMemoryHistory())

      const { fetchMock } = stubApi({
        'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
        'GET /api/me': { status: 200, body: session.me },
        'GET /api/admin/onboarding': {
          status: 200,
          body: {
            dismissed: false,
            hasNonDefaultOrgName: true,
            hasProvider: false,
            hasAgent: false,
            hasInvitedSomeone: false,
            hasSystemEmail: false,
          },
        },
        'POST /api/admin/onboarding/dismiss': { status: 204 },
      })

      const wrapper = mount(OnboardingChecklist, {
        global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      })
      await flush()
      await flush()

      expect(wrapper.find('[data-onboarding-checklist]').exists()).toBe(true)
      expect(wrapper.get('[data-onboarding-progress]').text()).toContain('1 of 4 core steps complete')
      expect(wrapper.get('[data-onboarding-step="provider"]').attributes('href')).toBe('/admin/agents?tab=providers')
      expect(wrapper.get('[data-onboarding-detect-local]').attributes('href')).toBe('/admin/agents?tab=providers&discover=local')
      expect(wrapper.get('[data-onboarding-step="agent"]').attributes('href')).toBe('/admin/agents')
      expect(wrapper.get('[data-onboarding-step="invite"]').attributes('href')).toBe('/admin/people')
      expect(wrapper.get('[data-onboarding-step="system-email"]').text()).toContain('Optional: Configure system email')

      await wrapper.get('[data-dismiss-onboarding]').trigger('click')
      await flush()
      await flush()

      const dismissCall = fetchMock.mock.calls.find(([url, init]) => String(url).includes('/api/admin/onboarding/dismiss') && init?.method === 'POST')
      expect(dismissCall).toBeTruthy()
      const refetchAfterDismiss = fetchMock.mock.calls.filter(([url]) => String(url).endsWith('/api/admin/onboarding'))
      expect(refetchAfterDismiss.length).toBeGreaterThanOrEqual(2)
    })

    it('hides when all core steps are complete', async () => {
      const pinia = createPinia()
      setActivePinia(pinia)
      const session = useSession()
      session.me = { personId: 'p1', displayName: 'Admin', role: 'Admin', orgName: 'Acme' }
      const router = createAppRouter(createMemoryHistory())

      stubApi({
        'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
        'GET /api/me': { status: 200, body: session.me },
        'GET /api/admin/onboarding': {
          status: 200,
          body: {
            dismissed: false,
            hasNonDefaultOrgName: true,
            hasProvider: true,
            hasAgent: true,
            hasInvitedSomeone: true,
            hasSystemEmail: false,
          },
        },
      })

      const wrapper = mount(OnboardingChecklist, {
        global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      })
      await flush()
      await flush()

      expect(wrapper.find('[data-onboarding-checklist]').exists()).toBe(false)
    })
  })

  describe('ProfileSettingsPage Email card', () => {
    it('shows SMTP note when unconfigured and saves email', async () => {
      setActivePinia(createPinia())
      const session = useSession()
      session.me = { personId: 'p1', displayName: 'Jeff', role: 'Member', orgName: 'Home' }

      const { fetchMock } = stubApi({
        'GET /api/me/profile': {
          status: 200,
          body: { displayName: 'Jeff', timeZone: 'UTC', location: null, units: 'Auto', about: null },
        },
        'GET /api/me/email': {
          status: 200,
          body: { email: 'old@example.com', systemEmailConfigured: false, emailVerified: false, pendingEmail: null },
        },
        'PUT /api/me/email': {
          status: 200,
          body: { email: 'new@example.com', systemEmailConfigured: false, emailVerified: false, pendingEmail: null },
        },
      })

      const wrapper = mount(ProfileSettingsPage, {
        global: { plugins: [queryPlugin(testQueryClient())] },
      })
      await flush()
      await flush()

      expect(wrapper.find('[data-smtp-unconfigured-note]').exists()).toBe(true)
      expect((wrapper.get('#profile-email').element as HTMLInputElement).value).toBe('old@example.com')

      await wrapper.get('#profile-email').setValue('new@example.com')
      await wrapper.get('[data-email-form]').trigger('submit')
      await flush()
      await flush()

      const put = fetchMock.mock.calls.find(([url, init]) => String(url).includes('/api/me/email') && init?.method === 'PUT')
      expect(JSON.parse(put![1]!.body as string)).toEqual({ email: 'new@example.com' })
      expect(toast.success).toHaveBeenCalledWith('Email saved.')
    })

    it('prompts for re-verification when PUT /api/me/email returns 401 and retries automatically', async () => {
      setActivePinia(createPinia())
      const session = useSession()
      session.me = { personId: 'p1', displayName: 'Jeff', role: 'Member', orgName: 'Home' }

      const table: Record<string, { status: number; body?: unknown }> = {
        'GET /api/me/profile': {
          status: 200,
          body: { displayName: 'Jeff', timeZone: 'UTC', location: null, units: 'Auto', about: null },
        },
        'GET /api/me/email': {
          status: 200,
          body: { email: 'old@example.com', systemEmailConfigured: true, emailVerified: true, pendingEmail: null },
        },
        'GET /api/me/sign-in': {
          status: 200,
          body: { name: 'jeff', passkey: true, password: true, ssoOnly: false, recentSignIn: false },
        },
        'GET /api/me/oidc': {
          status: 200,
          body: { linked: false, providerEnabled: false, providerDisplayName: null },
        },
        'POST /api/me/reverify/password': { status: 204 },
        'PUT /api/me/email': { status: 403, body: { title: 'Verify your identity again before making this change.' } },
      }
      const { fetchMock } = stubApi(table)

      const wrapper = mount(ProfileSettingsPage, {
        attachTo: document.body,
        global: { plugins: [queryPlugin(testQueryClient())] },
      })
      await flush()
      await flush()

      await wrapper.get('#profile-email').setValue('new@example.com')
      await wrapper.get('[data-email-form]').trigger('submit')
      for (let i = 0; i < 4; i++) await flush()

      const dialog = document.body.querySelector('[data-email-reverify-dialog]')
      expect(dialog).not.toBeNull()

      table['PUT /api/me/email'] = { status: 200, body: { email: 'old@example.com', systemEmailConfigured: true, emailVerified: true, pendingEmail: 'new@example.com' } }
      const pwInput = document.body.querySelector('#email-reverify-password') as HTMLInputElement
      pwInput.value = 'my-current-password'
      pwInput.dispatchEvent(new Event('input'))
      const pwForm = document.body.querySelector('[data-email-reverify-password-form]') as HTMLFormElement
      pwForm.dispatchEvent(new Event('submit', { cancelable: true }))
      for (let i = 0; i < 5; i++) await flush()

      const emailPuts = fetchMock.mock.calls.filter(([url, init]) => String(url).includes('/api/me/email') && init?.method === 'PUT')
      expect(emailPuts.length).toBe(2)
      expect(document.body.querySelector('[data-email-reverify-dialog]')).toBeNull()
      wrapper.unmount()
    })

    it('shows verified/unverified badges and pending email resend/cancel actions', async () => {
      setActivePinia(createPinia())
      const session = useSession()
      session.me = { personId: 'p1', displayName: 'Jeff', role: 'Member', orgName: 'Home' }

      const { fetchMock } = stubApi({
        'GET /api/me/profile': {
          status: 200,
          body: { displayName: 'Jeff', timeZone: 'UTC', location: null, units: 'Auto', about: null },
        },
        'GET /api/me/email': {
          status: 200,
          body: { email: 'old@example.com', systemEmailConfigured: true, emailVerified: true, pendingEmail: 'pending@example.com' },
        },
        'POST /api/me/email/resend-verification': { status: 204 },
        'DELETE /api/me/email/pending': {
          status: 200,
          body: { email: 'old@example.com', systemEmailConfigured: true, emailVerified: true, pendingEmail: null },
        },
      })

      const wrapper = mount(ProfileSettingsPage, {
        global: { plugins: [queryPlugin(testQueryClient())] },
      })
      await flush()
      await flush()

      expect(wrapper.find('[data-email-verified-badge]').exists()).toBe(true)
      expect(wrapper.find('[data-pending-email-banner]').text()).toContain('pending@example.com')

      await wrapper.get('[data-resend-verification]').trigger('click')
      await flush()
      expect(fetchMock.mock.calls.some(([u, init]) => String(u).includes('/api/me/email/resend-verification') && init?.method === 'POST')).toBe(true)

      await wrapper.get('[data-cancel-pending-email]').trigger('click')
      await flush()
      await flush()
      expect(wrapper.find('[data-pending-email-banner]').exists()).toBe(false)
    })

    it('disables Save email when blank or unchanged, removes email via ConfirmDialog, and replays null after reverify', async () => {
      setActivePinia(createPinia())
      const session = useSession()
      session.me = { personId: 'p1', displayName: 'Jeff', role: 'Member', orgName: 'Home' }

      const table: Record<string, { status: number; body?: unknown }> = {
        'GET /api/me/profile': {
          status: 200,
          body: { displayName: 'Jeff', timeZone: 'UTC', location: null, units: 'Auto', about: null },
        },
        'GET /api/me/email': {
          status: 200,
          body: { email: 'old@example.com', systemEmailConfigured: true, emailVerified: true, pendingEmail: null },
        },
        'GET /api/me/sign-in': {
          status: 200,
          body: { name: 'jeff', passkey: false, password: true, ssoOnly: false, recentSignIn: false },
        },
        'GET /api/me/oidc': {
          status: 200,
          body: { linked: false, providerEnabled: false, providerDisplayName: null },
        },
        'POST /api/me/reverify/password': { status: 204 },
        'PUT /api/me/email': { status: 403, body: { title: 'Verify your identity again before making this change.' } },
      }
      const { fetchMock } = stubApi(table)

      const wrapper = mount(ProfileSettingsPage, {
        attachTo: document.body,
        global: { plugins: [queryPlugin(testQueryClient())] },
      })
      await flush()
      await flush()

      expect(wrapper.text()).not.toContain('Leave blank and save to remove your email address.')
      expect(wrapper.get('[data-save-email]').attributes('disabled')).toBeDefined()

      // Typing a blank value keeps Save email disabled.
      await wrapper.get('#profile-email').setValue('   ')
      expect(wrapper.get('[data-save-email]').attributes('disabled')).toBeDefined()

      // Even if user typed something else in the input, confirming Remove email sends null and replays null after reverify!
      await wrapper.get('#profile-email').setValue('draft@example.com')
      await wrapper.get('[data-remove-email]').trigger('click')
      await flush()

      const confirmDialog = document.body.querySelector('[role="alertdialog"]')
      expect(confirmDialog?.textContent).toContain('Remove email address?')
      expect(confirmDialog?.textContent).toContain('offline digest')

      const confirmBtn = document.body.querySelector('[data-testid="confirm-remove-email"], [data-confirm-remove-email], [role="alertdialog"] button:last-child') as HTMLButtonElement
      confirmBtn.click()
      for (let i = 0; i < 4; i++) await flush()

      const reverifyDialog = document.body.querySelector('[data-email-reverify-dialog]')
      expect(reverifyDialog).not.toBeNull()
      expect(reverifyDialog?.textContent).toContain('remove your email address')

      table['PUT /api/me/email'] = {
        status: 200,
        body: { email: null, systemEmailConfigured: true, emailVerified: false, pendingEmail: null },
      }
      const pwInput = document.body.querySelector('#email-reverify-password') as HTMLInputElement
      pwInput.value = 'my-current-password'
      pwInput.dispatchEvent(new Event('input'))
      const pwForm = document.body.querySelector('[data-email-reverify-password-form]') as HTMLFormElement
      pwForm.dispatchEvent(new Event('submit', { cancelable: true }))
      for (let i = 0; i < 5; i++) await flush()

      const emailPuts = fetchMock.mock.calls.filter(([url, init]) => String(url).includes('/api/me/email') && init?.method === 'PUT')
      expect(emailPuts).toHaveLength(2)
      expect(JSON.parse(emailPuts[0]![1]!.body as string)).toEqual({ email: null })
      expect(JSON.parse(emailPuts[1]![1]!.body as string)).toEqual({ email: null })
      expect(toast.success).toHaveBeenCalledWith('Email removed.')
      expect(wrapper.find('[data-remove-email]').exists()).toBe(false)
      wrapper.unmount()
    })
  })

  describe('VerifyEmailPage & SignInPage label', () => {
    it('does not auto-POST on mount and verifies email on button click', async () => {
      const { fetchMock } = stubApi({
        'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
        'GET /api/me': { status: 401 },
        'POST /api/auth/email/verify': { status: 200, body: { email: 'jeff@example.com' } },
      })
      const pinia = createPinia()
      setActivePinia(pinia)
      const router = createAppRouter(createMemoryHistory())
      await router.push('/verify-email?token=tok-123')

      const wrapper = mount(VerifyEmailPage, {
        global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      })
      await flush()

      // Must NOT auto-POST on mount (protects against email link scanners)
      expect(fetchMock.mock.calls.some(([u]) => String(u).includes('/api/auth/email/verify'))).toBe(false)

      await wrapper.get('[data-confirm-verify-email]').trigger('click')
      await flush()
      await flush()

      const post = fetchMock.mock.calls.find(([u]) => String(u).includes('/api/auth/email/verify'))
      expect(JSON.parse(post![1]!.body as string)).toEqual({ token: 'tok-123' })
      expect(wrapper.get('[data-verify-email-success]').text()).toContain('jeff@example.com')
    })

    it('renders Username or email label on SignInPage', async () => {
      stubApi({
        'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
        'GET /api/me': { status: 401 },
        'GET /api/auth/oidc/status': { status: 200, body: { enabled: false, displayName: null, ssoOnly: false } },
      })
      const pinia = createPinia()
      setActivePinia(pinia)
      const router = createAppRouter(createMemoryHistory())
      await router.push('/signin')
      const wrapper = mount(SignInPage, { global: { plugins: [pinia, router] } })
      await flush()

      expect(wrapper.get('label[for="signin-name"]').text()).toBe('Username or email')
    })
  })

  describe('NotificationsPage Offline Email Digest card', () => {
    const notificationsGlobal = (qc: ReturnType<typeof testQueryClient>) => ({
      plugins: [queryPlugin(qc)],
      stubs: {
        AdminPage: { template: '<div><slot /></div>' },
        RouterLink: { props: ['to'], template: '<a :href="to"><slot /></a>' },
      },
    })

    it('shows hints when SMTP or email is missing and toggles digest when ready', async () => {
      setActivePinia(createPinia())

      stubApi({
        'GET /api/me/push': { status: 200, body: { vapidPublicKey: 'pk', devices: [] } },
        'GET /api/me/email-digest': { status: 200, body: { enabled: false, emailSet: false, systemEmailConfigured: false } },
      })

      const w1 = mount(NotificationsPage, { global: notificationsGlobal(testQueryClient()) })
      await flush()
      await flush()
      expect(w1.find('[data-digest-smtp-hint]').exists()).toBe(true)
      expect((w1.get('[data-toggle-digest]').element as HTMLButtonElement).disabled).toBe(true)

      stubApi({
        'GET /api/me/push': { status: 200, body: { vapidPublicKey: 'pk', devices: [] } },
        'GET /api/me/email-digest': { status: 200, body: { enabled: false, emailSet: false, systemEmailConfigured: true } },
      })

      const w2 = mount(NotificationsPage, { global: notificationsGlobal(testQueryClient()) })
      await flush()
      await flush()
      expect(w2.find('[data-digest-email-hint]').exists()).toBe(true)
      expect((w2.get('[data-toggle-digest]').element as HTMLButtonElement).disabled).toBe(true)

      const { fetchMock } = stubApi({
        'GET /api/me/push': { status: 200, body: { vapidPublicKey: 'pk', devices: [] } },
        'GET /api/me/email-digest': { status: 200, body: { enabled: false, emailSet: true, systemEmailConfigured: true } },
        'PUT /api/me/email-digest': { status: 200, body: { enabled: true, emailSet: true, systemEmailConfigured: true } },
      })

      const w3 = mount(NotificationsPage, { global: notificationsGlobal(testQueryClient()) })
      await flush()
      await flush()
      expect((w3.get('[data-toggle-digest]').element as HTMLButtonElement).disabled).toBe(false)

      await w3.get('[data-toggle-digest]').trigger('click')
      await flush()
      await flush()

      const put = fetchMock.mock.calls.find(([url, init]) => String(url).includes('/api/me/email-digest') && init?.method === 'PUT')
      expect(JSON.parse(put![1]!.body as string)).toEqual({ enabled: true })
      expect(w3.get('[data-toggle-digest]').text()).toContain('Turn off email digest')
    })
  })

  describe('SignInPage Recovery link', () => {
    it('toggles recovery form and requests recovery email', async () => {
      const { fetchMock } = stubApi({
        'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
        'GET /api/me': { status: 401 },
        'GET /api/auth/oidc/status': { status: 200, body: { enabled: false, displayName: null, ssoOnly: false } },
        'POST /api/auth/recovery/request': { status: 202 },
      })
      const pinia = createPinia()
      setActivePinia(pinia)
      const router = createAppRouter(createMemoryHistory())
      await router.push('/signin')
      const wrapper = mount(SignInPage, { global: { plugins: [pinia, router] } })
      await flush()

      expect(wrapper.find('form[data-way="recovery"]').exists()).toBe(false)
      await wrapper.get('[data-recovery-toggle]').trigger('click')
      expect(wrapper.find('form[data-way="recovery"]').exists()).toBe(true)

      await wrapper.get('#recovery-identifier').setValue('jeff@example.com')
      await wrapper.get('form[data-way="recovery"]').trigger('submit')
      await flush()
      await flush()

      const post = fetchMock.mock.calls.find(([url]) => String(url).includes('/api/auth/recovery/request'))
      expect(JSON.parse(post![1]!.body as string)).toEqual({ emailOrName: 'jeff@example.com' })
      expect(wrapper.find('[data-recovery-sent]').exists()).toBe(true)
    })
  })

  describe('Auto timezone capture on SetupPage & SignInChooser', () => {
    it('passes browser timeZone on completeSetup and registerPassword', async () => {
      const resolvedSpy = vi.spyOn(Intl.DateTimeFormat.prototype, 'resolvedOptions').mockReturnValue({
        timeZone: 'America/Chicago',
      } as Intl.ResolvedDateTimeFormatOptions)

      const { fetchMock } = stubApi({
        'GET /api/setup/status': { status: 200, body: { needsSetup: true } },
        'POST /api/setup': { status: 200, body: { personId: 'p1', inviteCode: 'inv-1' } },
        'POST /api/auth/invite': { status: 200, body: { displayName: 'Jeff', hasName: false, suggested: 'jeff' } },
        'POST /api/auth/password/register': { status: 204 },
        'GET /api/me': { status: 200, body: { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Acme' } },
        'POST /api/admin/providers/discover-local': { status: 200, body: { runtimes: [] } },
      })

      window.location.hash = '#token=abc123'
      const pinia = createPinia()
      setActivePinia(pinia)
      const router = createAppRouter(createMemoryHistory())
      await router.push('/setup')
      const wrapper = mount(SetupPage, { global: { plugins: [pinia, router] } })
      await flush()

      await wrapper.get('#org').setValue('Acme')
      await wrapper.get('#name').setValue('Jeff')
      await wrapper.get('form').trigger('submit')
      for (let i = 0; i < 3; i++) await flush()

      const setupPost = fetchMock.mock.calls.find(([url]) => String(url).endsWith('/api/setup'))
      expect(JSON.parse(setupPost![1]!.body as string).timeZone).toBe('America/Chicago')

      await wrapper.get('#invite-password').setValue('a long new password')
      await wrapper.get('form[data-way="password"]').trigger('submit')
      for (let i = 0; i < 3; i++) await flush()

      const regPost = fetchMock.mock.calls.find(([url]) => String(url).includes('/api/auth/password/register'))
      expect(JSON.parse(regPost![1]!.body as string).timeZone).toBe('America/Chicago')

      resolvedSpy.mockRestore()
    })

    it('passes browser timeZone on registerPasskey', async () => {
      const resolvedSpy = vi.spyOn(Intl.DateTimeFormat.prototype, 'resolvedOptions').mockReturnValue({
        timeZone: 'Europe/London',
      } as Intl.ResolvedDateTimeFormatOptions)

      const { fetchMock } = stubApi({
        'POST /api/auth/invite': { status: 200, body: { displayName: 'Jeff', hasName: false, suggested: 'jeff' } },
        'POST /api/auth/passkey/register/options': { status: 200, body: { challenge: 'c' } },
        'POST /api/auth/passkey/register': { status: 204 },
      })

      const router = createAppRouter(createMemoryHistory())
      const wrapper = mount(SignInChooser, {
        props: { inviteCode: 'inv-2' },
        global: { plugins: [router] },
      })
      await flush()
      await flush()

      await wrapper.get('[data-way="passkey"]').trigger('click')
      for (let i = 0; i < 4; i++) await flush()

      const passkeyPost = fetchMock.mock.calls.find(([url]) => String(url).endsWith('/api/auth/passkey/register'))
      expect(JSON.parse(passkeyPost![1]!.body as string).timeZone).toBe('Europe/London')

      resolvedSpy.mockRestore()
    })
  })
})
