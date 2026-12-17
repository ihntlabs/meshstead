import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import SecretsPage from '@/features/settings/pages/SecretsPage.vue'
import type { SecretsListView } from '@/features/settings/secretsApi'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []

async function mountSecrets(listBody: SecretsListView, extra: Record<string, Route> = {}) {
  const stub = stubApi({
    'GET /api/me/secrets': { status: 200, body: listBody },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    ...extra,
  } satisfies Record<string, Route>)
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push('/settings/secrets')
  const wrapper = mount(SecretsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
  mounted.push(wrapper)
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

describe('SecretsPage', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  it('shows_empty_state_when_no_secrets_are_saved', async () => {
    const { wrapper } = await mountSecrets({ keyConfigured: true, secrets: [] })
    expect(wrapper.get('[data-empty]').text()).toContain('No saved secrets yet')
  })

  it('creates_a_token_secret_and_never_displays_the_value', async () => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    const listRoute: Route = { status: 200, body: { keyConfigured: true, secrets: [] } }
    const { wrapper, fetchMock } = await mountSecrets(listRoute.body as SecretsListView, {
      'GET /api/me/secrets': listRoute,
      'PUT /api/me/secrets/PAPERLESS_TOKEN': {
        status: 200,
        body: {
          name: 'PAPERLESS_TOKEN',
          kind: 'token',
          description: 'Receipt sweep',
          username: null,
          envVars: ['PAPERLESS_TOKEN'],
          updatedAt: '2026-12-03T12:00:00Z',
        },
      },
    })

    listRoute.body = {
      keyConfigured: true,
      secrets: [
        {
          name: 'PAPERLESS_TOKEN',
          kind: 'token',
          description: 'Receipt sweep',
          username: null,
          envVars: ['PAPERLESS_TOKEN'],
          updatedAt: '2026-12-03T12:00:00Z',
        },
      ],
    }

    await wrapper.get('[data-secret-name]').setValue('paperless_token')
    await wrapper.get('[data-secret-value]').setValue('tok-super-secret-999')
    await wrapper.get('[data-secret-description]').setValue('Receipt sweep')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/me/secrets/PAPERLESS_TOKEN'))
    expect(put).toBeDefined()
    expect(JSON.parse(put![1]!.body as string)).toEqual({
      kind: 'token',
      description: 'Receipt sweep',
      username: null,
      value: 'tok-super-secret-999',
    })
    expect(wrapper.get('[data-secret-row="PAPERLESS_TOKEN"]').text()).toContain('PAPERLESS_TOKEN')
    expect(wrapper.text()).not.toContain('tok-super-secret-999')
  })

  it('creates_a_username_and_password_login_secret', async () => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    const { wrapper, fetchMock } = await mountSecrets(
      { keyConfigured: true, secrets: [] },
      {
        'PUT /api/me/secrets/NAS_LOGIN': {
          status: 200,
          body: {
            name: 'NAS_LOGIN',
            kind: 'login',
            description: 'Local NAS',
            username: 'jeff',
            envVars: ['NAS_LOGIN_USERNAME', 'NAS_LOGIN_PASSWORD'],
            updatedAt: '2026-12-03T12:00:00Z',
          },
        },
      },
    )

    await wrapper.get('[data-secret-kind-login]').trigger('click')
    await wrapper.get('[data-secret-name]').setValue('nas_login')
    await wrapper.get('[data-secret-username]').setValue('jeff')
    await wrapper.get('[data-secret-value]').setValue('pw-999')
    await wrapper.get('[data-secret-description]').setValue('Local NAS')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/me/secrets/NAS_LOGIN'))
    expect(put).toBeDefined()
    expect(JSON.parse(put![1]!.body as string)).toEqual({
      kind: 'login',
      description: 'Local NAS',
      username: 'jeff',
      value: 'pw-999',
    })
  })

  it('shows_server_validation_error_when_save_fails', async () => {
    const { wrapper } = await mountSecrets(
      { keyConfigured: true, secrets: [] },
      {
        'PUT /api/me/secrets/PATH': { status: 400, body: { title: 'Secret name "PATH" conflicts with a reserved system or proxy variable.' } },
      },
    )

    await wrapper.get('[data-secret-name]').setValue('PATH')
    await wrapper.get('[data-secret-value]').setValue('abc')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-secret-error]').text()).toContain('reserved system or proxy variable')
  })

  it('generates_an_ssh_key_and_shows_copyable_public_key', async () => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    const pub = 'ecdsa-sha2-nistp256 AAAAE2VjZHNhLXNoYTItbmlzdHAyNTY= meshstead-homelab_ssh'
    const listRoute: Route = { status: 200, body: { keyConfigured: true, secrets: [] } }
    const generated = {
      name: 'HOMELAB_SSH',
      kind: 'ssh_key' as const,
      description: 'Patch servers',
      username: 'patchbot',
      envVars: ['HOMELAB_SSH_FILE', 'HOMELAB_SSH_USERNAME'],
      updatedAt: '2026-12-03T12:00:00Z',
      publicKey: pub,
    }
    const { wrapper, fetchMock } = await mountSecrets(listRoute.body as SecretsListView, {
      'GET /api/me/secrets': listRoute,
      'POST /api/me/secrets/HOMELAB_SSH/generate-ssh-key': {
        status: 200,
        body: generated,
      },
    })

    listRoute.body = { keyConfigured: true, secrets: [generated] }

    await wrapper.get('[data-secret-kind-ssh-key]').trigger('click')
    await wrapper.get('[data-secret-name]').setValue('homelab_ssh')
    await wrapper.get('[data-secret-username]').setValue('patchbot')
    await wrapper.get('[data-secret-description]').setValue('Patch servers')
    await wrapper.get('[data-secret-generate-ssh-key]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const post = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'POST' && String(input).endsWith('/api/me/secrets/HOMELAB_SSH/generate-ssh-key'))
    expect(post).toBeDefined()
    expect(wrapper.get('[data-generated-public-key]').text()).toContain(pub)
    expect(wrapper.get('[data-secret-row="HOMELAB_SSH"]').text()).toContain('HOMELAB_SSH_FILE')
    expect(wrapper.find('[data-secret-copy-public-key="HOMELAB_SSH"]').exists()).toBe(true)
  })

  it('pins_token_secret_to_allowed_hosts_and_displays_host_bound_badge', async () => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    const savedSecret = {
      name: 'STRIPE_KEY',
      kind: 'token' as const,
      description: 'Stripe billing',
      username: null,
      envVars: ['STRIPE_KEY'],
      updatedAt: '2026-12-17T12:00:00Z',
      allowedHosts: ['api.stripe.com'],
    }
    const listRoute: Route = { status: 200, body: { keyConfigured: true, secrets: [] } }
    const { wrapper, fetchMock } = await mountSecrets(listRoute.body as SecretsListView, {
      'GET /api/me/secrets': listRoute,
      'PUT /api/me/secrets/STRIPE_KEY': { status: 200, body: savedSecret },
    })
    listRoute.body = { keyConfigured: true, secrets: [savedSecret] }

    await wrapper.get('[data-secret-name]').setValue('stripe_key')
    await wrapper.get('[data-secret-value]').setValue('sk_live_999')
    await wrapper.get('[data-secret-description]').setValue('Stripe billing')
    await wrapper.get('[data-secret-allowed-hosts]').setValue('api.stripe.com')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/me/secrets/STRIPE_KEY'))
    expect(put).toBeDefined()
    expect(JSON.parse(put![1]!.body as string)).toEqual({
      kind: 'token',
      description: 'Stripe billing',
      username: null,
      value: 'sk_live_999',
      allowedHosts: ['api.stripe.com'],
    })
    expect(wrapper.get('[data-secret-host-bound="STRIPE_KEY"]').text()).toContain('Host-bound')
    expect(wrapper.get('[data-secret-row-hosts="STRIPE_KEY"]').text()).toContain('api.stripe.com')
  })
})
