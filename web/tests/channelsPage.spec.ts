import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import ChannelsPage from '@/features/settings/pages/ChannelsPage.vue'
import { Select } from '@/shared/ui/select'
import { flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

const mounted: VueWrapper[] = []

async function mountPage(extra: Record<string, Route> = {}) {
  const stub = stubApi({
    'GET /api/me/channels': { status: 200, body: [] },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    ...extra,
  } satisfies Record<string, Route>)
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push('/settings/channels')
  const wrapper = mount(ChannelsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
  mounted.push(wrapper)
  for (let i = 0; i < 6; i++) await flush()
  return { wrapper, ...stub }
}

describe('ChannelsPage', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  it('shows_telegram_unconfigured_note_then_linking_default_agent_bots_toggle_test_and_unlink', async () => {
    const unconfigured = await mountPage()
    expect(unconfigured.wrapper.get('[data-channel-tab="telegram"]').attributes('aria-selected')).toBe('true')
    expect(unconfigured.wrapper.get('[data-telegram-unconfigured]').text()).toContain('Integrations & Bots → Messaging bots')

    const configuredChannel = {
      channelId: 'telegram',
      displayName: 'Telegram',
      configured: true,
      botHandle: 'meshstead_bot',
      threadedMode: false,
      linked: false,
      deliveryEnabled: false,
      externalDisplay: null,
      linkedAt: null,
      lastDeliveredAt: null,
      activeAgentId: null,
      activeRoomName: null,
      activeThreadTitle: null,
      agentBots: [],
    }
    const { wrapper, calls } = await mountPage({
      'GET /api/me/channels': { status: 200, body: [configuredChannel] },
      'POST /api/me/channels/telegram/link-code': {
        status: 200,
        body: { code: 'ABCD-EFGH-2345', deepLinkUrl: 'https://t.me/meshstead_bot?start=ABCDEFGH2345', expiresAt: '2030-11-27T12:10:00Z' },
      },
    })

    await wrapper.get('[data-telegram-link-button]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('POST /api/me/channels/telegram/link-code')
    expect(wrapper.get('[data-telegram-link-code]').text()).toContain('ABCD-EFGH-2345')
    expect(wrapper.get('[data-telegram-deep-link]').attributes('href')).toBe('https://t.me/meshstead_bot?start=ABCDEFGH2345')

    const linkedPage = await mountPage({
      'GET /api/agents': {
        status: 200,
        body: [
          { id: 'bill', displayName: 'Bill', role: 'Assistant', provider: 'p', model: 'm', tools: [] },
          { id: 'jules', displayName: 'Jules', role: 'Developer', provider: 'p', model: 'm', tools: [] },
        ],
      },
      'GET /api/me/channels': {
        status: 200,
        body: [{
          ...configuredChannel,
          threadedMode: true,
          linked: true,
          deliveryEnabled: true,
          externalDisplay: '@jeffcj',
          linkedAt: '2030-11-27T12:00:00Z',
          activeAgentId: 'bill',
          activeRoomName: 'Bill',
          activeThreadTitle: 'Morning chat',
          agentBots: [
            { agentId: 'jules', agentDisplayName: 'Jules', botHandle: 'jules_mesh_bot', activated: true, openUrl: 'https://t.me/jules_mesh_bot' },
          ],
        }],
      },
      'PUT /api/me/channels/telegram/default-agent': { status: 204 },
      'PUT /api/me/channels/telegram/delivery': { status: 204 },
      'POST /api/me/channels/telegram/test': { status: 200, body: { sent: true, error: null } },
      'DELETE /api/me/channels/telegram': { status: 204 },
    })

    expect(linkedPage.wrapper.get('[data-telegram-threaded-badge]').text()).toBe('Threaded Mode')
    expect(linkedPage.wrapper.get('[data-telegram-linked-info]').text()).toContain('@jeffcj')
    expect(linkedPage.wrapper.get('[data-telegram-active-context]').text()).toContain('Morning chat')
    expect(linkedPage.wrapper.get('[data-telegram-agent-bot="jules"]').text()).toContain('@jules_mesh_bot')

    const defaultAgentSelect = linkedPage.wrapper.findAllComponents(Select).find((s) => s.find('[data-telegram-default-agent]').exists())
    expect(defaultAgentSelect).toBeDefined()
    defaultAgentSelect!.vm.$emit('update:modelValue', 'jules')
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).toContain('PUT /api/me/channels/telegram/default-agent')

    await linkedPage.wrapper.get('[data-telegram-delivery-toggle]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).toContain('PUT /api/me/channels/telegram/delivery')

    await linkedPage.wrapper.get('[data-telegram-test]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).toContain('POST /api/me/channels/telegram/test')

    await linkedPage.wrapper.get('[data-telegram-unlink]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).not.toContain('DELETE /api/me/channels/telegram')
    const confirmTelegram = document.body.querySelector('[data-testid="confirm-unlink-channel"]') as HTMLButtonElement
    expect(confirmTelegram).toBeTruthy()
    confirmTelegram.click()
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).toContain('DELETE /api/me/channels/telegram')
  })

  it('lists_multiple_channels_in_the_left_rail_and_switches_panels', async () => {
    const { wrapper } = await mountPage({
      'GET /api/me/channels': {
        status: 200,
        body: [
          {
            channelId: 'telegram',
            displayName: 'Telegram',
            configured: true,
            botHandle: 'meshstead_bot',
            threadedMode: false,
            linked: true,
            deliveryEnabled: true,
            externalDisplay: '@jeffcj',
            linkedAt: '2030-11-27T12:00:00Z',
            lastDeliveredAt: null,
            activeAgentId: 'bill',
            activeRoomName: 'Bill',
            activeThreadTitle: null,
            agentBots: [],
          },
          {
            channelId: 'discord',
            displayName: 'Discord',
            configured: false,
            botHandle: null,
            threadedMode: false,
            linked: false,
            deliveryEnabled: false,
            externalDisplay: null,
            linkedAt: null,
            lastDeliveredAt: null,
            activeAgentId: null,
            activeRoomName: null,
            activeThreadTitle: null,
            agentBots: [],
          },
        ],
      },
    })

    const tabs = wrapper.findAll('[role="tab"]').map((el) => el.attributes('data-channel-tab'))
    expect(tabs).toEqual(['telegram', 'discord'])
    expect(wrapper.get('[data-channel-tab="telegram"]').attributes('aria-selected')).toBe('true')
    expect(wrapper.find('[data-telegram-section]').exists()).toBe(true)

    await wrapper.get('[data-channel-tab="discord"]').trigger('click')
    for (let i = 0; i < 2; i++) await flush()

    expect(wrapper.get('[data-channel-tab="discord"]').attributes('aria-selected')).toBe('true')
    expect(wrapper.find('[data-telegram-section]').exists()).toBe(false)
    expect(wrapper.get('[data-channel-panel="discord"]').text()).toContain('Discord is not configured for this organization yet.')
  })

  it('supports_discord_linking_default_agent_delivery_toggle_test_and_unlink', async () => {
    const discordUnlinked = {
      channelId: 'discord',
      displayName: 'Discord',
      configured: true,
      botHandle: 'meshstead_discord_bot',
      threadedMode: false,
      linked: false,
      deliveryEnabled: false,
      externalDisplay: null,
      linkedAt: null,
      lastDeliveredAt: null,
      activeAgentId: null,
      activeRoomName: null,
      activeThreadTitle: null,
      agentBots: [],
      botInviteUrl: 'https://discord.com/oauth2/authorize?client_id=123456789012345678',
    }
    const { wrapper, calls } = await mountPage({
      'GET /api/me/channels': { status: 200, body: [discordUnlinked] },
      'POST /api/me/channels/discord/link-code': {
        status: 200,
        body: { code: 'WXYZ-2345-6789', deepLinkUrl: 'https://discord.com/users/123456789012345678', expiresAt: '2030-11-27T12:10:00Z' },
      },
    })

    await wrapper.get('[data-discord-link-button]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('POST /api/me/channels/discord/link-code')
    expect(wrapper.get('[data-discord-link-code]').text()).toContain('WXYZ-2345-6789')
    expect(wrapper.get('[data-discord-deep-link]').attributes('href')).toBe('https://discord.com/users/123456789012345678')

    const linkedPage = await mountPage({
      'GET /api/agents': {
        status: 200,
        body: [{ id: 'bill', displayName: 'Bill', role: 'Assistant', provider: 'p', model: 'm', tools: [] }],
      },
      'GET /api/me/channels': {
        status: 200,
        body: [{
          ...discordUnlinked,
          linked: true,
          deliveryEnabled: true,
          externalDisplay: '@amanda',
          linkedAt: '2030-11-27T12:00:00Z',
          activeAgentId: 'bill',
          activeRoomName: 'Bill',
        }],
      },
      'PUT /api/me/channels/discord/default-agent': { status: 204 },
      'PUT /api/me/channels/discord/delivery': { status: 204 },
      'POST /api/me/channels/discord/test': { status: 200, body: { sent: true, error: null } },
      'DELETE /api/me/channels/discord': { status: 204 },
    })

    expect(linkedPage.wrapper.get('[data-discord-linked-info]').text()).toContain('@amanda')
    await linkedPage.wrapper.get('[data-discord-delivery-toggle]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).toContain('PUT /api/me/channels/discord/delivery')

    await linkedPage.wrapper.get('[data-discord-test]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).toContain('POST /api/me/channels/discord/test')

    await linkedPage.wrapper.get('[data-discord-unlink]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).not.toContain('DELETE /api/me/channels/discord')
    const confirmDiscord = document.body.querySelector('[data-testid="confirm-unlink-channel"]') as HTMLButtonElement
    expect(confirmDiscord).toBeTruthy()
    confirmDiscord.click()
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).toContain('DELETE /api/me/channels/discord')
  })

  it('switches_to_slack_tab_links_toggles_delivery_tests_and_unlinks', async () => {
    const slackChannel = {
      channelId: 'slack',
      displayName: 'Slack',
      configured: true,
      botHandle: 'meshstead_slack_bot',
      threadedMode: false,
      linked: false,
      deliveryEnabled: false,
      externalDisplay: null,
      linkedAt: null,
      lastDeliveredAt: null,
      activeAgentId: null,
      activeRoomName: null,
      activeThreadTitle: null,
      agentBots: [],
    }

    const { wrapper, calls } = await mountPage({
      'GET /api/me/channels': { status: 200, body: [slackChannel] },
      'POST /api/me/channels/slack/link-code': {
        status: 200,
        body: { code: 'WXYZ-1234-5678', deepLinkUrl: '', expiresAt: '2030-11-27T12:10:00Z' },
      },
    })

    await wrapper.get('[data-slack-link-button]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('POST /api/me/channels/slack/link-code')
    expect(wrapper.get('[data-slack-link-code]').text()).toContain('WXYZ-1234-5678')

    const linkedPage = await mountPage({
      'GET /api/agents': {
        status: 200,
        body: [{ id: 'bill', displayName: 'Bill', role: 'Assistant', provider: 'p', model: 'm', tools: [] }],
      },
      'GET /api/me/channels': {
        status: 200,
        body: [{
          ...slackChannel,
          linked: true,
          deliveryEnabled: true,
          externalDisplay: 'Amanda',
          linkedAt: '2030-11-27T12:00:00Z',
          activeAgentId: 'bill',
          activeRoomName: 'Bill',
        }],
      },
      'PUT /api/me/channels/slack/delivery': { status: 204 },
      'POST /api/me/channels/slack/test': { status: 200, body: { sent: true, error: null } },
      'DELETE /api/me/channels/slack': { status: 204 },
    })

    expect(linkedPage.wrapper.get('[data-slack-linked-info]').text()).toContain('Amanda')
    await linkedPage.wrapper.get('[data-slack-delivery-toggle]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).toContain('PUT /api/me/channels/slack/delivery')

    await linkedPage.wrapper.get('[data-slack-test]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).toContain('POST /api/me/channels/slack/test')

    await linkedPage.wrapper.get('[data-slack-unlink]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).not.toContain('DELETE /api/me/channels/slack')
    const confirmSlack = document.body.querySelector('[data-testid="confirm-unlink-channel"]') as HTMLButtonElement
    expect(confirmSlack).toBeTruthy()
    confirmSlack.click()
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).toContain('DELETE /api/me/channels/slack')
  })

  it('lists_enabled_custom_bridge_for_link_code_generation_and_unlink', async () => {
    const bridgeChannel = {
      channelId: 'bridge:matrix',
      displayName: 'Matrix',
      configured: true,
      botHandle: null,
      threadedMode: false,
      linked: false,
      deliveryEnabled: false,
      externalDisplay: null,
      linkedAt: null,
      lastDeliveredAt: null,
      activeAgentId: null,
      activeRoomName: null,
      activeThreadTitle: null,
      agentBots: [],
    }

    const { wrapper, calls } = await mountPage({
      'GET /api/me/channels': { status: 200, body: [bridgeChannel] },
      'POST /api/me/channels/bridge%3Amatrix/link-code': {
        status: 200,
        body: { code: 'MATX-1234-5678', deepLinkUrl: '', expiresAt: '2030-11-27T12:10:00Z' },
      },
    })

    expect(wrapper.get('[data-channel-tab="bridge:matrix"]').attributes('aria-selected')).toBe('true')
    expect(wrapper.get('[data-generic-channel-bridge-badge]').text()).toBe('Custom bridge')

    await wrapper.get('[data-generic-channel-link-button]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('POST /api/me/channels/bridge%3Amatrix/link-code')
    expect(wrapper.get('[data-generic-channel-link-code]').text()).toContain('MATX-1234-5678')
    expect(wrapper.find('[data-generic-copy-link-code]').exists()).toBe(true)

    const linkedPage = await mountPage({
      'GET /api/me/channels': {
        status: 200,
        body: [{
          ...bridgeChannel,
          linked: true,
          deliveryEnabled: true,
          externalDisplay: '@alice:example.com',
          linkedAt: '2030-11-27T12:00:00Z',
        }],
      },
      'DELETE /api/me/channels/bridge%3Amatrix': { status: 204 },
    })

    expect(linkedPage.wrapper.get('[data-channel-panel="bridge:matrix"]').text()).toContain('@alice:example.com')
    await linkedPage.wrapper.get('[data-generic-channel-unlink]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).not.toContain('DELETE /api/me/channels/bridge%3Amatrix')
    const confirmBridge = document.body.querySelector('[data-testid="confirm-unlink-channel"]') as HTMLButtonElement
    expect(confirmBridge).toBeTruthy()
    confirmBridge.click()
    for (let i = 0; i < 4; i++) await flush()
    expect(linkedPage.calls).toContain('DELETE /api/me/channels/bridge%3Amatrix')
  })
})
