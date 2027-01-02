import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import AuditLogTab from '@/features/admin/components/AuditLogTab.vue'
import PeoplePage from '@/features/admin/pages/PeoplePage.vue'
import SignInChooser from '@/features/auth/components/SignInChooser.vue'
import { passkeyErrorMessage } from '@/features/auth/messages'
import SignInPage from '@/features/auth/pages/SignInPage.vue'
import { useSession } from '@/features/auth/store'
import ProfileEmailCard from '@/features/settings/components/ProfileEmailCard.vue'
import SignInSettingsPage from '@/features/settings/pages/SignInSettingsPage.vue'
import { RECOVERY_CODES_WARNING } from '@/features/settings/useTotpSettings'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

vi.mock('@simplewebauthn/browser', () => ({
  startRegistration: vi.fn(async () => ({ id: 'cred-new' })),
  startAuthentication: vi.fn(async () => ({ id: 'cred-auth' })),
  browserSupportsWebAuthn: () => true,
}))

vi.mock('vue-sonner', () => ({
  toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() },
}))

vi.mock('@/shared/realtime/hub', () => ({
  createHub: () => ({
    start: vi.fn(async () => {}),
    stop: vi.fn(async () => {}),
    invoke: vi.fn(async () => {}),
  }),
}))

const mounted: VueWrapper[] = []

function makeRouter(path = '/') {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
  void router.push(path)
  return router
}

describe('G5 TOTP Auth, Settings, ProfileEmail, and Admin UI', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  it('preserves non-invite 403 explanation titles in passkeyErrorMessage', () => {
    expect(
      passkeyErrorMessage(
        new ApiError(403, 'fallback', 'Two-factor authentication is enabled on this account. Reset your password instead.'),
        'create',
      ),
    ).toBe('Two-factor authentication is enabled on this account. Reset your password instead.')
    expect(
      passkeyErrorMessage(new ApiError(403, 'fallback', "This invite link isn't valid any more."), 'create'),
    ).toBe('This invite link is no longer valid. Request a new one from an admin.')
  })

  it('SignInPage handles 2FA challenge, recovery toggle, cancel signout, and touch target classes', async () => {
    const routes: Record<string, Route> = {
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/auth/oidc/status': { status: 200, body: { enabled: false, displayName: null, ssoOnly: false } },
      'POST /api/auth/password/signin': { status: 200, body: { twoFactorRequired: true } },
      'POST /api/auth/totp/verify': { status: 200, body: { usedRecoveryCode: true, remainingRecoveryCodes: 9 } },
      'POST /api/auth/signout': { status: 204 },
      'GET /api/me': { status: 401 },
    }
    const { calls, fetchMock } = stubApi(routes)

    const pinia = createPinia()
    setActivePinia(pinia)
    const router = makeRouter('/signin?next=/rooms/r1')
    await router.isReady()
    const wrapper = mount(SignInPage, { global: { plugins: [pinia, router] }, attachTo: document.body })
    mounted.push(wrapper)
    await flush()

    calls.length = 0
    await wrapper.get('#signin-name').setValue('jeff')
    await wrapper.get('#signin-password').setValue('correct-password')
    await wrapper.get('form[data-way="password"]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    // Does NOT call /api/me until 2FA completes.
    expect(calls).not.toContain('GET /api/me')
    expect(wrapper.find('[data-totp-verify-form]').exists()).toBe(true)

    // Toggle button, submit button, and cancel button all enforce >= 44px touch target class.
    expect(wrapper.get('[data-totp-mode-toggle]').classes()).toContain('min-h-11')
    expect(wrapper.get('[data-totp-verify-submit]').classes()).toContain('min-h-11')
    expect(wrapper.get('[data-totp-cancel]').classes()).toContain('min-h-11')

    // Cancel clears the 2FA challenge cookie via signOut.
    await wrapper.get('[data-totp-cancel]').trigger('click')
    await flush()
    expect(calls).toContain('POST /api/auth/signout')
    expect(wrapper.find('[data-totp-verify-form]').exists()).toBe(false)
    // Password was cleared when challenge began.
    expect((wrapper.get('#signin-password').element as HTMLInputElement).value).toBe('')

    // Re-submit password, switch to recovery code, verify.
    routes['GET /api/me'] = { status: 200, body: { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Home' } }
    await wrapper.get('#signin-password').setValue('correct-password')
    await wrapper.get('form[data-way="password"]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    await wrapper.get('[data-totp-mode-toggle]').trigger('click')
    expect(wrapper.find('[data-totp-recovery-input]').exists()).toBe(true)
    await wrapper.get('[data-totp-recovery-input]').setValue('7K4M9-P2W8X')
    await wrapper.get('[data-totp-verify-form]').trigger('submit')
    for (let i = 0; i < 5; i++) await flush()

    const verifyCall = fetchMock.mock.calls.find(([u]) => String(u).includes('/api/auth/totp/verify'))
    expect(JSON.parse(verifyCall![1]!.body as string)).toEqual({ code: '7K4M9-P2W8X' })
    expect(calls).toContain('GET /api/me')
    expect(toast.info).toHaveBeenCalledWith('Signed in with a recovery code. 9 codes remaining.')
    expect(router.currentRoute.value.path).toBe('/rooms/r1')
  })

  it('SignInChooser hides passkey when invite.totpEnabled and completes 2FA before emitting done', async () => {
    stubApi({
      'POST /api/auth/invite': {
        status: 200,
        body: { displayName: 'Jeff', hasName: true, suggested: '', name: 'jeff', isRecovery: true, hasEmail: true, totpEnabled: true },
      },
      'POST /api/auth/password/register': { status: 200, body: { twoFactorRequired: true } },
      'POST /api/auth/totp/verify': { status: 200, body: { usedRecoveryCode: false } },
    })

    const router = makeRouter('/register?code=rec-1')
    await router.isReady()
    const wrapper = mount(SignInChooser, {
      props: { inviteCode: 'rec-1' },
      global: { plugins: [router] },
    })
    mounted.push(wrapper)
    for (let i = 0; i < 3; i++) await flush()

    expect(wrapper.find('[data-way="passkey"]').exists()).toBe(false)
    expect(wrapper.find('[data-totp-recovery-notice]').exists()).toBe(true)

    await wrapper.get('#invite-password').setValue('a brand new strong password')
    await wrapper.get('form[data-way="password"]').trigger('submit')
    for (let i = 0; i < 3; i++) await flush()

    expect(wrapper.emitted('done')).toBeUndefined()
    expect(wrapper.find('[data-totp-verify-form]').exists()).toBe(true)

    await wrapper.get('[data-totp-code-input]').setValue('123456')
    await wrapper.get('[data-totp-verify-form]').trigger('submit')
    for (let i = 0; i < 3; i++) await flush()

    expect(wrapper.emitted('done')).toHaveLength(1)
  })

  it('SignInSettingsPage handles TOTP setup, QR rendering, recovery codes cleanup, regenerate/disable inline errors, and pwd+totp session label', async () => {
    const recoveryCodes = [
      '11111-AAAAA', '22222-BBBBB', '33333-CCCCC', '44444-DDDDD', '55555-EEEEE',
      '66666-FFFFF', '77777-GGGGG', '88888-HHHHH', '99999-JJJJJ', '00000-KKKKK',
    ]
    const routes: Record<string, Route> = {
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/me/sign-in': {
        status: 200,
        body: { name: 'jeff', passkey: true, password: true, suggested: '', recentSignIn: true, canRemovePassword: true, totpEnabled: false, totpRecoveryCodesRemaining: 0 },
      },
      'GET /api/me/sessions': {
        status: 200,
        body: [
          { id: 's-1', signInMethod: 'pwd+totp', deviceLabel: 'Chrome', isPersistent: true, createdAt: '2026-12-30T10:00:00Z', lastSeenAt: '2026-12-30T10:05:00Z', isCurrent: true },
        ],
      },
      'POST /api/me/totp/setup': {
        status: 200,
        body: {
          secret: 'JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP',
          formattedSecret: 'JBSW Y3DP EHPK 3PXP JBSW Y3DP EHPK 3PXP',
          otpAuthUri: 'otpauth://totp/Meshstead:jeff?secret=JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP&issuer=Meshstead&algorithm=SHA1&digits=6&period=30',
          expiresAt: '2026-12-30T10:15:00Z',
        },
      },
      'POST /api/me/totp/confirm': {
        status: 200,
        body: { recoveryCodes, enabledAt: '2026-12-30T10:01:00Z' },
      },
      'POST /api/me/totp/recovery-codes/regenerate': {
        status: 400,
        body: { title: 'That code is not valid.' },
      },
      'POST /api/me/totp/disable': {
        status: 400,
        body: { title: 'That code is not valid.' },
      },
    }
    const { calls } = stubApi(routes)

    const pinia = createPinia()
    setActivePinia(pinia)
    const router = makeRouter('/settings/account?tab=sign-in')
    await router.isReady()
    const wrapper = mount(SignInSettingsPage, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-card="sessions"]').text()).toContain('Password + 2FA')
    await wrapper.get('[data-totp-setup-open]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const qrBox = document.body.querySelector('[data-totp-qr]')!
    expect(qrBox.className).toContain('bg-canvas')
    expect(qrBox.className).toContain('text-screen')
    expect(qrBox.querySelector('path')?.getAttribute('fill')).toBe('currentColor')

    // Confirm setup -> shows canonical copy and 10 recovery codes.
    const setupInput = document.body.querySelector('[data-totp-setup-code-input]') as HTMLInputElement
    setupInput.value = '654321'
    setupInput.dispatchEvent(new Event('input'))
    await flush()
    document.body.querySelector('[data-totp-setup-dialog] form')!.dispatchEvent(new Event('submit', { cancelable: true }))
    for (let i = 0; i < 4; i++) await flush()

    const recoveryDialog = document.body.querySelector('[data-totp-recovery-dialog]')!
    expect(recoveryDialog.textContent).toContain(RECOVERY_CODES_WARNING)
    expect(recoveryDialog.querySelectorAll('[data-recovery-code]')).toHaveLength(10)

    // Close clears one-time recovery codes immediately.
    ;(document.body.querySelector('[data-recovery-done]') as HTMLButtonElement).click()
    for (let i = 0; i < 3; i++) await flush()
    expect(document.body.querySelector('[data-totp-recovery-dialog]')).toBeNull()

    // Reload as enabled TOTP user.
    routes['GET /api/me/sign-in'] = {
      status: 200,
      body: { name: 'jeff', passkey: true, password: true, suggested: '', recentSignIn: true, canRemovePassword: true, totpEnabled: true, totpRecoveryCodesRemaining: 10, totpEnabledAt: '2026-12-30T10:01:00Z' },
    }
    wrapper.unmount()
    const wrapper2 = mount(SignInSettingsPage, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper2)
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper2.get('[data-totp-recovery-count]').text()).toContain('10 recovery codes remaining')

    // Remove password dialog warns about 2FA removal.
    await wrapper2.get('[data-remove-password]').trigger('click')
    await flush()
    expect(document.body.textContent).toContain(
      'Remove your password and username? Two-factor authentication and recovery codes for password sign-in will also be removed, and you will be signed out everywhere else.',
    )
    ;(document.body.querySelector('[data-confirm-cancel]') as HTMLButtonElement).click()
    await flush()

    // Regenerate 400 keeps dialog open with inline error.
    await wrapper2.get('[data-totp-regenerate-open]').trigger('click')
    await flush()
    const regenInput = document.body.querySelector('[data-totp-regenerate-input]') as HTMLInputElement
    regenInput.value = '000000'
    regenInput.dispatchEvent(new Event('input'))
    await flush()
    ;(document.body.querySelector('[data-testid="confirm-regenerate-totp"]') as HTMLButtonElement).click()
    for (let i = 0; i < 4; i++) await flush()
    expect(document.body.querySelector('[data-totp-regenerate-error]')?.textContent).toBe('That code is not valid.')

    routes['POST /api/me/totp/recovery-codes/regenerate'] = { status: 200, body: { recoveryCodes, generatedAt: '2026-12-30T10:10:00Z' } }
    ;(document.body.querySelector('[data-testid="confirm-regenerate-totp"]') as HTMLButtonElement).click()
    for (let i = 0; i < 4; i++) await flush()
    expect(document.body.querySelector('[data-totp-recovery-dialog]')).not.toBeNull()
    ;(document.body.querySelector('[data-recovery-done]') as HTMLButtonElement).click()
    await flush()

    // Disable 400 keeps dialog open with inline error; 204 closes and toasts.
    await wrapper2.get('[data-totp-disable-open]').trigger('click')
    await flush()
    const disableInput = document.body.querySelector('[data-totp-disable-input]') as HTMLInputElement
    disableInput.value = '000000'
    disableInput.dispatchEvent(new Event('input'))
    await flush()
    ;(document.body.querySelector('[data-testid="confirm-disable-totp"]') as HTMLButtonElement).click()
    for (let i = 0; i < 4; i++) await flush()
    expect(document.body.querySelector('[data-totp-disable-error]')?.textContent).toBe('That code is not valid.')

    routes['POST /api/me/totp/disable'] = { status: 204 }
    ;(document.body.querySelector('[data-testid="confirm-disable-totp"]') as HTMLButtonElement).click()
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('POST /api/me/totp/disable')
    expect(toast.success).toHaveBeenCalledWith('Two-factor authentication disabled. You are signed out everywhere else.')
  })

  it('prompts for TOTP code in both SignInSettingsPage and ProfileEmailCard password reverify forms', async () => {
    const table: Record<string, Route> = {
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/me/sign-in': {
        status: 200,
        body: { name: 'jeff', passkey: false, password: true, suggested: '', recentSignIn: false, totpEnabled: true },
      },
      'GET /api/me/oidc': { status: 200, body: { linked: false, providerEnabled: false, providerDisplayName: null } },
      'GET /api/me/email': {
        status: 200,
        body: { email: 'old@example.com', systemEmailConfigured: true, emailVerified: true, pendingEmail: null },
      },
      'PUT /api/me/email': { status: 403, body: { title: 'Verify your identity again before making this change.' } },
      'POST /api/me/reverify/password': { status: 204 },
    }
    const { fetchMock } = stubApi(table)
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = makeRouter('/settings/account?tab=sign-in')
    await router.isReady()

    // SignInSettingsPage stale session reverify + clicking Set up authenticator opens reverify instead of dialog
    const w1 = mount(SignInSettingsPage, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(w1)
    for (let i = 0; i < 4; i++) await flush()

    await w1.get('#reverify-password-input').setValue('my-pw')
    await w1.get('[data-reverify-totp-input]').setValue('123456')
    await w1.get('form[data-form="reverify-password"]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const firstReverify = fetchMock.mock.calls.find(([u]) => String(u).includes('/api/me/reverify/password'))
    expect(JSON.parse(firstReverify![1]!.body as string)).toEqual({ password: 'my-pw', code: '123456' })
    w1.unmount()

    // Clicking Set up authenticator with recentSignIn: false requests reverify instead of opening setup dialog
    table['GET /api/me/sign-in'] = {
      status: 200,
      body: { name: 'jeff', passkey: false, password: true, suggested: '', recentSignIn: false, totpEnabled: false },
    }
    const wStale = mount(SignInSettingsPage, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wStale)
    for (let i = 0; i < 4; i++) await flush()
    await wStale.get('[data-totp-setup-open]').trigger('click')
    await flush()
    expect(document.body.querySelector('[data-totp-setup-dialog]')).toBeNull()
    expect(wStale.find('[data-reverify-panel]').exists()).toBe(true)
    expect(fetchMock.mock.calls.some(([u]) => String(u).includes('/api/me/totp/setup'))).toBe(false)
    wStale.unmount()

    // A 403 mid-mutation closes the dialog and triggers requireReverify
    table['GET /api/me/sign-in'] = {
      status: 200,
      body: { name: 'jeff', passkey: false, password: true, suggested: '', recentSignIn: true, totpEnabled: true, totpRecoveryCodesRemaining: 5 },
    }
    table['POST /api/me/totp/disable'] = {
      status: 403,
      body: { title: 'Verify your identity again before making this change.' },
    }
    const w403 = mount(SignInSettingsPage, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(w403)
    for (let i = 0; i < 4; i++) await flush()
    expect(w403.find('[data-reverify-panel]').exists()).toBe(false)
    await w403.get('[data-totp-disable-open]').trigger('click')
    await flush()
    const disableInput = document.body.querySelector('[data-totp-disable-input]') as HTMLInputElement
    disableInput.value = '123456'
    disableInput.dispatchEvent(new Event('input'))
    await flush()
    ;(document.body.querySelector('[data-testid="confirm-disable-totp"]') as HTMLButtonElement).click()
    for (let i = 0; i < 4; i++) await flush()
    expect(document.body.querySelector('[data-totp-disable-input]')).toBeNull()
    expect(w403.find('[data-reverify-panel]').exists()).toBe(true)
    w403.unmount()

    // Restore stale state for ProfileEmailCard reverify dialog test
    table['GET /api/me/sign-in'] = {
      status: 200,
      body: { name: 'jeff', passkey: false, password: true, suggested: '', recentSignIn: false, totpEnabled: true },
    }

    // ProfileEmailCard reverify dialog includes TOTP input
    const w2 = mount(ProfileEmailCard, {
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(w2)
    for (let i = 0; i < 4; i++) await flush()

    await w2.get('#profile-email').setValue('new@example.com')
    await w2.get('[data-email-form]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    table['PUT /api/me/email'] = { status: 200, body: { email: 'old@example.com', systemEmailConfigured: true, emailVerified: true, pendingEmail: 'new@example.com' } }
    const pw = document.body.querySelector('#email-reverify-password') as HTMLInputElement
    pw.value = 'my-pw'
    pw.dispatchEvent(new Event('input'))
    const code = document.body.querySelector('[data-email-reverify-totp]') as HTMLInputElement
    code.value = '7K4M9-P2W8X'
    code.dispatchEvent(new Event('input'))
    await flush()
    document.body.querySelector('[data-email-reverify-password-form]')!.dispatchEvent(new Event('submit', { cancelable: true }))
    for (let i = 0; i < 5; i++) await flush()

    const reverifyCalls = fetchMock.mock.calls.filter(([u]) => String(u).includes('/api/me/reverify/password'))
    expect(JSON.parse(reverifyCalls[1]![1]!.body as string)).toEqual({ password: 'my-pw', code: '7K4M9-P2W8X' })
  })

  it('PeoplePage shows 2FA badge, hides Reset 2FA on self, resets disabled/active member, and invalidates people + audit caches', async () => {
    const qc = testQueryClient()
    const invalidateSpy = vi.spyOn(qc, 'invalidateQueries')

    const { calls } = stubApi({
      'GET /api/people': {
        status: 200,
        body: [
          { id: 'admin-self', displayName: 'Self Admin', role: 'Admin' },
          { id: 'm1', displayName: 'Alice', role: 'Member', disabledAt: '2026-12-20T00:00:00Z' },
        ],
      },
      'GET /api/admin/people/sign-in': {
        status: 200,
        body: [
          { personId: 'admin-self', name: 'self', passkey: true, password: true, totp: true },
          { personId: 'm1', name: 'alice', passkey: false, password: true, totp: true },
        ],
      },
      'POST /api/admin/people/m1/reset-totp': { status: 204 },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/admin/audit-log': {
        status: 200,
        body: [
          { id: 'a1', category: 'org', kind: 'PersonTotpReset', actor: 'admin-self', subject: 'm1', roomId: null, jobId: null, agentId: null, host: null, port: null, at: '2026-12-30T10:00:00Z' },
        ],
      },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    useSession().me = { personId: 'admin-self', displayName: 'Self Admin', role: 'Admin', orgName: 'Home' }

    const wrapper = mount(PeoplePage, {
      global: { plugins: [pinia, queryPlugin(qc)] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    const selfRow = wrapper.get('[data-person-row="admin-self"]')
    expect(selfRow.find('[data-person-2fa-badge]').exists()).toBe(true)
    expect(selfRow.find('[data-testid="person-reset-totp"]').exists()).toBe(false)

    const aliceRow = wrapper.get('[data-person-row="m1"]')
    expect(aliceRow.find('[data-person-2fa-badge]').exists()).toBe(true)
    await aliceRow.get('[data-testid="person-reset-totp"]').trigger('click')
    await flush()

    const confirmBtn = document.body.querySelector('[data-testid="confirm-reset-totp"]') as HTMLButtonElement
    confirmBtn.click()
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('POST /api/admin/people/m1/reset-totp')
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.people.root() })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.adminAudit.root() })

    const auditWrapper = mount(AuditLogTab, {
      global: { plugins: [pinia, queryPlugin(qc)] },
    })
    mounted.push(auditWrapper)
    for (let i = 0; i < 4; i++) await flush()
    expect(auditWrapper.text()).toContain('Reset member two-factor authentication')
  })
})
