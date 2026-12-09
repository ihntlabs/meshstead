import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { useSession } from '@/features/auth/store'
import AccountChannelsPage from '@/features/settings/pages/AccountChannelsPage.vue'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('@/shared/realtime/hub', () => ({
  createHub: () => ({
    start: vi.fn().mockResolvedValue(undefined),
    stop: vi.fn().mockResolvedValue(undefined),
    on: vi.fn(),
    off: vi.fn(),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    invoke: vi.fn(),
    send: vi.fn(),
    state: 'Disconnected',
  }),
}))

describe('Personal API keys tab', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('renders_api_keys_creates_shows_copy_once_and_revokes', async () => {
    const { calls } = stubApi({
      'GET /api/me/api-keys': {
        status: 200,
        body: [
          {
            id: 'key-1',
            name: 'Existing key',
            keyPrefix: 'msk_existing',
            defaultAgentId: 'jules',
            createdAt: '2026-01-01T00:00:00Z',
            lastUsedAt: null,
          },
        ],
      },
      'GET /api/agents': { status: 200, body: [{ id: 'jules', displayName: 'Jules' }] },
      'POST /api/me/api-keys': {
        status: 201,
        body: {
          id: 'key-2',
          name: 'My CLI key',
          keyPrefix: 'msk_new12345',
          key: 'msk_new12345_secret_token_value',
          defaultAgentId: null,
          createdAt: '2026-01-02T00:00:00Z',
        },
      },
      'DELETE /api/me/api-keys/key-1': { status: 204 },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession(pinia)
    session.me = { personId: 'p1', displayName: 'Alex', role: 'Member', orgName: 'Riverside' }

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
    })
    await router.push('/settings/account?tab=api-keys')

    const write = vi.fn().mockResolvedValue(undefined)
    Object.assign(navigator, {
      clipboard: { write },
      permissions: {
        query: vi.fn().mockResolvedValue({
          state: 'granted',
          addEventListener: vi.fn(),
          removeEventListener: vi.fn(),
        }),
      },
    })
    vi.stubGlobal('ClipboardItem', class { items: Record<string, Blob>; constructor(items: Record<string, Blob>) { this.items = items } })

    const wrapper = mount(AccountChannelsPage, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: { AppShell: { template: '<div data-app-shell><slot /></div>' } },
      },
      attachTo: document.body,
    })
    await vi.dynamicImportSettled()
    await flush()
    await flush()

    expect(wrapper.text()).toContain('Existing key')
    expect(wrapper.text()).toContain('msk_existing')

    await wrapper.find('#api-key-name').setValue('My CLI key')
    await wrapper.find('form').trigger('submit')
    await flush()
    await flush()

    expect(calls).toContain('POST /api/me/api-keys')
    const keyBanner = wrapper.find('[data-testid="created-api-key-value"]')
    expect(keyBanner.exists()).toBe(true)
    expect(keyBanner.text()).toContain('msk_new12345_secret_token_value')

    const copyBtn = wrapper.findAll('button').find((b) => b.text().includes('Copy'))
    expect(copyBtn).toBeDefined()
    await copyBtn!.trigger('click')
    await flush()
    expect(write).toHaveBeenCalledTimes(1)
    expect(copyBtn!.text()).toContain('Copied')

    const revokeBtn = wrapper.findAll('button').find((b) => b.text().includes('Revoke'))
    expect(revokeBtn).toBeDefined()
    await revokeBtn!.trigger('click')
    await flush()

    const confirmBtn = document.body.querySelector('[data-testid="confirm-revoke-api-key"]') as HTMLButtonElement
    expect(confirmBtn).toBeTruthy()
    confirmBtn.click()
    await flush()
    await flush()

    expect(calls).toContain('DELETE /api/me/api-keys/key-1')
    wrapper.unmount()
  })
})
