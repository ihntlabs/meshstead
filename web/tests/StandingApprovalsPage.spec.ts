import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import StandingApprovalsPage from '@/features/admin/pages/StandingApprovalsPage.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

type Row = { id: string; ownerName: string; tool: string; label: string | null; where: string; createdAt: string }

async function mountPage(rows: Row[], revoke: Route = { status: 204 }, listing: Route = { status: 200, body: rows }) {
  const stub = stubApi({
    'GET /api/admin/standing-approvals': listing,
    [`DELETE /api/admin/standing-approvals/${rows[0]?.id ?? 'none'}`]: revoke,
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
  } satisfies Record<string, Route>)
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(StandingApprovalsPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

const row = (over: Partial<Row> = {}): Row => ({
  id: 'r1',
  ownerName: 'Jules',
  tool: 'Send email',
  label: 'Send an email',
  where: "Jules's own things",
  createdAt: '2026-11-01T00:00:00Z',
  ...over,
})

describe('StandingApprovalsPage', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('lists_everyones_rules_with_their_owner', async () => {
    const { wrapper } = await mountPage([row()])

    const tr = wrapper.get('tr[data-rule]')
    expect(tr.text()).toContain('Jules')
    expect(tr.text()).toContain('Send an email')
    expect(tr.text()).toContain('Send email · Jules\'s own things')
    expect(tr.text()).toContain(new Date('2026-11-01T00:00:00Z').toLocaleDateString('en-US'))
  })

  it('take_back_calls_the_admin_api_and_reloads', async () => {
    const { wrapper, calls } = await mountPage([row()])

    await wrapper.get('[data-revoke]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('DELETE /api/admin/standing-approvals/r1')
    expect(calls.filter((c) => c === 'GET /api/admin/standing-approvals')).toHaveLength(2)
  })

  it('says_so_when_there_are_none', async () => {
    const { wrapper } = await mountPage([])

    expect(wrapper.get('[data-empty]').text()).toBe('Nobody has allowed anything always.')
    expect(wrapper.findAll('tr[data-rule]')).toHaveLength(0)
  })

  it('a_rule_on_something_the_admin_cannot_see_shows_hidden_and_can_still_be_taken_back', async () => {
    const { wrapper, calls } = await mountPage([row({ label: null, where: "a rule in a room you're not in" })])

    const tr = wrapper.get('tr[data-rule]')
    expect(tr.get('[data-hidden]').text()).toBe('Hidden')
    expect(tr.text()).toContain("Send email · a rule in a room you're not in")
    await tr.get('[data-revoke]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    expect(calls).toContain('DELETE /api/admin/standing-approvals/r1')
  })

  it('a_failed_take_back_keeps_the_row_and_shows_why', async () => {
    const { wrapper } = await mountPage([row()], { status: 403, body: { title: 'You are not an admin.' } })

    await wrapper.get('[data-revoke]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-error]').text()).toBe('You are not an admin.')
    expect(wrapper.findAll('tr[data-rule]')).toHaveLength(1)
  })

  it('a_failed_load_says_so_instead_of_claiming_nobody_has_allowed_anything', async () => {
    const { wrapper } = await mountPage([], { status: 204 }, { status: 500, body: { title: 'The list could not be read.' } })

    expect(wrapper.get('[data-error]').text()).toBe('The list could not be read.')
    expect(wrapper.find('[data-empty]').exists()).toBe(false)
  })
})
