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
})
