import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import PeoplePage from '@/features/admin/pages/PeoplePage.vue'
import { useChat } from '@/features/chat/store'
import { SelectItem } from '@/shared/ui/select'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

type Person = {
  id: string
  displayName: string
  role: 'Admin' | 'Member'
  disabledAt?: string | null
  erasedAt?: string | null
}

const gardener: Person = { id: 'p1', displayName: 'The gardener', role: 'Admin' }
const reader: Person = { id: 'p2', displayName: 'The reader', role: 'Member' }

type SignIn = { personId: string; name: string | null; passkey: boolean; password: boolean }

async function mountPage(
  people: Person[],
  peopleRoute: Route = { status: 200, body: people },
  signIns: SignIn[] = [],
  extraRoutes: Record<string, Route> = {},
) {
  const stub = stubApi({
    'GET /api/people': peopleRoute,
    'GET /api/admin/people/sign-in': { status: 200, body: signIns },
    'POST /api/people': { status: 201, body: { personId: 'p3', inviteCode: 'welcome123' } },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    ...extraRoutes,
  } satisfies Record<string, Route>)
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(PeoplePage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

describe('PeoplePage', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('lists_everyone_in_the_org_with_their_role', async () => {
    const { wrapper } = await mountPage([gardener, reader])

    expect(wrapper.text()).toContain('The gardener')
    expect(wrapper.text()).toContain('Standard organization member.')
    expect(wrapper.text()).toContain('The reader')
    expect(wrapper.text()).toContain('Member')
  })

  it('each_row_says_how_the_person_signs_in', async () => {
    const people: Person[] = [
      { id: 'a', displayName: 'Ana', role: 'Member' },
      { id: 'b', displayName: 'Ben', role: 'Member' },
      { id: 'c', displayName: 'Cy', role: 'Member' },
      { id: 'd', displayName: 'Di', role: 'Member' },
    ]
    const { wrapper } = await mountPage(people, undefined, [
      { personId: 'a', name: null, passkey: true, password: false },
      { personId: 'b', name: 'ben', passkey: false, password: true },
      { personId: 'c', name: 'cy', passkey: true, password: true },
      { personId: 'd', name: null, passkey: false, password: false },
    ])

    const rows = wrapper.findAll('li')
    expect(rows.map((r) => r.get('[data-sign-in]').text())).toEqual([
      'Signs in with: passkey',
      'Signs in with: password',
      'Signs in with: passkey and password',
      'Signs in with: None',
    ])
    expect(rows[1].get('[data-sign-in-name]').text()).toBe('ben')
    expect(rows[0].find('[data-sign-in-name]').exists()).toBe(false)
  })

  it('the_role_choices_are_member_and_admin', async () => {
    const { wrapper } = await mountPage([gardener])

    // The page's one pick list, the role. Its choices are drawn while it is closed too (so the picked one can be named).
    const choices = wrapper.findAllComponents(SelectItem)
    expect(choices.map((c) => c.text())).toEqual(['Member', 'Admin'])
    expect(choices.map((c) => c.props('value'))).toEqual(['Member', 'Admin'])
  })

  it('adding_a_person_shows_their_invite_link_and_refreshes_the_list', async () => {
    const { wrapper, calls } = await mountPage([gardener])

    await wrapper.get('input#person-name').setValue('The reader')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('POST /api/people')
    // The list was refetched after the add, so the new person would show up once the server has them.
    expect(calls.lastIndexOf('GET /api/people')).toBeGreaterThan(calls.indexOf('POST /api/people'))
    expect(wrapper.text()).toContain('Invite link for The reader (single-use, expires in 3 days).')
    expect((wrapper.get('input#person-name').element as HTMLInputElement).value).toBe('')
  })

  it('a_failed_first_load_shows_why_and_no_empty_state', async () => {
    stubApi({
      'GET /api/people': { status: 500, body: { title: 'The list could not be read.' } },
      'GET /api/admin/people/sign-in': { status: 200, body: [] },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    } satisfies Record<string, Route>)
    const pinia = createPinia()
    setActivePinia(pinia)
    // The app shell loads this same directory itself; give it one already so only the page's load can fail.
    useChat().rooms = [{ id: 'r0', kind: 'Private', name: 'A room', agents: [], people: [], owner: null, canManage: false, archivedAt: null, archivedBy: null }]
    const wrapper = mount(PeoplePage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-error]').text()).toBe('The list could not be read.')
    expect(wrapper.findAll('li')).toHaveLength(0)
  })

  it('shows_erase_data_only_after_deactivation_and_confirms_permanent_erasure', async () => {
    const activeMember: Person = { id: 'p2', displayName: 'Active member', role: 'Member', disabledAt: null, erasedAt: null }
    const disabledMember: Person = {
      id: 'p3',
      displayName: 'Former member',
      role: 'Member',
      disabledAt: '2026-12-28T00:00:00Z',
      erasedAt: null,
    }
    const erasedMember: Person = {
      id: 'p4',
      displayName: 'Deleted user',
      role: 'Member',
      disabledAt: '2026-12-28T00:00:00Z',
      erasedAt: '2026-12-28T01:00:00Z',
    }

    const { wrapper, calls } = await mountPage(
      [gardener, activeMember, disabledMember, erasedMember],
      undefined,
      [],
      {
        'POST /api/admin/people/p3/erase': {
          status: 202,
          body: { personId: 'p3', requestedAt: '2026-12-28T02:00:00Z', completedAt: null },
        },
      },
    )

    const activeRow = wrapper.get('[data-person-row="p2"]')
    expect(activeRow.find('[data-testid="person-erase"]').exists()).toBe(false)
    expect(activeRow.text()).toContain('Deactivate')

    const disabledRow = wrapper.get('[data-person-row="p3"]')
    expect(disabledRow.text()).toContain('Disabled')
    expect(disabledRow.text()).toContain('Reactivate')
    const eraseBtn = disabledRow.get('[data-testid="person-erase"]')
    expect(eraseBtn.text()).toBe('Erase data')

    const erasedRow = wrapper.get('[data-person-row="p4"]')
    expect(erasedRow.get('[data-erased-badge]').text()).toBe('Erased')
    expect(erasedRow.find('[data-testid="person-erase"]').exists()).toBe(false)
    expect(erasedRow.text()).not.toContain('Reactivate')
    expect(erasedRow.text()).not.toContain('Deactivate')

    await eraseBtn.trigger('click')
    for (let i = 0; i < 3; i++) await flush()

    const dialogText = document.body.textContent ?? ''
    expect(dialogText).toContain("Erase Former member's data?")
    expect(dialogText).toContain('Deleted user')
    expect(dialogText).toContain('direct chats with remaining members are kept archived')
    expect(dialogText).toContain('standard pg_dump')

    const confirmBtn = document.body.querySelector<HTMLButtonElement>('[data-testid="confirm-erase-person"]')
    expect(confirmBtn).not.toBeNull()
    confirmBtn!.click()
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('POST /api/admin/people/p3/erase')
    expect(calls.lastIndexOf('GET /api/people')).toBeGreaterThan(calls.indexOf('POST /api/admin/people/p3/erase'))
  })
})