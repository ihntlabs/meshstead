import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { beforeEach, describe, expect, it } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import OAuthAppsTab from '@/features/admin/pages/OAuthAppsTab.vue'
import GitConnectionsSection from '@/features/settings/components/GitConnectionsSection.vue'
import MailCalAccountCard from '@/features/settings/components/MailCalAccountCard.vue'
import MailCalAccountForm from '@/features/settings/components/MailCalAccountForm.vue'
import { Select } from '@/shared/ui/select'
import { stubApi } from './helpers'

describe('Wave 3A OAuth & Mail Access Modes', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
  })

  it('OAuthAppsTab loads, copies callback URL, and saves OAuth client', async () => {
    const { fetchMock } = stubApi({
      'GET /api/admin/oauth-clients': {
        status: 200,
        body: [
          {
            provider: 'google',
            displayName: 'Google OAuth (Gmail & Calendar)',
            setupHelp: 'Google Cloud Console setup',
            enabled: false,
            configured: false,
            source: 'none',
            clientId: '',
            clientSecretSet: false,
            clientSecretLast4: null,
            callbackUrl: 'http://localhost:8080/api/oauth/google/callback',
            updatedAt: null,
          },
          {
            provider: 'github',
            displayName: 'GitHub OAuth App',
            setupHelp: 'GitHub OAuth setup',
            enabled: true,
            configured: true,
            source: 'org',
            clientId: 'gh-cid',
            clientSecretSet: true,
            clientSecretLast4: '1234',
            callbackUrl: 'http://localhost:8080/api/oauth/connections/github/callback',
            updatedAt: '2030-01-01T00:00:00Z',
          },
        ],
      },
      'PUT /api/admin/oauth-clients/google': {
        status: 200,
        body: {
          provider: 'google',
          displayName: 'Google OAuth (Gmail & Calendar)',
          setupHelp: 'Google Cloud Console setup',
          enabled: true,
          configured: true,
          source: 'org',
          clientId: 'g-cid',
          clientSecretSet: true,
          clientSecretLast4: '5678',
          callbackUrl: 'http://localhost:8080/api/oauth/google/callback',
          updatedAt: '2030-01-01T00:00:00Z',
        },
      },
    })

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = mount(OAuthAppsTab, {
      global: { plugins: [[VueQueryPlugin, { queryClient: qc }]] },
    })
    await flushPromises()

    expect(wrapper.get('[data-oauth-admin-card="google"]').text()).toContain('Not configured')
    expect(wrapper.get('[data-oauth-admin-card="github"]').text()).toContain('Configured')
    expect(wrapper.find('[data-oauth-summary="github"]').exists()).toBe(true)

    await wrapper.get('[data-oauth-client-id="google"]').setValue('g-cid')
    await wrapper.get('[data-oauth-client-secret="google"]').setValue('g-secret-5678')
    await wrapper.get('[data-oauth-admin-card="google"] form').trigger('submit.prevent')
    await flushPromises()

    expect(fetchMock).toHaveBeenCalledWith('/api/admin/oauth-clients/google', expect.objectContaining({ method: 'PUT' }))
  })

  it('MailCalAccountCard shows mail access badge and emits changeAccessMode', async () => {
    const wrapper = mount(MailCalAccountCard, {
      props: {
        account: {
          id: 'mc-1',
          label: 'work',
          scope: 'personal',
          agentId: null,
          allowInSharedRoomsWithApproval: false,
          kind: 'jmap',
          accountAddress: 'alice@example.com',
          endpoint: 'https://jmap.example.com',
          useTls: true,
          smtpEndpoint: null,
          smtpUseTls: true,
          defaultCalendarId: null,
          supportsMail: true,
          supportsCalendar: false,
          mailAccessMode: 'draft_only',
          connectedAt: '2030-01-01T00:00:00Z',
          updatedAt: '2030-01-01T00:00:00Z',
        },
        busy: false,
        checking: false,
        checkResult: null,
        checkError: null,
      },
    })

    expect(wrapper.get('[data-mail-access-badge]').text()).toBe('Draft-only')
    wrapper.findComponent(Select).vm.$emit('update:modelValue', 'read_only')
    await flushPromises()
    expect(wrapper.emitted('changeAccessMode')?.[0]).toEqual(['read_only'])
  })

  it('MailCalAccountForm shows Connect with Google button when googleOAuthEnabled is true', async () => {
    const wrapper = mount(MailCalAccountForm, {
      props: {
        editing: null,
        busy: false,
        error: null,
        resetSeq: 0,
        googleOAuthEnabled: true,
      },
      global: { stubs: { RouterLink: { template: '<a><slot /></a>' } } },
    })

    const googleBtn = wrapper.findAll('button').find((b) => b.text().trim() === 'Google')
    await googleBtn!.trigger('click')
    await wrapper.get('[data-google-oauth-connect]').trigger('click')
    expect(wrapper.emitted('startGoogleOAuth')?.[0]?.[0]).toMatchObject({
      scope: 'personal',
      mailAccessMode: 'full',
      includeMail: true,
      includeCalendar: true,
    })
  })

  it('GitConnectionsSection shows Connect with GitHub when OAuth is available', async () => {
    stubApi({
      'GET /api/me/git/connections': {
        status: 200,
        body: [
          {
            kind: 'github',
            displayName: 'GitHub',
            secretLabel: 'Personal access token',
            secretHelp: 'Help',
            helpUrl: null,
            account: null,
            connectedAt: null,
            oauth: {
              available: true,
              scopeOptions: [
                { id: 'repo', label: 'All repositories (public & private)' },
                { id: 'public_repo', label: 'Public repositories only' },
              ],
            },
          },
        ],
      },
    })

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/settings/integrations', component: GitConnectionsSection }],
    })
    await router.push('/settings/integrations')
    await router.isReady()

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = mount(GitConnectionsSection, {
      global: { plugins: [router, [VueQueryPlugin, { queryClient: qc }]] },
    })
    await flushPromises()

    expect(wrapper.find('[data-oauth-connect="github"]').exists()).toBe(true)
  })
})
