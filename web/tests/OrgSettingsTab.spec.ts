import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import OrgSettingsTab from '@/features/admin/components/OrgSettingsTab.vue'
import { useSession } from '@/features/auth/store'
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

let mountedWrapper: ReturnType<typeof mount> | null = null

async function mountTab(routes: Record<string, { status: number; body?: unknown }> = {}) {
  const client = testQueryClient()
  const stub = stubApi({
    'GET /api/admin/org': { status: 200, body: { id: 'org-1', name: 'Riverside', skillReviewModel: null } },
    'PUT /api/admin/org': { status: 200, body: { id: 'org-1', name: 'Northwind', skillReviewModel: null } },
    'PUT /api/admin/org/tool-output-retention': { status: 200, body: { toolOutputRetentionDays: 90 } },
    'PUT /api/admin/org/audit-retention': { status: 200, body: { auditRetentionDays: 90 } },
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
  mountedWrapper = wrapper
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, client, session, ...stub }
}

describe('OrgSettingsTab', () => {
  afterEach(() => {
    mountedWrapper?.unmount()
    mountedWrapper = null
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

  it('saves_lengthened_tool_output_retention_directly_without_confirmation_modal', async () => {
    const { wrapper, fetchMock, client } = await mountTab({
      'GET /api/admin/org': {
        status: 200,
        body: { id: 'org-1', name: 'Riverside', toolOutputRetentionDays: 30 },
      },
      'PUT /api/admin/org/tool-output-retention': {
        status: 200,
        body: { toolOutputRetentionDays: 90 },
      },
    })
    const invalidateSpy = vi.spyOn(client, 'invalidateQueries')

    const card = wrapper.get('[data-tool-output-retention-card]')
    expect(card.text()).toContain('4,096 characters')
    expect(card.text()).toContain('permanently deleted')
    expect(card.find('[data-tool-output-retention-custom]').exists()).toBe(false)

    card.findComponent({ name: 'Select' }).vm.$emit('update:modelValue', '90')
    await flush()
    await card.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(document.body.querySelector('[data-testid="confirm-shorten-retention"]')).toBeNull()
    const putCalls = fetchMock.mock.calls.filter(
      ([url, init]) => String(url).endsWith('/api/admin/org/tool-output-retention') && init?.method === 'PUT',
    )
    expect(putCalls).toHaveLength(1)
    expect(JSON.parse(String(putCalls[0]![1]!.body))).toEqual({ days: 90 })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.adminOrg.root() })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.adminAudit.root() })
  })

  it('requires_confirm_dialog_when_shortening_tool_output_retention_from_finite_or_indefinite', async () => {
    const { wrapper, fetchMock } = await mountTab({
      'GET /api/admin/org': {
        status: 200,
        body: { id: 'org-1', name: 'Riverside', toolOutputRetentionDays: 0 },
      },
      'PUT /api/admin/org/tool-output-retention': {
        status: 200,
        body: { toolOutputRetentionDays: 7 },
      },
    })

    const card = wrapper.get('[data-tool-output-retention-card]')
    card.findComponent({ name: 'Select' }).vm.$emit('update:modelValue', '7')
    await flush()
    await card.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    // Not saved yet: ConfirmDialog must be shown warning of permanent deletion.
    expect(
      fetchMock.mock.calls.filter(([url, init]) => String(url).endsWith('/api/admin/org/tool-output-retention') && init?.method === 'PUT'),
    ).toHaveLength(0)
    expect(document.body.textContent).toContain('permanently delete stored full tool outputs older than 7 days')

    const confirmBtn = document.body.querySelector('[data-testid="confirm-shorten-retention"]') as HTMLButtonElement | null
    expect(confirmBtn).not.toBeNull()
    confirmBtn!.click()
    for (let i = 0; i < 4; i++) await flush()

    const putCalls = fetchMock.mock.calls.filter(
      ([url, init]) => String(url).endsWith('/api/admin/org/tool-output-retention') && init?.method === 'PUT',
    )
    expect(putCalls).toHaveLength(1)
    expect(JSON.parse(String(putCalls[0]![1]!.body))).toEqual({ days: 7 })
  })

  it('validates_and_saves_custom_tool_output_retention_days_and_supports_zero_indefinite', async () => {
    const { wrapper, fetchMock } = await mountTab({
      'GET /api/admin/org': {
        status: 200,
        body: { id: 'org-1', name: 'Riverside', toolOutputRetentionDays: 45 },
      },
      'PUT /api/admin/org/tool-output-retention': {
        status: 200,
        body: { toolOutputRetentionDays: 0 },
      },
    })

    const card = wrapper.get('[data-tool-output-retention-card]')
    const customInput = card.get('[data-tool-output-retention-custom]')
    expect((customInput.element as HTMLInputElement).value).toBe('45')

    // Out-of-range custom days disable Save button
    await customInput.setValue('4000')
    await flush()
    expect(card.get('[data-tool-output-retention-save]').attributes('disabled')).toBeDefined()

    // Switch to '0' (Keep until chat is deleted — lengthening, so no ConfirmDialog) -> hides custom input and saves directly
    card.findComponent({ name: 'Select' }).vm.$emit('update:modelValue', '0')
    await flush()
    expect(card.find('[data-tool-output-retention-custom]').exists()).toBe(false)
    expect(card.get('[data-tool-output-retention-save]').attributes('disabled')).toBeUndefined()

    await card.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const putCalls = fetchMock.mock.calls.filter(
      ([url, init]) => String(url).endsWith('/api/admin/org/tool-output-retention') && init?.method === 'PUT',
    )
    expect(putCalls).toHaveLength(1)
    expect(JSON.parse(String(putCalls[0]![1]!.body))).toEqual({ days: 0 })
  })

  it('defaults_audit_retention_to_indefinite_and_requires_confirm_dialog_when_enabling_pruning', async () => {
    const { wrapper, fetchMock, client } = await mountTab({
      'GET /api/admin/org': {
        status: 200,
        body: { id: 'org-1', name: 'Riverside', auditRetentionDays: 0 },
      },
      'PUT /api/admin/org/audit-retention': {
        status: 200,
        body: { auditRetentionDays: 90 },
      },
    })
    const invalidateSpy = vi.spyOn(client, 'invalidateQueries')

    const card = wrapper.get('[data-audit-retention-card]')
    expect(card.text()).toContain('kept indefinitely by default')
    expect(card.find('[data-audit-retention-custom]').exists()).toBe(false)

    card.findComponent({ name: 'Select' }).vm.$emit('update:modelValue', '90')
    await flush()
    await card.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    // Not saved yet: ConfirmDialog must warn of permanent audit deletion.
    expect(
      fetchMock.mock.calls.filter(([url, init]) => String(url).endsWith('/api/admin/org/audit-retention') && init?.method === 'PUT'),
    ).toHaveLength(0)
    expect(document.body.textContent).toContain('permanently delete organization, room, agent, and network destination audit log records older than 90 days')

    const confirmBtn = document.body.querySelector('[data-testid="confirm-shorten-audit-retention"]') as HTMLButtonElement | null
    expect(confirmBtn).not.toBeNull()
    confirmBtn!.click()
    for (let i = 0; i < 4; i++) await flush()

    const putCalls = fetchMock.mock.calls.filter(
      ([url, init]) => String(url).endsWith('/api/admin/org/audit-retention') && init?.method === 'PUT',
    )
    expect(putCalls).toHaveLength(1)
    expect(JSON.parse(String(putCalls[0]![1]!.body))).toEqual({ days: 90 })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.adminOrg.root() })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.adminAudit.root() })
  })

  it('validates_custom_audit_retention_days_and_saves_lengthening_without_confirm_dialog', async () => {
    const { wrapper, fetchMock } = await mountTab({
      'GET /api/admin/org': {
        status: 200,
        body: { id: 'org-1', name: 'Riverside', auditRetentionDays: 120 },
      },
      'PUT /api/admin/org/audit-retention': {
        status: 200,
        body: { auditRetentionDays: 365 },
      },
    })

    const card = wrapper.get('[data-audit-retention-card]')
    const customInput = card.get('[data-audit-retention-custom]')
    expect((customInput.element as HTMLInputElement).value).toBe('120')

    // Out-of-range custom days disable Save button
    await customInput.setValue('4000')
    await flush()
    expect(card.get('[data-audit-retention-save]').attributes('disabled')).toBeDefined()

    // Lengthening from 120 -> 365 saves directly without ConfirmDialog
    card.findComponent({ name: 'Select' }).vm.$emit('update:modelValue', '365')
    await flush()
    expect(card.find('[data-audit-retention-custom]').exists()).toBe(false)
    expect(card.get('[data-audit-retention-save]').attributes('disabled')).toBeUndefined()

    await card.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    expect(document.body.querySelector('[data-testid="confirm-shorten-audit-retention"]')).toBeNull()
    const putCalls = fetchMock.mock.calls.filter(
      ([url, init]) => String(url).endsWith('/api/admin/org/audit-retention') && init?.method === 'PUT',
    )
    expect(putCalls).toHaveLength(1)
    expect(JSON.parse(String(putCalls[0]![1]!.body))).toEqual({ days: 365 })
  })
})
