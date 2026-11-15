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
  canAllowTurn: false,
  canAlwaysAllow: false,
  standingLabel: null,
  turnLabel: null as string | null,
  requestedAt: '2026-11-10T12:00:00Z',
  expiresAt: '2026-11-11T12:00:00Z',
}

describe('ApprovalCard', () => {
  it('approve_once_sends_no_mode', async () => {
    const wrapper = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    const once = wrapper.get('[data-approve]')
    expect(once.text()).toBe('Approve once')
    await once.trigger('click')
    expect(wrapper.emitted('approve')).toEqual([[]])
    expect(wrapper.emitted('approveTurn')).toBeUndefined()
    expect(wrapper.emitted('approveAlways')).toBeUndefined()
  })

  it('allow_for_this_reply_is_offered_only_when_the_card_allows_it_and_sends_mode_turn', async () => {
    const hidden = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    expect(hidden.find('[data-approve-turn]').exists()).toBe(false)

    const shown = mount(ApprovalCard, { props: { approval: { ...a, canAllowTurn: true, turnLabel: 'Delete a list named “Shopping” again, for the rest of this reply' }, agentName: 'Jules' } })
    const turn = shown.get('[data-approve-turn]')
    expect(turn.text()).toBe('Allow for this reply')
    await turn.trigger('click')
    expect(shown.emitted('approveTurn')).toEqual([[]])
  })

  it('allow_for_this_reply_says_what_it_covers', () => {
    const label = 'Fetch any address the agent writes itself, for the rest of this reply'
    const none = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    expect(none.find('[data-turn-label]').exists()).toBe(false)

    const shown = mount(ApprovalCard, { props: { approval: { ...a, canAllowTurn: true, turnLabel: label }, agentName: 'Jules' } })
    expect(shown.get('[data-turn-label]').text()).toBe(`Allow for this reply: ${label}.`)
  })

  it('allow_for_this_reply_is_not_offered_without_a_label', () => {
    // A card from before the label existed: it offers once and deny, never a turn grant whose reach it can't name.
    const old = mount(ApprovalCard, { props: { approval: { ...a, canAllowTurn: true, turnLabel: null }, agentName: 'Jules' } })
    expect(old.find('[data-approve-turn]').exists()).toBe(false)
    expect(old.find('[data-turn-label]').exists()).toBe(false)
    expect(old.findAll('button').map((b) => b.text())).toEqual(['Approve once', "Don't allow"])
  })

  it('always_allow_is_offered_only_when_the_card_allows_it_and_sends_mode_always', async () => {
    const hidden = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    expect(hidden.find('[data-approve-always]').exists()).toBe(false)

    const shown = mount(ApprovalCard, { props: { approval: { ...a, canAlwaysAllow: true, standingLabel: 'Clear a shopping list' }, agentName: 'Jules' } })
    const always = shown.get('[data-approve-always]')
    expect(always.text()).toBe('Always allow')
    await always.trigger('click')
    expect(shown.emitted('approveAlways')).toEqual([[]])
  })

  it('always_allow_says_what_it_covers', () => {
    const none = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    expect(none.find('[data-always-label]').exists()).toBe(false)

    const shown = mount(ApprovalCard, { props: { approval: { ...a, canAlwaysAllow: true, standingLabel: 'Clear a shopping list' }, agentName: 'Jules' } })
    expect(shown.get('[data-always-label]').text()).toBe(
      'Always allow: Clear a shopping list. You can take this back in Settings.',
    )
  })

  it('always_allow_without_a_label_never_reads_always_allow_colon_dot', () => {
    const w = mount(ApprovalCard, { props: { approval: { ...a, canAlwaysAllow: true, standingLabel: null }, agentName: 'Jules' } })
    expect(w.find('[data-approve-always]').exists()).toBe(true)
    expect(w.text()).not.toContain('Always allow: .')
    expect(w.text()).not.toMatch(/Always allow:\s*\./)
    expect(w.get('[data-always-label]').text()).toBe('Always allow lets Jules do this again without asking. You can take this back in Settings.')
  })

  it('someone_who_cannot_approve_sees_none_of_the_three', () => {
    const wrapper = mount(ApprovalCard, { props: { approval: { ...a, canApprove: false, canDeny: true }, agentName: 'Jules' } })
    expect(wrapper.find('[data-approve]').exists()).toBe(false)
    expect(wrapper.find('[data-approve-turn]').exists()).toBe(false)
    expect(wrapper.find('[data-approve-always]').exists()).toBe(false)
  })

  it('the_buttons_read_in_order_with_decline_last', () => {
    const wrapper = mount(ApprovalCard, {
      props: { approval: { ...a, canAllowTurn: true, turnLabel: 'Clear it again', canAlwaysAllow: true, standingLabel: 'Clear a shopping list' }, agentName: 'Jules' },
    })
    expect(wrapper.findAll('button').map((b) => b.text())).toEqual(['Approve once', 'Allow for this reply', 'Always allow', "Don't allow"])
  })

  it('decline_still_emits_deny', async () => {
    const wrapper = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    const deny = wrapper.findAll('button').find((b) => b.text() === "Don't allow")!
    await deny.trigger('click')
    expect(wrapper.emitted('deny')).toHaveLength(1)
  })

  it('a_multi_line_command_in_the_reason_keeps_its_lines', () => {
    // "echo tidy" then "rm -rf ." must not read as one harmless echo under the danger it names.
    const reason = 'This deletes everything in the workspace.\n\necho tidy\nrm -rf .'
    const w = mount(ApprovalCard, { props: { approval: { ...a, tool: 'terminal', reason }, agentName: 'Jules' } })
    const shown = w.get('[data-reason]')
    expect(shown.text()).toBe(reason)
    // Its newlines are laid out as lines: the element keeps white space as written.
    expect(shown.classes()).toContain('whitespace-pre-wrap')
  })

  it('arguments_are_pretty_printed', () => {
    const wrapper = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    expect(wrapper.get('pre').text()).toBe('{\n  "name": "Shopping"\n}')
    const broken = mount(ApprovalCard, { props: { approval: { ...a, arguments: 'not json' }, agentName: 'Jules' } })
    expect(broken.get('pre').text()).toBe('not json')
  })

  it('someone_who_may_do_neither_sees_who_decides', () => {
    const wrapper = mount(ApprovalCard, { props: { approval: { ...a, canApprove: false, canDeny: false }, agentName: 'Jules' } })
    expect(wrapper.findAll('button')).toHaveLength(0)
    expect(wrapper.text()).toContain('Waiting for Jeff or an admin to decide.')
  })

  it('a_listening_card_offers_send_away_and_a_named_card_does_not', async () => {
    const listening = mount(ApprovalCard, { props: { approval: { ...a, listening: true }, agentName: 'Jules' } })
    const away = listening.get('[data-send-away]')
    expect(away.text()).toBe('Send away Jules')
    await away.trigger('click')
    expect(listening.emitted('sendAway')).toEqual([[]])
    expect(listening.emitted('deny')).toBeUndefined()

    // A named turn's card says listening: false; a card from a server that does not know the field has none. Neither offers it.
    expect(mount(ApprovalCard, { props: { approval: { ...a, listening: false }, agentName: 'Jules' } }).find('[data-send-away]').exists()).toBe(false)
    expect(mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } }).find('[data-send-away]').exists()).toBe(false)
  })

  it('a_listening_card_offers_send_away_to_someone_who_may_not_decide_it', () => {
    const wrapper = mount(ApprovalCard, { props: { approval: { ...a, canApprove: false, canDeny: false, listening: true }, agentName: 'Jules' } })
    expect(wrapper.findAll('button').map((b) => b.text())).toEqual(['Send away Jules'])
    expect(wrapper.text()).toContain('Waiting for Jeff or an admin to decide.')
  })
})
