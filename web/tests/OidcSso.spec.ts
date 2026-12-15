import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { createAppRouter } from '@/app/router'
import SsoAdminTab from '@/features/admin/components/SsoAdminTab.vue'
import SignInChooser from '@/features/auth/components/SignInChooser.vue'
import { oidcErrorMessage } from '@/features/auth/messages'
import SignInPage from '@/features/auth/pages/SignInPage.vue'
import SignInSettingsPage from '@/features/settings/pages/SignInSettingsPage.vue'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('@simplewebauthn/browser', () => ({
  startRegistration: vi.fn(async () => ({ id: 'cred' })),
  startAuthentication: vi.fn(async () => ({ id: 'cred' })),
  browserSupportsWebAuthn: () => true,
}))

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))

const mounted: VueWrapper[] = []

describe('OIDC SSO UI', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  it('shows SSO button on SignInPage when enabled and hides when disabled', async () => {
    stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 401 },
      'GET /api/auth/oidc/status': { status: 200, body: { enabled: true, displayName: 'Okta', ssoOnly: false } },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createAppRouter(createMemoryHistory())
    await router.push('/signin')
    const wrapper = mount(SignInPage, { global: { plugins: [pinia, router] } })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    const btn = wrapper.find('button[data-way="oidc"]')
    expect(btn.exists()).toBe(true)
    expect(btn.text()).toContain('Sign in with Okta')
    expect(wrapper.find('button[data-way="passkey"]').exists()).toBe(true)
    expect(wrapper.find('form[data-way="password"]').exists()).toBe(true)

    stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 401 },
      'GET /api/auth/oidc/status': { status: 200, body: { enabled: false, displayName: null, ssoOnly: false } },
    })
    const pinia2 = createPinia()
    setActivePinia(pinia2)
    const router2 = createAppRouter(createMemoryHistory())
    await router2.push('/signin')
    const wrapper2 = mount(SignInPage, { global: { plugins: [pinia2, router2] } })
    mounted.push(wrapper2)
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper2.find('button[data-way="oidc"]').exists()).toBe(false)
  })

  it('hides local sign-in controls on SignInPage in SSO-only mode and strips sso_error preserving next', async () => {
    stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 401 },
      'GET /api/auth/oidc/status': { status: 200, body: { enabled: true, displayName: 'Okta', ssoOnly: true } },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createAppRouter(createMemoryHistory())
    await router.push('/signin?sso_error=domain_not_allowed&next=%2Fboards')
    const wrapper = mount(SignInPage, { global: { plugins: [pinia, router] } })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-signin-error]').text()).toContain(oidcErrorMessage('domain_not_allowed'))
    expect(router.currentRoute.value.query.sso_error).toBeUndefined()
    expect(router.currentRoute.value.query.next).toBe('/boards')
    expect(wrapper.find('button[data-way="oidc"]').exists()).toBe(true)
    expect(wrapper.find('[data-sso-only-note]').exists()).toBe(true)
    expect(wrapper.find('button[data-way="passkey"]').exists()).toBe(false)
    expect(wrapper.find('form[data-way="password"]').exists()).toBe(false)
  })

  it('SignInChooser handles ssoOnly invite vs recovery invite', async () => {
    stubApi({
      'POST /api/auth/invite': {
        status: 200,
        body: { displayName: 'Alice', hasName: false, suggested: 'alice', ssoOnly: true, isRecovery: false },
      },
    })
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push('/register?code=c1')
    const wrapper = mount(SignInChooser, { props: { inviteCode: 'c1' }, global: { plugins: [router] } })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('[data-sso-only-invite]').exists()).toBe(true)
    expect(wrapper.find('button[data-way="passkey"]').exists()).toBe(false)
    expect(wrapper.find('form[data-way="password"]').exists()).toBe(false)

    stubApi({
      'POST /api/auth/invite': {
        status: 200,
        body: { displayName: 'Alice', hasName: true, suggested: '', name: 'alice', ssoOnly: true, isRecovery: true },
      },
    })
    const wrapper2 = mount(SignInChooser, { props: { inviteCode: 'c2' }, global: { plugins: [router] } })
    mounted.push(wrapper2)
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper2.find('[data-recovery-invite]').exists()).toBe(true)
    expect(wrapper2.find('button[data-way="passkey"]').exists()).toBe(true)
    expect(wrapper2.find('form[data-way="password"]').exists()).toBe(true)
  })

  it('shows link and unlink guard in SignInSettingsPage', async () => {
    const { fetchMock } = stubApi({
      'GET /api/me/sign-in': { status: 200, body: { name: null, passkey: false, password: false, suggested: 'alice' } },
      'GET /api/me/oidc': {
        status: 200,
        body: {
          providerEnabled: true,
          providerDisplayName: 'Google',
          linked: true,
          email: 'alice@example.com',
          displayName: 'Alice',
          linkedAt: '2026-06-01T00:00:00Z',
          canUnlink: false,
        },
      },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push('/settings/sign-in')
    const wrapper = mount(SignInSettingsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.text()).toContain('Sign-in methods: single sign-on')
    const card = wrapper.get('[data-card="oidc"]')
    expect(card.text()).toContain('alice@example.com')
    expect(card.text()).toContain('Add a password or passkey before unlinking')
    const unlinkBtn = card.get('button[data-oidc-unlink]')
    expect((unlinkBtn.element as HTMLButtonElement).disabled).toBe(true)
    expect(fetchMock.mock.calls.some(([u]) => String(u).includes('/api/me/oidc'))).toBe(true)
  })

  it('renders status badge, inline callback URL, collapsed advanced options, secret toggle, discovery test, and save in SsoAdminTab', async () => {
    const { fetchMock } = stubApi({
      'GET /api/admin/oidc': {
        status: 200,
        body: {
          configured: false,
          enabled: false,
          ssoOnly: false,
          unlinkedActiveMemberCount: 0,
          oidcOnlyMemberCount: 0,
          providerDisplay: 'Single sign-on',
          issuerUrl: '',
          clientId: '',
          clientSecretSet: false,
          clientSecretLast4: null,
          scopes: ['openid', 'profile', 'email'],
          allowedEmailDomains: [],
          autoProvisionUsers: false,
          callbackUrl: 'https://meshstead.example.org/api/auth/oidc/callback',
          updatedAt: null,
        },
      },
      'POST /api/admin/oidc/test': {
        status: 200,
        body: {
          configured: true,
          reachable: true,
          statusCode: 200,
          latencyMs: 42,
          authorizationEndpoint: 'https://login.microsoftonline.com/tenant/oauth2/v2.0/authorize',
          tokenEndpoint: 'https://login.microsoftonline.com/tenant/oauth2/v2.0/token',
          jwkCount: 3,
        },
      },
      'PUT /api/admin/oidc': { status: 204 },
    })

    const wrapper = mount(SsoAdminTab, { global: { plugins: [queryPlugin(testQueryClient())] }, attachTo: document.body })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    // No placebo presets and no raw browser checkboxes
    expect(wrapper.findAll('[data-preset]')).toHaveLength(0)
    expect(wrapper.findAll('input[type="checkbox"]')).toHaveLength(0)

    // Status badge in CardHeader
    const statusBadge = wrapper.get('[data-sso-status]')
    expect(statusBadge.text()).toBe('Not configured')
    expect(statusBadge.attributes('data-variant')).toBe('outline')

    // Inline read-only Callback URL input
    const callbackInput = wrapper.get('input[data-callback-url]').element as HTMLInputElement
    expect(callbackInput.readOnly).toBe(true)
    expect(callbackInput.value).toBe('https://meshstead.example.org/api/auth/oidc/callback')

    // Advanced options collapsed by default on fresh setup
    const advancedDetails = wrapper.get('details[data-advanced-options]')
    expect((advancedDetails.element as HTMLDetailsElement).open).toBe(false)

    // Password reveal toggle
    const secretInput = wrapper.get('#oidc-client-secret')
    expect(secretInput.attributes('type')).toBe('password')
    const toggleBtn = wrapper.get('button[aria-label="Show client secret"]')
    expect(toggleBtn.attributes('aria-pressed')).toBe('false')
    await toggleBtn.trigger('click')
    expect(secretInput.attributes('type')).toBe('text')
    expect(toggleBtn.attributes('aria-pressed')).toBe('true')
    expect(toggleBtn.attributes('aria-label')).toBe('Hide client secret')
    await toggleBtn.trigger('click')
    expect(secretInput.attributes('type')).toBe('password')

    // Enable SSO via design-system Checkbox (#oidc-enabled)
    const enabledBox = wrapper.get('#oidc-enabled')
    expect(enabledBox.attributes('role')).toBe('checkbox')
    expect(wrapper.get('#oidc-sso-only').attributes('disabled')).toBeDefined()
    await enabledBox.trigger('click')
    expect(enabledBox.attributes('data-state')).toBe('checked')
    expect(wrapper.get('#oidc-sso-only').attributes('disabled')).toBeUndefined()

    // Open Advanced options to edit displayName, domains, and auto-provision
    ;(advancedDetails.element as HTMLDetailsElement).open = true
    await advancedDetails.trigger('toggle')
    expect((advancedDetails.element as HTMLDetailsElement).open).toBe(true)
    await wrapper.get('#oidc-display-name').setValue('Microsoft')
    await wrapper.get('#oidc-domains').setValue('acme.com')
    await wrapper.get('#oidc-auto-provision').trigger('click')

    // Fill core connection fields and run discovery test
    await wrapper.get('#oidc-issuer').setValue('https://login.microsoftonline.com/tenant/v2.0')
    await wrapper.get('#oidc-client-id').setValue('client-123')
    await wrapper.get('#oidc-client-secret').setValue('super-secret')

    await wrapper.get('button[data-test-oidc]').trigger('click')
    for (let i = 0; i < 3; i++) await flush()
    const testResult = wrapper.get('[data-test-result]')
    expect(testResult.attributes('role')).toBe('status')
    expect(testResult.text()).toContain('3 signing key(s) found')

    await wrapper.get('form[data-form="oidc-admin"]').trigger('submit')
    for (let i = 0; i < 3; i++) await flush()

    const putCall = fetchMock.mock.calls.find(([u, init]) => String(u).includes('/api/admin/oidc') && init?.method === 'PUT')
    expect(putCall).toBeTruthy()
    const payload = JSON.parse(putCall![1]!.body as string)
    expect(payload).toMatchObject({
      enabled: true,
      ssoOnly: false,
      displayName: 'Microsoft',
      issuerUrl: 'https://login.microsoftonline.com/tenant/v2.0',
      clientId: 'client-123',
      clientSecret: 'super-secret',
      allowedEmailDomains: ['acme.com'],
      autoProvisionUsers: true,
    })
  })

  it('auto-opens advanced options for saved custom values, reflects status badges, and confirms ssoOnly and remove', async () => {
    const { fetchMock, calls } = stubApi({
      'GET /api/admin/oidc': {
        status: 200,
        body: {
          configured: true,
          enabled: true,
          ssoOnly: false,
          unlinkedActiveMemberCount: 3,
          oidcOnlyMemberCount: 2,
          providerDisplay: 'Okta',
          issuerUrl: 'https://example.okta.com',
          clientId: 'client-1',
          clientSecretSet: true,
          clientSecretLast4: '9999',
          scopes: ['openid', 'profile', 'email'],
          allowedEmailDomains: [],
          autoProvisionUsers: true,
          callbackUrl: 'https://meshstead.example.org/api/auth/oidc/callback',
          updatedAt: '2026-06-01T00:00:00Z',
        },
      },
      'PUT /api/admin/oidc': { status: 204 },
      'DELETE /api/admin/oidc': { status: 204 },
    })

    const wrapper = mount(SsoAdminTab, { global: { plugins: [queryPlugin(testQueryClient())] }, attachTo: document.body })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    // Status badge reflects Enabled (secondary) and advanced options open automatically
    const statusBadge = wrapper.get('[data-sso-status]')
    expect(statusBadge.text()).toBe('Enabled')
    expect(statusBadge.attributes('data-variant')).toBe('secondary')
    expect((wrapper.get('details[data-advanced-options]').element as HTMLDetailsElement).open).toBe(true)

    // Enable SSO-only -> ConfirmDialog with unlinkedActiveMemberCount (3) and recovery-invite
    await wrapper.get('#oidc-sso-only').trigger('click')
    await wrapper.get('form[data-form="oidc-admin"]').trigger('submit')
    await flush()

    expect(document.body.textContent).toContain('3 active members do not have a linked SSO account')
    expect(document.body.textContent).toContain('recovery-invite')
    ;(document.body.querySelector('[data-testid="confirm-oidc-action"]') as HTMLButtonElement).click()
    for (let i = 0; i < 4; i++) await flush()

    const putCall = fetchMock.mock.calls.find(([u, init]) => String(u).includes('/api/admin/oidc') && init?.method === 'PUT')
    expect(JSON.parse(putCall![1]!.body as string)).toMatchObject({ ssoOnly: true })

    // Remove OIDC -> ConfirmDialog with oidcOnlyMemberCount (2) and recovery-invite
    await wrapper.get('[data-delete-oidc]').trigger('click')
    await flush()
    expect(document.body.textContent).toContain('2 members have no password or passkey')
    expect(document.body.textContent).toContain('recovery-invite')
    ;(document.body.querySelector('[data-testid="confirm-oidc-action"]') as HTMLButtonElement).click()
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('DELETE /api/admin/oidc')
  })

  it('shows Disabled and SSO-only status badge variants in SsoAdminTab', async () => {
    const base = {
      configured: true,
      enabled: false,
      ssoOnly: false,
      unlinkedActiveMemberCount: 0,
      oidcOnlyMemberCount: 0,
      providerDisplay: 'Single sign-on',
      issuerUrl: 'https://idp.example.com',
      clientId: 'client-1',
      clientSecretSet: false,
      clientSecretLast4: null,
      scopes: ['openid', 'profile', 'email'],
      allowedEmailDomains: [],
      autoProvisionUsers: false,
      callbackUrl: 'https://meshstead.example.org/api/auth/oidc/callback',
      updatedAt: '2026-06-01T00:00:00Z',
    }

    stubApi({ 'GET /api/admin/oidc': { status: 200, body: base } })
    const disabledWrapper = mount(SsoAdminTab, { global: { plugins: [queryPlugin(testQueryClient())] }, attachTo: document.body })
    mounted.push(disabledWrapper)
    for (let i = 0; i < 4; i++) await flush()
    expect(disabledWrapper.get('[data-sso-status]').text()).toBe('Disabled')
    expect(disabledWrapper.get('[data-sso-status]').attributes('data-variant')).toBe('outline')
    expect((disabledWrapper.get('details[data-advanced-options]').element as HTMLDetailsElement).open).toBe(false)

    stubApi({ 'GET /api/admin/oidc': { status: 200, body: { ...base, enabled: true, ssoOnly: true } } })
    const ssoOnlyWrapper = mount(SsoAdminTab, { global: { plugins: [queryPlugin(testQueryClient())] }, attachTo: document.body })
    mounted.push(ssoOnlyWrapper)
    for (let i = 0; i < 4; i++) await flush()
    expect(ssoOnlyWrapper.get('[data-sso-status]').text()).toBe('SSO-only')
    expect(ssoOnlyWrapper.get('[data-sso-status]').attributes('data-variant')).toBe('default')
  })
})
