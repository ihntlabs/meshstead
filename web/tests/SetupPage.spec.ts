import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory } from 'vue-router'
import { createAppRouter } from '@/app/router'
import SetupPage from '@/features/setup/pages/SetupPage.vue'
import { flush, stubApi } from './helpers'

vi.mock('@simplewebauthn/browser', () => ({
  startRegistration: vi.fn(async () => ({ id: 'cred' })),
  startAuthentication: vi.fn(async () => ({ id: 'cred' })),
  browserSupportsWebAuthn: () => true,
}))

async function mountPage() {
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createAppRouter(createMemoryHistory())
  return mount(SetupPage, { global: { plugins: [pinia, router] } })
}

describe('SetupPage', () => {
  beforeEach(() => {
    window.location.hash = ''
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
    window.location.hash = ''
  })

  it('reads_the_token_from_the_fragment_and_clears_it', async () => {
    const { fetchMock } = stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: true } },
      'POST /api/setup': { status: 403, body: { title: 'The setup token is not valid.' } },
    })
    window.location.hash = '#token=abc123'
    const replaceState = vi.spyOn(history, 'replaceState')
    const wrapper = await mountPage()
    await flush()

    // The secret leaves the address bar as soon as the page has it.
    expect(replaceState).toHaveBeenCalledWith(null, '', '/setup')
    expect(window.location.hash).toBe('')

    await wrapper.get('#org').setValue('The Johnsons')
    await wrapper.get('#name').setValue('Jeff')
    await wrapper.get('form').trigger('submit')
    await flush()
    await flush()

    const post = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')
    expect(JSON.parse(post![1]!.body as string)).toEqual(
      expect.objectContaining({ token: 'abc123', orgName: 'The Johnsons', adminDisplayName: 'Jeff' }),
    )
    expect(wrapper.text()).toContain('This setup link has expired or is invalid. Generate a new one with setup-link.')
    expect(wrapper.find('#token').exists()).toBe(false)
  })

  it('an_escaped_token_in_the_fragment_arrives_unchanged', async () => {
    const { fetchMock } = stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: true } },
      'POST /api/setup': { status: 403, body: { title: 'The setup token is not valid.' } },
    })
    // What SetupToken.Link produces for the token " a+b&c#d%e f " (surrounding spaces included).
    window.location.hash = '#token=%20a%2Bb%26c%23d%25e%20f%20'
    const wrapper = await mountPage()
    await flush()
    await wrapper.get('#org').setValue('The Johnsons')
    await wrapper.get('#name').setValue('Jeff')
    await wrapper.get('form').trigger('submit')
    await flush()
    await flush()

    const post = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')
    expect(JSON.parse(post![1]!.body as string).token).toBe(' a+b&c#d%e f ')
  })

  it('after_the_form_it_offers_both_ways_and_a_password_finishes_setup', async () => {
    const { fetchMock } = stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: true } },
      'POST /api/setup': { status: 200, body: { personId: 'p1', inviteCode: 'first-invite' } },
      'POST /api/auth/invite': { status: 200, body: { displayName: 'Jeff', hasName: false, suggested: 'jeff' } },
      'POST /api/auth/password/register': { status: 204 },
      'GET /api/me': { status: 200, body: { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'The Johnsons' } },
      'POST /api/admin/providers/discover-local': { status: 200, body: { runtimes: [] } },
    })
    window.location.hash = '#token=abc123'
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createAppRouter(createMemoryHistory())
    await router.push('/setup')
    const wrapper = mount(SetupPage, { global: { plugins: [pinia, router] } })
    await flush()

    await wrapper.get('#org').setValue('The Johnsons')
    await wrapper.get('#name').setValue('Jeff')
    await wrapper.get('#setup-email').setValue('jeff@example.com')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 3; i++) await flush()

    const setupPost = fetchMock.mock.calls.find(([input]) => String(input).includes('/api/setup') && !String(input).includes('/status'))
    expect(JSON.parse(setupPost![1]!.body as string)).toEqual(
      expect.objectContaining({ orgName: 'The Johnsons', adminDisplayName: 'Jeff', email: 'jeff@example.com' }),
    )

    // The chooser, for the invite setup issued: a passkey or a name and password.
    expect(wrapper.find('#org').exists()).toBe(false)
    expect(wrapper.findAll('button').some((b) => b.text().includes('Create passkey'))).toBe(true)
    expect((wrapper.get('#invite-name').element as HTMLInputElement).value).toBe('jeff')

    await wrapper.get('#invite-password').setValue('a long new password')
    await wrapper.get('form[data-way="password"]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const post = fetchMock.mock.calls.find(([input]) => String(input).includes('/password/register'))
    expect(JSON.parse(post![1]!.body as string)).toEqual(
      expect.objectContaining({ inviteCode: 'first-invite', name: 'jeff', password: 'a long new password' }),
    )

    // Post-SignInChooser shows the skippable Day-0 quick start step before entering chat.
    expect(wrapper.find('[data-setup-quickstart]').exists()).toBe(true)
    await wrapper.get('[data-quickstart-skip]').trigger('click')
    // The chat page loads lazily, so the navigation lands a little later.
    await vi.waitFor(() => expect(router.currentRoute.value.path).toBe('/'), { timeout: 5000 })
  })

  it('without_a_link_it_explains_where_to_find_one', async () => {
    const { calls } = stubApi({ 'GET /api/setup/status': { status: 200, body: { needsSetup: true } } })
    const wrapper = await mountPage()
    await flush()

    expect(wrapper.text()).toContain('Open the setup link from the server log.')
    expect(wrapper.text()).toContain('cd deploy && docker compose exec core dotnet Meshstead.Web.dll setup-link')
    expect(wrapper.findAll('input')).toHaveLength(0)
    expect(wrapper.find('button[type="submit"]').exists()).toBe(false)
    expect(calls).not.toContain('POST /api/setup')
  })
})
