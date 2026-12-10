import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory } from 'vue-router'
import { createAppRouter } from '@/app/router'
import RegisterPage from '@/features/auth/pages/RegisterPage.vue'
import { flush, type Route, stubApi } from './helpers'

vi.mock('@simplewebauthn/browser', () => ({
  startRegistration: vi.fn(async () => ({ id: 'cred' })),
  startAuthentication: vi.fn(async () => ({ id: 'cred' })),
  browserSupportsWebAuthn: () => true,
}))

const me = { personId: 'p1', displayName: 'Jeff', role: 'Member', orgName: 'Home' }

async function mountPage(routes: Record<string, Route>, code = 'abc') {
  const table: Record<string, Route> = {
    'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
    'GET /api/me': { status: 401 },
    ...routes,
  }
  const stub = stubApi(table)
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createAppRouter(createMemoryHistory())
  await router.push(`/register?code=${code}`)
  const wrapper = mount(RegisterPage, { global: { plugins: [pinia, router] } })
  for (let i = 0; i < 3; i++) await flush()
  return { wrapper, router, table, ...stub }
}

const buttonNamed = (wrapper: Awaited<ReturnType<typeof mountPage>>['wrapper'], text: string) =>
  wrapper.findAll('button').find((b) => b.text().includes(text))

describe('RegisterPage', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('register_page_shows_error_for_bad_invite', async () => {
    const { wrapper, calls } = await mountPage({
      'POST /api/auth/invite': { status: 403, body: { title: "This invite link isn't valid any more." } },
    }, 'bad')

    expect(calls).toContain('POST /api/auth/invite')
    expect(wrapper.text()).toContain('This invite link is no longer valid. Request a new one from an admin.')
    expect(buttonNamed(wrapper, 'Create passkey')).toBeUndefined()
  })

  it('a_failed_invite_lookup_can_be_tried_again', async () => {
    const { wrapper, table } = await mountPage({
      'POST /api/auth/invite': { status: 500, body: { title: 'Something went wrong.' } },
    })
    expect(buttonNamed(wrapper, 'Create passkey')).toBeUndefined()

    table['POST /api/auth/invite'] = { status: 200, body: { displayName: 'Jeff', hasName: false, suggested: 'jeff' } }
    await buttonNamed(wrapper, 'Try again')!.trigger('click')
    for (let i = 0; i < 3; i++) await flush()

    expect(buttonNamed(wrapper, 'Create passkey')).toBeDefined()
    expect(buttonNamed(wrapper, 'Create account')).toBeDefined()
  })

  it('offers_a_passkey_or_a_name_and_password_with_the_suggested_name', async () => {
    const { wrapper } = await mountPage({
      'POST /api/auth/invite': { status: 200, body: { displayName: 'Jeff', hasName: false, suggested: 'jeff' } },
    })

    expect(buttonNamed(wrapper, 'Create passkey')).toBeDefined()
    expect(buttonNamed(wrapper, 'Create account')).toBeDefined()
    expect((wrapper.get('#invite-name').element as HTMLInputElement).value).toBe('jeff')
    expect(wrapper.get('#invite-password').attributes('autocomplete')).toBe('new-password')
    expect(wrapper.find('#invite-email').exists()).toBe(true)
  })

  it('captures_optional_email_on_fresh_invite_and_hides_when_already_set', async () => {
    const { wrapper, table, fetchMock } = await mountPage({
      'POST /api/auth/invite': { status: 200, body: { displayName: 'Alice', hasName: false, suggested: 'alice', hasEmail: false } },
      'POST /api/auth/password/register': { status: 204 },
    })

    table['GET /api/me'] = { status: 200, body: me }
    await wrapper.get('#invite-email').setValue('alice@example.com')
    await wrapper.get('#invite-password').setValue('a long new password')
    await wrapper.get('form[data-way="password"]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const post = fetchMock.mock.calls.find(([input]) => String(input).includes('/password/register'))
    expect(JSON.parse(post![1]!.body as string)).toEqual(
      expect.objectContaining({ inviteCode: 'abc', name: 'alice', email: 'alice@example.com' }),
    )

    const withEmail = await mountPage({
      'POST /api/auth/invite': { status: 200, body: { displayName: 'Bob', hasName: false, suggested: 'bob', hasEmail: true } },
    })
    expect(withEmail.wrapper.find('#invite-email').exists()).toBe(false)
  })

  it('with_a_chosen_name_asks_only_for_a_password_and_sends_no_name', async () => {
    const { wrapper, router, table, fetchMock } = await mountPage({
      'POST /api/auth/invite': { status: 200, body: { displayName: 'Jeff', hasName: true, suggested: '', name: 'jeff.j' } },
      'POST /api/auth/password/register': { status: 204 },
    })
    expect(wrapper.find('#invite-name').exists()).toBe(false)
    // A reset shows the name the person keeps, in case they forgot it too.
    expect(wrapper.get('[data-kept-name]').text()).toBe('Username: jeff.j')

    // Signed in once the registration lands.
    table['GET /api/me'] = { status: 200, body: me }
    await wrapper.get('#invite-password').setValue('a long new password')
    await wrapper.get('form[data-way="password"]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const post = fetchMock.mock.calls.find(([input]) => String(input).includes('/password/register'))
    expect(JSON.parse(post![1]!.body as string)).toEqual(
      expect.objectContaining({ inviteCode: 'abc', name: null, password: 'a long new password' }),
    )
    // The chat page loads lazily, so the navigation lands a little later.
    await vi.waitFor(() => expect(router.currentRoute.value.path).toBe('/'), { timeout: 5000 })
  })

  it('recovery_invite_distinguishes_account_recovery_from_fresh_registration', async () => {
    const { wrapper } = await mountPage({
      'POST /api/auth/invite': {
        status: 200,
        body: { displayName: 'Jeff', hasName: true, suggested: '', name: 'jeff', isRecovery: true },
      },
    })

    expect(wrapper.get('h1').text()).toBe('Recover your account')
    expect(wrapper.get('[data-recovery-invite]').text()).toContain('Your existing account and data stay intact')
    expect(buttonNamed(wrapper, 'Add a new passkey')).toBeDefined()
    expect(wrapper.get('form[data-way="password"] h2').text()).toBe('Or set a new password')
    expect(buttonNamed(wrapper, 'Reset password & sign in')).toBeDefined()
    expect(buttonNamed(wrapper, 'Create account')).toBeUndefined()
  })
})
