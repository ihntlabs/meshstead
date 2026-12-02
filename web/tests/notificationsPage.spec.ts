import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import NotificationsPage from '@/features/settings/pages/NotificationsPage.vue'
import { flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

const VAPID = 'BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8'

const mounted: VueWrapper[] = []

function stubBrowserPush(opts: {
  endpoint?: string | null
  permission?: NotificationPermission
  ua?: string
  standalone?: boolean
  secure?: boolean
} = {}) {
  let sub: {
    endpoint: string
    getKey: (k: 'p256dh' | 'auth') => ArrayBuffer
    unsubscribe: ReturnType<typeof vi.fn>
  } | null = opts.endpoint
    ? {
        endpoint: opts.endpoint,
        getKey: () => new Uint8Array([1, 2, 3, 4]).buffer,
        unsubscribe: vi.fn(async () => {
          sub = null
          return true
        }),
      }
    : null

  const reg = {
    pushManager: {
      getSubscription: vi.fn(async () => sub),
      subscribe: vi.fn(async () => {
        sub = {
          endpoint: 'https://fcm.googleapis.com/fcm/send/new-device',
          getKey: () => new Uint8Array([1, 2, 3, 4]).buffer,
          unsubscribe: vi.fn(async () => {
            sub = null
            return true
          }),
        }
        return sub
      }),
    },
  }

  vi.stubGlobal('isSecureContext', opts.secure ?? true)
  Object.defineProperty(window, 'matchMedia', {
    configurable: true,
    value: vi.fn(() => ({ matches: opts.standalone ?? false })),
  })
  Object.defineProperty(navigator, 'userAgent', {
    configurable: true,
    value: opts.ua ?? 'Mozilla/5.0 (X11; Linux x86_64) Chrome/120.0.0.0 Safari/537.36',
  })
  Object.defineProperty(navigator, 'serviceWorker', {
    configurable: true,
    value: {
      register: vi.fn(async () => reg),
      getRegistration: vi.fn(async () => reg),
      ready: Promise.resolve(reg),
    },
  })
  vi.stubGlobal('PushManager', class {})
  vi.stubGlobal('Notification', {
    permission: opts.permission ?? 'default',
    requestPermission: vi.fn(async () => 'granted' as NotificationPermission),
  })
  return { reg }
}

async function mountPage(
  devices: Array<{ id: string; label: string; addedAt: string; lastSeenAt: string; lastPushedAt: string | null }> = [],
  extra: Record<string, Route> = {},
) {
  const stub = stubApi({
    'GET /api/me/push': { status: 200, body: { vapidPublicKey: VAPID, devices } },
    'GET /api/me/channels': { status: 200, body: [] },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    ...extra,
  } satisfies Record<string, Route>)
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push('/settings/notifications')
  const wrapper = mount(NotificationsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
  mounted.push(wrapper)
  for (let i = 0; i < 6; i++) await flush()
  return { wrapper, ...stub }
}

describe('NotificationsPage', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  it('shows_ios_home_screen_guidance_when_opened_from_safari_tab', async () => {
    stubBrowserPush({
      ua: 'Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 Safari/604.1',
      standalone: false,
    })
    const { wrapper } = await mountPage()

    expect(wrapper.get('[data-ios-hint]').text()).toContain('Add to Home Screen')
    expect(wrapper.find('[data-toggle-device]').exists()).toBe(false)
  })

  it('turns_on_notifications_and_sends_test_for_this_device', async () => {
    stubBrowserPush({ permission: 'default' })
    const created = {
      id: 'd1',
      label: 'Chrome on Linux',
      addedAt: '2030-11-27T12:00:00Z',
      lastSeenAt: '2030-11-27T12:00:00Z',
      lastPushedAt: null,
    }
    const { wrapper, calls } = await mountPage([], {
      'POST /api/me/push/devices': { status: 200, body: created },
      'POST /api/me/push/test': { status: 200, body: { sent: 1, removed: 0, failed: 0 } },
    })

    expect(wrapper.find('[data-empty]').exists()).toBe(true)
    await wrapper.get('[data-toggle-device]').trigger('click')
    for (let i = 0; i < 6; i++) await flush()

    expect(calls).toContain('POST /api/me/push/devices')
  })

  it('shows_existing_devices_allows_send_test_and_removal', async () => {
    stubBrowserPush({ endpoint: 'https://fcm.googleapis.com/fcm/send/d1', permission: 'granted' })
    const devices = [
      { id: 'd1', label: 'Chrome on Linux', addedAt: '2030-11-27T12:00:00Z', lastSeenAt: '2030-11-27T12:00:00Z', lastPushedAt: null },
      { id: 'd2', label: 'Safari on iPhone', addedAt: '2030-11-26T12:00:00Z', lastSeenAt: '2030-11-26T12:00:00Z', lastPushedAt: null },
    ]
    const { wrapper, calls, fetchMock } = await mountPage(devices, {
      'POST /api/me/push/devices/sync': { status: 200, body: { status: 'active', deviceId: 'd1' } },
      'POST /api/me/push/test': { status: 200, body: { sent: 1, removed: 0, failed: 0 } },
      'DELETE /api/me/push/devices/d2': { status: 204 },
    })

    expect(wrapper.get('[data-toggle-device]').text()).toContain('Turn off for this device')
    expect(wrapper.get('[data-device="d1"]').text()).toContain('This device')

    await wrapper.get('[data-send-test]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('POST /api/me/push/test')
    expect(fetchMock.mock.calls.some((c) => String(c[0]).includes('/api/me/push/test?deviceId=d1'))).toBe(true)

    await wrapper.get('[data-device="d2"] button').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('DELETE /api/me/push/devices/d2')
  })

  it('shows_telegram_unconfigured_note_then_linking_toggle_test_and_unlink', async () => {
    stubBrowserPush({ permission: 'granted' })
    const unconfigured = await mountPage()
    expect(unconfigured.wrapper.get('[data-telegram-unconfigured]').text()).toContain('Admin → Channels')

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
    const { wrapper, calls } = await mountPage([], {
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

    const linkedPage = await mountPage([], {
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

    expect(linkedPage.wrapper.get('[data-telegram-linked-info]').text()).toContain('@jeffcj')
    expect(linkedPage.wrapper.get('[data-telegram-active-context]').text()).toContain('Morning chat')
    expect(linkedPage.wrapper.get('[data-telegram-agent-bot="jules"]').text()).toContain('@jules_mesh_bot')

    await linkedPage.wrapper.get('[data-telegram-default-agent]').setValue('jules')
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
    expect(linkedPage.calls).toContain('DELETE /api/me/channels/telegram')
  })
})
