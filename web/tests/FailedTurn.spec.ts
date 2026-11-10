import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import FailedTurn from '@/features/chat/components/FailedTurn.vue'

describe('FailedTurn', () => {
  it('shows_the_provider_detail_when_there_is_one', () => {
    const wrapper = mount(FailedTurn, { props: { message: "Carlos couldn't answer just now — try again.", detail: 'HTTP 400: unknown model' } })
    expect(wrapper.text()).toContain("Carlos couldn't answer just now — try again.")
    expect(wrapper.text()).toContain('HTTP 400: unknown model')
  })

  it('shows_only_the_plain_message_without_detail', () => {
    const wrapper = mount(FailedTurn, { props: { message: "Carlos couldn't answer just now — try again." } })
    expect(wrapper.text()).toBe("Carlos couldn't answer just now — try again.")
  })
})
