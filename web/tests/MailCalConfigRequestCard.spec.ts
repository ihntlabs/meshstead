import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import Conversation from '@/features/chat/components/Conversation.vue'
import MailCalConfigRequestCard from '@/features/chat/components/MailCalConfigRequestCard.vue'
import { useChat } from '@/features/chat/store'
import type { MailCalConfigRequest } from '@/features/chat/types'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

function makeRequest(overrides: Partial<MailCalConfigRequest> = {}): MailCalConfigRequest {
  return {
    id: 'mc-1',
    threadId: 't1',
    turnId: 'u1',
    agent: 'jules',
    targetPersonId: 'p1',
    target: 'fastmail',
    title: 'Connect Fastmail (Mail & Calendar)',
    description: 'Connect your personal Fastmail account securely.',
    presetId: 'fastmail',
    isPinnedPreset: true,
    defaultLabel: 'fastmail',
    suggestedAddress: 'alice@fastmail.com',
    imapEndpoint: 'imap.fastmail.com:993',
    imapUseTls: true,
    smtpEndpoint: 'smtp.fastmail.com:465',
    smtpUseTls: true,
    calDavUrl: 'https://caldav.fastmail.com/',
    endpointHost: 'imap.fastmail.com:993',
    offerCalDav: true,
    defaultAccessMode: 'full',
    status: 'pending',
    outcomeSummary: null,
    canSubmit: true,
    canCancel: true,
    createdAt: '2026-12-13T01:00:00Z',
    submittedAt: null,
    cancelledAt: null,
    ...overrides,
  }
}

describe('MailCalConfigRequestCard', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('renders_verified_preset_badge_fastmail_caldav_default_on_and_submits_with_selected_access_mode', async () => {
    const wrapper = mount(MailCalConfigRequestCard, {
      props: { configRequest: makeRequest(), agentName: 'Jules' },
    })

    expect(wrapper.get('[data-mailcal-config-title]').text()).toBe('Connect Fastmail (Mail & Calendar)')
    expect(wrapper.find('[data-mailcal-config-preset-badge]').exists()).toBe(true)
    expect(wrapper.find('[data-mailcal-config-custom-warning]').exists()).toBe(false)
    expect(wrapper.get('[data-mailcal-config-pinned-endpoints]').text()).toContain('imap.fastmail.com:993')
    expect(wrapper.get('[data-mailcal-config-pinned-endpoints]').text()).toContain('smtp.fastmail.com:465')
    expect(wrapper.get('[data-mailcal-config-pinned-endpoints]').text()).toContain('https://caldav.fastmail.com/')
    expect(wrapper.get('[data-mailcal-config-submit]').text()).toBe('Test & Connect')

    // Password visibility toggle
    const pwInput = wrapper.get('[data-mailcal-config-input="password"]')
    expect(pwInput.attributes('type')).toBe('password')
    await wrapper.get('[data-mailcal-config-toggle-visibility]').trigger('click')
    expect(pwInput.attributes('type')).toBe('text')

    // Select Draft Only access mode
    await wrapper.get('[data-mailcal-config-mode="draft_only"]').trigger('click')
    await pwInput.setValue('fm-app-secret-12345')
    await wrapper.get('[data-mailcal-config-form]').trigger('submit.prevent')

    expect(wrapper.emitted('submit')).toEqual([
      [
        {
          label: 'fastmail',
          accountAddress: 'alice@fastmail.com',
          password: 'fm-app-secret-12345',
          connectCalDav: true,
          mailAccessMode: 'draft_only',
        },
      ],
    ])
  })

  it('renders_custom_host_warning_badge_and_editable_custom_imap_smtp_fields', async () => {
    const wrapper = mount(MailCalConfigRequestCard, {
      props: {
        configRequest: makeRequest({
          target: 'imap_smtp',
          presetId: 'custom',
          isPinnedPreset: false,
          title: 'Connect Custom Mail (mail.example.com:993)',
          defaultLabel: 'work',
          suggestedAddress: '',
          imapEndpoint: 'mail.example.com:993',
          smtpEndpoint: 'smtp.example.com:465',
          calDavUrl: null,
          endpointHost: 'mail.example.com:993',
          offerCalDav: false,
          defaultAccessMode: 'read_only',
        }),
        agentName: 'Jules',
      },
    })

    expect(wrapper.find('[data-mailcal-config-preset-badge]').exists()).toBe(false)
    expect(wrapper.get('[data-mailcal-config-custom-warning]').text()).toContain('Custom host: mail.example.com:993')
    expect(wrapper.find('[data-mailcal-config-connect-caldav]').exists()).toBe(false)

    await wrapper.get('[data-mailcal-config-input="accountAddress"]').setValue('alice@example.com')
    await wrapper.get('[data-mailcal-config-input="password"]').setValue('custom-mail-pass')
    await wrapper.get('[data-mailcal-config-form]').trigger('submit.prevent')

    expect(wrapper.emitted('submit')).toEqual([
      [
        {
          label: 'work',
          accountAddress: 'alice@example.com',
          password: 'custom-mail-pass',
          imapEndpoint: 'mail.example.com:993',
          imapUseTls: true,
          smtpEndpoint: 'smtp.example.com:465',
          smtpUseTls: true,
          mailAccessMode: 'read_only',
        },
      ],
    ])
  })

  it('clears_secret_inputs_on_status_resolution_and_unmount', async () => {
    const wrapper = mount(MailCalConfigRequestCard, {
      props: { configRequest: makeRequest(), agentName: 'Jules' },
    })

    await wrapper.get('[data-mailcal-config-input="password"]').setValue('super-secret-password')
    await wrapper.get('[data-mailcal-config-toggle-visibility]').trigger('click')
    expect((wrapper.get('[data-mailcal-config-input="password"]').element as HTMLInputElement).value).toBe('super-secret-password')

    await wrapper.setProps({
      configRequest: makeRequest({
        status: 'submitted',
        canSubmit: false,
        canCancel: false,
        outcomeSummary: 'Connected Fastmail mail (fastmail) and CalDAV calendar (fastmail-calendar) for alice@fastmail.com.',
      }),
    })

    expect(wrapper.find('[data-mailcal-config-form]').exists()).toBe(false)
    expect(wrapper.get('[data-mailcal-config-outcome]').text()).toContain('Connected Fastmail mail')

    // If re-rendered as pending, password was cleared on resolution
    await wrapper.setProps({ configRequest: makeRequest({ status: 'pending' }) })
    expect((wrapper.get('[data-mailcal-config-input="password"]').element as HTMLInputElement).value).toBe('')
    expect(wrapper.get('[data-mailcal-config-input="password"]').attributes('type')).toBe('password')

    wrapper.unmount()
  })

  it('wires_into_chat_store_and_Conversation_with_submit_and_cancel_endpoints', async () => {
    const submitted = makeRequest({
      status: 'submitted',
      canSubmit: false,
      canCancel: false,
      outcomeSummary: 'Connected Fastmail mail (fastmail) and CalDAV calendar (fastmail-calendar) for alice@fastmail.com.',
      submittedAt: '2026-12-13T01:02:00Z',
    })
    const cancelled = makeRequest({
      id: 'mc-2',
      status: 'cancelled',
      canSubmit: false,
      canCancel: false,
      cancelledAt: '2026-12-13T01:03:00Z',
    })

    const { calls } = stubApi({
      'POST /api/threads/t1/mail-cal-config-requests/mc-1/submit': { status: 204 },
      'POST /api/threads/t1/mail-cal-config-requests/mc-2/cancel': { status: 204 },
      'GET /api/threads/t1/mail-cal-config-requests': { status: 200, body: [submitted, cancelled] },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onMailCalConfigRequest(makeRequest())

    const wrapper = mount(Conversation, {
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })

    const card = wrapper.get('[data-mailcal-config-card]')
    await card.get('[data-mailcal-config-input="password"]').setValue('app-pw-live-test-9999')
    await card.get('[data-mailcal-config-form]').trigger('submit.prevent')
    await flush()

    expect(calls).toContain('POST /api/threads/t1/mail-cal-config-requests/mc-1/submit')
    expect(wrapper.get('[data-mailcal-config-badge="submitted"]').text()).toBe('✓ Connected')
    expect(wrapper.get('[data-mailcal-config-outcome]').text()).toContain('Connected Fastmail mail')
    expect(wrapper.html()).not.toContain('app-pw-live-test-9999')

    // SignalR-delivered pending card can be cancelled cleanly
    chat.onMailCalConfigRequest(makeRequest({ id: 'mc-2', status: 'pending', canSubmit: true, canCancel: true }))
    await flush()
    await wrapper.get('[data-mailcal-config-cancel]').trigger('click')
    await flush()

    expect(calls).toContain('POST /api/threads/t1/mail-cal-config-requests/mc-2/cancel')
    expect(wrapper.get('[data-mailcal-config-badge="cancelled"]').text()).toBe('Cancelled')

    wrapper.unmount()
  })
})
