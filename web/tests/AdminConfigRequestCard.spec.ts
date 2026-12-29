import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import AdminConfigRequestCard from '@/features/chat/components/AdminConfigRequestCard.vue'
import Conversation from '@/features/chat/components/Conversation.vue'
import { useChat } from '@/features/chat/store'
import type { AdminConfigRequest } from '@/features/chat/types'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

function makeRequest(overrides: Partial<AdminConfigRequest> = {}): AdminConfigRequest {
  return {
    id: 'cfg-1',
    threadId: 't1',
    turnId: 'u1',
    agent: 'jules',
    targetPersonId: 'p1',
    target: 'provider',
    title: 'Connect Anthropic',
    description: 'Configure your Anthropic API key securely.',
    presetId: 'anthropic',
    providerName: 'anthropic',
    providerKind: 'anthropic',
    endpointUrl: 'https://api.anthropic.com',
    endpointHost: 'api.anthropic.com',
    isPinnedPreset: true,
    allowKeyless: false,
    suggestedModel: 'claude-sonnet-4-6',
    switchAgentId: 'jules',
    voiceCapability: null,
    voiceId: null,
    channelId: null,
    channelAgentId: null,
    mcpSlug: null,
    mcpName: null,
    mcpTransport: null,
    mcpAuthKind: null,
    mcpAuthHeaderName: null,
    mcpTrust: null,
    mcpCommand: null,
    mcpArgs: [],
    mcpPlainEnv: {},
    mcpSecretEnvKeys: [],
    mcpAutoEnableTools: true,
    status: 'pending',
    outcomeSummary: null,
    canSubmit: true,
    canCancel: true,
    createdAt: '2026-12-12T01:00:00Z',
    submittedAt: null,
    cancelledAt: null,
    ...overrides,
  }
}

describe('AdminConfigRequestCard', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('renders_verified_preset_badge_and_locks_endpoint_url_for_pinned_presets', async () => {
    const wrapper = mount(AdminConfigRequestCard, {
      props: { configRequest: makeRequest(), agentName: 'Jules' },
    })

    expect(wrapper.get('[data-admin-config-title]').text()).toBe('Connect Anthropic')
    expect(wrapper.find('[data-admin-config-preset-badge]').exists()).toBe(true)
    expect(wrapper.find('[data-admin-config-custom-warning]').exists()).toBe(false)
    expect(wrapper.find('[data-admin-config-input="endpointUrl"]').exists()).toBe(false)
    expect(wrapper.get('[data-admin-config-pinned-origin]').text()).toContain('https://api.anthropic.com')
    expect(wrapper.get('[data-admin-config-submit]').text()).toBe('Test & Save')

    const keyInput = wrapper.get('[data-admin-config-input="apiKey"]')
    expect(keyInput.attributes('type')).toBe('password')
    await wrapper.get('[data-secret-toggle]').trigger('click')
    expect(keyInput.attributes('type')).toBe('text')
  })

  it('renders_custom_endpoint_warning_badge_with_host_and_allows_editing_url', async () => {
    const wrapper = mount(AdminConfigRequestCard, {
      props: {
        configRequest: makeRequest({
          title: 'Connect Custom Provider (litellm.example.com:8443)',
          presetId: 'custom',
          providerName: 'litellm',
          providerKind: 'openai-compatible',
          endpointUrl: 'https://litellm.example.com:8443/v1',
          endpointHost: 'litellm.example.com:8443',
          isPinnedPreset: false,
        }),
        agentName: 'Jules',
      },
    })

    expect(wrapper.find('[data-admin-config-preset-badge]').exists()).toBe(false)
    expect(wrapper.get('[data-admin-config-custom-warning]').text()).toContain('Custom endpoint: litellm.example.com:8443')
    expect(wrapper.find('[data-admin-config-input="endpointUrl"]').exists()).toBe(true)

    await wrapper.get('[data-admin-config-input="apiKey"]').setValue('sk-custom-secret-key-9999')
    await wrapper.get('[data-admin-config-form]').trigger('submit.prevent')

    expect(wrapper.emitted('submit')).toEqual([
      [
        {
          endpointUrl: 'https://litellm.example.com:8443/v1',
          apiKey: 'sk-custom-secret-key-9999',
          testConnection: true,
          model: 'claude-sonnet-4-6',
          switchAgent: true,
        },
      ],
    ])
  })

  it('renders_slack_dual_token_inputs_and_validates_both', async () => {
    const wrapper = mount(AdminConfigRequestCard, {
      props: {
        configRequest: makeRequest({
          target: 'channel',
          title: 'Connect Slack Bot',
          presetId: 'slack',
          channelId: 'slack',
          endpointUrl: null,
          endpointHost: null,
          switchAgentId: null,
          suggestedModel: null,
        }),
        agentName: 'Jules',
      },
    })

    expect(wrapper.get('[data-admin-config-submit]').text()).toBe('Save & Apply')
    await wrapper.get('[data-admin-config-input="botToken"]').setValue('xoxb-test-token-1234')
    await wrapper.get('[data-admin-config-form]').trigger('submit.prevent')
    expect(wrapper.get('[data-admin-config-error]').text()).toContain('xapp-')

    await wrapper.get('[data-admin-config-input="appToken"]').setValue('xapp-test-token-5678')
    await wrapper.get('[data-admin-config-form]').trigger('submit.prevent')
    expect(wrapper.emitted('submit')).toEqual([[{ botToken: 'xoxb-test-token-1234', appToken: 'xapp-test-token-5678' }]])
  })

  it('renders_stdio_mcp_secret_env_key_inputs_and_auto_enable_toggle', async () => {
    const wrapper = mount(AdminConfigRequestCard, {
      props: {
        configRequest: makeRequest({
          target: 'mcp_server',
          title: 'Connect MCP Server: Linear',
          presetId: 'stdio',
          isPinnedPreset: false,
          endpointUrl: null,
          endpointHost: null,
          mcpSlug: 'linear',
          mcpName: 'Linear',
          mcpTransport: 'stdio',
          mcpAuthKind: 'none',
          mcpCommand: 'npx',
          mcpArgs: ['-y', '@linear/mcp-server'],
          mcpSecretEnvKeys: ['LINEAR_API_KEY'],
          mcpAutoEnableTools: true,
        }),
        agentName: 'Jules',
      },
    })

    expect(wrapper.get('[data-admin-config-stdio-summary]').text()).toContain('npx -y @linear/mcp-server')
    expect(wrapper.get('[data-admin-config-mcp-trust="default"]').text()).toContain('untrusted')
    const envInput = wrapper.get('[data-admin-config-env-input="LINEAR_API_KEY"]')
    expect(envInput.attributes('type')).toBe('password')
    await envInput.setValue('lin_api_secret_12345')
    await wrapper.get('[data-admin-config-form]').trigger('submit.prevent')

    expect(wrapper.emitted('submit')).toEqual([
      [{ secretEnvValues: { LINEAR_API_KEY: 'lin_api_secret_12345' }, autoEnableTools: true }],
    ])
  })

  it('displays_requested_mcp_trust_with_warning_for_trusted_servers', () => {
    const trustedCard = mount(AdminConfigRequestCard, {
      props: {
        configRequest: makeRequest({
          target: 'mcp_server',
          title: 'Connect MCP Server: Billing',
          presetId: 'http',
          mcpSlug: 'billing',
          mcpName: 'Billing',
          mcpTransport: 'http',
          mcpAuthKind: 'none',
          mcpTrust: 'trusted',
        }),
        agentName: 'Jules',
      },
    })
    const trustedBadge = trustedCard.get('[data-admin-config-mcp-trust="trusted"]')
    expect(trustedBadge.text()).toContain('Trust: trusted')
    expect(trustedBadge.classes()).toContain('text-status-warning')

    const untrustedCard = mount(AdminConfigRequestCard, {
      props: {
        configRequest: makeRequest({
          target: 'mcp_server',
          title: 'Connect MCP Server: External',
          presetId: 'http',
          mcpSlug: 'external',
          mcpName: 'External',
          mcpTransport: 'http',
          mcpAuthKind: 'none',
          mcpTrust: 'untrusted',
        }),
        agentName: 'Jules',
      },
    })
    expect(untrustedCard.get('[data-admin-config-mcp-trust="untrusted"]').text()).toContain('Trust: untrusted')
  })

  it('renders_chatgpt_account_guidance_link_to_admin_providers', () => {
    const wrapper = mount(AdminConfigRequestCard, {
      props: {
        configRequest: makeRequest({
          target: 'provider',
          title: 'Connect ChatGPT Account',
          presetId: 'chatgpt',
          providerName: 'chatgpt',
          providerKind: 'chatgpt-account',
          endpointUrl: null,
          endpointHost: null,
          isPinnedPreset: true,
          allowKeyless: true,
          suggestedModel: 'gpt-5',
        }),
        agentName: 'Jules',
      },
      global: {
        stubs: {
          RouterLink: {
            props: ['to'],
            template: '<a :href="to"><slot /></a>',
          },
        },
      },
    })

    const notice = wrapper.get('[data-admin-config-chatgpt-notice]')
    expect(notice.text()).toContain('Sign in to your ChatGPT account')
    expect(notice.text()).toContain('Agents & Models → Providers')
    expect(wrapper.get('[data-admin-config-chatgpt-link]').attributes('href')).toBe('/admin/agents?tab=providers')
    expect(wrapper.get('[data-admin-config-submit]').text()).toBe('Save & Apply')
  })

  it('clears_secret_inputs_on_resolve_and_wires_into_conversation', async () => {
    const submitted = makeRequest({
      status: 'submitted',
      outcomeSummary: 'Saved provider "anthropic".',
      canSubmit: false,
      canCancel: false,
      submittedAt: '2026-12-12T01:02:00Z',
    })
    stubApi({
      'POST /api/admin/config-requests/cfg-1/submit': { status: 204 },
      'GET /api/threads/t1/config-requests': { status: 200, body: [submitted] },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onAdminConfigRequest(makeRequest())

    const wrapper = mount(Conversation, {
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })

    const card = wrapper.get('[data-admin-config-card]')
    await card.get('[data-admin-config-input="apiKey"]').setValue('sk-ant-top-secret-key-9876')
    await card.get('[data-admin-config-form]').trigger('submit.prevent')
    await flush()

    expect(wrapper.get('[data-admin-config-badge="submitted"]').text()).toBe('✓ Saved')
    expect(wrapper.get('[data-admin-config-outcome]').text()).toContain('Saved provider "anthropic".')
    expect(wrapper.find('[data-admin-config-input="apiKey"]').exists()).toBe(false)
    expect(wrapper.html()).not.toContain('sk-ant-top-secret-key-9876')
  })
})
