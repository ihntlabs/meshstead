import { mount } from '@vue/test-utils'
import { h } from 'vue'
import { describe, expect, it } from 'vitest'
import ApprovalCard from '@/features/chat/components/ApprovalCard.vue'
import { textSize, visible } from '@/features/chat/lib/approvalArguments'

const a = {
  turnId: 'u1',
  callId: 'c1',
  agent: 'jules',
  tool: 'list_clear',
  arguments: '{"name":"Shopping"}',
  reason: 'This deletes “Shopping” and everything on it. It can\'t be undone.',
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
    expect(shown.get('[data-turn-label]').text()).toBe(`${label}, without asking you again.`)
  })

  it('allow_for_this_reply_is_not_offered_without_a_label', () => {
    // A card from before the label existed: it offers once and deny, never a turn grant whose reach it can't name.
    const old = mount(ApprovalCard, { props: { approval: { ...a, canAllowTurn: true, turnLabel: null }, agentName: 'Jules' } })
    expect(old.find('[data-approve-turn]').exists()).toBe(false)
    expect(old.find('[data-turn-label]').exists()).toBe(false)
    expect(old.findAll('button').map((b) => b.text())).toEqual(['Approve once', "Deny"])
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
      'Always allow: Clear a shopping list. You can revoke this in Settings.',
    )
  })

  it('always_allow_without_a_label_never_reads_always_allow_colon_dot', () => {
    const w = mount(ApprovalCard, { props: { approval: { ...a, canAlwaysAllow: true, standingLabel: null }, agentName: 'Jules' } })
    expect(w.find('[data-approve-always]').exists()).toBe(true)
    expect(w.text()).not.toContain('Always allow: .')
    expect(w.text()).not.toMatch(/Always allow:\s*\./)
    expect(w.get('[data-always-label]').text()).toBe('Allow Jules to do this without asking. You can revoke this in Settings.')
  })

  it('someone_who_cannot_approve_sees_none_of_the_three', () => {
    const wrapper = mount(ApprovalCard, { props: { approval: { ...a, canApprove: false, canDeny: true }, agentName: 'Jules' } })
    expect(wrapper.find('[data-approve]').exists()).toBe(false)
    expect(wrapper.find('[data-approve-turn]').exists()).toBe(false)
    expect(wrapper.find('[data-approve-always]').exists()).toBe(false)
  })

  it('the_two_plain_choices_come_first', () => {
    const wrapper = mount(ApprovalCard, {
      props: { approval: { ...a, canAllowTurn: true, turnLabel: 'Clear it again', canAlwaysAllow: true, standingLabel: 'Clear a shopping list' }, agentName: 'Jules' },
    })
    expect(wrapper.findAll('button').map((b) => b.text())).toEqual(['Approve once', "Deny", 'Allow for this reply', 'Always allow'])
    // The two plain choices sit together in the decision row, and the wider grants are outside it.
    const row = wrapper.get('[data-decision]')
    expect(row.findAll('button').map((b) => b.text())).toEqual(['Approve once', "Deny"])
  })

  it('the_title_asks_in_plain_words_and_the_reason_leads', () => {
    const w = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    const title = w.get('[data-title]')
    expect(title.text()).toBe('Jules requires approval')
    expect(title.text()).not.toContain('list_clear')
    // The reason follows the title, and is the lead sentence of the card.
    const reason = w.get('[data-reason]')
    expect(reason.text()).toBe('This deletes “Shopping” and everything on it. It can\'t be undone.')
    expect(title.element.compareDocumentPosition(reason.element) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  })

  it('the_arguments_are_behind_details_closed', () => {
    const w = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    const details = w.get('[data-details]')
    expect(details.element.tagName).toBe('DETAILS')
    expect(details.attributes('open')).toBeUndefined()
    const summary = details.get('summary')
    expect(summary.text()).toContain('Details')
    expect(summary.get('code').text()).toBe('list_clear')
    expect(details.get('pre').text()).toBe('{\n  "name": "Shopping"\n}')
    // The reason, and the buttons, are outside the fold.
    expect(details.find('[data-reason]').exists()).toBe(false)
    expect(details.find('button').exists()).toBe(false)
  })

  it('approve_once_and_dont_allow_weigh_the_same', () => {
    const w = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    const once = w.get('[data-approve]')
    const deny = w.get('[data-deny]')
    expect(once.classes().sort()).toEqual(deny.classes().sort())
    // No button on the card is the solid, strongest one.
    for (const b of w.findAll('button')) expect(b.classes()).not.toContain('bg-primary')
    const wide = mount(ApprovalCard, {
      props: { approval: { ...a, canAllowTurn: true, turnLabel: 'Clear it again', canAlwaysAllow: true, standingLabel: 'Clear a list', listening: true }, agentName: 'Jules' },
    })
    for (const b of wide.findAll('button')) expect(b.classes()).not.toContain('bg-primary')
  })

  it('both_decision_buttons_grow_and_wrap_for_larger_text', () => {
    // With a large root font the labels must wrap inside their column, not overlap: a fixed height with no-wrap text overflows.
    const w = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    for (const sel of ['[data-approve]', '[data-deny]']) {
      const classes = w.get(sel).classes()
      for (const c of ['h-auto', 'min-h-11', 'py-2', 'whitespace-normal']) expect(classes, `${sel} ${c}`).toContain(c)
      for (const c of ['h-11', 'whitespace-nowrap']) expect(classes, `${sel} ${c}`).not.toContain(c)
    }
  })

  it('two_cards_in_one_conversation_never_share_a_described_by_id', () => {
    const wide = { ...a, canAllowTurn: true, turnLabel: 'Clear it again', canAlwaysAllow: true, standingLabel: 'Clear a list' }
    const w = mount({ render: () => h('div', [h(ApprovalCard, { approval: wide, agentName: 'Jules' }), h(ApprovalCard, { approval: { ...wide, callId: 'c2' }, agentName: 'Jules' })]) })
    const lines = w.findAll('[data-turn-label], [data-always-label]')
    expect(lines).toHaveLength(4)
    const ids = lines.map((l) => l.attributes('id'))
    expect(new Set(ids).size).toBe(4)
    // Each grant describes itself with the line beside it, never the other card's.
    for (const card of w.findAllComponents(ApprovalCard)) {
      const turn = card.get('[data-turn-label]').attributes('id')
      const always = card.get('[data-always-label]').attributes('id')
      expect(card.get('[data-approve-turn]').attributes('aria-describedby')).toBe(turn)
      expect(card.get('[data-approve-always]').attributes('aria-describedby')).toBe(always)
    }
  })

  it('a_card_that_offers_only_once_has_exactly_two_buttons', () => {
    const w = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    expect(w.findAll('button').map((b) => b.text())).toEqual(['Approve once', "Deny"])
  })

  it('each_wider_grant_is_described_by_its_own_line', () => {
    const w = mount(ApprovalCard, {
      props: { approval: { ...a, canAllowTurn: true, turnLabel: 'Clear it again', canAlwaysAllow: true, standingLabel: 'Clear a shopping list' }, agentName: 'Jules' },
    })
    const turnLine = w.get('[data-turn-label]')
    const alwaysLine = w.get('[data-always-label]')
    expect(turnLine.text()).toBe('Clear it again, without asking you again.')
    expect(turnLine.attributes('id')).toBeTruthy()
    expect(alwaysLine.attributes('id')).toBeTruthy()
    expect(turnLine.attributes('id')).not.toBe(alwaysLine.attributes('id'))
    expect(w.get('[data-approve-turn]').attributes('aria-describedby')).toBe(turnLine.attributes('id'))
    expect(w.get('[data-approve-always]').attributes('aria-describedby')).toBe(alwaysLine.attributes('id'))
    // Each line sits directly beneath its own button, not in a block at the foot of the card.
    expect(w.get('[data-approve-turn]').element.parentElement!.contains(turnLine.element)).toBe(true)
    expect(w.get('[data-approve-always]').element.parentElement!.contains(alwaysLine.element)).toBe(true)
  })

  it('send_away_is_apart_from_the_decision', () => {
    const w = mount(ApprovalCard, { props: { approval: { ...a, listening: true }, agentName: 'Jules' } })
    const listening = w.get('[data-listening]')
    expect(listening.text()).toContain('Jules is active in this thread without a mention.')
    expect(listening.get('[data-send-away]').text()).toBe('Dismiss Jules')
    expect(w.get('[data-decision]').find('[data-send-away]').exists()).toBe(false)
    expect(w.get('[data-decision]').element.contains(listening.element)).toBe(false)
  })

  it('decline_still_emits_deny', async () => {
    const wrapper = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    const deny = wrapper.findAll('button').find((b) => b.text() === "Deny")!
    await deny.trigger('click')
    expect(wrapper.emitted('deny')).toHaveLength(1)
  })

  it('a_multi_line_command_in_the_reason_keeps_its_lines', () => {
    // "echo tidy" then "rm -rf ." must not read as one harmless echo under the danger it names.
    const reason = 'This deletes everything in the workspace.\n\necho tidy\nrm -rf .'
    const w = mount(ApprovalCard, { props: { approval: { ...a, tool: 'terminal', reason }, agentName: 'Jules' } })
    expect(w.get('[data-reason]').text()).toBe('This deletes everything in the workspace.')
    const shown = w.get('[data-shown]')
    expect(shown.element.tagName).toBe('PRE')
    expect(shown.element.textContent).toBe('echo tidy\nrm -rf .')
    // Its newlines are laid out as lines: the element keeps white space as written.
    expect(shown.classes()).toContain('whitespace-pre-wrap')
  })

  it('what_will_run_is_in_view_whole_never_folded_and_never_scrolled_out_of_sight', () => {
    const command = `${'echo line\n'.repeat(200)}git push --force`
    const w = mount(ApprovalCard, { props: { approval: { ...a, tool: 'terminal', reason: `This overwrites history on the remote.\n\n${command}` }, agentName: 'Jules' } })
    const shown = w.get('[data-shown]')
    expect(shown.element.textContent).toBe(command)
    expect(shown.element.closest('details')).toBeNull()
    for (const c of shown.classes()) expect(c).not.toMatch(/^(max-h-|overflow-)/)
  })

  it('what_will_run_breaks_between_words_so_an_option_stays_in_one_piece', () => {
    const w = mount(ApprovalCard, { props: { approval: { ...a, tool: 'terminal', reason: 'This can delete branches or tags on the remote.\n\ngit push origin \\\n  --delete delete-me' }, agentName: 'Jules' } })
    const words = w.findAll('[data-shown] span').map((s) => s.text())
    expect(words).toEqual(['git', 'push', 'origin', '\\', '--delete', 'delete-me'])
    for (const s of w.findAll('[data-shown] span')) expect(s.classes()).toContain('inline-block')
    expect(w.get('[data-shown]').element.textContent).toBe('git push origin \\\n  --delete delete-me')
  })

  it('invisible_characters_in_what_will_run_are_written_out', () => {
    const w = mount(ApprovalCard, { props: { approval: { ...a, tool: 'terminal', reason: 'This deletes files in bulk.\n\nrm a\u202Eb' }, agentName: 'Jules' } })
    expect(w.get('[data-shown]').element.textContent).toBe('rm a\\u202Eb')
  })

  it('every_danger_is_named_above_what_will_run', () => {
    const w = mount(ApprovalCard, { props: { approval: { ...a, tool: 'execute_code', reason: 'This overwrites history on the remote.\nThis deletes untracked files.\n\ngit clean -f' }, agentName: 'Jules' } })
    expect(w.get('[data-reason]').text()).toBe('This overwrites history on the remote.\nThis deletes untracked files.')
    expect(w.get('[data-shown]').element.textContent).toBe('git clean -f')
  })

  it('a_settings_write_shows_its_path_and_text_and_another_tools_reason_stays_prose', () => {
    const write = mount(ApprovalCard, { props: { approval: { ...a, tool: 'write_file', reason: 'This changes a settings file that other tools trust.\n\n.npmrc\n\nx=1' }, agentName: 'Jules' } })
    expect(write.get('[data-shown]').element.textContent).toBe('.npmrc\n\nx=1')
    const prose = mount(ApprovalCard, { props: { approval: { ...a, tool: 'job_manage', reason: 'First.\n\nSecond.' }, agentName: 'Jules' } })
    expect(prose.find('[data-shown]').exists()).toBe(false)
    expect(prose.get('[data-reason]').text()).toBe('First.\n\nSecond.')
  })

  it('the_wider_grants_wait_behind_more_choices_closed', () => {
    const wide = { ...a, canAllowTurn: true, turnLabel: 'Clear it again', canAlwaysAllow: true, standingLabel: 'Clear a list' }
    const w = mount(ApprovalCard, { props: { approval: wide, agentName: 'Jules' } })
    const more = w.get('[data-more]')
    expect(more.element.tagName).toBe('DETAILS')
    expect(more.attributes('open')).toBeUndefined()
    expect(more.get('summary').text()).toBe('More options')
    expect(more.findAll('button').map((b) => b.text())).toEqual(['Allow for this reply', 'Always allow'])
    expect(more.find('[data-approve]').exists()).toBe(false)
    // No wider grant is drawn larger than the two plain choices.
    for (const b of more.findAll('button')) expect(b.classes()).not.toContain('w-full')
    expect(mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } }).find('[data-more]').exists()).toBe(false)
  })

  it('arguments_are_pretty_printed', () => {
    const wrapper = mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } })
    expect(wrapper.get('[data-details] pre').text()).toBe('{\n  "name": "Shopping"\n}')
    const broken = mount(ApprovalCard, { props: { approval: { ...a, arguments: 'not json' }, agentName: 'Jules' } })
    expect(broken.get('[data-details] pre').text()).toBe('not json')
  })

  it('someone_who_may_do_neither_sees_who_decides', () => {
    const wrapper = mount(ApprovalCard, { props: { approval: { ...a, canApprove: false, canDeny: false }, agentName: 'Jules' } })
    expect(wrapper.findAll('button')).toHaveLength(0)
    expect(wrapper.text()).toContain('Waiting for Jeff or an admin to decide.')
  })

  it('a_listening_card_offers_send_away_and_a_named_card_does_not', async () => {
    const listening = mount(ApprovalCard, { props: { approval: { ...a, listening: true }, agentName: 'Jules' } })
    const away = listening.get('[data-send-away]')
    expect(away.text()).toBe('Dismiss Jules')
    await away.trigger('click')
    expect(listening.emitted('sendAway')).toEqual([[]])
    expect(listening.emitted('deny')).toBeUndefined()

    // A named turn's card says listening: false; a card from a server that does not know the field has none. Neither offers it.
    expect(mount(ApprovalCard, { props: { approval: { ...a, listening: false }, agentName: 'Jules' } }).find('[data-send-away]').exists()).toBe(false)
    expect(mount(ApprovalCard, { props: { approval: a, agentName: 'Jules' } }).find('[data-send-away]').exists()).toBe(false)
  })

  it('a_listening_card_offers_send_away_to_someone_who_may_not_decide_it', () => {
    const wrapper = mount(ApprovalCard, { props: { approval: { ...a, canApprove: false, canDeny: false, listening: true }, agentName: 'Jules' } })
    expect(wrapper.findAll('button').map((b) => b.text())).toEqual(['Dismiss Jules'])
    expect(wrapper.text()).toContain('Waiting for Jeff or an admin to decide.')
  })

  // Skills plan, Ruling 32: a skill save after outside content is approved by a person who reads what it would save.
  const skillCard = (args: object) => ({
    ...a,
    tool: 'skill_manage',
    target: 'person' as const,
    ownerName: 'Member A',
    arguments: JSON.stringify(args),
    reason: 'Save a new skill “deploy-checks”, described as “Before a deploy”, with steps of 18 characters, 2 lines, shown below.\nIt asked for this after reading a web page or other outside content in this reply, so check the details below before you approve.',
  })

  it('a_skill_save_card_shows_its_steps_as_text_with_their_size', () => {
    const w = mount(ApprovalCard, {
      props: { approval: skillCard({ action: 'create', name: 'deploy-checks', description: 'Before a deploy', body: '1. Build.\n2. Ship.' }), agentName: 'Helper' },
    })
    const body = w.get('[data-skill-text="body"]')
    expect(body.get('[data-size]').text()).toBe('Steps · 18 characters, 2 lines')
    expect(body.get('pre').text()).toBe('1. Build.\n2. Ship.')
    expect(body.get('pre').classes()).toContain('whitespace-pre-wrap')
    // The rest of the arguments are still shown, without the steps; nothing reads as an escaped line break.
    const rest = w.get('[data-arguments]').text()
    expect(rest).toContain('"name": "deploy-checks"')
    expect(rest).not.toContain('Build')
    expect(w.text()).not.toContain('\\n')
  })

  it('a_skill_save_card_keeps_what_it_would_save_in_view_and_offers_once_only', () => {
    const w = mount(ApprovalCard, {
      props: { approval: skillCard({ action: 'create', name: 'deploy-checks', description: 'Before a deploy', body: '1. Build.\n2. Ship.' }), agentName: 'Helper' },
    })
    // What a person must read before they approve is not folded away.
    expect(w.get('[data-details]').attributes('open')).toBeDefined()
    expect(w.get('[data-details]').find('[data-skill-text="body"]').exists()).toBe(true)
    // No "for this reply" and no "always": two buttons.
    expect(w.findAll('button').map((b) => b.text())).toEqual(['Approve once', "Deny"])
    expect(w.get('[data-title]').text()).toBe('Helper requires approval')
  })

  it('a_patch_card_shows_what_it_replaces_and_with_what', () => {
    const w = mount(ApprovalCard, {
      props: { approval: skillCard({ action: 'patch', name: 'deploy-checks', find: '2. Ship.', replace: '2. Test.\n3. Ship.' }), agentName: 'Helper' },
    })
    expect(w.findAll('[data-skill-text]').map((s) => s.attributes('data-skill-text'))).toEqual(['find', 'replace'])
    expect(w.get('[data-skill-text="find"] [data-size]').text()).toBe('Text it replaces · 8 characters, 1 line')
    expect(w.get('[data-skill-text="replace"] [data-size]').text()).toBe('New text · 17 characters, 2 lines')
    expect(w.get('[data-skill-text="replace"] pre').text()).toBe('2. Test.\n3. Ship.')
  })

  it('a_file_and_a_note_are_shown_as_text_too', () => {
    const file = mount(ApprovalCard, {
      props: { approval: skillCard({ action: 'write_file', name: 'deploy-checks', path: 'references/notes.md', content: 'a\nb' }), agentName: 'Helper' },
    })
    expect(file.get('[data-skill-text="content"] [data-size]').text()).toBe('File content · 3 characters, 2 lines')
    const split = mount(ApprovalCard, {
      props: { approval: skillCard({ action: 'split', name: 'deploy-checks', body: '1. Build.', note: 'host x' }), agentName: 'Helper' },
    })
    expect(split.findAll('[data-skill-text]').map((s) => s.attributes('data-skill-text'))).toEqual(['body', 'note'])
    expect(split.get('[data-skill-text="note"] [data-size]').text()).toBe('Note for this conversation · 6 characters, 1 line')
  })

  it('a_skill_card_with_no_text_to_read_and_every_other_tool_keep_the_json_block', () => {
    const del = mount(ApprovalCard, { props: { approval: skillCard({ action: 'delete', name: 'deploy-checks' }), agentName: 'Helper' } })
    expect(del.find('[data-skill-text]').exists()).toBe(false)
    expect(del.get('[data-arguments]').text()).toBe('{\n  "action": "delete",\n  "name": "deploy-checks"\n}')
    // Another tool's body field is that tool's business: shown as JSON, as always.
    const other = mount(ApprovalCard, { props: { approval: { ...a, arguments: JSON.stringify({ body: 'x\ny' }) }, agentName: 'Helper' } })
    expect(other.find('[data-skill-text]').exists()).toBe(false)
    expect(other.get('pre').text()).toBe('{\n  "body": "x\\ny"\n}')
  })

  it('the_text_of_a_skill_card_is_never_html', () => {
    const w = mount(ApprovalCard, { props: { approval: skillCard({ action: 'create', name: 'x', description: 'd', body: '<b>bold</b><script>1</script>' }), agentName: 'Helper' } })
    const pre = w.get('[data-skill-text="body"] pre')
    expect(pre.text()).toBe('<b>bold</b><script>1</script>')
    expect(pre.find('b').exists()).toBe(false)
    expect(pre.html()).toContain('&lt;b&gt;')
  })

  it('invisible_and_reordering_characters_are_written_out_on_every_card', () => {
    // A right-to-left override, a zero-width space and a line separator, in a list's name and in a skill's steps.
    const hidden = 'Shop\u202Eping\u200B\u2028end'
    const list = mount(ApprovalCard, { props: { approval: { ...a, arguments: JSON.stringify({ name: hidden }) }, agentName: 'Helper' } })
    const shown = list.get('pre').text()
    expect(shown).toBe('{\n  "name": "Shop\\u202Eping\\u200B\\u2028end"\n}')
    for (const c of ['\u202E', '\u200B', '\u2028']) expect(shown).not.toContain(c)

    const skill = mount(ApprovalCard, { props: { approval: skillCard({ action: 'create', name: 'x', description: 'd', body: hidden }), agentName: 'Helper' } })
    expect(skill.get('[data-skill-text="body"] pre').text()).toBe('Shop\\u202Eping\\u200B\\u2028end')
    // Its size is of what was sent, not of what is written out.
    expect(skill.get('[data-skill-text="body"] [data-size]').text()).toBe('Steps · 14 characters, 1 line')
    // Control: ordinary text, tabs and line breaks are left as they are.
    expect(visible('a\tb\nc')).toBe('a\tb\nc')
  })

  it('a_lone_carriage_return_is_written_out_and_still_counted_as_a_line', () => {
    // Laid out as a space by the browser, it would show two steps as one line while the size says two.
    expect(visible('1. Build.\r2. Ship.')).toBe('1. Build.\\u000D2. Ship.')
    expect(textSize('1. Build.\r2. Ship.')).toBe('18 characters, 2 lines')
    const w = mount(ApprovalCard, { props: { approval: skillCard({ action: 'create', name: 'x', description: 'd', body: '1. Build.\r2. Ship.' }), agentName: 'Helper' } })
    expect(w.get('[data-skill-text="body"] pre').text()).toBe('1. Build.\\u000D2. Ship.')
    // Control: CR LF is one line break, kept as it is.
    expect(visible('a\r\nb')).toBe('a\r\nb')
  })

  it('a_size_counts_as_the_server_does', () => {
    expect(textSize('')).toBe('0 characters, 0 lines')
    expect(textSize('\u{1F600}')).toBe('1 character, 1 line')
    expect(textSize('a\r\nb\rc\nd')).toBe('8 characters, 4 lines')
    expect(textSize('x'.repeat(4812))).toBe('4,812 characters, 1 line')
  })

  it('mail_send_and_mail_draft_render_visible_email_body_above_details_with_escaped_invisible_chars', () => {
    const sendCard = mount(ApprovalCard, {
      props: {
        approval: {
          ...a,
          tool: 'mail_send',
          reason: 'Send email from \'work\' to bob@example.com — Subject: "Quarterly update"',
          arguments: JSON.stringify({
            account: 'work',
            to: ['bob@example.com'],
            cc: ['carol@example.com'],
            subject: 'Quarterly\u202E update',
            body: 'Hi Bob,\nHere is the\u200B report.',
          }),
        },
        agentName: 'Helper',
      },
    })

    const preview = sendCard.get('[data-mail-preview]')
    expect(preview.text()).toContain('bob@example.com')
    expect(preview.text()).toContain('carol@example.com')
    expect(preview.text()).toContain('Quarterly\\u202E update')
    expect(sendCard.get('[data-mail-body]').text()).toBe('Hi Bob,\nHere is the\\u200B report.')
    expect(sendCard.get('[data-details]').attributes('open')).toBeUndefined()

    const draftCard = mount(ApprovalCard, {
      props: {
        approval: {
          ...a,
          tool: 'mail_draft',
          reason: 'Save draft',
          arguments: JSON.stringify({
            to: ['alice@example.com'],
            subject: 'Draft',
            body: '<b>not html</b>',
          }),
        },
        agentName: 'Helper',
      },
    })
    expect(draftCard.get('[data-mail-body]').text()).toBe('<b>not html</b>')
    expect(draftCard.get('[data-mail-body]').find('b').exists()).toBe(false)
  })
})
