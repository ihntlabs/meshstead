import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { oidcErrorMessage } from '@/features/auth/messages'
import SignInSettingsPage from '@/features/settings/pages/SignInSettingsPage.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

vi.mock('@simplewebauthn/browser', () => ({
  startRegistration: vi.fn(async () => ({ id: 'cred-new' })),
  startAuthentication: vi.fn(async () => ({ id: 'cred-auth' })),
  browserSupportsWebAuthn: () => true,
}))

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))

const mounted: VueWrapper[] = []

async function mountPage(
  mine: {
    name: string | null
    passkey: boolean
    password: boolean
    suggested: string
    recentSignIn?: boolean
    passkeyCount?: number
    canRemovePassword?: boolean
    ssoOnly?: boolean
  },
  extra: Record<string, Route> = {},
  initialUrl = '/settings/account?tab=sign-in',
) {
  const stub = stubApi({
    'GET /api/me/sign-in': { status: 200, body: mine },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    ...extra,
  })
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push(initialUrl)
  const wrapper = mount(SignInSettingsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
  mounted.push(wrapper)
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, router, ...stub }
}

describe('SignInSettingsPage', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  it('with_a_password_offers_a_change_and_a_rename', async () => {
    const { wrapper, fetchMock } = await mountPage(
      { name: 'jeff', passkey: true, password: true, suggested: '' },
      { 'POST /api/me/sign-in-name': { status: 204 } },
    )

    expect(wrapper.text()).toContain('Sign-in methods: passkey and password')
    // Collapsed on load so no simultaneous current-password inputs mount.
    expect(wrapper.find('#current-password').exists()).toBe(false)
    expect(wrapper.find('form[data-form="rename"]').exists()).toBe(false)
    expect(wrapper.find('form[data-form="add"]').exists()).toBe(false)

    await wrapper.get('[data-open-change-password]').trigger('click')
    expect(wrapper.find('#current-password').exists()).toBe(true)

    await wrapper.get('[data-open-rename]').trigger('click')
    expect(wrapper.find('#current-password').exists()).toBe(false)
    await wrapper.get('#rename-name').setValue('jeff.j')
    await wrapper.get('#rename-password').setValue('my current password')
    await wrapper.get('form[data-form="rename"]').trigger('submit')
    for (let i = 0; i < 3; i++) await flush()

    const post = fetchMock.mock.calls.find(([input]) => String(input).includes('/api/me/sign-in-name'))
    expect(JSON.parse(post![1]!.body as string)).toEqual({ name: 'jeff.j', password: 'my current password' })
  })

  it('without_a_password_offers_to_add_one_with_the_suggested_name', async () => {
    const { wrapper } = await mountPage({ name: null, passkey: true, password: false, suggested: 'jeff' })

    expect(wrapper.text()).toContain('Sign-in methods: passkey')
    expect(wrapper.find('#current-password').exists()).toBe(false)
    expect(wrapper.find('form[data-form="rename"]').exists()).toBe(false)
    expect((wrapper.get('#add-name').element as HTMLInputElement).value).toBe('jeff')
    expect(wrapper.get('form[data-form="add"]').text()).toContain('Add a password')
  })

  it('stale_passkey_session_offers_inline_reverify_and_hides_after_verify', async () => {
    const routes: Record<string, Route> = {
      'GET /api/me/sign-in': { status: 200, body: { name: null, passkey: true, password: false, suggested: 'jeff', recentSignIn: false } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/me': { status: 200, body: { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Home' } },
      'POST /api/me/reverify/passkey/options': { status: 200, body: { challenge: 'abc' } },
      'POST /api/me/reverify/passkey': { status: 204 },
    }
    const stub = stubApi(routes)
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push('/settings/account?tab=sign-in')
    const wrapper = mount(SignInSettingsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('[data-passkey-verify]').exists()).toBe(true)

    routes['GET /api/me/sign-in'] = {
      status: 200,
      body: { name: null, passkey: true, password: false, suggested: 'jeff', recentSignIn: true },
    }
    await wrapper.get('[data-verify-passkey]').trigger('click')
    for (let i = 0; i < 6; i++) await flush()

    expect(stub.calls).toContain('POST /api/me/reverify/passkey/options')
    expect(stub.calls).toContain('POST /api/me/reverify/passkey')
    expect(stub.calls.some((c) => c.includes('/api/auth/passkey/signin'))).toBe(false)
    expect(wrapper.find('[data-passkey-verify]').exists()).toBe(false)
  })

  it('403_from_add_password_surfaces_inline_passkey_verification', async () => {
    const { wrapper } = await mountPage(
      { name: null, passkey: true, password: false, suggested: 'jeff', recentSignIn: true },
      { 'POST /api/me/password/new': { status: 403, body: { title: 'Sign in again first, then add a password.' } } },
    )

    expect(wrapper.find('[data-passkey-verify]').exists()).toBe(false)

    await wrapper.get('#add-password').setValue('correct horse battery')
    await wrapper.get('form[data-form="add"]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-error]').text()).toBe('Sign in again first, then add a password.')
    expect(wrapper.find('[data-passkey-verify]').exists()).toBe(true)
  })

  it('lists_adds_renames_revokes_passkeys_and_enforces_last_passkey_lockout', async () => {
    const pk1 = { id: 'pk-1', name: 'MacBook Touch ID', createdAt: '2026-06-01T00:00:00Z', transports: ['internal'], isBackedUp: true }
    const pk2 = { id: 'pk-2', name: 'YubiKey', createdAt: '2026-06-02T00:00:00Z', transports: ['usb'], isBackedUp: false }

    const { wrapper, fetchMock, calls } = await mountPage(
      { name: null, passkey: true, password: false, suggested: 'jeff', recentSignIn: true, passkeyCount: 2 },
      {
        'GET /api/me/passkeys': { status: 200, body: { passkeys: [pk1, pk2], canRemoveLast: false } },
        'POST /api/me/passkeys/options': { status: 200, body: { challenge: 'reg' } },
        'POST /api/me/passkeys': { status: 201, body: { id: 'pk-3', name: 'Phone', createdAt: '2026-06-03T00:00:00Z', transports: ['hybrid'], isBackedUp: true } },
        'PUT /api/me/passkeys/pk-1': { status: 200, body: { ...pk1, name: 'Work MacBook' } },
        'DELETE /api/me/passkeys/pk-2': { status: 204 },
      },
    )

    const card = wrapper.get('[data-card="passkeys"]')
    expect(card.text()).toContain('MacBook Touch ID')
    expect(card.text()).toContain('Synced')
    expect(card.text()).toContain('This device')
    expect(card.text()).toContain('YubiKey')
    expect(card.text()).toContain('Device-bound')

    // Add passkey
    await card.get('[data-passkey-add-open]').trigger('click')
    await card.get('#new-passkey-name').setValue('Phone')
    await card.get('form[data-form="passkey-add"]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('POST /api/me/passkeys/options')
    const addCall = fetchMock.mock.calls.find(([u, init]) => String(u).endsWith('/api/me/passkeys') && init?.method === 'POST')
    expect(JSON.parse(addCall![1]!.body as string)).toMatchObject({ name: 'Phone' })

    // Rename passkey
    await card.get('[data-passkey-id="pk-1"] [data-passkey-rename]').trigger('click')
    await card.get('[data-passkey-rename-input]').setValue('Work MacBook')
    await card.get('form[data-form="passkey-rename"]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('PUT /api/me/passkeys/pk-1')

    // Delete passkey via ConfirmDialog
    await card.get('[data-passkey-id="pk-2"] [data-passkey-delete]').trigger('click')
    await flush()
    const confirmBtn = document.body.querySelector('[data-testid="confirm-delete-passkey"]') as HTMLButtonElement
    expect(confirmBtn).toBeTruthy()
    confirmBtn.click()
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('DELETE /api/me/passkeys/pk-2')
  })

  it('disables_removing_last_passkey_when_canRemoveLast_is_false', async () => {
    const pk1 = { id: 'pk-1', name: null, createdAt: '2026-06-01T00:00:00Z', transports: ['internal'], isBackedUp: false }
    const { wrapper } = await mountPage(
      { name: null, passkey: true, password: false, suggested: 'jeff', recentSignIn: true, passkeyCount: 1 },
      { 'GET /api/me/passkeys': { status: 200, body: { passkeys: [pk1], canRemoveLast: false } } },
    )

    const card = wrapper.get('[data-card="passkeys"]')
    expect(card.text()).toContain('Passkey')
    expect(card.find('[data-passkey-last-guard]').exists()).toBe(true)
    const delBtn = card.get('[data-passkey-delete]').element as HTMLButtonElement
    expect(delBtn.disabled).toBe(true)
  })

  it('removes_password_behind_confirm_dialog_when_allowed', async () => {
    const { wrapper, calls } = await mountPage(
      { name: 'jeff', passkey: true, password: true, suggested: '', recentSignIn: true, passkeyCount: 1, canRemovePassword: true },
      { 'DELETE /api/me/password': { status: 204 } },
    )

    await wrapper.get('[data-remove-password]').trigger('click')
    await flush()
    const confirmBtn = document.body.querySelector('[data-testid="confirm-remove-password"]') as HTMLButtonElement
    expect(confirmBtn).toBeTruthy()
    confirmBtn.click()
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('DELETE /api/me/password')
  })

  it('lists_active_sessions_and_revokes_other_sessions', async () => {
    const s1 = { id: 's-1', signInMethod: 'passkey', deviceLabel: 'Chrome on macOS', isPersistent: false, createdAt: '2026-06-01T10:00:00Z', lastSeenAt: '2026-06-01T10:05:00Z', isCurrent: true }
    const s2 = { id: 's-2', signInMethod: 'pwd', deviceLabel: 'Firefox on Linux', isPersistent: true, createdAt: '2026-06-01T09:00:00Z', lastSeenAt: '2026-06-01T09:30:00Z', isCurrent: false }

    const { wrapper, calls } = await mountPage(
      { name: 'jeff', passkey: true, password: true, suggested: '', recentSignIn: true },
      {
        'GET /api/me/sessions': { status: 200, body: [s1, s2] },
        'DELETE /api/me/sessions/s-2': { status: 204 },
        'POST /api/me/sessions/sign-out-others': { status: 200, body: { revokedCount: 1 } },
      },
    )

    const card = wrapper.get('[data-card="sessions"]')
    expect(card.text()).toContain('Chrome on macOS')
    expect(card.text()).toContain('Firefox on Linux')
    expect(card.find('[data-session-id="s-1"] [data-session-current]').exists()).toBe(true)
    expect(card.find('[data-session-id="s-1"] [data-session-revoke]').exists()).toBe(false)
    expect(card.find('[data-session-id="s-2"] [data-session-revoke]').exists()).toBe(true)

    // Revoke single session
    await card.get('[data-session-id="s-2"] [data-session-revoke]').trigger('click')
    await flush()
    ;(document.body.querySelector('[data-testid="confirm-revoke-session"]') as HTMLButtonElement).click()
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('DELETE /api/me/sessions/s-2')

    // Sign out all other sessions
    await card.get('[data-sessions-signout-others]').trigger('click')
    await flush()
    ;(document.body.querySelector('[data-testid="confirm-signout-others"]') as HTMLButtonElement).click()
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('POST /api/me/sessions/sign-out-others')
  })

  it('supports_password_reverify_and_reads_then_strips_sso_error_preserving_tab', async () => {
    const { wrapper, router, calls } = await mountPage(
      { name: 'jeff', passkey: false, password: true, suggested: '', recentSignIn: false },
      { 'POST /api/me/reverify/password': { status: 204 } },
      '/settings/account?tab=sign-in&sso_error=reauth_required',
    )

    expect(wrapper.get('[data-sso-error-banner]').text()).toContain(oidcErrorMessage('reauth_required'))
    expect(router.currentRoute.value.query.sso_error).toBeUndefined()
    expect(router.currentRoute.value.query.tab).toBe('sign-in')

    await wrapper.get('#reverify-password-input').setValue('my-secret-password')
    await wrapper.get('form[data-form="reverify-password"]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('POST /api/me/reverify/password')
  })
})
