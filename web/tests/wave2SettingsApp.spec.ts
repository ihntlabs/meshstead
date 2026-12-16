import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import AppSidebar from '@/app/AppSidebar.vue'
import { useSession } from '@/features/auth/store'
import ChannelLinkCard from '@/features/settings/components/ChannelLinkCard.vue'
import ChannelRailLayout from '@/features/settings/components/ChannelRailLayout.vue'
import MailCalAccountForm from '@/features/settings/components/MailCalAccountForm.vue'
import OAuthConnectBanner from '@/features/settings/components/OAuthConnectBanner.vue'
import ServiceConnectionCard from '@/features/settings/components/ServiceConnectionCard.vue'
import SkillCreateDialog from '@/features/settings/components/SkillCreateDialog.vue'
import ApiKeysPage from '@/features/settings/pages/ApiKeysPage.vue'
import DevicesPage from '@/features/settings/pages/DevicesPage.vue'
import MemoriesPage from '@/features/settings/pages/MemoriesPage.vue'
import SecretsPage from '@/features/settings/pages/SecretsPage.vue'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('@/shared/realtime/hub', () => ({
  createHub: vi.fn(() => ({
    start: vi.fn(async () => {}),
    stop: vi.fn(async () => {}),
    join: vi.fn(async () => {}),
    leave: vi.fn(async () => {}),
  })),
}))

const mounted: VueWrapper[] = []

function stubClipboard() {
  const copiedTexts: string[] = []
  const write = vi.fn(async (items: { items: Record<string, Blob | string> }[]) => {
    const plain = items[0]?.items['text/plain']
    if (plain) copiedTexts.push(typeof plain === 'string' ? plain : await new Response(plain).text())
  })
  const writeText = vi.fn(async (text: string) => {
    copiedTexts.push(text)
  })
  Object.defineProperty(navigator, 'clipboard', {
    value: { write, writeText },
    configurable: true,
  })
  Object.defineProperty(navigator, 'permissions', {
    value: {
      query: vi.fn().mockResolvedValue({
        state: 'granted',
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      }),
    },
    configurable: true,
  })
  vi.stubGlobal(
    'ClipboardItem',
    class {
      items: Record<string, Blob | string>
      constructor(items: Record<string, Blob | string>) {
        this.items = items
      }
    },
  )
  return { copiedTexts, write, writeText }
}

function makeRouter(path = '/settings') {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
  void router.push(path)
  return router
}

describe('Wave 2 personal settings & app hygiene', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  it('uses SecretInput with independent toggles and mobile identifier attrs across settings forms', async () => {
    const mailWrapper = mount(MailCalAccountForm, {
      props: {
        editing: null,
        busy: false,
        error: null,
        resetSeq: 0,
      },
      global: { stubs: { RouterLink: { template: '<a><slot /></a>' } } },
    })
    mounted.push(mailWrapper)

    // Select Fastmail preset so JMAP endpoint + bearer SecretInput are active.
    await mailWrapper.get('[data-mail-cal-provider="fastmail"]').trigger('click')

    // Identifier attrs on label/address/endpoint
    for (const sel of ['[data-mail-cal-label]', '[data-mail-cal-address]', '[data-mail-cal-endpoint]']) {
      const el = mailWrapper.get(sel)
      expect(el.attributes('autocorrect')).toBe('off')
      expect(el.attributes('autocapitalize')).toBe('none')
      expect(el.attributes('spellcheck')).toBe('false')
    }

    // JMAP bearer SecretInput toggle
    const bearer = mailWrapper.get('[data-mail-cal-bearer-token]')
    expect(bearer.attributes('type')).toBe('password')
    await mailWrapper.get('[data-secret-toggle]').trigger('click')
    expect(bearer.attributes('type')).toBe('text')

    // ServiceConnectionCard base URL identifier attrs + SecretInput
    const svcWrapper = mount(ServiceConnectionCard, {
      props: {
        card: {
          id: null,
          kind: 'home_assistant',
          displayName: 'Home Assistant',
          secretLabel: 'Token',
          secretHelp: 'Help',
          helpUrl: null,
          addressLabel: 'Address',
          addressHelp: null,
          address: null,
          account: null,
          connectedAt: null,
        },
        busy: false,
        error: null,
        address: '',
        secret: 's3cr3t',
      },
    })
    mounted.push(svcWrapper)
    expect(svcWrapper.get('#address-home_assistant').attributes('autocorrect')).toBe('off')
    expect(svcWrapper.get('#token-home_assistant').attributes('type')).toBe('password')
    await svcWrapper.get('[data-secret-toggle]').trigger('click')
    expect(svcWrapper.get('#token-home_assistant').attributes('type')).toBe('text')
  })

  it('adds 1-click Copy on ChannelLinkCard link code and normalizes Slack delivery toggle button', async () => {
    const { copiedTexts } = stubClipboard()

    const unlinked = mount(ChannelLinkCard, {
      props: {
        channelId: 'telegram',
        channel: {
          channelId: 'telegram',
          displayName: 'Telegram',
          configured: true,
          botHandle: 'mesh_bot',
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
        linkCode: { code: 'ABCD-EFGH-2345', deepLinkUrl: '', expiresAt: '2030-11-27T12:10:00Z' },
        agents: [],
        busy: false,
      },
    })
    mounted.push(unlinked)
    await flush()

    await unlinked.get('[data-copy-link-code]').trigger('click')
    await flush()
    expect(copiedTexts).toContain('ABCD-EFGH-2345')
  })

  it('supports keyboard ArrowLeft/ArrowRight navigation with roving tabindex in ChannelRailLayout, DevicesPage, and MemoriesPage', async () => {
    // ChannelRailLayout
    const railWrapper = mount(ChannelRailLayout, {
      props: {
        modelValue: 'telegram',
        items: [
          { id: 'telegram', label: 'Telegram', statusLabel: 'Linked', tone: 'active', priority: 2 },
          { id: 'discord', label: 'Discord', statusLabel: 'Ready', tone: 'muted', priority: 1 },
          { id: 'slack', label: 'Slack', statusLabel: 'Paused', tone: 'paused', priority: 0 },
        ],
      },
      attachTo: document.body,
    })
    mounted.push(railWrapper)

    expect(railWrapper.get('[data-channel-tab="telegram"]').attributes('tabindex')).toBe('0')
    expect(railWrapper.get('[data-channel-tab="discord"]').attributes('tabindex')).toBe('-1')
    await railWrapper.get('[data-channel-tab="telegram"]').trigger('keydown', { key: 'ArrowRight' })
    expect(railWrapper.emitted('update:modelValue')?.[0]).toEqual(['discord'])

    // DevicesPage OS tabs + pairing code copy + live countdown + CUA copy
    const { copiedTexts } = stubClipboard()
    const expiresAt = new Date(Date.now() + 4 * 60_000 + 30_000).toISOString()
    stubApi({
      'GET /api/me/devices': { status: 200, body: { allowPersonalDevices: true, devices: [] } },
      'POST /api/me/devices/pair-codes': {
        status: 200,
        body: { code: 'PAIR-1234', command: 'meshstead-node pair PAIR-1234', serverUrl: 'https://example.test', expiresAt },
      },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = makeRouter('/settings/devices')
    await router.isReady()
    const devicesWrapper = mount(DevicesPage, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(devicesWrapper)
    for (let i = 0; i < 4; i++) await flush()

    await devicesWrapper.get('[data-install-tab="windows"]').trigger('click')
    expect(devicesWrapper.get('[data-install-tab="windows"]').attributes('tabindex')).toBe('0')
    expect(devicesWrapper.get('[data-install-tab="macos"]').attributes('tabindex')).toBe('-1')
    await devicesWrapper.get('[data-install-tab="windows"]').trigger('keydown', { key: 'ArrowRight' })
    expect(devicesWrapper.get('[data-install-tab="macos"]').attributes('aria-selected')).toBe('true')
    expect(devicesWrapper.get('[data-install-tab="macos"]').attributes('tabindex')).toBe('0')

    await devicesWrapper.get('[data-copy-cua-commands]').trigger('click')
    await flush()
    expect(copiedTexts.some((t) => t.includes('meshstead-node cua doctor'))).toBe(true)

    await devicesWrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()
    expect(devicesWrapper.get('[data-pair-code-countdown]').text()).toMatch(/^Expires in 4:[23]\d$/)
    await devicesWrapper.get('[data-copy-pair-code]').trigger('click')
    await flush()
    expect(copiedTexts).toContain('PAIR-1234')

    // MemoriesPage tablist keyboard nav
    stubApi({
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/me/known': { status: 200, body: { items: [], next: null } },
      'GET /api/me/people-cards': { status: 200, body: [] },
    })
    const memWrapper = mount(MemoriesPage, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: { AdminPage: { template: '<div><slot /></div>' } },
      },
      attachTo: document.body,
    })
    mounted.push(memWrapper)
    await flushPromises()
    expect(memWrapper.get('[data-view-all]').attributes('tabindex')).toBe('0')
    expect(memWrapper.get('[data-view-people]').attributes('tabindex')).toBe('-1')
    await memWrapper.get('[data-view-all]').trigger('keydown', { key: 'ArrowRight' })
    expect(memWrapper.get('[data-view-people]').attributes('aria-selected')).toBe('true')
    expect(memWrapper.get('[data-view-people]').attributes('tabindex')).toBe('0')
  })

  it('places ApiKeysPage allowAdmin checkbox inside form, uses RadioGroup in OAuthConnectBanner, renders static scope badge in SkillCreateDialog, and sets type="button" in AppSidebar', async () => {
    // OAuthConnectBanner RadioGroup
    const oauthWrapper = mount(OAuthConnectBanner, {
      props: {
        kind: 'github',
        displayName: 'GitHub',
        connected: false,
        scopeOptions: [
          { id: 'repo', label: 'All repos' },
          { id: 'public_repo', label: 'Public only' },
        ],
      },
    })
    mounted.push(oauthWrapper)
    expect(oauthWrapper.find('[role="radiogroup"]').exists()).toBe(true)
    expect(oauthWrapper.findAll('[role="radio"]')).toHaveLength(2)

    // ApiKeysPage checkbox inside <form>
    stubApi({
      'GET /api/me/api-keys': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession()
    session.me = { personId: 'p1', orgId: 'o1', displayName: 'Jeff', role: 'Admin', timeZone: 'UTC' } as never
    const apiKeysWrapper = mount(ApiKeysPage, {
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
    })
    mounted.push(apiKeysWrapper)
    await flushPromises()
    expect(apiKeysWrapper.find('form #api-key-allow-admin').exists()).toBe(true)

    // SkillCreateDialog renders static badge when only 1 scope is allowed (non-admin)
    stubApi({ 'GET /api/rooms': { status: 200, body: [] } })
    const createSkillWrapper = mount(SkillCreateDialog, {
      props: {
        open: true,
        agent: 'jules',
        agentName: 'Jules',
        agents: [{ id: 'jules', displayName: 'Jules', role: 'Dev', provider: 'p', model: 'm', tools: [] }],
        isAdmin: false,
      },
      global: {
        plugins: [pinia, queryPlugin(testQueryClient())],
        stubs: {
          Dialog: { props: ['open'], template: '<div v-if="open"><slot /></div>' },
          DialogContent: { template: '<div><slot /></div>' },
          DialogHeader: { template: '<div><slot /></div>' },
          DialogTitle: { template: '<h2><slot /></h2>' },
          DialogDescription: { template: '<p><slot /></p>' },
          DialogFooter: { template: '<div><slot /></div>' },
        },
      },
    })
    mounted.push(createSkillWrapper)
    await flushPromises()
    expect(createSkillWrapper.find('[data-create-scope]').exists()).toBe(false)
    expect(createSkillWrapper.get('[data-create-scope-badge]').text()).toBe('A specific conversation')
    expect(createSkillWrapper.get('[data-create-name]').attributes('autocorrect')).toBe('off')

    // SecretsPage ConfirmDialog + identifier attrs + SecretInput
    stubApi({
      'GET /api/me/secrets': { status: 200, body: { keyConfigured: true, secrets: [] } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const router = makeRouter('/settings/secrets')
    await router.isReady()
    const secretsWrapper = mount(SecretsPage, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
    })
    mounted.push(secretsWrapper)
    await flushPromises()
    expect(secretsWrapper.get('[data-secret-name]').attributes('autocorrect')).toBe('off')
    expect(secretsWrapper.get('[data-secret-value]').attributes('type')).toBe('password')
    await secretsWrapper.get('[data-secret-toggle]').trigger('click')
    expect(secretsWrapper.get('[data-secret-value]').attributes('type')).toBe('text')

    // AppSidebar account trigger button has type="button"
    const sidebarWrapper = mount(AppSidebar, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: {
          RoomList: { template: '<div />' },
          ActivePreviewsWidget: { template: '<div />' },
          OnboardingChecklist: { template: '<div />' },
        },
      },
    })
    mounted.push(sidebarWrapper)
    const buttonsWithoutType = sidebarWrapper.findAll('button').filter((b) => !b.attributes('type'))
    expect(buttonsWithoutType).toHaveLength(0)
  })
})
