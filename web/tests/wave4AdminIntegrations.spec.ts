import { DOMWrapper, flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import AgentBotChannelDialog from '@/features/admin/components/AgentBotChannelDialog.vue'
import SystemEmailTab from '@/features/admin/components/SystemEmailTab.vue'
import { mcpPresets } from '@/features/admin/mcpPresets'
import IntegrationsPage from '@/features/admin/pages/IntegrationsPage.vue'
import NetworkPage from '@/features/admin/pages/NetworkPage.vue'
import OAuthAppsTab from '@/features/admin/pages/OAuthAppsTab.vue'
import WebhooksTab from '@/features/admin/pages/WebhooksTab.vue'
import { chooseOption, flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

const mounted: VueWrapper[] = []

function track<T extends VueWrapper>(wrapper: T): T {
  mounted.push(wrapper)
  return wrapper
}

afterEach(() => {
  while (mounted.length) mounted.pop()!.unmount()
  document.body.innerHTML = ''
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('Wave 4 Admin Integrations Redesigns', () => {
  it('mcpPresets removes placebo presets and only ships working defaults', () => {
    const ids = mcpPresets.map((p) => p.id)
    expect(ids).not.toContain('custom_stdio')
    expect(ids).not.toContain('local')
    expect(ids).not.toContain('remote')
    expect(ids).toEqual(['mslearn', 'context7', 'everything', 'playwright'])

    for (const preset of mcpPresets) {
      expect(preset.name.trim().length).toBeGreaterThan(0)
      expect(preset.slug.trim().length).toBeGreaterThan(1)
      if (preset.transport === 'http') {
        expect(preset.url).toMatch(/^https:\/\//)
      } else {
        expect(preset.command?.trim().length).toBeGreaterThan(0)
        expect(preset.args?.every((a) => a.trim().length > 0)).toBe(true)
      }
    }
  })

  it('McpServersSection consolidates entry points and collapses OAuth DCR overrides under Advanced options', async () => {
    stubApi({
      'GET /api/admin/plugins': { status: 200, body: [] },
      'GET /api/admin/mcp': { status: 200, body: [] },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push('/admin/integrations')
    const wrapper = track(
      mount(IntegrationsPage, {
        global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    // Consolidated header entry points + single clean empty-state CTA.
    expect(wrapper.find('[data-add-mcp]').exists()).toBe(true)
    expect(wrapper.find('[data-mcp-catalog-toggle]').exists()).toBe(true)
    expect(wrapper.find('[data-mcp-import-json]').exists()).toBe(true)
    expect(wrapper.find('[data-add-mcp-empty]').exists()).toBe(true)
    expect(wrapper.find('[data-try-mslearn]').exists()).toBe(false)
    expect(wrapper.find('[data-try-playwright]').exists()).toBe(false)

    await wrapper.get('[data-add-mcp]').trigger('click')
    await flush()

    const body = new DOMWrapper(document.body)
    const formDialog = body.get('[data-mcp-form]')
    expect(formDialog.classes()).toContain('max-h-[90dvh]')
    expect(formDialog.classes()).toContain('overflow-y-auto')

    const selects = wrapper.findAllComponents({ name: 'Select' })
    const authSelect = selects.find((s) => Boolean(document.body.querySelector('[data-mcp-auth-kind]')) && s.props('modelValue') === 'none')!
    authSelect.vm.$emit('update:modelValue', 'oauth')
    await flush()

    const advancedDetails = body.get('[data-mcp-advanced]').element as HTMLDetailsElement
    expect(advancedDetails.open).toBe(false)
    expect(advancedDetails.querySelector('[data-mcp-oauth-client-id]')).not.toBeNull()
    expect(advancedDetails.querySelector('[data-mcp-oauth-scopes]')).not.toBeNull()
    expect(advancedDetails.querySelector('[data-mcp-secret]')).not.toBeNull()
  })

  it('WebhookEditorDialog adapts hints, secret placeholder, and clickable event chips per provider', async () => {
    stubApi({
      'GET /api/admin/webhooks': { status: 200, body: [] },
    })
    const wrapper = track(
      mount(WebhooksTab, {
        global: { plugins: [queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    await wrapper.get('[data-webhook-create]').trigger('click')
    await flush()

    const body = new DOMWrapper(document.body)
    const dialog = body.get('[data-webhook-editor-dialog]')
    expect(dialog.classes()).toContain('sm:max-w-lg')
    expect(dialog.classes()).toContain('grid-cols-1')
    expect(dialog.classes()).toContain('overflow-x-hidden')
    expect(body.get('[data-webhook-name]').attributes('autocomplete')).toBe('off')
    expect(body.get('[data-webhook-desc]').attributes('autocomplete')).toBe('off')
    expect(body.get('[data-webhook-secret]').attributes('autocomplete')).toBe('new-password')

    const advancedDetails = body.get('[data-webhook-advanced]').element as HTMLDetailsElement
    expect(advancedDetails.open).toBe(false)
    expect(body.get('[data-webhook-signature-hint]').text()).toContain('X-Meshstead-Signature')

    // Switch to GitHub -> X-Hub-Signature-256, GitHub secret placeholder, GitHub chips.
    await chooseOption(body.get('[data-webhook-provider]').element, 'GitHub (X-Hub-Signature-256)')
    await flush()
    expect(body.get('[data-webhook-signature-hint]').text()).toContain('X-Hub-Signature-256')
    expect(body.get('[data-webhook-secret]').attributes('placeholder')).toContain('GitHub webhook secret')
    expect(body.get('[data-webhook-events]').attributes('placeholder')).toContain('push, pull_request')

    await body.get('[data-webhook-event-chip="push"]').trigger('click')
    await body.get('[data-webhook-event-chip="release"]').trigger('click')
    expect((body.get('[data-webhook-events]').element as HTMLInputElement).value).toBe('push, release')

    // Clicking an active chip toggles it off.
    await body.get('[data-webhook-event-chip="push"]').trigger('click')
    expect((body.get('[data-webhook-events]').element as HTMLInputElement).value).toBe('release')

    // Switch to Linear -> Linear-Signature, Linear secret placeholder, Linear chips.
    await chooseOption(body.get('[data-webhook-provider]').element, 'Linear (Linear-Signature)')
    await flush()
    expect(body.get('[data-webhook-signature-hint]').text()).toContain('Linear-Signature')
    expect(body.get('[data-webhook-secret]').attributes('placeholder')).toContain('Linear signing secret')
    expect(body.get('[data-webhook-events]').attributes('placeholder')).toContain('Issue, Comment, Project')
    expect(body.find('[data-webhook-event-chip="Issue"]').exists()).toBe(true)
    expect(body.find('[data-webhook-event-chip="Comment"]').exists()).toBe(true)
    expect(body.find('[data-webhook-event-chip="Project"]').exists()).toBe(true)
  })

  it('SystemEmailTab supports SMTP presets, auto-syncs ports, guards dirty test sends, and shows summary-first', async () => {
    const unconfigured = {
      enabled: false,
      host: '',
      port: 587,
      useImplicitTls: false,
      requireStartTls: true,
      username: null,
      passwordSet: false,
      fromAddress: '',
      fromName: null,
      updatedAt: null,
    }
    const savedResend = {
      enabled: true,
      host: 'smtp.resend.com',
      port: 465,
      useImplicitTls: true,
      requireStartTls: false,
      username: 'resend',
      passwordSet: true,
      fromAddress: 'noreply@acme.test',
      fromName: 'Acme',
      updatedAt: '2026-12-16T00:00:00Z',
    }
    const getRoute: Route = { status: 200, body: unconfigured }
    stubApi({
      'GET /api/admin/system-email': getRoute,
      'PUT /api/admin/system-email': { status: 200, body: savedResend },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = track(
      mount(SystemEmailTab, {
        global: { plugins: [pinia, queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    // Unconfigured: form is open and Send test email is disabled with clear hint.
    expect(wrapper.find('[data-smtp-summary]').exists()).toBe(false)
    expect((wrapper.get('[data-smtp-test-btn]').element as HTMLButtonElement).disabled).toBe(true)
    expect(wrapper.get('[data-smtp-test-hint]').text()).toContain('Save settings before sending a test email')

    // Presets genuinely fill host, port, security mode.
    await wrapper.get('[data-smtp-preset="postmark"]').trigger('click')
    expect((wrapper.get('[data-smtp-host]').element as HTMLInputElement).value).toBe('smtp.postmarkapp.com')
    expect((wrapper.get('[data-smtp-port]').element as HTMLInputElement).value).toBe('587')

    await wrapper.get('[data-smtp-preset="resend"]').trigger('click')
    expect((wrapper.get('[data-smtp-host]').element as HTMLInputElement).value).toBe('smtp.resend.com')
    expect((wrapper.get('[data-smtp-port]').element as HTMLInputElement).value).toBe('465')
    expect((wrapper.get('[data-smtp-username]').element as HTMLInputElement).value).toBe('resend')

    // Switching security mode auto-syncs default ports (465 -> 587 -> 25).
    await chooseOption(wrapper.get('[data-smtp-security]').element, 'STARTTLS')
    await flush()
    expect((wrapper.get('[data-smtp-port]').element as HTMLInputElement).value).toBe('587')

    await chooseOption(wrapper.get('[data-smtp-security]').element, 'Plain')
    await flush()
    expect((wrapper.get('[data-smtp-port]').element as HTMLInputElement).value).toBe('25')

    // Custom non-standard port is preserved when switching security mode.
    await wrapper.get('[data-smtp-port]').setValue('2525')
    await chooseOption(wrapper.get('[data-smtp-security]').element, 'Implicit TLS')
    await flush()
    expect((wrapper.get('[data-smtp-port]').element as HTMLInputElement).value).toBe('2525')

    // Save -> returns to calm summary card and enables Send test email.
    getRoute.body = savedResend
    await wrapper.get('[data-smtp-from-address]').setValue('noreply@acme.test')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('[data-smtp-summary]').exists()).toBe(true)
    expect(wrapper.get('[data-smtp-summary]').text()).toContain('smtp.resend.com:465')
    expect((wrapper.get('[data-smtp-test-btn]').element as HTMLButtonElement).disabled).toBe(false)

    // Opening Edit and typing a change marks form dirty and disables Send test email again.
    await wrapper.get('[data-smtp-edit-toggle]').trigger('click')
    await wrapper.get('[data-smtp-host]').setValue('smtp.fastmail.com')
    await flush()
    expect((wrapper.get('[data-smtp-test-btn]').element as HTMLButtonElement).disabled).toBe(true)
    expect(wrapper.get('[data-smtp-test-hint]').text()).toContain('Save settings before sending a test email')
  })

  it('AgentBotChannelDialog renders compact list with zero inline password inputs and opens a real Dialog per agent', async () => {
    const wrapper = track(
      mount(AgentBotChannelDialog, {
        props: {
          channel: 'slack',
          description: 'Dedicated Slack agent bots.',
          slots: [
            { agentId: 'a1', enabled: true, botHandle: 'ops_bot', hasPrimaryToken: true, primaryTokenLast4: '1111', hasSecondaryToken: true, secondaryTokenLast4: '2222' },
            { agentId: 'a2', enabled: false, botHandle: null, hasPrimaryToken: true, primaryTokenLast4: '3333', hasSecondaryToken: true, secondaryTokenLast4: '4444' },
            { agentId: 'a3', enabled: false, botHandle: null, hasPrimaryToken: false, hasSecondaryToken: false },
          ],
          agentNameById: new Map([
            ['a1', 'Ops'],
            ['a2', 'Docs'],
            ['a3', 'Research'],
          ]),
          primaryTokens: { a3: 'xoxb-new-token' },
          secondaryTokens: { a3: 'xapp-new-token' },
          busy: false,
        },
        attachTo: document.body,
      }),
    )

    // Zero inline password inputs for all 3 agents!
    expect(wrapper.findAll('input[type="password"]')).toHaveLength(0)
    expect(wrapper.get('[data-slack-agent-bot-status="a1"]').text()).toBe('Connected as @ops_bot')
    expect(wrapper.get('[data-slack-agent-bot-status="a2"]').text()).toBe('Paused')
    expect(wrapper.get('[data-slack-agent-bot-status="a3"]').text()).toBe('Not configured')
    expect(wrapper.get('[data-slack-agent-configure="a1"]').text()).toContain('Edit')
    expect(wrapper.get('[data-slack-agent-configure="a3"]').text()).toContain('Configure')

    // Clicking Configure opens a real Dialog for that single agent.
    await wrapper.get('[data-slack-agent-configure="a3"]').trigger('click')
    await flush()

    const dialogEl = document.body.querySelector('[data-agent-bot-dialog]') as HTMLElement | null
    expect(dialogEl).not.toBeNull()
    expect(dialogEl!.classList.contains('max-h-[90dvh]')).toBe(true)
    expect(dialogEl!.querySelectorAll('input[type="password"]')).toHaveLength(2)

    const body = new DOMWrapper(document.body)
    await body.get('[data-agent-bot-dialog] form').trigger('submit')
    await flush()
    expect(wrapper.emitted('save')).toEqual([['a3', true]])
  })

  it('OAuthAppsTab renders calm summary for configured apps and reveals edit form only when Edit is clicked', async () => {
    stubApi({
      'GET /api/admin/oauth-clients': {
        status: 200,
        body: [
          {
            provider: 'github',
            displayName: 'GitHub OAuth App',
            setupHelp: 'GitHub OAuth setup',
            enabled: true,
            configured: true,
            source: 'org',
            clientId: 'gh-client-123',
            clientSecretSet: true,
            clientSecretLast4: '9876',
            callbackUrl: 'http://localhost:8080/api/oauth/connections/github/callback',
            updatedAt: '2026-12-10T00:00:00Z',
          },
        ],
      },
    })

    const wrapper = track(
      mount(OAuthAppsTab, {
        global: { plugins: [queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    await flushPromises()

    expect(wrapper.get('[data-oauth-summary="github"]').text()).toContain('gh-client-123')
    expect(wrapper.find('[data-oauth-client-id="github"]').exists()).toBe(false)
    expect(wrapper.find('[data-oauth-client-secret="github"]').exists()).toBe(false)

    await wrapper.get('[data-oauth-edit="github"]').trigger('click')
    expect(wrapper.find('[data-oauth-client-id="github"]').exists()).toBe(true)
    expect(wrapper.find('[data-oauth-client-secret="github"]').exists()).toBe(true)

    await wrapper.get('[data-oauth-cancel="github"]').trigger('click')
    expect(wrapper.find('[data-oauth-summary="github"]').exists()).toBe(true)
    expect(wrapper.find('[data-oauth-client-secret="github"]').exists()).toBe(false)
  })

  it('NetworkPage shows existing rules first, collapses add panel when rules exist, and reveals SSH options on port 22', async () => {
    stubApi({
      'GET /api/admin/network': {
        status: 200,
        body: [
          {
            id: 'r1',
            host: '10.0.0.20',
            port: 5432,
            addresses: ['10.0.0.20'],
            allowedByName: 'Admin',
            allowedAt: '2026-12-10T00:00:00Z',
          },
        ],
      },
      'GET /api/me/secrets': { status: 200, body: { keyConfigured: true, secrets: [] } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push('/admin/network')
    const wrapper = track(
      mount(NetworkPage, {
        global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    // Existing rules shown immediately; Add rule panel collapsed by default.
    expect(wrapper.find('[data-entry="r1"]').exists()).toBe(true)
    expect(wrapper.find('[data-network-add-card]').exists()).toBe(false)

    // Open Add rule panel -> appears AFTER existing rules list in DOM order.
    await wrapper.get('[data-network-add-toggle]').trigger('click')
    await flush()
    const regionEl = wrapper.get('[data-network-region]').element
    const addCardEl = wrapper.get('[data-network-add-card]').element
    expect(Boolean(regionEl.compareDocumentPosition(addCardEl) & Node.DOCUMENT_POSITION_FOLLOWING)).toBe(true)

    // Non-SSH port keeps SSH host options collapsed.
    await wrapper.get('[data-network-endpoints]').setValue('db.internal:5432')
    await flush()
    const sshDetails = wrapper.get('[data-network-ssh-options]').element as HTMLDetailsElement
    expect(sshDetails.open).toBe(false)

    // Port 22 automatically reveals SSH host options.
    await wrapper.get('[data-network-endpoints]').setValue('10.0.0.12:22')
    await flush()
    expect(sshDetails.open).toBe(true)
  })
})
