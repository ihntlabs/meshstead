import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import Conversation from '@/features/chat/components/Conversation.vue'
import VaultRequestCard from '@/features/chat/components/VaultRequestCard.vue'
import { useChat } from '@/features/chat/store'
import type { VaultRequest } from '@/features/chat/types'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

function makeRequest(overrides: Partial<VaultRequest> = {}): VaultRequest {
  return {
    id: 'vr-1',
    threadId: 't1',
    turnId: 'u1',
    agent: 'jules',
    targetPersonId: 'p1',
    targetPersonName: 'Jeff',
    serviceName: 'DirectAdmin',
    description: 'Your password gets stored encrypted and is only filled into the page when it is needed.',
    allowedOrigins: ['https://panel.example.com:2222'],
    fields: ['username', 'password'],
    secretName: 'DIRECTADMIN_LOGIN',
    status: 'pending',
    canSubmit: true,
    canCancel: true,
    createdAt: '2026-12-04T01:00:00Z',
    submittedAt: null,
    cancelledAt: null,
    ...overrides,
  }
}

describe('VaultRequestCard', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('renders_secure_form_eyebrow_origins_and_login_inputs', () => {
    const wrapper = mount(VaultRequestCard, {
      props: { vaultRequest: makeRequest(), agentName: 'Jules' },
    })

    expect(wrapper.get('[data-vault-eyebrow]').text()).toBe('Vault · Secure form')
    expect(wrapper.get('[data-vault-title]').text()).toBe('Sign in to DirectAdmin')
    expect(wrapper.get('[data-vault-badge="pending"]').text()).toBe('Pending')
    expect(wrapper.findAll('[data-vault-origin]').map((el) => el.text())).toEqual(['https://panel.example.com:2222'])
    expect(wrapper.get('[data-vault-secret-name]').text()).toBe('DIRECTADMIN_LOGIN')
    expect(wrapper.find('[data-vault-input="username"]').exists()).toBe(true)
    expect(wrapper.find('[data-vault-input="password"]').exists()).toBe(true)
    expect(wrapper.find('[data-vault-input="token"]').exists()).toBe(false)
  })

  it('renders_token_input_for_token_only_requests_and_toggles_visibility', async () => {
    const wrapper = mount(VaultRequestCard, {
      props: {
        vaultRequest: makeRequest({ serviceName: 'GitHub', fields: ['token'], secretName: 'GITHUB_TOKEN' }),
        agentName: 'Jules',
      },
    })

    expect(wrapper.get('[data-vault-title]').text()).toBe('Credentials for GitHub')
    const tokenInput = wrapper.get('[data-vault-input="token"]')
    expect(tokenInput.attributes('type')).toBe('password')
    expect(wrapper.find('[data-vault-input="username"]').exists()).toBe(false)

    await wrapper.get('[data-vault-toggle-visibility]').trigger('click')
    expect(tokenInput.attributes('type')).toBe('text')
  })

  it('validates_empty_fields_and_emits_submit_payload', async () => {
    const wrapper = mount(VaultRequestCard, {
      props: { vaultRequest: makeRequest(), agentName: 'Jules' },
    })

    await wrapper.get('[data-vault-form]').trigger('submit.prevent')
    expect(wrapper.get('[data-vault-error]').text()).toBe('Enter a username.')
    expect(wrapper.emitted('submit')).toBeUndefined()

    await wrapper.get('[data-vault-input="username"]').setValue('  admin  ')
    await wrapper.get('[data-vault-form]').trigger('submit.prevent')
    expect(wrapper.get('[data-vault-error]').text()).toBe('Enter a password.')
    expect(wrapper.emitted('submit')).toBeUndefined()

    await wrapper.get('[data-vault-input="password"]').setValue('s3cr3t-pass')
    await wrapper.get('[data-vault-form]').trigger('submit.prevent')
    expect(wrapper.emitted('submit')).toEqual([[{ username: 'admin', password: 's3cr3t-pass' }]])
  })

  it('renders_submitted_and_cancelled_states_without_inputs', async () => {
    const wrapper = mount(VaultRequestCard, {
      props: { vaultRequest: makeRequest(), agentName: 'Jules' },
    })

    await wrapper.get('[data-vault-input="username"]').setValue('admin')
    await wrapper.get('[data-vault-input="password"]').setValue('s3cr3t-pass')

    await wrapper.setProps({
      vaultRequest: makeRequest({ status: 'submitted', submittedAt: '2026-12-04T01:05:00Z' }),
    })

    expect(wrapper.get('[data-vault-badge="submitted"]').text()).toBe('✓ Submitted')
    expect(wrapper.get('[data-vault-outcome]').text()).toContain('✓ Submitted')
    expect(wrapper.find('[data-vault-form]').exists()).toBe(false)
    expect(wrapper.find('[data-vault-input="password"]').exists()).toBe(false)

    await wrapper.setProps({
      vaultRequest: makeRequest({ status: 'cancelled', cancelledAt: '2026-12-04T01:06:00Z' }),
    })

    expect(wrapper.get('[data-vault-badge="cancelled"]').text()).toBe('Cancelled')
    expect(wrapper.find('[data-vault-form]').exists()).toBe(false)
  })

  it('shows_waiting_state_when_viewer_cannot_submit', async () => {
    const wrapper = mount(VaultRequestCard, {
      props: {
        vaultRequest: makeRequest({ canSubmit: false, canCancel: true, targetPersonName: 'Amanda' }),
        agentName: 'Jules',
      },
    })

    expect(wrapper.find('[data-vault-form]').exists()).toBe(false)
    expect(wrapper.get('[data-vault-waiting]').text()).toBe('Only Amanda can submit credentials here.')
    await wrapper.get('[data-vault-cancel]').trigger('click')
    expect(wrapper.emitted('cancel')).toEqual([[]])
  })

  it('wires_into_conversation_and_updates_in_place_on_submit_and_cancel', async () => {
    const submitted = makeRequest({ status: 'submitted', submittedAt: '2026-12-04T01:02:00Z' })
    const cancelled = makeRequest({ id: 'vr-2', status: 'cancelled', cancelledAt: '2026-12-04T01:03:00Z' })
    stubApi({
      'POST /api/vault-requests/vr-1/submit': { status: 200, body: submitted },
      'POST /api/vault-requests/vr-2/cancel': { status: 200, body: cancelled },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onVaultRequest(makeRequest())
    chat.onVaultRequest(makeRequest({ id: 'vr-2', serviceName: 'GitHub', fields: ['token'], secretName: 'GITHUB_TOKEN' }))

    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    const cards = wrapper.findAll('[data-vault-card]')
    expect(cards.length).toBe(2)

    await cards[0]!.get('[data-vault-input="username"]').setValue('jeff')
    await cards[0]!.get('[data-vault-input="password"]').setValue('top-secret-password')
    await cards[0]!.get('[data-vault-form]').trigger('submit.prevent')
    await flush()

    expect(wrapper.findAll('[data-vault-card]')[0]!.get('[data-vault-badge="submitted"]').text()).toBe('✓ Submitted')
    expect(chat.messages).toEqual([])

    await wrapper.findAll('[data-vault-card]')[1]!.get('[data-vault-cancel]').trigger('click')
    await flush()

    expect(wrapper.findAll('[data-vault-card]')[1]!.get('[data-vault-badge="cancelled"]').text()).toBe('Cancelled')
  })
})
