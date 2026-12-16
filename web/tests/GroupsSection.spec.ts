import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import GroupsSection from '@/features/admin/components/GroupsSection.vue'
import type { OrgGroup } from '@/features/admin/groupsApi'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

type Person = { id: string; displayName: string; role: 'Admin' | 'Member' }

const alice: Person = { id: 'p-alice', displayName: 'Alice', role: 'Admin' }
const bob: Person = { id: 'p-bob', displayName: 'Bob', role: 'Member' }

const engGroup: OrgGroup = {
  id: 'g-eng',
  name: 'Engineering',
  slug: 'engineering',
  description: 'Product engineers',
  members: ['p-alice', 'p-bob'],
  managers: ['p-alice'],
  externalClaim: 'eng-team',
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
}

let activeWrapper: VueWrapper | null = null

async function mountGroups(groups: OrgGroup[], extraRoutes: Record<string, Route> = {}) {
  const stub = stubApi({
    'GET /api/groups': { status: 200, body: groups },
    'GET /api/people': { status: 200, body: [alice, bob] },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    ...extraRoutes,
  })
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(GroupsSection, {
    global: { plugins: [pinia, queryPlugin(testQueryClient())] },
    attachTo: document.body,
  })
  activeWrapper = wrapper
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

function lastBodyFor(fetchMock: ReturnType<typeof stubApi>['fetchMock'], method: string, path: string) {
  const call = [...fetchMock.mock.calls].reverse().find(([input, init]) => {
    const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
    return (init?.method ?? 'GET').toUpperCase() === method && url.pathname === path
  })
  return call?.[1]?.body ? JSON.parse(String(call[1].body)) : null
}

describe('GroupsSection', () => {
  afterEach(() => {
    activeWrapper?.unmount()
    activeWrapper = null
    vi.unstubAllGlobals()
  })

  it('shows empty state when no groups exist', async () => {
    const { wrapper } = await mountGroups([])
    expect(wrapper.find('[data-groups-empty]').exists()).toBe(true)
    expect(wrapper.text()).toContain('No groups yet')
  })

  it('lists existing groups with members, managers, and OIDC claim', async () => {
    const { wrapper } = await mountGroups([engGroup])
    const card = wrapper.get('[data-group-card="engineering"]')
    expect(card.text()).toContain('Engineering')
    expect(card.text()).toContain('Product engineers')
    expect(card.text()).toContain('OIDC: eng-team')
    expect(card.text()).toContain('2 members')
    expect(card.text()).toContain('1 manager')
  })

  it('creates a new group with members, managers, and OIDC claim', async () => {
    const created: OrgGroup = {
      ...engGroup,
      id: 'g-analytics',
      name: 'Enterprise Analytics',
      slug: 'enterprise-analytics',
      description: 'BI and data',
      members: ['p-bob'],
      managers: ['p-alice'],
      externalClaim: 'analytics',
    }
    const { wrapper, calls, fetchMock } = await mountGroups([], {
      'POST /api/admin/groups': { status: 200, body: created },
    })

    await wrapper.get('[data-new-group]').trigger('click')
    await wrapper.get('#group-name').setValue('Enterprise Analytics')
    await wrapper.get('#group-description').setValue('BI and data')
    await wrapper.get('#group-claim').setValue('analytics')

    const checkboxes = wrapper.findAll('button[role="checkbox"]')
    await checkboxes[1]!.trigger('click') // Bob member
    await checkboxes[2]!.trigger('click') // Alice manager

    await wrapper.get('[data-group-form] form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('POST /api/admin/groups')
    expect(lastBodyFor(fetchMock, 'POST', '/api/admin/groups')).toEqual({
      name: 'Enterprise Analytics',
      description: 'BI and data',
      members: ['p-bob'],
      managers: ['p-alice'],
      externalClaim: 'analytics',
    })
  })

  it('edits an existing group', async () => {
    const updated: OrgGroup = { ...engGroup, name: 'Core Engineering', description: 'Updated desc' }
    const { wrapper, calls, fetchMock } = await mountGroups([engGroup], {
      'PUT /api/groups/g-eng': { status: 200, body: updated },
    })

    await wrapper.get('[data-edit-group="engineering"]').trigger('click')
    await wrapper.get('#group-name').setValue('Core Engineering')
    await wrapper.get('#group-description').setValue('Updated desc')
    await wrapper.get('[data-group-form] form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('PUT /api/groups/g-eng')
    const body = lastBodyFor(fetchMock, 'PUT', '/api/groups/g-eng') as Record<string, unknown>
    expect(body.name).toBe('Core Engineering')
    expect(body.description).toBe('Updated desc')
  })

  it('deletes a group after confirmation', async () => {
    const { wrapper, calls } = await mountGroups([engGroup], {
      'DELETE /api/groups/g-eng': { status: 204 },
    })

    await wrapper.get('[data-delete-group="engineering"]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    const confirmBtn = document.body.querySelector('[data-testid="confirm-delete-group"]') as HTMLButtonElement
    expect(confirmBtn).toBeTruthy()
    confirmBtn.click()
    for (let i = 0; i < 4; i++) await flush()

    expect(calls).toContain('DELETE /api/groups/g-eng')
  })

  it('opens NewRoomDialog pre-selected for the group when Create room is clicked', async () => {
    const { wrapper, fetchMock } = await mountGroups([engGroup], {
      'POST /api/rooms': { status: 201, body: { roomId: 'r-eng' } },
    })

    await wrapper.get('[data-create-group-room="engineering"]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const dialog = document.body.querySelector('[role="dialog"]') as HTMLElement
    expect(dialog).toBeTruthy()
    expect(dialog.textContent).toContain('New room')
    const selectTrigger = dialog.querySelector('button[role="combobox"]') as HTMLElement
    expect(selectTrigger?.textContent).toContain('Engineering')

    const input = dialog.querySelector('input[type="text"]') as HTMLInputElement
    input.value = 'Engineering Room'
    input.dispatchEvent(new Event('input'))
    await flush()

    const submit = [...dialog.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Create room')!
    submit.click()
    for (let i = 0; i < 4; i++) await flush()

    expect(lastBodyFor(fetchMock, 'POST', '/api/rooms')).toEqual({
      name: 'Engineering Room',
      people: [],
      agents: [],
      groupId: 'g-eng',
      openToGroup: true,
    })
  })
})
