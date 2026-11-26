import { mount } from '@vue/test-utils'
import { nextTick } from 'vue'
import { describe, expect, it, vi } from 'vitest'
import TypingBubble from '@/features/chat/components/TypingBubble.vue'

describe('TypingBubble', () => {
  it('every_running_turn_can_be_stopped_and_says_so_while_it_stops', async () => {
    const wrapper = mount(TypingBubble, { props: { agentName: 'Jules', text: '', tool: 'terminal' } })
    await wrapper.get('[data-stop]').trigger('click')
    expect(wrapper.emitted('stop')).toHaveLength(1)
    await wrapper.setProps({ stopping: true })
    expect(wrapper.get('[data-stop]').text()).toBe('Stopping…')
    expect(wrapper.get('[data-stop]').attributes('disabled')).toBeDefined()
  })

  it('a_listening_turn_has_stop_and_send_away', () => {
    const wrapper = mount(TypingBubble, { props: { agentName: 'Jules', text: '', listening: true } })
    expect(wrapper.find('[data-stop]').exists()).toBe(true)
    expect(wrapper.find('[data-send-away]').exists()).toBe(true)
  })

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

  it('only_the_latest_narration_line_shows_until_expanded', async () => {
    const narration = ['one', 'two', 'three', 'four', 'five', 'six']
    const wrapper = mount(TypingBubble, { props: { agentName: 'Jules', text: 'live', narration } })
    expect(wrapper.findAll('[data-narration-line]').map((l) => l.text())).toEqual(['six'])
    const toggle = wrapper.get('button[data-narration-toggle]')
    expect(toggle.text()).toBe('+5 earlier')
    await toggle.trigger('click')
    expect(wrapper.findAll('[data-narration-line]').map((l) => l.text())).toEqual(narration)
    expect(toggle.text()).toBe('Show fewer')
    expect(wrapper.text()).toContain('live')
  })

  it('one_narration_line_has_nothing_to_fold', () => {
    const wrapper = mount(TypingBubble, { props: { agentName: 'Jules', text: '', narration: ['Checking the disk.'] } })
    expect(wrapper.findAll('[data-narration-line]').map((l) => l.text())).toEqual(['Checking the disk.'])
    expect(wrapper.find('button[data-narration-toggle]').exists()).toBe(false)
  })

  it('the_now_line_shows_step_and_elapsed', () => {
    const started = Date.now() - (4 * 60_000 + 30_000)
    const using = mount(TypingBubble, { props: { agentName: 'Jules', text: '', tool: 'terminal', step: 3, startedAt: started } })
    expect(using.get('.step-now').text()).toBe('Using terminal… · step 3 · 4 min')

    const thinking = mount(TypingBubble, { props: { agentName: 'Jules', text: '', step: 2, startedAt: started } })
    expect(thinking.get('.step-now').text()).toBe('Jules is thinking · step 2 · 4 min')

    // A parked turn: its time keeps running, and it says what it waits for.
    const waiting = mount(TypingBubble, { props: { agentName: 'Jules', text: '', waiting: 'you', startedAt: started } })
    expect(waiting.get('.step-waiting').text()).toBe('Waiting for your approval · 4 min')

    // Under a minute, and an hour on.
    expect(mount(TypingBubble, { props: { agentName: 'Jules', text: '', tool: 'terminal', startedAt: Date.now() - 5_000 } }).get('.step-now').text()).toBe('Using terminal… · under a minute')
    expect(mount(TypingBubble, { props: { agentName: 'Jules', text: '', tool: 'terminal', startedAt: Date.now() - 65 * 60_000 } }).get('.step-now').text()).toBe('Using terminal… · 1 h 5 min')
  })

  it('step_one_is_not_shown', () => {
    const startedAt = Date.now() - 120_000
    const text = (step?: number) => mount(TypingBubble, { props: { agentName: 'Jules', text: '', tool: 'terminal', step, startedAt } }).get('.step-now').text()
    expect(text(2)).toContain('step 2') // control
    expect(text(1)).not.toContain('step')
    expect(text(undefined)).not.toContain('step')
    expect(text(1)).toBe('Using terminal… · 2 min')
  })

  it('a_neutral_line_says_working_with_no_dots_and_no_clock_and_a_live_one_keeps_its_clock', () => {
    const startedAt = Date.now() - (3 * 60 + 12) * 60_000
    const neutral = mount(TypingBubble, { props: { agentName: 'Jules', text: '', neutral: true, step: 3, startedAt } })
    expect(neutral.get('.step-now').text()).toBe('Jules is working · step 3')
    expect(neutral.find('.dots').exists()).toBe(false)
    expect(neutral.text()).not.toContain('thinking')
    expect(neutral.text()).not.toContain(' h ')
    // Control: the same turn, live, keeps its dots and its clock.
    const live = mount(TypingBubble, { props: { agentName: 'Jules', text: '', step: 3, startedAt } })
    expect(live.get('.step-now').text()).toBe('Jules is thinking · step 3 · 3 h 12 min')
    expect(live.find('.dots').exists()).toBe(true)
  })

  it('a_bubble_with_no_start_time_shows_no_elapsed_text', () => {
    expect(mount(TypingBubble, { props: { agentName: 'Jules', text: '', tool: 'terminal' } }).get('.step-now').text()).toBe('Using terminal…')
  })

  it('the_elapsed_time_is_not_announced', () => {
    const wrapper = mount(TypingBubble, { props: { agentName: 'Jules', text: '', tool: 'terminal', step: 3, startedAt: Date.now() - 4 * 60_000 - 5_000 } })
    const hidden = wrapper.findAll('[aria-hidden="true"]').filter((e) => e.text().includes('4 min'))
    expect(hidden).toHaveLength(1)
    // What is announced when the line changes is the tool and the step, not the clock.
    const announced = wrapper.get('.step-now').element.cloneNode(true) as HTMLElement
    announced.querySelectorAll('[aria-hidden="true"]').forEach((e) => e.remove())
    expect(announced.textContent?.replace(/\s+/g, ' ').trim()).toBe('Using terminal… step 3')
  })

  it('the_elapsed_time_moves_on_every_fifteen_seconds', async () => {
    vi.useFakeTimers()
    try {
      // 50 s in: a clock that ticks more often than every 15 s would read "1 min" by 14 s from now, so the control can go red.
      const wrapper = mount(TypingBubble, { props: { agentName: 'Jules', text: '', tool: 'terminal', startedAt: Date.now() - 50_000 } })
      expect(wrapper.get('.step-now').text()).toBe('Using terminal… · under a minute')
      vi.advanceTimersByTime(14_000)
      await nextTick()
      expect(wrapper.get('.step-now').text()).toBe('Using terminal… · under a minute') // control: not before the interval
      vi.advanceTimersByTime(1_000)
      await nextTick()
      expect(wrapper.get('.step-now').text()).toBe('Using terminal… · 1 min')
    } finally {
      vi.useRealTimers()
    }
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
