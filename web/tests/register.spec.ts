import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory } from 'vue-router'
import { createAppRouter } from '@/app/router'
import RegisterPage from '@/features/auth/pages/RegisterPage.vue'
import { flush, stubApi } from './helpers'

vi.mock('@simplewebauthn/browser', () => ({
  startRegistration: vi.fn(async () => ({ id: 'cred' })),
  startAuthentication: vi.fn(async () => ({ id: 'cred' })),
  browserSupportsWebAuthn: () => true,
}))

describe('RegisterPage', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('register_page_shows_error_for_bad_invite', async () => {
    const { calls } = stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 401 },
      'POST /api/auth/passkey/register/options': { status: 403, body: { title: "This invite link isn't valid any more." } },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createAppRouter(createMemoryHistory())
    await router.push('/register?code=bad')
    const wrapper = mount(RegisterPage, { global: { plugins: [pinia, router] } })

    await wrapper.get('button[type="submit"]').trigger('submit')
    await flush()
    await flush()

    expect(calls).toContain('POST /api/auth/passkey/register/options')
    expect(wrapper.text()).toContain("This invite link isn't valid any more. Ask whoever invited you for a new one.")
    expect(calls).not.toContain('POST /api/auth/passkey/register')
  })
})
