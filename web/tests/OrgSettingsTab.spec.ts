import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import OrgSettingsTab from '@/features/admin/components/OrgSettingsTab.vue'
import { useSession } from '@/features/auth/store'
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

async function mountTab(routes: Record<string, { status: number; body?: unknown }> = {}) {
  const client = testQueryClient()
  const stub = stubApi({
    'GET /api/admin/org': { status: 200, body: { id: 'org-1', name: 'Riverside', skillReviewModel: null } },
    'PUT /api/admin/org': { status: 200, body: { id: 'org-1', name: 'Northwind', skillReviewModel: null } },
    'GET /api/admin/providers': { status: 200, body: ['anthropic', 'ollama'] },
    'GET /api/admin/providers/anthropic/models': { status: 200, body: { models: ['claude-opus-4', 'claude-sonnet-4'] } },
    'PUT /api/admin/skill-review-model': { status: 200, body: { skillReviewModel: { provider: 'anthropic', model: 'claude-opus-4' } } },
    ...routes,
  })
  const pinia = createPinia()
  setActivePinia(pinia)
  const session = useSession(pinia)
  session.me = { personId: 'p1', displayName: 'Alex', role: 'Admin', orgName: 'Riverside' }

  const wrapper = mount(OrgSettingsTab, {
    global: { plugins: [pinia, queryPlugin(client)] },
    attachTo: document.body,
  })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, client, session, ...stub }
}

describe('OrgSettingsTab', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('loads_org_name_and_saves_rename_updating_session_and_queries', async () => {
    const { wrapper, fetchMock, client, session } = await mountTab()
    const invalidateSpy = vi.spyOn(client, 'invalidateQueries')

    expect((wrapper.get('input#org-name').element as HTMLInputElement).value).toBe('Riverside')

    await wrapper.get('input#org-name').setValue('Northwind')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(put).toBeDefined()
    expect(JSON.parse(put![1]!.body as string)).toEqual({ name: 'Northwind' })
    expect(session.me?.orgName).toBe('Northwind')
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.adminOrg.root() })
  })

  it('shows_error_when_rename_fails', async () => {
    const { wrapper } = await mountTab({
      'PUT /api/admin/org': { status: 400, body: { title: 'Organization name is required.' } },
    })

    await wrapper.get('input#org-name').setValue('Bad Name')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-save-error]').text()).toContain('Organization name is required.')
  })

  it('saves_and_clears_org_skill_review_model', async () => {
    const { wrapper, fetchMock, client } = await mountTab()
    const invalidateSpy = vi.spyOn(client, 'invalidateQueries')

    const reviewCard = wrapper.get('[data-skill-review-model-card]')
    reviewCard.findAllComponents({ name: 'Select' })[0]!.vm.$emit('update:modelValue', 'anthropic')
    for (let i = 0; i < 4; i++) await flush()

    reviewCard.findAllComponents({ name: 'Select' })[1]!.vm.$emit('update:modelValue', 'claude-opus-4')
    await flush()
    await reviewCard.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([url, init]) => String(url).includes('/api/admin/skill-review-model') && init?.method === 'PUT')
    expect(put).toBeDefined()
    expect(JSON.parse(put![1]!.body as string)).toEqual({ provider: 'anthropic', model: 'claude-opus-4' })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.adminOrg.root() })
  })

  it('caches_provider_names_under_providers_names_without_colliding_with_providers_all', async () => {
    const { client } = await mountTab()

    expect(client.getQueryData(keys.providers.names())).toEqual(['anthropic', 'ollama'])
    expect(client.getQueryData(keys.providers.all())).toBeUndefined()
  })

  it('toggles_allow_direct_node_workspaces_and_invalidates_org_and_rooms', async () => {
    const { wrapper, fetchMock, client } = await mountTab({
      'GET /api/admin/org': {
        status: 200,
        body: { id: 'org-1', name: 'Riverside', allowPersonalDevices: true, allowDirectNodeWorkspaces: true },
      },
      'PUT /api/admin/direct-node-workspaces': {
        status: 200,
        body: { allowDirectNodeWorkspaces: false },
      },
    })
    const invalidateSpy = vi.spyOn(client, 'invalidateQueries')

    const checkbox = wrapper.get('[data-allow-direct-node-workspaces]')
    expect(checkbox.attributes('data-state')).toBe('checked')
    expect(checkbox.attributes('disabled')).toBeUndefined()
    await checkbox.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(
      ([url, init]) => String(url).includes('/api/admin/direct-node-workspaces') && init?.method === 'PUT',
    )
    expect(put).toBeDefined()
    expect(JSON.parse(String(put![1]!.body))).toEqual({ allowDirectNodeWorkspaces: false })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.adminOrg.root() })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.rooms.root() })
  })

  it('disables_direct_node_workspaces_toggle_when_personal_devices_are_off', async () => {
    const { wrapper } = await mountTab({
      'GET /api/admin/org': {
        status: 200,
        body: { id: 'org-1', name: 'Riverside', allowPersonalDevices: false, allowDirectNodeWorkspaces: true },
      },
    })

    const checkbox = wrapper.get('[data-allow-direct-node-workspaces]')
    expect(checkbox.attributes('disabled')).toBeDefined()
  })

  it('toggles_allow_external_node_agents_and_invalidates_org_and_agents', async () => {
    const { wrapper, fetchMock, client } = await mountTab({
      'GET /api/admin/org': {
        status: 200,
        body: { id: 'org-1', name: 'Riverside', allowPersonalDevices: true, allowExternalNodeAgents: true },
      },
      'PUT /api/admin/external-node-agents': {
        status: 200,
        body: { allowExternalNodeAgents: false },
      },
    })
    const invalidateSpy = vi.spyOn(client, 'invalidateQueries')

    const checkbox = wrapper.get('[data-allow-external-node-agents]')
    expect(checkbox.attributes('data-state')).toBe('checked')
    expect(checkbox.attributes('disabled')).toBeUndefined()
    await checkbox.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(
      ([url, init]) => String(url).includes('/api/admin/external-node-agents') && init?.method === 'PUT',
    )
    expect(put).toBeDefined()
    expect(JSON.parse(String(put![1]!.body))).toEqual({ allowExternalNodeAgents: false })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.adminOrg.root() })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.agents.root() })
  })

  it('disables_external_node_agents_toggle_when_personal_devices_are_off', async () => {
    const { wrapper } = await mountTab({
      'GET /api/admin/org': {
        status: 200,
        body: { id: 'org-1', name: 'Riverside', allowPersonalDevices: false, allowExternalNodeAgents: true },
      },
    })

    const checkbox = wrapper.get('[data-allow-external-node-agents]')
    expect(checkbox.attributes('disabled')).toBeDefined()
  })
})
