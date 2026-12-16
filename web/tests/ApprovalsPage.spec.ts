import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import ApprovalsPage from '@/features/settings/pages/ApprovalsPage.vue'
import { createHub } from '@/shared/realtime/hub'
import { fakeHubConnection, flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

type Rule = { id: string; tool: string; label: string; where: string; createdAt: string; revokedByName: string | null; revokedAt: string | null }

async function mountPage(active: Rule[], takenBack: Rule[], revokeStatus = 204, listing: Route = { status: 200, body: { active, takenBack } }) {
  const queryClient = testQueryClient()
  const routes = {
    'GET /api/me/standing-approvals': listing,
    [`DELETE /api/me/standing-approvals/${active[0]?.id ?? 'none'}`]: { status: revokeStatus, body: revokeStatus === 204 ? undefined : { title: 'It is not yours.' } },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
  } satisfies Record<string, Route>
  const stub = stubApi(routes)
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(ApprovalsPage, { global: { plugins: [pinia, queryPlugin(queryClient)] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, queryClient, routes, ...stub }
}

const rule = (over: Partial<Rule> = {}): Rule => ({
  id: 'r1',
  tool: 'Send email',
  label: 'Send an email to Jules',
  where: 'Your own things',
  createdAt: '2026-11-01T00:00:00Z',
  revokedByName: null,
  revokedAt: null,
  ...over,
})

describe('ApprovalsPage', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('says_so_when_nothing_is_always_allowed', async () => {
    const { wrapper } = await mountPage([], [])

    expect(wrapper.get('[data-empty]').text()).toContain('No standing approvals')
    expect(wrapper.findAll('[data-rule]')).toHaveLength(0)
  })

  it('lists_each_rule_with_its_tool_place_and_date', async () => {
    const { wrapper } = await mountPage([rule()], [])

    const row = wrapper.get('[data-rule]')
    expect(row.text()).toContain('Send an email to Jules')
    expect(row.text()).toContain('Send email')
    expect(row.text()).toContain('Your own things')
    expect(row.text()).toContain(new Date('2026-11-01T00:00:00Z').toLocaleDateString('en-US'))
  })

  it('stop_allowing_calls_the_api_and_reloads', async () => {
    const { wrapper, calls } = await mountPage([rule()], [])

    await wrapper.get('[data-revoke]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).not.toContain('DELETE /api/me/standing-approvals/r1')
    const confirmBtn = document.body.querySelector('[data-testid="confirm-revoke-approval"]') as HTMLButtonElement
    expect(confirmBtn).toBeTruthy()
    confirmBtn.click()
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('DELETE /api/me/standing-approvals/r1')
    expect(calls.filter((c) => c === 'GET /api/me/standing-approvals')).toHaveLength(2)
    wrapper.unmount()
  })

  it('a_failed_revoke_keeps_the_row_and_shows_why', async () => {
    const { wrapper } = await mountPage([rule()], [], 409)

    await wrapper.get('[data-revoke]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    const confirmBtn = document.body.querySelector('[data-testid="confirm-revoke-approval"]') as HTMLButtonElement
    expect(confirmBtn).toBeTruthy()
    confirmBtn.click()
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.findAll('[data-rule]')).toHaveLength(1)
    expect(wrapper.get('[data-error]').text()).toBe('It is not yours.')
    wrapper.unmount()
  })

  it('a_refetch_that_fails_keeps_the_stale_list_and_says_why_above_it', async () => {
    const { wrapper, routes, queryClient } = await mountPage([rule()], [])
    routes['GET /api/me/standing-approvals'] = { status: 500, body: { title: 'The list could not be read.' } }

    await queryClient.invalidateQueries()
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.findAll('[data-rule]')).toHaveLength(1)
    expect(wrapper.get('[data-error]').text()).toBe('The list could not be read.')
    expect(wrapper.find('[data-error]').element.compareDocumentPosition(wrapper.get('[data-rule]').element) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  })

  it('rules_an_admin_took_back_are_listed_with_who_and_when_and_no_button', async () => {
    const { wrapper } = await mountPage(
      [],
      [rule({ revokedByName: 'Jules', revokedAt: '2026-11-05T00:00:00Z' })],
    )

    const row = wrapper.get('[data-taken-back]')
    expect(row.text()).toContain('Revoked by Jules on')
    expect(row.text()).toContain(new Date('2026-11-05T00:00:00Z').toLocaleDateString('en-US'))
    expect(row.find('[data-revoke]').exists()).toBe(false)
  })

  it('a_failed_load_says_so_instead_of_claiming_nothing_is_allowed', async () => {
    const { wrapper } = await mountPage([], [], 204, { status: 500, body: { title: 'The list could not be read.' } })

    expect(wrapper.get('[data-error]').text()).toBe('The list could not be read.')
    expect(wrapper.find('[data-empty]').exists()).toBe(false)
  })

  describe('when_an_admin_takes_a_rule_back', () => {
    /** The server's two answers: before the admin acts, and after. The hub event only tells the page to ask again. */
    async function openWithLiveHub() {
      const mounted = await mountPage([rule()], [])
      const connection = fakeHubConnection()
      createHub({}, vi.fn(), { build: () => connection as never, queryClient: mounted.queryClient })
      mounted.routes['GET /api/me/standing-approvals'] = {
        status: 200,
        body: { active: [], takenBack: [rule({ revokedByName: 'Jules', revokedAt: '2026-11-05T00:00:00Z' })] },
      }
      return { ...mounted, connection }
    }

    it('a_rule_taken_back_by_an_admin_disappears_from_the_owners_page_live', async () => {
      const { wrapper, connection, calls } = await openWithLiveHub()
      expect(wrapper.findAll('[data-rule]')).toHaveLength(1)

      connection.push('standingApprovalTakenBack', { ruleId: 'r1' })
      for (let i = 0; i < 4; i++) await flush()

      expect(wrapper.findAll('[data-rule]')).toHaveLength(0)
      expect(wrapper.get('[data-taken-back]').text()).toContain('Revoked by Jules on')
      expect(calls.filter((c) => c === 'GET /api/me/standing-approvals')).toHaveLength(2)
    })

    it('without_the_event_the_row_stays', async () => {
      const { wrapper, calls } = await openWithLiveHub()

      for (let i = 0; i < 4; i++) await flush()

      expect(wrapper.findAll('[data-rule]')).toHaveLength(1)
      expect(calls.filter((c) => c === 'GET /api/me/standing-approvals')).toHaveLength(1)
    })
  })
})
