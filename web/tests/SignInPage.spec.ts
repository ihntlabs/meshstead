import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory } from 'vue-router'
import { createAppRouter } from '@/app/router'
import SignInPage from '@/features/auth/pages/SignInPage.vue'
import { flush, stubApi } from './helpers'

vi.mock('@simplewebauthn/browser', () => ({
  startRegistration: vi.fn(async () => ({ id: 'cred' })),
  startAuthentication: vi.fn(async () => ({ id: 'cred' })),
  browserSupportsWebAuthn: () => true,
}))

describe('SignInPage', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('posts_the_name_and_password_and_shows_the_refusal', async () => {
    const { fetchMock } = stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 401 },
      'POST /api/auth/password/signin': { status: 401, body: { title: "That name and password don't match." } },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createAppRouter(createMemoryHistory())
    await router.push('/signin')
    const wrapper = mount(SignInPage, { global: { plugins: [pinia, router] } })

    await wrapper.get('#signin-name').setValue('jeff')
    await wrapper.get('#signin-password').setValue('not the password')
    await wrapper.get('form[data-way="password"]').trigger('submit')
    for (let i = 0; i < 3; i++) await flush()

    const post = fetchMock.mock.calls.find(([input]) => String(input).includes('/password/signin'))
    expect(JSON.parse(post![1]!.body as string)).toEqual({ name: 'jeff', password: 'not the password' })
    expect(wrapper.text()).toContain("That name and password don't match.")
  })
})
