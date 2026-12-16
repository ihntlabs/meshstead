import { DOMWrapper, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import ChannelsAdminPage from '@/features/admin/pages/ChannelsAdminPage.vue'
import { flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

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
})
