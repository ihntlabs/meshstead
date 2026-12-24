import { DOMWrapper, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import ChannelsAdminPage from '@/features/admin/pages/ChannelsAdminPage.vue'
import { flush, openedMenu, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

const mounted: VueWrapper[] = []

async function mountAdminChannels(extra: Record<string, Route> = {}) {
  const stub = stubApi({
    'GET /api/admin/channels/telegram': {
      status: 200,
      body: {
        enabled: false,
        tokenSet: false,
        tokenLast4: null,
        botHandle: null,
        threadedMode: false,
        running: false,
        linkedCount: 0,
        agentBots: [
          { agentId: 'bill', enabled: false, tokenSet: false, tokenLast4: null, botHandle: null, threadedMode: false, running: false },
        ],
      },
    },
    'GET /api/admin/channels/discord': {
      status: 200,
      body: {
        enabled: false,
        tokenSet: false,
        tokenLast4: null,
        botHandle: null,
        botUserId: null,
        inviteUrl: null,
        running: false,
        linkedCount: 0,
        agentBots: [
          { agentId: 'bill', enabled: false, tokenSet: false, tokenLast4: null, botHandle: null, botUserId: null, inviteUrl: null, running: false },
        ],
      },
    },
    'GET /api/admin/channels/slack': {
      status: 200,
      body: {
        enabled: false,
        botTokenSet: false,
        botTokenLast4: null,
        appTokenSet: false,
        appTokenLast4: null,
        botHandle: null,
        botUserId: null,
        running: false,
        linkedCount: 0,
        agentBots: [
          { agentId: 'bill', enabled: false, botTokenSet: false, botTokenLast4: null, appTokenSet: false, appTokenLast4: null, botHandle: null, botUserId: null, running: false },
        ],
      },
    },
    'GET /api/admin/channels/bridges': { status: 200, body: [] },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': {
      status: 200,
      body: [{ id: 'bill', displayName: 'Bill', role: 'Assistant', provider: 'p', model: 'm', tools: [] }],
    },
    ...extra,
  })
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push('/admin/channels')
  const wrapper = mount(ChannelsAdminPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
  mounted.push(wrapper)
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

describe('ChannelsAdminPage', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  it('saves_telegram_bot_token_and_shows_connected_status', async () => {
    const { wrapper, calls, fetchMock } = await mountAdminChannels({
      'PUT /api/admin/channels/telegram': { status: 204 },
    })

    expect(wrapper.get('[data-channel-tab="telegram"]').attributes('aria-selected')).toBe('true')
    expect(wrapper.get('[data-channel-tab="telegram"]').text()).toContain('Not set up')
    expect(wrapper.get('[data-telegram-status]').text()).toBe('Not set up')
    await wrapper.get('#telegram-bot-token').setValue('123456789:SECRET_TOKEN_XYZ_999')
    await wrapper.get('[data-telegram-admin] form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('PUT /api/admin/channels/telegram')
    const putCall = fetchMock.mock.calls.find((c) => String(c[0]).includes('/api/admin/channels/telegram') && c[1]?.method === 'PUT')
    expect(putCall?.[1]?.body).toContain('123456789:SECRET_TOKEN_XYZ_999')
  })

  it('pauses_and_removes_configured_telegram_bot_and_configures_agent_bot', async () => {
    const { wrapper, calls } = await mountAdminChannels({
      'GET /api/admin/channels/telegram': {
        status: 200,
        body: {
          enabled: true,
          tokenSet: true,
          tokenLast4: '_999',
          botHandle: 'meshstead_bot',
          threadedMode: true,
          running: true,
          linkedCount: 2,
          agentBots: [
            { agentId: 'bill', enabled: false, tokenSet: false, tokenLast4: null, botHandle: null, threadedMode: false, running: false },
          ],
        },
      },
      'PUT /api/admin/channels/telegram': { status: 204 },
      'DELETE /api/admin/channels/telegram': { status: 204 },
      'PUT /api/admin/channels/telegram/agents/bill': { status: 204 },
    })

    expect(wrapper.get('[data-channel-tab="telegram"]').attributes('aria-selected')).toBe('true')
    expect(wrapper.get('[data-channel-tab="telegram"]').text()).toContain('Connected')
    expect(wrapper.get('[data-telegram-status]').text()).toContain('@meshstead_bot')
    expect(wrapper.get('[data-telegram-threaded]').text()).toContain('Threaded Mode')
    expect(wrapper.get('[data-linked-count]').text()).toContain('2')

    await wrapper.get('[data-telegram-pause]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('PUT /api/admin/channels/telegram')

    await wrapper.get('[data-telegram-remove]').trigger('click')
    await flush()
    expect(calls).not.toContain('DELETE /api/admin/channels/telegram')
    const confirmRemoveBtn = document.body.querySelector('[data-testid="confirm-remove-telegram-bot"]') as HTMLButtonElement | null
    expect(confirmRemoveBtn).not.toBeNull()
    confirmRemoveBtn!.click()
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('DELETE /api/admin/channels/telegram')

    await wrapper.get('[data-agent-configure="bill"]').trigger('click')
    await flush()
    const body = new DOMWrapper(document.body)
    await body.get('[data-agent-token="bill"]').setValue('555444333:AGENT_TOKEN_ABC_1234')
    await body.get('[data-agent-bot-dialog] form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('PUT /api/admin/channels/telegram/agents/bill')
  })

  it('switches_to_discord_tab_saves_bot_token_and_configures_agent_bot', async () => {
    const { wrapper, calls } = await mountAdminChannels({
      'GET /api/admin/channels/discord': {
        status: 200,
        body: {
          enabled: true,
          tokenSet: true,
          tokenLast4: '0001',
          botHandle: 'meshstead_discord_bot',
          botUserId: '123456789012345678',
          inviteUrl: 'https://discord.com/oauth2/authorize?client_id=123456789012345678&scope=bot%20applications.commands&permissions=2048',
          running: true,
          linkedCount: 1,
          agentBots: [
            { agentId: 'bill', enabled: false, tokenSet: false, tokenLast4: null, botHandle: null, botUserId: null, inviteUrl: null, running: false },
          ],
        },
      },
      'PUT /api/admin/channels/discord': { status: 204 },
      'DELETE /api/admin/channels/discord': { status: 204 },
      'PUT /api/admin/channels/discord/agents/bill': { status: 204 },
    })

    await wrapper.get('[data-channel-tab="discord"]').trigger('click')
    for (let i = 0; i < 2; i++) await flush()

    expect(wrapper.get('[data-channel-tab="discord"]').attributes('aria-selected')).toBe('true')
    expect(wrapper.get('[data-discord-status]').text()).toContain('@meshstead_discord_bot')
    expect(wrapper.get('[data-discord-linked-count]').text()).toContain('1')
    expect(wrapper.get('[data-discord-invite-url]').attributes('href')).toContain('client_id=123456789012345678')

    await wrapper.get('[data-discord-pause]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('PUT /api/admin/channels/discord')

    await wrapper.get('[data-discord-agent-configure="bill"]').trigger('click')
    await flush()
    const body = new DOMWrapper(document.body)
    await body.get('[data-discord-agent-token="bill"]').setValue('MTIzNDU2Nzg5MDEyMzQ1Njc4.Gabcde.AGENT_DISCORD_TOKEN_0002')
    await body.get('[data-agent-bot-dialog] form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('PUT /api/admin/channels/discord/agents/bill')
  })

  it('switches_to_slack_tab_saves_tokens_pauses_and_configures_agent_bot', async () => {
    const { wrapper, calls } = await mountAdminChannels({
      'GET /api/admin/channels/slack': {
        status: 200,
        body: {
          enabled: true,
          botTokenSet: true,
          botTokenLast4: '0001',
          appTokenSet: true,
          appTokenLast4: '0002',
          botHandle: 'meshstead_slack_bot',
          botUserId: 'U0123456789',
          running: true,
          linkedCount: 2,
          agentBots: [
            { agentId: 'bill', enabled: false, botTokenSet: false, botTokenLast4: null, appTokenSet: false, appTokenLast4: null, botHandle: null, botUserId: null, running: false },
          ],
        },
      },
      'PUT /api/admin/channels/slack': { status: 204 },
      'PUT /api/admin/channels/slack/agents/bill': { status: 204 },
    })

    await wrapper.get('[data-channel-tab="slack"]').trigger('click')
    for (let i = 0; i < 2; i++) await flush()

    expect(wrapper.get('[data-channel-tab="slack"]').attributes('aria-selected')).toBe('true')
    expect(wrapper.get('[data-slack-status]').text()).toContain('@meshstead_slack_bot')
    expect(wrapper.get('[data-slack-linked-count]').text()).toContain('2')

    await wrapper.get('[data-slack-pause]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('PUT /api/admin/channels/slack')

    await wrapper.get('[data-slack-agent-configure="bill"]').trigger('click')
    await flush()
    const body = new DOMWrapper(document.body)
    await body.get('[data-slack-agent-bot-token="bill"]').setValue('xoxb-1234567890-1234567890123-AGENT_BOT_TOKEN_0001')
    await body.get('[data-slack-agent-app-token="bill"]').setValue('xapp-1-A0123456789-0123456789012-AGENT_APP_TOKEN_0002')
    await body.get('[data-agent-bot-dialog] form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('PUT /api/admin/channels/slack/agents/bill')
  })

  it('creates_a_matrix_bridge_from_preset_reveals_secret_copies_inbound_url_tests_rotates_and_removes', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined)
    vi.stubGlobal('navigator', { ...navigator, clipboard: { writeText } })

    const createdBridge = {
      slug: 'matrix',
      channelId: 'bridge:matrix',
      displayName: 'Matrix',
      preset: 'matrix' as const,
      outboundUrl: 'https://matrix.example.com/meshstead/outbound',
      enabled: true,
      allowPrivateNetwork: false,
      supportsEdits: true,
      supportsButtons: false,
      supportsThreads: true,
      supportsTyping: true,
      supportsFiles: true,
      signingSecretSet: true,
      signingSecretLast4: '9xyz',
      inboundWebhookPath: '/api/channels/bridges/matrix/inbound',
      inboundWebhookUrl: null,
      linkedCount: 1,
      updatedAt: '2026-12-23T22:30:00Z',
    }
    let bridgeList = [] as typeof createdBridge[]

    const { wrapper, calls, fetchMock } = await mountAdminChannels({
      'POST /api/admin/channels/bridges': {
        status: 201,
        body: { bridge: createdBridge, signingSecret: 'whsec_test_matrix_secret_9xyz' },
      },
      'PUT /api/admin/channels/bridges/matrix': {
        status: 200,
        body: { ...createdBridge, allowPrivateNetwork: true, supportsButtons: true },
      },
      'POST /api/admin/channels/bridges/matrix/test': {
        status: 200,
        body: { ok: true, statusCode: 200, latencyMs: 42, error: null },
      },
      'POST /api/admin/channels/bridges/matrix/rotate-secret': {
        status: 200,
        body: { bridge: { ...createdBridge, signingSecretLast4: '4rot' }, signingSecret: 'whsec_rotated_4rot' },
      },
      'DELETE /api/admin/channels/bridges/matrix': { status: 204 },
    })

    const baseImpl = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}`
      if (key === 'GET /api/admin/channels/bridges') {
        calls.push(key)
        return new Response(JSON.stringify(bridgeList), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (key === 'POST /api/admin/channels/bridges') {
        bridgeList = [createdBridge]
      } else if (key === 'PUT /api/admin/channels/bridges/matrix') {
        bridgeList = [{ ...createdBridge, allowPrivateNetwork: true, supportsButtons: true }]
      } else if (key === 'DELETE /api/admin/channels/bridges/matrix') {
        bridgeList = []
      }
      return baseImpl(input, init)
    })

    const body = new DOMWrapper(document.body)

    // Open "+ Add bridge" menu and verify all 5 presets
    const menu = await openedMenu(() => wrapper.get('[data-add-bridge]').trigger('click'))
    for (const preset of ['matrix', 'signal', 'whatsapp', 'teams', 'custom']) {
      expect(menu.querySelector(`[data-add-bridge-preset="${preset}"]`)).not.toBeNull()
    }
    ;(menu.querySelector('[data-add-bridge-preset="matrix"]') as HTMLElement).click()
    for (let i = 0; i < 3; i++) await flush()

    // Form has <= 6 primary fields, advanced options collapsed by default
    expect(body.find('[data-bridge-dialog]').exists()).toBe(true)
    expect((body.get('[data-bridge-display-name]').element as HTMLInputElement).value).toBe('Matrix')
    expect((body.get('[data-bridge-slug]').element as HTMLInputElement).value).toBe('matrix')
    expect(body.get('[data-bridge-slug]').attributes('autocorrect')).toBe('off')
    expect(body.get('[data-bridge-slug]').attributes('autocapitalize')).toBe('off')
    expect(body.get('[data-bridge-slug]').attributes('spellcheck')).toBe('false')
    expect(body.get('[data-bridge-outbound-url]').attributes('autocorrect')).toBe('off')
    expect(body.get('[data-bridge-outbound-url]').attributes('type')).toBe('url')
    expect(body.get('[data-bridge-advanced]').attributes('open')).toBeUndefined()

    await body.get('[data-bridge-outbound-url]').setValue('https://matrix.example.com/meshstead/outbound')
    await body.get('[data-bridge-dialog] form').trigger('submit')
    for (let i = 0; i < 6; i++) await flush()

    expect(calls).toContain('POST /api/admin/channels/bridges')
    const postCall = fetchMock.mock.calls.find((c) => String(c[0]).includes('/api/admin/channels/bridges') && c[1]?.method === 'POST')
    const sent = JSON.parse(String(postCall?.[1]?.body))
    expect(sent).toMatchObject({
      slug: 'matrix',
      preset: 'matrix',
      displayName: 'Matrix',
      outboundUrl: 'https://matrix.example.com/meshstead/outbound',
      enabled: true,
      allowPrivateNetwork: false,
      supportsEdits: true,
      supportsButtons: false,
      supportsThreads: true,
      supportsTyping: true,
      supportsFiles: true,
    })

    // Rail selects the new bridge and panel shows one-time secret + copyable inbound URL
    expect(wrapper.get('[data-channel-tab="bridge:matrix"]').attributes('aria-selected')).toBe('true')
    expect(wrapper.get('[data-bridge-secret-banner]').text()).toContain('whsec_test_matrix_secret_9xyz')
    expect((wrapper.get('[data-bridge-inbound-url]').element as HTMLInputElement).value)
      .toContain('/api/channels/bridges/matrix/inbound')

    await wrapper.get('[data-bridge-copy-inbound]').trigger('click')
    await flush()
    expect(wrapper.find('[data-bridge-copy-secret]').exists()).toBe(true)

    // Test bridge ping diagnostic
    await wrapper.get('[data-bridge-test]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('POST /api/admin/channels/bridges/matrix/test')
    expect(wrapper.get('[data-bridge-test-result]').text()).toContain('42ms')
    expect(wrapper.get('[data-bridge-test-result]').text()).toContain('HTTP 200')

    // Rotate secret via ConfirmDialog
    await wrapper.get('[data-bridge-rotate]').trigger('click')
    await flush()
    expect(calls).not.toContain('POST /api/admin/channels/bridges/matrix/rotate-secret')
    ;(document.body.querySelector('[data-testid="confirm-rotate-bridge-secret"]') as HTMLButtonElement).click()
    for (let i = 0; i < 5; i++) await flush()
    expect(calls).toContain('POST /api/admin/channels/bridges/matrix/rotate-secret')
    expect(wrapper.get('[data-bridge-revealed-secret]').text()).toContain('whsec_rotated_4rot')

    // Edit bridge and save
    await wrapper.get('[data-bridge-edit]').trigger('click')
    for (let i = 0; i < 3; i++) await flush()
    await body.get('[data-bridge-dialog] form').trigger('submit')
    for (let i = 0; i < 5; i++) await flush()
    expect(calls).toContain('PUT /api/admin/channels/bridges/matrix')

    // Remove bridge via ConfirmDialog
    await wrapper.get('[data-bridge-remove]').trigger('click')
    await flush()
    expect(calls).not.toContain('DELETE /api/admin/channels/bridges/matrix')
    ;(document.body.querySelector('[data-testid="confirm-remove-bridge"]') as HTMLButtonElement).click()
    for (let i = 0; i < 6; i++) await flush()
    expect(calls).toContain('DELETE /api/admin/channels/bridges/matrix')
  })

  it('shows_validation_error_for_invalid_bridge_slug_or_url', async () => {
    const { wrapper, calls } = await mountAdminChannels()
    const body = new DOMWrapper(document.body)

    const menu = await openedMenu(() => wrapper.get('[data-add-bridge]').trigger('click'))
    ;(menu.querySelector('[data-add-bridge-preset="custom"]') as HTMLElement).click()
    for (let i = 0; i < 3; i++) await flush()

    await body.get('[data-bridge-slug]').setValue('INVALID SLUG!')
    await body.get('[data-bridge-outbound-url]').setValue('ftp://nope.example.com')
    await body.get('[data-bridge-dialog] form').trigger('submit')
    await flush()

    expect(calls).not.toContain('POST /api/admin/channels/bridges')
    expect(body.get('[data-bridge-form-error]').text()).toContain('Slug must be')
  })
})
