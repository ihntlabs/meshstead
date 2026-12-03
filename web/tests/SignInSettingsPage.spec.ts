import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import SignInSettingsPage from '@/features/settings/pages/SignInSettingsPage.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

vi.mock('@simplewebauthn/browser', () => ({
  startRegistration: vi.fn(async () => ({ id: 'cred' })),
  startAuthentication: vi.fn(async () => ({ id: 'cred' })),
  browserSupportsWebAuthn: () => true,
}))

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))

const mounted: VueWrapper[] = []

async function mountPage(
  mine: { name: string | null; passkey: boolean; password: boolean; suggested: string; recentSignIn?: boolean },
  extra: Record<string, Route> = {},
) {
  const stub = stubApi({
    'GET /api/me/sign-in': { status: 200, body: mine },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    ...extra,
  })
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push('/settings/sign-in')
  const wrapper = mount(SignInSettingsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
  mounted.push(wrapper)
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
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

    expect(wrapper.text()).toContain('You sign in with: passkey and password')
    expect(wrapper.find('#current-password').exists()).toBe(true)
    expect(wrapper.find('form[data-form="add"]').exists()).toBe(false)

    await wrapper.get('#rename-name').setValue('jeff.j')
    await wrapper.get('#rename-password').setValue('my current password')
    await wrapper.get('form[data-form="rename"]').trigger('submit')
    for (let i = 0; i < 3; i++) await flush()

    const post = fetchMock.mock.calls.find(([input]) => String(input).includes('/api/me/sign-in-name'))
    expect(JSON.parse(post![1]!.body as string)).toEqual({ name: 'jeff.j', password: 'my current password' })
  })

  it('without_a_password_offers_to_add_one_with_the_suggested_name', async () => {
    const { wrapper } = await mountPage({ name: null, passkey: true, password: false, suggested: 'jeff' })

    expect(wrapper.text()).toContain('You sign in with: passkey')
    expect(wrapper.find('#current-password').exists()).toBe(false)
    expect(wrapper.find('form[data-form="rename"]').exists()).toBe(false)
    expect((wrapper.get('#add-name').element as HTMLInputElement).value).toBe('jeff')
    expect(wrapper.get('form[data-form="add"]').text()).toContain('Add a password')
  })

  it('stale_passkey_session_offers_inline_passkey_verification_and_hides_after_verify', async () => {
    const routes: Record<string, Route> = {
      'GET /api/me/sign-in': { status: 200, body: { name: null, passkey: true, password: false, suggested: 'jeff', recentSignIn: false } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/me': { status: 200, body: { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Home' } },
      'POST /api/auth/passkey/signin/options': { status: 200, body: { challenge: 'abc' } },
      'POST /api/auth/passkey/signin': { status: 204 },
    }
    const stub = stubApi(routes)
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push('/settings/sign-in')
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

    expect(stub.calls).toContain('POST /api/auth/passkey/signin/options')
    expect(stub.calls).toContain('POST /api/auth/passkey/signin')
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
})
