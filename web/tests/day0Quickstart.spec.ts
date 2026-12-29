import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory } from 'vue-router'
import { createAppRouter } from '@/app/router'
import { useSession } from '@/features/auth/store'
import Conversation from '@/features/chat/components/Conversation.vue'
import { adminStarterPrompts } from '@/features/chat/lib/starters'
import { useChat } from '@/features/chat/store'
import type { Room } from '@/features/chat/types'
import SetupQuickStart from '@/features/setup/components/SetupQuickStart.vue'
import SetupPage from '@/features/setup/pages/SetupPage.vue'
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))
vi.mock('@/shared/realtime/hub', () => ({
  createHub: vi.fn(() => ({
    start: vi.fn(async () => {}),
    join: vi.fn(async () => {}),
    leave: vi.fn(async () => {}),
    stop: vi.fn(async () => {}),
    connected: { value: false },
  })),
}))
Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

describe('Day-0 Quickstart (SetupQuickStart & SetupPage)', () => {
  beforeEach(() => {
    window.location.hash = ''
  })

  afterEach(() => {
    vi.useRealTimers()
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
    window.location.hash = ''
  })

  it('auto-probes local runtimes on mount and connects Ollama in 1 click into private chat with Jules', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    const { fetchMock } = stubApi({
      'POST /api/admin/providers/discover-local': {
        status: 200,
        body: {
          runtimes: [
            {
              kind: 'ollama',
              suggestedSlug: 'ollama',
              baseUrl: 'http://localhost:11434/v1',
              models: ['qwen2.5:14b', 'llama3.2:latest'],
            },
          ],
        },
      },
      'POST /api/admin/onboarding/quickstart': {
        status: 200,
        body: { provider: 'ollama', model: 'qwen2.5:14b', agentId: 'jules', createdAgent: true, modelCount: 2 },
      },
      'POST /api/agents/jules/private-room': {
        status: 200,
        body: { roomId: 'room-jules-1' },
      },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [{ id: 'jules', displayName: 'Jules' }] },
    })

    const wrapper = mount(SetupQuickStart, { global: { plugins: [pinia] } })
    await flush()
    await flush()

    expect(wrapper.find('[data-quickstart-local-section]').exists()).toBe(true)
    expect(wrapper.find('[data-quickstart-local-runtime="ollama"]').exists()).toBe(true)

    await wrapper.get('[data-quickstart-local-use]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const quickstartCall = fetchMock.mock.calls.find(([url]) => String(url).endsWith('/api/admin/onboarding/quickstart'))
    expect(quickstartCall).toBeTruthy()
    expect(JSON.parse(quickstartCall![1]!.body as string)).toEqual({
      presetId: 'ollama',
      providerName: 'ollama',
      baseUrl: 'http://localhost:11434/v1',
      model: 'qwen2.5:14b',
      agentId: 'jules',
      agentDisplayName: 'Jules',
      workspaceNetworkMode: 'allowlist',
      workspaceNetworkPresets: ['packages', 'github'],
    })
    expect(wrapper.emitted('done')).toEqual([['room-jules-1']])
  })

  it('connects a cloud API key preset and navigates straight into private chat from SetupPage', async () => {
    const { fetchMock } = stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: true } },
      'POST /api/setup': { status: 200, body: { personId: 'p1', inviteCode: 'inv-1' } },
      'POST /api/auth/invite': { status: 200, body: { displayName: 'Jeff', hasName: false, suggested: 'jeff' } },
      'POST /api/auth/password/register': { status: 204 },
      'GET /api/me': { status: 200, body: { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Acme' } },
      'POST /api/admin/providers/discover-local': { status: 200, body: { runtimes: [] } },
      'POST /api/admin/onboarding/quickstart': {
        status: 200,
        body: { provider: 'openai', model: 'gpt-5.2', agentId: 'jules', createdAgent: true, modelCount: 10 },
      },
      'POST /api/agents/jules/private-room': {
        status: 200,
        body: { roomId: 'room-jules-2' },
      },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [{ id: 'jules', displayName: 'Jules' }] },
    })

    window.location.hash = '#token=tok-quickstart'
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createAppRouter(createMemoryHistory())
    await router.push('/setup')
    const wrapper = mount(SetupPage, { global: { plugins: [pinia, router] } })
    await flush()

    await wrapper.get('#org').setValue('Acme')
    await wrapper.get('#name').setValue('Jeff')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 3; i++) await flush()

    await wrapper.get('#invite-password').setValue('a long new password')
    await wrapper.get('form[data-way="password"]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('[data-setup-quickstart]').exists()).toBe(true)

    await wrapper.get('[data-quickstart-preset="openai"]').trigger('click')
    await wrapper.get('[data-quickstart-apikey]').setValue('sk-live-test-key-123456')
    await wrapper.get('[data-quickstart-cloud-form]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const quickstartCall = fetchMock.mock.calls.find(([url]) => String(url).endsWith('/api/admin/onboarding/quickstart'))
    expect(JSON.parse(quickstartCall![1]!.body as string)).toEqual({
      presetId: 'openai',
      apiKey: 'sk-live-test-key-123456',
      model: 'gpt-5.2',
      agentId: 'jules',
      agentDisplayName: 'Jules',
      workspaceNetworkMode: 'allowlist',
      workspaceNetworkPresets: ['packages', 'github'],
    })
    await vi.waitFor(() => expect(router.currentRoute.value.path).toBe('/rooms/room-jules-2'), { timeout: 15000 })
  }, 20000)

  it('supports ChatGPT device-code sign-in and completes quickstart when approved', async () => {
    vi.useFakeTimers()
    const pinia = createPinia()
    setActivePinia(pinia)
    const { fetchMock } = stubApi({
      'POST /api/admin/providers/discover-local': { status: 200, body: { runtimes: [] } },
      'POST /api/admin/providers/chatgpt/chatgpt-sign-in': {
        status: 200,
        body: { signInId: 's-1', userCode: 'ABCD-1234', verificationUrl: 'https://auth.openai.com/codex/device', expiresAt: '2030-01-01T00:00:00Z' },
      },
      'POST /api/admin/providers/chatgpt/chatgpt-sign-in/s-1/check': {
        status: 200,
        body: { state: 'done' },
      },
      'POST /api/admin/onboarding/quickstart': {
        status: 200,
        body: { provider: 'chatgpt', model: 'gpt-5.2', agentId: 'jules', createdAgent: true, modelCount: 3 },
      },
      'POST /api/agents/jules/private-room': {
        status: 200,
        body: { roomId: 'room-chatgpt' },
      },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [{ id: 'jules', displayName: 'Jules' }] },
    })

    const wrapper = mount(SetupQuickStart, { global: { plugins: [pinia] } })
    await flush()

    await wrapper.get('[data-quickstart-preset="chatgpt"]').trigger('click')
    await wrapper.get('[data-quickstart-chatgpt-start]').trigger('click')
    await flush()

    expect(wrapper.get('[data-quickstart-chatgpt-code]').text()).toBe('ABCD-1234')

    await vi.advanceTimersByTimeAsync(5000)
    for (let i = 0; i < 4; i++) await flush()

    const quickstartCall = fetchMock.mock.calls.find(([url]) => String(url).endsWith('/api/admin/onboarding/quickstart'))
    expect(JSON.parse(quickstartCall![1]!.body as string)).toEqual({
      presetId: 'chatgpt',
      providerName: 'chatgpt',
      agentId: 'jules',
      agentDisplayName: 'Jules',
      workspaceNetworkMode: 'allowlist',
      workspaceNetworkPresets: ['packages', 'github'],
    })
    expect(wrapper.emitted('done')).toEqual([['room-chatgpt']])
  })

  it('shows server validation errors without navigating', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    stubApi({
      'POST /api/admin/providers/discover-local': { status: 200, body: { runtimes: [] } },
      'POST /api/admin/onboarding/quickstart': { status: 400, body: { title: 'Invalid API key.' } },
    })

    const wrapper = mount(SetupQuickStart, { global: { plugins: [pinia] } })
    await flush()

    await wrapper.get('[data-quickstart-apikey]').setValue('sk-bad-key-123456')
    await wrapper.get('[data-quickstart-cloud-form]').trigger('submit')
    await flush()
    await flush()

    expect(wrapper.get('[data-quickstart-error]').text()).toContain('Invalid API key.')
    expect(wrapper.emitted('done')).toBeUndefined()
  })

  it('lets the admin name their starter agent with live slug preview and passes agentDisplayName + agentId', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    const { fetchMock } = stubApi({
      'POST /api/admin/providers/discover-local': { status: 200, body: { runtimes: [] } },
      'POST /api/admin/onboarding/quickstart': {
        status: 200,
        body: { provider: 'anthropic', model: 'claude-sonnet-4-6', agentId: 'home-helper', createdAgent: true, modelCount: 5 },
      },
      'POST /api/agents/home-helper/private-room': {
        status: 200,
        body: { roomId: 'room-home-helper' },
      },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [{ id: 'home-helper', displayName: 'Home Helper' }] },
    })

    const wrapper = mount(SetupQuickStart, { global: { plugins: [pinia] } })
    await flush()

    // Defaults to Jules / @jules
    expect(wrapper.get('[data-quickstart-agent-slug]').text()).toBe('@jules')
    expect(wrapper.get('[data-quickstart-submit]').text()).toContain('Jules')

    // Edge cases: leading digit and unslugifiable characters
    await wrapper.get('[data-quickstart-agent-name]').setValue('42 Assistant')
    expect(wrapper.get('[data-quickstart-agent-slug]').text()).toBe('@a-42-assistant')
    await wrapper.get('[data-quickstart-agent-name]').setValue('!!!')
    expect(wrapper.get('[data-quickstart-agent-slug]').text()).toBe('@jules')

    // Set final custom name
    await wrapper.get('[data-quickstart-agent-name]').setValue('Home Helper')
    expect(wrapper.get('[data-quickstart-agent-slug]').text()).toBe('@home-helper')
    expect(wrapper.text()).toContain('wire up Home Helper')
    expect(wrapper.get('[data-quickstart-submit]').text()).toContain('Home Helper')

    await wrapper.get('[data-quickstart-apikey]').setValue('sk-ant-custom-agent-123456')
    await wrapper.get('[data-quickstart-cloud-form]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const quickstartCall = fetchMock.mock.calls.find(([url]) => String(url).endsWith('/api/admin/onboarding/quickstart'))
    expect(JSON.parse(quickstartCall![1]!.body as string)).toEqual({
      presetId: 'anthropic',
      apiKey: 'sk-ant-custom-agent-123456',
      model: 'claude-sonnet-4-6',
      agentId: 'home-helper',
      agentDisplayName: 'Home Helper',
      workspaceNetworkMode: 'allowlist',
      workspaceNetworkPresets: ['packages', 'github'],
    })
    expect(wrapper.emitted('done')).toEqual([['room-home-helper']])
  })

  it('lets the admin customize workspace network allow-list presets or switch to full/off', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    const { fetchMock } = stubApi({
      'POST /api/admin/providers/discover-local': { status: 200, body: { runtimes: [] } },
      'POST /api/admin/onboarding/quickstart': {
        status: 200,
        body: { provider: 'anthropic', model: 'claude-sonnet-4-6', agentId: 'jules', createdAgent: true, modelCount: 3, workspaceNetworkMode: 'allowlist' },
      },
      'POST /api/agents/jules/private-room': {
        status: 200,
        body: { roomId: 'room-net-1' },
      },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [{ id: 'jules', displayName: 'Jules' }] },
    })

    const wrapper = mount(SetupQuickStart, { global: { plugins: [pinia] } })
    await flush()

    // Defaults to allowlist with packages + github checked and no empty warning
    expect(wrapper.get('[data-quickstart-network-mode="allowlist"]').attributes('aria-checked')).toBe('true')
    expect(wrapper.find('[data-quickstart-network-presets]').exists()).toBe(true)
    expect(wrapper.find('[data-quickstart-network-empty-warning]').exists()).toBe(false)

    // Unchecking all presets shows inline warning
    await wrapper.get('[data-quickstart-network-preset="packages"]').trigger('click')
    await wrapper.get('[data-quickstart-network-preset="github"]').trigger('click')
    expect(wrapper.find('[data-quickstart-network-empty-warning]').exists()).toBe(true)

    // Re-enable packages and enable containers (github remains unchecked)
    await wrapper.get('[data-quickstart-network-preset="packages"]').trigger('click')
    await wrapper.get('[data-quickstart-network-preset="containers"]').trigger('click')
    expect(wrapper.find('[data-quickstart-network-empty-warning]').exists()).toBe(false)

    await wrapper.get('[data-quickstart-apikey]').setValue('sk-ant-network-preset-123456')
    await wrapper.get('[data-quickstart-cloud-form]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const firstCall = fetchMock.mock.calls.find(([url]) => String(url).endsWith('/api/admin/onboarding/quickstart'))
    expect(JSON.parse(firstCall![1]!.body as string)).toEqual({
      presetId: 'anthropic',
      apiKey: 'sk-ant-network-preset-123456',
      model: 'claude-sonnet-4-6',
      agentId: 'jules',
      agentDisplayName: 'Jules',
      workspaceNetworkMode: 'allowlist',
      workspaceNetworkPresets: ['packages', 'containers'],
    })

    // Switch to full and off -> preset checkboxes hide and workspaceNetworkPresets is omitted
    const wrapper2 = mount(SetupQuickStart, { global: { plugins: [pinia] } })
    await flush()

    await wrapper2.get('[data-quickstart-network-mode="full"]').trigger('click')
    expect(wrapper2.find('[data-quickstart-network-presets]').exists()).toBe(false)

    await wrapper2.get('[data-quickstart-network-mode="off"]').trigger('click')
    expect(wrapper2.get('[data-quickstart-network-mode="off"]').attributes('aria-checked')).toBe('true')
    expect(wrapper2.find('[data-quickstart-network-presets]').exists()).toBe(false)

    await wrapper2.get('[data-quickstart-apikey]').setValue('sk-ant-network-off-123456')
    await wrapper2.get('[data-quickstart-cloud-form]').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const quickstartCalls = fetchMock.mock.calls.filter(([url]) => String(url).endsWith('/api/admin/onboarding/quickstart'))
    expect(JSON.parse(quickstartCalls[1]![1]!.body as string)).toEqual({
      presetId: 'anthropic',
      apiKey: 'sk-ant-network-off-123456',
      model: 'claude-sonnet-4-6',
      agentId: 'jules',
      agentDisplayName: 'Jules',
      workspaceNetworkMode: 'off',
    })
  })
})

describe('Day-0 Admin Starter Chips (starters.ts & EmptyConversation)', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  const privateRoom: Room = { id: 'r1', kind: 'Private', name: 'Jules', agents: ['jules'], people: ['p1'], owner: null, canManage: false, archivedAt: null, archivedBy: null }
  const sharedRoom: Room = { id: 'r2', kind: 'Shared', name: 'Team', agents: ['jules'], people: ['p1', 'p2'], owner: null, canManage: false, archivedAt: null, archivedBy: null }

  it('computes only unconfigured Day-0 admin chips for an admin in a private room', () => {
    const fresh = {
      dismissed: false,
      hasChannel: false,
      hasSearch: false,
      hasMcpServer: false,
      hasPairedDevice: false,
      hasBoard: false,
    }
    const all = adminStarterPrompts(privateRoom, fresh, true)
    expect(all.map((s) => s.label)).toEqual([
      'Connect Telegram or Discord',
      'Install an MCP server',
      'Set up web search',
      'Pair my laptop',
      'Create a board',
    ])

    // Configured capabilities disappear
    const partial = adminStarterPrompts(privateRoom, { ...fresh, hasChannel: true, hasSearch: true, hasBoard: true }, true)
    expect(partial.map((s) => s.label)).toEqual(['Install an MCP server', 'Pair my laptop'])

    // Hidden for non-admins, shared rooms, and dismissed checklists
    expect(adminStarterPrompts(privateRoom, fresh, false)).toEqual([])
    expect(adminStarterPrompts(sharedRoom, fresh, true)).toEqual([])
    expect(adminStarterPrompts(privateRoom, { ...fresh, dismissed: true }, true)).toEqual([])
  })

  it('renders admin starter chips in Conversation for an admin in an empty private room and fills composer on click', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession()
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Acme' }
    const chat = useChat()
    chat.rooms = [privateRoom]
    chat.agents = [{ id: 'jules', displayName: 'Jules' }]
    chat.currentRoomId = privateRoom.id

    const qc = testQueryClient()
    qc.setQueryData(keys.voice.status(), { sttEnabled: false, ttsEnabled: false, maxAudioBytes: 25 * 1024 * 1024 })
    qc.setQueryData(keys.chat.previewConfig(), { enabled: false, wildcard: false })
    qc.setQueryData(keys.gifs.status(), { enabled: false })

    stubApi({
      'GET /api/admin/onboarding': {
        status: 200,
        body: {
          dismissed: false,
          hasProvider: true,
          hasAgent: true,
          hasNonDefaultOrgName: true,
          hasInvitedSomeone: false,
          hasSystemEmail: false,
          hasChannel: false,
          hasSearch: true,
          hasMcpServer: false,
          hasPairedDevice: false,
          hasBoard: false,
        },
      },
    })

    const wrapper = mount(Conversation, {
      global: { plugins: [pinia, queryPlugin(qc)] },
      attachTo: document.body,
    })
    await flush()
    await flush()

    expect(wrapper.find('[data-admin-starters]').exists()).toBe(true)
    expect(wrapper.find('[data-admin-starter="channel"]').exists()).toBe(true)
    expect(wrapper.find('[data-admin-starter="mcp"]').exists()).toBe(true)
    expect(wrapper.find('[data-admin-starter="search"]').exists()).toBe(false)
    expect(wrapper.find('[data-admin-starter="device"]').exists()).toBe(true)
    expect(wrapper.find('[data-admin-starter="board"]').exists()).toBe(true)

    await wrapper.get('[data-admin-starter="channel"]').trigger('click')
    await flush()

    const box = wrapper.get('textarea').element as HTMLTextAreaElement
    expect(box.value).toBe('Help me connect Telegram or Discord to Meshstead.')
    expect(wrapper.emitted('send')).toBeUndefined()
  })

  it('never fetches /api/admin/onboarding or shows admin chips for non-admin members', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession()
    session.me = { personId: 'p2', displayName: 'Amanda', role: 'Member', orgName: 'Acme' }
    const chat = useChat()
    chat.rooms = [privateRoom]
    chat.agents = [{ id: 'jules', displayName: 'Jules' }]
    chat.currentRoomId = privateRoom.id

    const qc = testQueryClient()
    qc.setQueryData(keys.voice.status(), { sttEnabled: false, ttsEnabled: false, maxAudioBytes: 25 * 1024 * 1024 })
    qc.setQueryData(keys.chat.previewConfig(), { enabled: false, wildcard: false })
    qc.setQueryData(keys.gifs.status(), { enabled: false })

    const { calls } = stubApi({})

    const wrapper = mount(Conversation, {
      global: { plugins: [pinia, queryPlugin(qc)] },
      attachTo: document.body,
    })
    await flush()
    await flush()

    expect(wrapper.find('[data-admin-starters]').exists()).toBe(false)
    expect(calls.some((c) => c.includes('/api/admin/onboarding'))).toBe(false)
  })
})
