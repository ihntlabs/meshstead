import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import TypingBubble from '@/features/chat/components/TypingBubble.vue'

describe('TypingBubble', () => {
  it('names_the_tool_while_it_runs', () => {
    const wrapper = mount(TypingBubble, { props: { agentName: 'Jules', text: '', tool: 'web_fetch' } })
    expect(wrapper.text()).toContain('Using web_fetch…')
    expect(wrapper.text()).not.toContain('is thinking')
  })

  it('text_wins_over_the_tool_line', () => {
    const wrapper = mount(TypingBubble, { props: { agentName: 'Jules', text: 'Hello', tool: 'web_fetch' } })
    expect(wrapper.text()).toContain('Hello')
    expect(wrapper.text()).not.toContain('Using web_fetch')
  })

  it('says_thinking_with_neither', () => {
    const wrapper = mount(TypingBubble, { props: { agentName: 'Jules', text: '' } })
    expect(wrapper.text()).toContain('Jules is thinking')
  })

  it('shows_narration_lines_with_the_tool_line', () => {
    const wrapper = mount(TypingBubble, { props: { agentName: 'Jules', text: '', tool: 'terminal', narration: ['Checking the disk.'] } })
    expect(wrapper.text()).toContain('Checking the disk.')
    expect(wrapper.text()).toContain('Using terminal…')
  })

  it('keeps_the_last_four_lines_and_folds_the_rest', async () => {
    const narration = ['one', 'two', 'three', 'four', 'five', 'six']
    const wrapper = mount(TypingBubble, { props: { agentName: 'Jules', text: 'live', narration } })
    expect(wrapper.findAll('[data-narration-line]').map((l) => l.text())).toEqual(['three', 'four', 'five', 'six'])
    const toggle = wrapper.get('button[data-narration-toggle]')
    expect(toggle.text()).toBe('+2 earlier')
    await toggle.trigger('click')
    expect(wrapper.findAll('[data-narration-line]')).toHaveLength(6)
    expect(wrapper.text()).toContain('live')
  })

  it('a_waiting_bubble_shows_the_waiting_line_instead_of_thinking', () => {
    const mine = mount(TypingBubble, { props: { agentName: 'Jules', text: '', narration: ['Clearing it now.'], waiting: 'you' } })
    expect(mine.text()).toContain('Clearing it now.')
    expect(mine.text()).toContain('Waiting for your approval')
    expect(mine.text()).not.toContain('is thinking')
    const theirs = mount(TypingBubble, { props: { agentName: 'Jules', text: '', waiting: 'someone' } })
    expect(theirs.text()).toContain('Waiting for approval')
    expect(theirs.text()).not.toContain('your approval')
  })

  it('a_listening_bubble_offers_send_away_and_a_named_one_does_not', async () => {
    const listening = mount(TypingBubble, { props: { agentName: 'Jules', text: '', listening: true } })
    const away = listening.get('[data-send-away]')
    expect(away.text()).toBe('Send away')
    await away.trigger('click')
    expect(listening.emitted('sendAway')).toEqual([[]])

    // A named turn's bubble, and one from a server that does not send the field, have no button.
    expect(mount(TypingBubble, { props: { agentName: 'Jules', text: '', listening: false } }).find('[data-send-away]').exists()).toBe(false)
    expect(mount(TypingBubble, { props: { agentName: 'Jules', text: '' } }).find('[data-send-away]').exists()).toBe(false)
  })
})
