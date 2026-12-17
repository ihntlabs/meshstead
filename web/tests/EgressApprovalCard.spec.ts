import { mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import EgressApprovalCard from '@/features/chat/components/EgressApprovalCard.vue'
import type { EgressApprovalRequest } from '@/features/chat/types'

const mounted: VueWrapper[] = []

function makeRequest(overrides: Partial<EgressApprovalRequest> = {}): EgressApprovalRequest {
  return {
    id: 'req-1',
    threadId: 'thread-1',
    workspaceKey: 'p-123-jules',
    agent: 'jules',
    hosts: ['registry.npmjs.org'],
    status: 'pending',
    canDecide: true,
    createdAt: '2026-12-17T12:00:00Z',
    ...overrides,
  }
}

function mountCard(request: EgressApprovalRequest, extra: { busy?: boolean; error?: string | null } = {}) {
  const wrapper = mount(EgressApprovalCard, {
    props: {
      request,
      agentName: 'Jules',
      ...extra,
    },
  })
  mounted.push(wrapper)
  return wrapper
}

describe('EgressApprovalCard', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
  })

  it('renders_admin_decision_buttons_and_emits_decisions', async () => {
    const wrapper = mountCard(makeRequest())
    expect(wrapper.get('[data-egress-host]').text()).toBe('registry.npmjs.org')

    await wrapper.get('[data-egress-allow-once]').trigger('click')
    await wrapper.get('[data-egress-allow-workspace]').trigger('click')
    await wrapper.get('[data-egress-deny]').trigger('click')

    expect(wrapper.emitted('decide')).toEqual([['once'], ['workspace'], ['deny']])
  })

  it('hides_decision_buttons_and_shows_waiting_note_for_non_admins', () => {
    const wrapper = mountCard(makeRequest({ canDecide: false }))
    expect(wrapper.find('[data-egress-allow-once]').exists()).toBe(false)
    expect(wrapper.find('[data-egress-allow-workspace]').exists()).toBe(false)
    expect(wrapper.find('[data-egress-deny]').exists()).toBe(false)
    expect(wrapper.get('[data-egress-admin-only]').text()).toContain('organization administrator')
  })

  it('renders_resolved_status_badge', () => {
    const wrapper = mountCard(makeRequest({ status: 'approved_workspace' }))
    expect(wrapper.get('[data-egress-badge="approved"]').text()).toContain('Allowed for workspace')
    expect(wrapper.find('[data-egress-allow-once]').exists()).toBe(false)
  })
})
