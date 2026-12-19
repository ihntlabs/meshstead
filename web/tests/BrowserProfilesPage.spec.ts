import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import type { BrowserProfileView } from '@/features/settings/browserProfilesApi'
import BrowserProfilesPage from '@/features/settings/pages/BrowserProfilesPage.vue'
import CredentialsPage from '@/features/settings/pages/CredentialsPage.vue'
import { queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('vue-sonner', () => ({
  toast: {
    info: vi.fn(),
    success: vi.fn(),
    error: vi.fn(),
  },
}))

const sampleProfiles: BrowserProfileView[] = [
  {
    id: 'bp-1',
    scopeKind: 'Personal',
    agentId: 'bill',
    agentName: 'Bill',
    jobId: null,
    jobName: null,
    domains: ['github.com', 'docs.github.com', 'linear.app', 'notion.so', 'slack.com'],
    cookieCount: 14,
    originCount: 3,
    createdAt: '2026-12-10T12:00:00Z',
    updatedAt: new Date(Date.now() - 2 * 3600_000).toISOString(),
    lastUsedAt: new Date(Date.now() - 30 * 60_000).toISOString(),
  },
  {
    id: 'bp-2',
    scopeKind: 'Job',
    agentId: 'bill',
    agentName: 'Bill',
    jobId: 'job-99',
    jobName: 'Monthly Invoice Sweep',
    domains: ['billing.acme.example'],
    cookieCount: 1,
    originCount: 1,
    createdAt: '2026-12-01T08:00:00Z',
    updatedAt: new Date(Date.now() - 86_400_000).toISOString(),
    lastUsedAt: null,
  },
]

describe('BrowserProfilesPage', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
  })

  afterEach(() => {
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('renders Personal and Scheduled job rows with capped domain chips and metadata', async () => {
    stubApi({
      'GET /api/me/browser-profiles': { status: 200, body: sampleProfiles },
    })

    const qc = testQueryClient()
    const wrapper = mount(BrowserProfilesPage, {
      global: { plugins: [queryPlugin(qc)] },
      attachTo: document.body,
    })

    await flushPromises()

    const list = wrapper.get('[data-browser-profiles-list]')
    expect(list.text()).toContain('Personal')
    expect(list.text()).toContain('Bill')
    expect(list.text()).toContain('14 cookies · 3 origins')
    expect(list.text()).toContain('Scheduled job')
    expect(list.text()).toContain('Monthly Invoice Sweep')
    expect(list.text()).toContain('1 cookie · 1 origin')

    const firstRow = wrapper.get('[data-browser-profile-id="bp-1"]')
    expect(firstRow.findAll('[data-browser-profile-domain]')).toHaveLength(4)
    expect(firstRow.text()).toContain('+1 more')
    expect(firstRow.text()).not.toContain('slack.com')

    wrapper.unmount()
  })

  it('shows empty state when no profiles exist', async () => {
    stubApi({
      'GET /api/me/browser-profiles': { status: 200, body: [] },
    })

    const qc = testQueryClient()
    const wrapper = mount(BrowserProfilesPage, {
      global: { plugins: [queryPlugin(qc)] },
      attachTo: document.body,
    })

    await flushPromises()
    expect(wrapper.get('[data-browser-profiles-empty]').text()).toContain('No saved browser profiles')
    wrapper.unmount()
  })

  it('shows alert state on load error', async () => {
    stubApi({
      'GET /api/me/browser-profiles': { status: 500, body: { title: 'Server error', detail: 'Database offline.' } },
    })

    const qc = testQueryClient()
    const wrapper = mount(BrowserProfilesPage, {
      global: { plugins: [queryPlugin(qc)] },
      attachTo: document.body,
    })

    await flushPromises()
    expect(wrapper.get('[data-browser-profiles-error]').text()).toContain('Database offline.')
    wrapper.unmount()
  })

  it('requires destructive ConfirmDialog before wiping a browser profile', async () => {
    const { calls } = stubApi({
      'GET /api/me/browser-profiles': { status: 200, body: sampleProfiles },
      'DELETE /api/me/browser-profiles/bp-1': { status: 204 },
    })

    const qc = testQueryClient()
    const wrapper = mount(BrowserProfilesPage, {
      global: { plugins: [queryPlugin(qc)] },
      attachTo: document.body,
    })

    await flushPromises()

    await wrapper.get('[data-browser-profile-id="bp-1"] [data-wipe-browser-profile]').trigger('click')
    await flushPromises()

    expect(calls.some((c) => c.startsWith('DELETE '))).toBe(false)
    expect(document.body.textContent).toContain('Wipe browser profile?')
    expect(document.body.textContent).toContain('need to sign in again')

    const confirmBtn = document.body.querySelector('[data-testid="confirm-wipe-browser-profile"]') as HTMLButtonElement
    expect(confirmBtn).toBeTruthy()
    confirmBtn.click()
    await flushPromises()

    expect(calls).toContain('DELETE /api/me/browser-profiles/bp-1')
    wrapper.unmount()
  })

  it('exposes Browser profiles as the 3rd tab in CredentialsPage', async () => {
    stubApi({
      'GET /api/me/browser-profiles': { status: 200, body: sampleProfiles },
      'GET /api/me/secrets': { status: 200, body: { keyConfigured: true, secrets: [] } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/skills/unread': { status: 200, body: [] },
      'GET /api/jobs/inbox/unread': { status: 200, body: { count: 0 } },
      'GET /api/previews/active': { status: 200, body: [] },
    })

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/settings/credentials', component: CredentialsPage }],
    })
    await router.push('/settings/credentials?tab=browser-profiles')
    await router.isReady()

    const qc = testQueryClient()
    const wrapper = mount(CredentialsPage, {
      global: { plugins: [router, queryPlugin(qc)] },
      attachTo: document.body,
    })

    await flushPromises()
    await flushPromises()

    const tabs = wrapper.findAll('[role="tab"]')
    expect(tabs.map((t) => t.text().trim())).toEqual(['Secrets', 'API keys', 'Browser profiles'])
    expect(wrapper.find('[data-browser-profiles-card]').exists()).toBe(true)

    wrapper.unmount()
  })
})
