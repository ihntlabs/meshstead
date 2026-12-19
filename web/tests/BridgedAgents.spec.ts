import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import AgentsPage from '@/features/admin/pages/AgentsPage.vue'
import { useSession } from '@/features/auth/store'
import BridgedAgentHeaderPill from '@/features/chat/components/BridgedAgentHeaderPill.vue'
import Conversation from '@/features/chat/components/Conversation.vue'
import { formatAcpPresetLabel } from '@/features/chat/lib/acpPreset'
import { useChat } from '@/features/chat/store'
import type { AgentSummary, ChatMessage } from '@/features/chat/types'
import DeviceAcpAgents from '@/features/settings/components/DeviceAcpAgents.vue'
import { hubInvalidations } from '@/shared/query/hubInvalidation'
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('@/shared/realtime/hub', () => ({
  createHub: vi.fn(() => ({ start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) })),
}))

function makeExternalAgent(overrides: Partial<NonNullable<AgentSummary['external']>> = {}, agentOverrides: Partial<AgentSummary> = {}): AgentSummary {
  return {
    id: 'acp-claude-mac',
    displayName: 'Claude Code',
    runtime: 'ExternalAcp',
    isPersonalExternal: true,
    hasEscalationModel: true,
    escalationModelLabel: 'opus-4',
    external: {
      deviceId: 'd-mac',
      deviceName: 'WSL Rig',
      acpAgentSlug: 'claude-code',
      presetKind: 'claude-code',
      deviceOnline: true,
      devicePaused: false,
      defaultWorkspaceRootAlias: 'myrepo',
      ...overrides,
    },
    ...agentOverrides,
  }
}

function makeRouter() {
  return createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
}

describe('Bridged external ACP agents UI', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('maps all ACP preset kinds to readable labels', () => {
    expect(formatAcpPresetLabel('claude-code')).toBe('Claude Code')
    expect(formatAcpPresetLabel('hermes')).toBe('Hermes')
    expect(formatAcpPresetLabel('codex')).toBe('Codex')
    expect(formatAcpPresetLabel('gemini-cli')).toBe('Gemini CLI')
    expect(formatAcpPresetLabel('opencode')).toBe('OpenCode')
    expect(formatAcpPresetLabel('copilot')).toBe('Copilot')
    expect(formatAcpPresetLabel('custom')).toBe('Custom')
  })

  it('renders BridgedAgentHeaderPill online, offline, paused, and hides for native agents', () => {
    const nativeWrapper = mount(BridgedAgentHeaderPill, {
      props: { agent: { id: 'a1', displayName: 'Helper', runtime: 'Native' } },
    })
    expect(nativeWrapper.find('[data-bridged-agent-pill]').exists()).toBe(false)

    const onlineWrapper = mount(BridgedAgentHeaderPill, {
      props: { agent: makeExternalAgent({ deviceOnline: true, devicePaused: false }) },
    })
    const onlinePill = onlineWrapper.get('[data-bridged-agent-pill]')
    expect(onlinePill.attributes('data-bridged-status')).toBe('online')
    expect(onlinePill.text()).toContain('Bridged ACP')
    expect(onlinePill.text()).toContain('Claude Code')
    expect(onlinePill.find('[data-bridged-status-label]').exists()).toBe(false)
    expect(onlinePill.classes()).toContain('bg-primary/10')
    expect(onlinePill.classes()).toContain('text-primary')

    const offlineWrapper = mount(BridgedAgentHeaderPill, {
      props: { agent: makeExternalAgent({ deviceOnline: false, devicePaused: false, presetKind: 'codex' }) },
    })
    const offlinePill = offlineWrapper.get('[data-bridged-agent-pill]')
    expect(offlinePill.attributes('data-bridged-status')).toBe('offline')
    expect(offlinePill.text()).toContain('Codex')
    expect(offlinePill.text()).toContain('Offline')
    expect(offlinePill.classes()).toContain('bg-muted')
    expect(offlinePill.classes()).toContain('text-muted-foreground')

    const pausedWrapper = mount(BridgedAgentHeaderPill, {
      props: { agent: makeExternalAgent({ deviceOnline: true, devicePaused: true, presetKind: 'gemini-cli' }) },
    })
    const pausedPill = pausedWrapper.get('[data-bridged-agent-pill]')
    expect(pausedPill.attributes('data-bridged-status')).toBe('paused')
    expect(pausedPill.text()).toContain('Gemini CLI')
    expect(pausedPill.text()).toContain('Paused')
    expect(pausedPill.classes()).toContain('bg-muted')
  })

  it('shows offline composer banner, disables composer, and hides escalation retry for ExternalAcp agents', async () => {
    stubApi({
      'GET /api/voice/status': { status: 200, body: { sttEnabled: false, ttsEnabled: false } },
      'GET /api/preview/config': { status: 200, body: { enabled: false, wildcard: false } },
      'GET /api/gifs/status': { status: 200, body: { enabled: false } },
      'GET /api/threads/t1/remembered': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession(pinia)
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Riverside' }
    const chat = useChat(pinia)
    chat.agents = [makeExternalAgent({ deviceOnline: false, devicePaused: false })]
    chat.rooms = [{
      id: 'r1',
      kind: 'Private',
      name: 'Claude Code',
      agents: ['acp-claude-mac'],
      people: ['p1'],
      owner: 'p1',
      canManage: true,
      archivedAt: null,
      archivedBy: null,
    }]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    const reply: ChatMessage = {
      messageId: 'm1',
      threadId: 't1',
      authorKind: 'Agent',
      authorId: 'acp-claude-mac',
      authorName: 'Claude Code',
      text: 'Hello from your workstation.',
      at: '2026-12-19T12:00:00Z',
      turnId: 'turn-1',
    }
    chat.messages = [reply]

    const wrapper = mount(Conversation, {
      global: {
        plugins: [pinia, makeRouter(), queryPlugin(testQueryClient())],
        stubs: {
          TurnFiles: true,
          VoiceCallBar: true,
        },
      },
    })
    for (let i = 0; i < 4; i++) await flush()

    const banner = wrapper.get('[data-bridged-offline-banner]')
    expect(banner.attributes('data-bridged-unavailable-kind')).toBe('offline')
    expect(banner.text()).toContain('WSL Rig is offline — start meshstead-node on your workstation to chat with @Claude Code.')

    const composer = wrapper.findComponent({ name: 'Composer' })
    expect(composer.props('disabled')).toBe(true)
    expect(composer.props('placeholder')).toBe('WSL Rig is offline.')

    const msgView = wrapper.findComponent({ name: 'MessageView' })
    expect(msgView.props('canEscalate')).toBe(false)
  })

  it('shows paused composer banner and disables send when device is paused', async () => {
    stubApi({
      'GET /api/voice/status': { status: 200, body: { sttEnabled: false, ttsEnabled: false } },
      'GET /api/preview/config': { status: 200, body: { enabled: false, wildcard: false } },
      'GET /api/gifs/status': { status: 200, body: { enabled: false } },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession(pinia)
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Riverside' }
    const chat = useChat(pinia)
    chat.agents = [makeExternalAgent({ deviceOnline: true, devicePaused: true })]
    chat.rooms = [{
      id: 'r1',
      kind: 'Private',
      name: 'Claude Code',
      agents: ['acp-claude-mac'],
      people: ['p1'],
      owner: 'p1',
      canManage: true,
      archivedAt: null,
      archivedBy: null,
    }]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'

    const wrapper = mount(Conversation, {
      global: { plugins: [pinia, makeRouter(), queryPlugin(testQueryClient())] },
    })
    for (let i = 0; i < 4; i++) await flush()

    const banner = wrapper.get('[data-bridged-offline-banner]')
    expect(banner.attributes('data-bridged-unavailable-kind')).toBe('paused')
    expect(banner.text()).toContain('WSL Rig is paused')
    expect(wrapper.findComponent({ name: 'Composer' }).props('disabled')).toBe(true)
  })

  it('filters out isPersonalExternal agents from AgentsPage', async () => {
    const orgAgent: AgentSummary = {
      id: 'carlos',
      displayName: 'Carlos',
      role: 'Org assistant',
      provider: 'anthropic',
      model: 'claude-sonnet-4',
      tools: [],
    }
    const personalAcp = makeExternalAgent({}, { id: 'acp-personal-1', displayName: 'My Local Claude' })
    stubApi({
      'GET /api/agents': { status: 200, body: [personalAcp, orgAgent] },
      'GET /api/admin/providers': { status: 200, body: ['anthropic'] },
      'GET /api/admin/providers/anthropic/models': { status: 200, body: { models: ['claude-sonnet-4'] } },
      'GET /api/admin/tools': { status: 200, body: [] },
      'GET /api/admin/soul-templates': { status: 200, body: [] },
      'GET /api/agents/carlos/platform-prompt': { status: 200, body: { nameLine: 'You are Carlos.', blocks: [], tailExample: '', listeningExample: '' } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/admin/sandbox': {
        status: 200,
        body: { configured: true, reachable: true, imagePresent: true, warnings: [], problem: null, network: { on: true, since: null, byName: null }, machine: null },
      },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(AgentsPage, {
      global: {
        plugins: [pinia, makeRouter(), queryPlugin(testQueryClient())],
        stubs: {
          AppShell: { template: '<div data-app-shell><slot /></div>' },
        },
      },
      attachTo: document.body,
    })
    for (let i = 0; i < 6; i++) await flush()

    expect(wrapper.text()).toContain('Carlos')
    expect(wrapper.text()).not.toContain('My Local Claude')
    wrapper.unmount()
  })

  it('renders DeviceAcpAgents chips with preset label, @agentId, and optional root alias', () => {
    const wrapper = mount(DeviceAcpAgents, {
      props: {
        agents: [
          { slug: 'claude-code', preset: 'claude-code', displayName: 'Claude Code', agentId: 'acp-claude', defaultRootAlias: 'myrepo' },
          { slug: 'codex', preset: 'codex', displayName: 'Codex', agentId: 'acp-codex', defaultRootAlias: null },
        ],
      },
    })

    const claudeChip = wrapper.get('[data-device-acp-agent-chip="claude-code"]')
    expect(claudeChip.text()).toContain('Claude Code')
    expect(claudeChip.text()).toContain('@acp-claude')
    expect(claudeChip.text()).toContain('root: myrepo')

    const codexChip = wrapper.get('[data-device-acp-agent-chip="codex"]')
    expect(codexChip.text()).toContain('Codex')
    expect(codexChip.text()).toContain('@acp-codex')
    expect(codexChip.text()).not.toContain('root:')
  })

  it('invalidates devices, agents, and rooms query keys on devicesChanged hub event', () => {
    const client = testQueryClient()
    const invalidateSpy = vi.spyOn(client, 'invalidateQueries')
    const inv = hubInvalidations(client)

    inv.onEvent('devicesChanged')

    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.devices.root() })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.agents.root() })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.rooms.root() })
  })
})
