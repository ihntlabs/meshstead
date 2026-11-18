import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import PeoplePage from '@/features/admin/pages/PeoplePage.vue'
import { useChat } from '@/features/chat/store'
import { SelectItem } from '@/shared/ui/select'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

type Person = { id: string; displayName: string; role: 'Admin' | 'Member' }

const gardener: Person = { id: 'p1', displayName: 'The gardener', role: 'Admin' }
const reader: Person = { id: 'p2', displayName: 'The reader', role: 'Member' }

async function mountPage(people: Person[], peopleRoute: Route = { status: 200, body: people }) {
  const stub = stubApi({
    'GET /api/people': peopleRoute,
    'POST /api/people': { status: 201, body: { personId: 'p3', inviteCode: 'welcome123' } },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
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
    expect(wrapper.text()).toContain('Can add people, agents and rooms.')
    expect(wrapper.text()).toContain('The reader')
    expect(wrapper.text()).toContain('A full part of the organization.')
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
    expect(wrapper.text()).toContain('Send this link to The reader. It works once and expires in 3 days.')
    expect((wrapper.get('input#person-name').element as HTMLInputElement).value).toBe('')
  })

  it('a_failed_first_load_shows_why_and_no_empty_state', async () => {
    stubApi({
      'GET /api/people': { status: 500, body: { title: 'The list could not be read.' } },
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
})