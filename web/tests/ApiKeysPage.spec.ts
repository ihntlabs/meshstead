import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useSession } from '@/features/auth/store'
import ApiKeysPage from '@/features/settings/pages/ApiKeysPage.vue'

vi.mock('vue-sonner', () => ({
  toast: {
    info: vi.fn(),
    success: vi.fn(),
    error: vi.fn(),
  },
}))

describe('ApiKeysPage', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  function mountPage(role: 'Admin' | 'Member') {
    const session = useSession()
    session.me = {
      personId: 'p1',
      orgId: 'o1',
      orgName: 'Test Org',
      displayName: 'Test User',
      role,
      timeZone: 'America/New_York',
      hasPasskey: false,
      hasPassword: true,
      signInName: 'test',
    } as typeof session.me

    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input)
        if (url.endsWith('/api/me/api-keys')) {
          return new Response(
            JSON.stringify([
              {
                id: 'k1',
                name: 'CLI',
                keyPrefix: 'msk_abc1',
                defaultAgentId: null,
                scopes: ['chat', 'admin'],
                createdAt: '2026-01-01T00:00:00Z',
                lastUsedAt: null,
              },
            ]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        return new Response(JSON.stringify([]), { status: 200, headers: { 'content-type': 'application/json' } })
      }),
    )

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    return mount(ApiKeysPage, {
      global: {
        plugins: [[VueQueryPlugin, { queryClient: qc }]],
      },
      attachTo: document.body,
    })
  }

  it('shows admin checkbox only for admins and renders scope badges', async () => {
    const adminWrapper = mountPage('Admin')
    await flushPromises()
    expect(adminWrapper.find('#api-key-allow-admin').exists()).toBe(true)
    expect(adminWrapper.text()).toContain('Chat')
    expect(adminWrapper.text()).toContain('Admin')

    const memberWrapper = mountPage('Member')
    await flushPromises()
    expect(memberWrapper.find('#api-key-allow-admin').exists()).toBe(false)
    adminWrapper.unmount()
    memberWrapper.unmount()
  })

  it('requires confirmation before revoking an API key', async () => {
    const wrapper = mountPage('Admin')
    await flushPromises()

    await wrapper.get('[data-revoke-api-key]').trigger('click')
    await flushPromises()

    const fetchMock = vi.mocked(fetch)
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'DELETE')).toBe(false)

    const confirmBtn = document.body.querySelector('[data-testid="confirm-revoke-api-key"]') as HTMLButtonElement
    expect(confirmBtn).toBeTruthy()
    confirmBtn.click()
    await flushPromises()

    expect(
      fetchMock.mock.calls.some(([input, init]) => String(input).endsWith('/api/me/api-keys/k1') && init?.method === 'DELETE'),
    ).toBe(true)
    wrapper.unmount()
  })
})
