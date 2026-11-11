import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import ApprovalCard from '@/features/chat/components/ApprovalCard.vue'

const a = {
  turnId: 'u1',
  callId: 'c1',
  agent: 'jules',
  tool: 'list_clear',
  arguments: '{"name":"Shopping"}',
  reason: "list_clear can't be undone.",
  owner: 'p1',
  ownerName: 'Jeff',
  target: 'room' as const,
  canApprove: true,
  canDeny: true,
  requestedAt: '2026-11-10T12:00:00Z',
  expiresAt: '2026-11-11T12:00:00Z',
}

describe('ApprovalCard', () => {
  it('someone_who_may_do_both_gets_both_buttons', () => {
    const wrapper = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    expect(wrapper.findAll('button').map((b) => b.text())).toEqual(['Approve', "Don't allow"])
    expect(wrapper.text()).toContain('Jules wants to use list_clear')
    expect(wrapper.text()).toContain("list_clear can't be undone.")
    expect(wrapper.text()).not.toContain('Waiting for')
    expect(wrapper.text()).not.toContain('Only')
  })

  it('an_admin_on_a_persons_own_action_can_only_decline', () => {
    const wrapper = mount(ApprovalCard, { props: { approval: { ...a, target: 'person', canApprove: false, canDeny: true }, agentName: 'Jules' } })
    expect(wrapper.findAll('button').map((b) => b.text())).toEqual(["Don't allow"])
    expect(wrapper.text()).toContain('Only Jeff can approve this.')
  })

  it('someone_who_may_do_neither_sees_who_decides', () => {
    const wrapper = mount(ApprovalCard, { props: { approval: { ...a, canApprove: false, canDeny: false }, agentName: 'Jules' } })
    expect(wrapper.findAll('button')).toHaveLength(0)
    expect(wrapper.text()).toContain('Waiting for Jeff or an admin to decide.')
  })

  it('approve_emits_grant_and_dont_allow_emits_deny', async () => {
    const wrapper = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    const [first, second] = wrapper.findAll('button')
    await first.trigger('click')
    await second.trigger('click')
    expect(wrapper.emitted('grant')).toHaveLength(1)
    expect(wrapper.emitted('deny')).toHaveLength(1)
  })

  it('arguments_are_pretty_printed', () => {
    const wrapper = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    expect(wrapper.get('pre').text()).toBe('{\n  "name": "Shopping"\n}')
    const broken = mount(ApprovalCard, { props: { approval: { ...a, arguments: 'not json' }, agentName: 'Jules' } })
    expect(broken.get('pre').text()).toBe('not json')
  })
})
