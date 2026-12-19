import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import AgentScreenPanel from '@/features/chat/components/AgentScreenPanel.vue'
import type { CompiledBrowserSkillDraft, ThreadBrowserSessionStatusView } from '@/features/chat/types'
import { queryPlugin, testQueryClient } from './helpers'

vi.mock('vue-sonner', () => ({
  toast: {
    info: vi.fn(),
    success: vi.fn(),
    error: vi.fn(),
  },
}))

const baseStatus: ThreadBrowserSessionStatusView = {
  privateEligible: true,
  secretKeyConfigured: true,
  profile: {
    id: 'bp-1',
    scopeKind: 'Personal',
    agentId: 'bill',
    agentName: 'Bill',
    jobId: null,
    jobName: null,
    domains: ['github.com', 'linear.app', 'notion.so'],
    cookieCount: 8,
    originCount: 2,
    createdAt: '2026-12-10T12:00:00Z',
    updatedAt: '2026-12-19T00:00:00Z',
    lastUsedAt: null,
  },
  recordingActive: false,
  recordedStepCount: 0,
  maskedFieldCount: 0,
}

const sampleDraft: CompiledBrowserSkillDraft = {
  name: 'download-monthly-invoice',
  description: 'Download the latest invoice PDF from the billing portal.',
  body: '1. Open https://billing.example.com\n2. Fill password via vault_fill\n3. Click Download PDF',
  markdown: '---\nname: download-monthly-invoice\n---\n1. Open https://billing.example.com',
  stepCount: 5,
  maskedFieldCount: 2,
  hosts: ['billing.example.com'],
}

function setSessionRole(role: 'Admin' | 'Member') {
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
}

describe('AgentScreenPanel recording & browser profiles', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    vi.clearAllMocks()
  })

  afterEach(() => {
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  function installFetchMock(statusOverride?: Partial<ThreadBrowserSessionStatusView>) {
    const requests: Array<{ key: string; body: unknown }> = []
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      const method = (init?.method ?? 'GET').toUpperCase()
      const key = `${method} ${url.pathname}${url.search}`
      const parsedBody = init?.body ? JSON.parse(String(init.body)) : null
      requests.push({ key, body: parsedBody })

      if (method === 'POST' && url.pathname === '/api/threads/t1/screen') {
        const viewOnly = parsedBody?.viewOnly ?? true
        return new Response(
          JSON.stringify({
            url: `https://abc.preview.test/_meshstead/enter?ticket=t&next=${encodeURIComponent(`/vnc.html?view_only=${viewOnly ? '1' : '0'}`)}`,
            port: 6080,
            viewOnly,
            agent: 'bill',
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        )
      }
      if (method === 'GET' && url.pathname === '/api/threads/t1/browser-session') {
        return new Response(JSON.stringify({ ...baseStatus, ...statusOverride }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        })
      }
      if (method === 'POST' && url.pathname === '/api/threads/t1/browser-session/save') {
        return new Response(JSON.stringify(baseStatus.profile), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        })
      }
      if (method === 'POST' && url.pathname === '/api/threads/t1/screen/recording/start') {
        return new Response(
          JSON.stringify({ active: true, stepCount: 0, maskedFieldCount: 0, startedAt: '2026-12-19T06:00:00Z' }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        )
      }
      if (method === 'POST' && url.pathname === '/api/threads/t1/screen/recording/stop') {
        return new Response(JSON.stringify(sampleDraft), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        })
      }
      if (method === 'POST' && url.pathname === '/api/agents/bill/skills') {
        return new Response(JSON.stringify({ skillId: 'sk-1', name: parsedBody?.name ?? 'skill', version: 1 }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        })
      }
      throw new Error(`unexpected fetch: ${key}`)
    })
    vi.stubGlobal('fetch', fetchMock)
    return { requests, fetchMock }
  }

  it('hides ScreenSessionToolbar completely in shared/direct rooms', async () => {
    setSessionRole('Member')
    const { requests } = installFetchMock()
    const qc = testQueryClient()

    const wrapper = mount(AgentScreenPanel, {
      props: {
        open: true,
        threadId: 't1',
        roomId: 'r-shared',
        isPrivateRoom: false,
        wide: true,
        agents: [{ id: 'bill', displayName: 'Bill' }],
        defaultAgent: 'bill',
      },
      global: { plugins: [queryPlugin(qc)] },
      attachTo: document.body,
    })

    await flushPromises()
    expect(wrapper.find('[data-screen-session-toolbar]').exists()).toBe(false)
    expect(requests.some((r) => r.key.includes('browser-session'))).toBe(false)
    wrapper.unmount()
  })

  it('shows toolbar in private rooms, displays saved domains, saves session, and disables save when secret key missing', async () => {
    setSessionRole('Member')
    const { requests } = installFetchMock()
    const qc = testQueryClient()

    const wrapper = mount(AgentScreenPanel, {
      props: {
        open: true,
        threadId: 't1',
        roomId: 'r-priv',
        isPrivateRoom: true,
        wide: true,
        agents: [{ id: 'bill', displayName: 'Bill' }],
        defaultAgent: 'bill',
      },
      global: { plugins: [queryPlugin(qc)] },
      attachTo: document.body,
    })

    await flushPromises()
    await flushPromises()

    expect(wrapper.get('[data-screen-profile-status]').text()).toBe('Saved: github.com (+2)')

    await wrapper.get('[data-save-browser-profile]').trigger('click')
    await flushPromises()

    expect(requests.some((r) => r.key === 'POST /api/threads/t1/browser-session/save')).toBe(true)
    expect(toast.success).toHaveBeenCalledWith('Browser session saved securely.')
    wrapper.unmount()

    installFetchMock({ secretKeyConfigured: false, profile: null })
    const qc2 = testQueryClient()
    const wrapper2 = mount(AgentScreenPanel, {
      props: {
        open: true,
        threadId: 't1',
        roomId: 'r-priv',
        isPrivateRoom: true,
        wide: true,
        agents: [{ id: 'bill', displayName: 'Bill' }],
        defaultAgent: 'bill',
      },
      global: { plugins: [queryPlugin(qc2)] },
      attachTo: document.body,
    })

    await flushPromises()
    await flushPromises()

    expect(wrapper2.get('[data-screen-profile-status]').text()).toBe('Session not saved')
    expect((wrapper2.get('[data-save-browser-profile]').element as HTMLButtonElement).disabled).toBe(true)
    wrapper2.unmount()
  })

  it('auto-switches to interactive mode on record start, opens RecordToSkillDialog on stop, and saves skill', async () => {
    setSessionRole('Member')
    const { requests } = installFetchMock()
    const qc = testQueryClient()

    const wrapper = mount(AgentScreenPanel, {
      props: {
        open: true,
        threadId: 't1',
        roomId: 'r-priv',
        isPrivateRoom: true,
        wide: true,
        agents: [{ id: 'bill', displayName: 'Bill' }],
        defaultAgent: 'bill',
      },
      global: { plugins: [queryPlugin(qc)] },
      attachTo: document.body,
    })

    await flushPromises()
    await flushPromises()

    expect(wrapper.find('[data-screen-controlling-pill]').exists()).toBe(false)

    await wrapper.get('[data-start-screen-recording]').trigger('click')
    await flushPromises()
    await flushPromises()

    expect(requests.some((r) => r.key === 'POST /api/threads/t1/screen/recording/start')).toBe(true)
    expect(requests.some((r) => r.key === 'POST /api/threads/t1/screen' && (r.body as { viewOnly?: boolean })?.viewOnly === false)).toBe(true)
    expect(wrapper.get('[data-screen-controlling-pill]').text()).toContain('Controlling')
    expect(wrapper.get('[data-screen-recording-indicator]').text()).toContain('Recording…')

    await wrapper.get('[data-stop-screen-recording]').trigger('click')
    await flushPromises()
    await flushPromises()

    expect(requests.some((r) => r.key === 'POST /api/threads/t1/screen/recording/stop')).toBe(true)

    const maskedNotice = document.body.querySelector('[data-record-skill-masked-notice]')
    expect(maskedNotice?.textContent).toContain('2 sensitive fields automatically masked')
    expect(document.body.querySelector('[data-record-skill-scope-static]')?.textContent?.trim()).toBe('This private room')

    const nameInput = document.body.querySelector('[data-record-skill-name]') as HTMLInputElement
    expect(nameInput.value).toBe('download-monthly-invoice')
    nameInput.value = 'fetch-acme-invoice'
    nameInput.dispatchEvent(new Event('input'))
    await flushPromises()

    const saveBtn = document.body.querySelector('[data-record-skill-save]') as HTMLButtonElement
    saveBtn.click()
    await flushPromises()

    const createReq = requests.find((r) => r.key === 'POST /api/agents/bill/skills')
    expect(createReq).toBeTruthy()
    expect(createReq?.body).toMatchObject({
      name: 'fetch-acme-invoice',
      description: sampleDraft.description,
      body: sampleDraft.body,
      scope: 'room',
      roomId: 'r-priv',
    })
    expect(toast.success).toHaveBeenCalledWith('Saved skill "fetch-acme-invoice".')
    wrapper.unmount()
  })

  it('closes the mobile screen sheet when opening RecordToSkillDialog', async () => {
    setSessionRole('Member')
    installFetchMock()
    const qc = testQueryClient()

    const wrapper = mount(AgentScreenPanel, {
      props: {
        open: true,
        threadId: 't1',
        roomId: 'r-priv',
        isPrivateRoom: true,
        wide: false,
        agents: [{ id: 'bill', displayName: 'Bill' }],
        defaultAgent: 'bill',
      },
      global: { plugins: [queryPlugin(qc)] },
      attachTo: document.body,
    })

    await flushPromises()
    await flushPromises()

    const startBtn = document.body.querySelector('[data-start-screen-recording]') as HTMLButtonElement
    expect(startBtn).toBeTruthy()
    startBtn.click()
    await flushPromises()
    await flushPromises()

    const stopBtn = document.body.querySelector('[data-stop-screen-recording]') as HTMLButtonElement
    expect(stopBtn).toBeTruthy()
    stopBtn.click()
    await flushPromises()
    await flushPromises()

    expect(wrapper.emitted('update:open')).toEqual([[false]])
    expect(document.body.querySelector('[data-record-skill-dialog]')).toBeTruthy()
    wrapper.unmount()
  })
})
