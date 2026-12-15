import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import AgentBotChannelDialog from '@/features/admin/components/AgentBotChannelDialog.vue'
import BotChannelCard from '@/features/admin/components/BotChannelCard.vue'
import LanBridgesTab from '@/features/admin/pages/LanBridgesTab.vue'
import StandingApprovalsPage from '@/features/admin/pages/StandingApprovalsPage.vue'
import WebhooksTab from '@/features/admin/pages/WebhooksTab.vue'
import { flush, queryPlugin, stubApiDeferred, testQueryClient } from './helpers'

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

describe('Wave 1 Admin Destructive Safety Guardrails', () => {
  it('BotChannelCard gates remove behind ConfirmDialog, cancels cleanly, and respects busy state', async () => {
    const wrapper = track(
      mount(BotChannelCard, {
        props: {
          channel: 'slack',
          primaryToken: '',
          secondaryToken: '',
          status: {
            enabled: true,
            botHandle: 'acme_slack_bot',
            linkedCount: 4,
            running: true,
            hasPrimaryToken: true,
            primaryTokenLast4: '1111',
            hasSecondaryToken: true,
            secondaryTokenLast4: '2222',
          },
          busy: false,
        },
        attachTo: document.body,
      }),
    )

    await wrapper.get('[data-slack-remove]').trigger('click')
    await flush()

    expect(wrapper.emitted('remove')).toBeUndefined()
    expect(document.body.textContent).toContain('Remove Slack bot?')
    expect(document.body.textContent).toContain('deletes its saved tokens and immediately disconnects all 4 linked members')

    // Cancel closes cleanly without emitting remove.
    const cancelBtn = document.body.querySelector('[data-confirm-cancel]') as HTMLButtonElement | null
    expect(cancelBtn).not.toBeNull()
    cancelBtn!.click()
    await flush()
    expect(wrapper.emitted('remove')).toBeUndefined()
    expect(document.body.querySelector('[data-testid="confirm-remove-slack-bot"]')).toBeNull()

    // Re-open and verify busy disables dialog controls and shows confirming label.
    await wrapper.get('[data-slack-remove]').trigger('click')
    await flush()
    await wrapper.setProps({ busy: true })
    await flush()

    const busyConfirmBtn = document.body.querySelector('[data-testid="confirm-remove-slack-bot"]') as HTMLButtonElement | null
    const busyCancelBtn = document.body.querySelector('[data-confirm-cancel]') as HTMLButtonElement | null
    expect(busyConfirmBtn?.disabled).toBe(true)
    expect(busyCancelBtn?.disabled).toBe(true)
    expect(busyConfirmBtn?.textContent?.trim()).toBe('Removing…')

    // Clear busy and confirm -> emits remove once and closes.
    await wrapper.setProps({ busy: false })
    await flush()
    ;(document.body.querySelector('[data-testid="confirm-remove-slack-bot"]') as HTMLButtonElement).click()
    await flush()

    expect(wrapper.emitted('remove')).toHaveLength(1)
    expect(document.body.querySelector('[data-testid="confirm-remove-slack-bot"]')).toBeNull()
  })

  it('AgentBotChannelDialog gates slot remove behind ConfirmDialog naming agent and channel', async () => {
    const wrapper = track(
      mount(AgentBotChannelDialog, {
        props: {
          channel: 'discord',
          description: 'Dedicated Discord agent bots.',
          slots: [
            {
              agentId: 'agent-1',
              enabled: true,
              botHandle: 'bill_discord',
              hasPrimaryToken: true,
              primaryTokenLast4: '9999',
            },
          ],
          agentNameById: new Map([['agent-1', 'Bill']]),
          primaryTokens: {},
          busy: false,
        },
        attachTo: document.body,
      }),
    )

    await wrapper.get('[data-discord-agent-remove="agent-1"]').trigger('click')
    await flush()

    expect(wrapper.emitted('remove')).toBeUndefined()
    expect(document.body.textContent).toContain("Remove Bill's Discord bot?")
    expect(document.body.textContent).toContain('Discord')
    expect(document.body.textContent).toContain('Bill')
    expect(document.body.textContent).toContain('@bill_discord')

    // Cancel closes without emitting remove.
    ;(document.body.querySelector('[data-confirm-cancel]') as HTMLButtonElement).click()
    await flush()
    expect(wrapper.emitted('remove')).toBeUndefined()
    expect(document.body.querySelector('[data-testid="confirm-remove-discord-agent-bot"]')).toBeNull()

    // Re-open and confirm -> emits remove with agentId.
    await wrapper.get('[data-discord-agent-remove="agent-1"]').trigger('click')
    await flush()
    ;(document.body.querySelector('[data-testid="confirm-remove-discord-agent-bot"]') as HTMLButtonElement).click()
    await flush()

    expect(wrapper.emitted('remove')).toEqual([['agent-1']])
    expect(document.body.querySelector('[data-testid="confirm-remove-discord-agent-bot"]')).toBeNull()
  })

  it('LanBridgesTab ConfirmDialog cancels cleanly via Cancel/Esc and shows busy state while revoking', async () => {
    const { calls, release } = stubApiDeferred(
      {
        'GET /api/admin/bridges': {
          status: 200,
          body: {
            allowLanBridges: true,
            bridges: [
              {
                id: 'b1',
                name: 'Living Room Pi',
                slug: 'living-room-pi',
                tokenPrefix: 'msn_abc',
                os: 'Linux',
                arch: 'Arm64',
                clientVersion: '0.4.0',
                createdAt: '2026-12-14T00:00:00Z',
                lastSeenAt: '2026-12-14T01:00:00Z',
                online: true,
                inGraceWindow: false,
                paused: false,
                connectedAt: '2026-12-14T01:00:00Z',
                scope: {
                  roomScope: 'AllOrgRooms',
                  allowedRoomIds: [],
                  allowScheduledJobs: true,
                  allowExternalChannels: true,
                  allowSubagents: false,
                },
                services: [],
                mcpServers: [],
              },
            ],
          },
        },
        'GET /api/rooms': { status: 200, body: [] },
      },
      'DELETE /api/admin/bridges/b1',
    )

    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = track(
      mount(LanBridgesTab, {
        global: { plugins: [pinia, queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    const revokeBtn = wrapper.findAll('button').find((b) => b.text().trim() === 'Revoke')!
    await revokeBtn.trigger('click')
    await flush()

    expect(document.body.textContent).toContain('Revoke LAN bridge?')
    expect(document.body.textContent).toContain('Living Room Pi')

    // Cancel closes without calling DELETE.
    ;(document.body.querySelector('[data-confirm-cancel]') as HTMLButtonElement).click()
    await flush()
    expect(calls).not.toContain('DELETE /api/admin/bridges/b1')
    expect(document.body.querySelector('[data-testid="confirm-revoke-lan-bridge"]')).toBeNull()

    // Re-open and press Escape -> closes cleanly without calling DELETE.
    await revokeBtn.trigger('click')
    await flush()
    expect(document.body.querySelector('[data-testid="confirm-revoke-lan-bridge"]')).not.toBeNull()
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flush()
    expect(calls).not.toContain('DELETE /api/admin/bridges/b1')
    expect(document.body.querySelector('[data-testid="confirm-revoke-lan-bridge"]')).toBeNull()

    // Re-open and confirm -> enters busy state until DELETE resolves.
    await revokeBtn.trigger('click')
    await flush()
    const confirmBtn = document.body.querySelector('[data-testid="confirm-revoke-lan-bridge"]') as HTMLButtonElement
    confirmBtn.click()
    await flush()

    expect(calls.filter((c) => c === 'DELETE /api/admin/bridges/b1')).toHaveLength(1)
    expect(confirmBtn.disabled).toBe(true)
    expect(confirmBtn.textContent?.trim()).toBe('Revoking…')
    const busyCancelBtn = document.body.querySelector('[data-confirm-cancel]') as HTMLButtonElement
    expect(busyCancelBtn.disabled).toBe(true)

    release({ status: 204 })
    for (let i = 0; i < 4; i++) await flush()

    expect(document.body.querySelector('[data-testid="confirm-revoke-lan-bridge"]')).toBeNull()
  })

  it('WebhooksTab ConfirmDialog cancels cleanly via Cancel/Esc and shows busy state while deleting', async () => {
    const { calls, release } = stubApiDeferred(
      {
        'GET /api/admin/webhooks': {
          status: 200,
          body: [
            {
              id: 'wh-1',
              slug: 'abc123slug',
              endpointUrl: 'https://example.test/api/webhooks/abc123slug',
              name: 'GitHub CI',
              description: 'Build alerts',
              provider: 'GitHub',
              enabled: true,
              allowMemberBinding: true,
              allowedEvents: ['push'],
              maxTimestampSkewSeconds: 300,
              hasPreviousSecretOverlap: false,
              previousSecretExpiresAt: null,
              receivedCount: 4,
              duplicateCount: 0,
              skippedBusyCount: 0,
              lastReceivedAt: null,
              lastEventType: null,
              createdAt: '2026-12-10T00:00:00Z',
              updatedAt: '2026-12-10T00:00:00Z',
            },
          ],
        },
      },
      'DELETE /api/admin/webhooks/wh-1',
    )

    const wrapper = track(
      mount(WebhooksTab, {
        global: { plugins: [queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    const deleteTrigger = wrapper.get('button[aria-label="Delete GitHub CI"]')
    await deleteTrigger.trigger('click')
    await flush()

    expect(document.body.textContent).toContain('Delete inbound webhook?')
    expect(document.body.textContent).toContain('GitHub CI')

    // Cancel closes without deleting.
    ;(document.body.querySelector('[data-confirm-cancel]') as HTMLButtonElement).click()
    await flush()
    expect(calls).not.toContain('DELETE /api/admin/webhooks/wh-1')
    expect(document.body.querySelector('[data-testid="confirm-delete-webhook"]')).toBeNull()

    // Escape closes without deleting.
    await deleteTrigger.trigger('click')
    await flush()
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flush()
    expect(calls).not.toContain('DELETE /api/admin/webhooks/wh-1')
    expect(document.body.querySelector('[data-testid="confirm-delete-webhook"]')).toBeNull()

    // Confirm enters busy state until DELETE resolves.
    await deleteTrigger.trigger('click')
    await flush()
    const confirmBtn = document.body.querySelector('[data-testid="confirm-delete-webhook"]') as HTMLButtonElement
    confirmBtn.click()
    await flush()

    expect(calls.filter((c) => c === 'DELETE /api/admin/webhooks/wh-1')).toHaveLength(1)
    expect(confirmBtn.disabled).toBe(true)
    expect(confirmBtn.textContent?.trim()).toBe('Deleting…')
    const busyCancelBtn = document.body.querySelector('[data-confirm-cancel]') as HTMLButtonElement
    expect(busyCancelBtn.disabled).toBe(true)

    release({ status: 204 })
    for (let i = 0; i < 4; i++) await flush()

    expect(document.body.querySelector('[data-testid="confirm-delete-webhook"]')).toBeNull()
  })

  it('StandingApprovalsPage disables Revoke while mutation is pending to prevent double-submit', async () => {
    const { calls, release } = stubApiDeferred(
      {
        'GET /api/admin/standing-approvals': {
          status: 200,
          body: [
            {
              id: 'r1',
              ownerName: 'Jules',
              tool: 'Send email',
              label: 'Send an email',
              where: "Jules's own things",
              createdAt: '2026-11-01T00:00:00Z',
            },
            {
              id: 'r2',
              ownerName: 'Alex',
              tool: 'Create event',
              label: 'Create calendar event',
              where: 'Team room',
              createdAt: '2026-11-02T00:00:00Z',
            },
          ],
        },
        'GET /api/rooms': { status: 200, body: [] },
        'GET /api/people': { status: 200, body: [] },
        'GET /api/agents': { status: 200, body: [] },
      },
      'DELETE /api/admin/standing-approvals/r1',
    )

    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = track(
      mount(StandingApprovalsPage, {
        global: { plugins: [pinia, queryPlugin(testQueryClient())] },
        attachTo: document.body,
      }),
    )
    for (let i = 0; i < 4; i++) await flush()

    const revokeButtons = wrapper.findAll('[data-revoke]')
    expect(revokeButtons).toHaveLength(2)
    expect((revokeButtons[0].element as HTMLButtonElement).disabled).toBe(false)

    await revokeButtons[0].trigger('click')
    await flush()

    expect(calls.filter((c) => c === 'DELETE /api/admin/standing-approvals/r1')).toHaveLength(1)
    expect((revokeButtons[0].element as HTMLButtonElement).disabled).toBe(true)
    expect((revokeButtons[1].element as HTMLButtonElement).disabled).toBe(true)
    expect(revokeButtons[0].text()).toBe('Revoking…')

    // Second click while pending is ignored.
    await revokeButtons[0].trigger('click')
    await flush()
    expect(calls.filter((c) => c === 'DELETE /api/admin/standing-approvals/r1')).toHaveLength(1)

    release({ status: 204 })
    for (let i = 0; i < 4; i++) await flush()
  })
})
