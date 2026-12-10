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

  it('renders retry button when canRetry is true and emits retry', async () => {
    const wrapper = mount(FailedTurn, {
      props: { message: 'Turn failed', canRetry: true },
    })
    const btn = wrapper.get('[data-retry-turn]')
    expect(btn.text()).toContain('Retry')
    await btn.trigger('click')
    expect(wrapper.emitted('retry')).toHaveLength(1)
  })

  it('disables retry button while retrying', () => {
    const wrapper = mount(FailedTurn, {
      props: { message: 'Turn failed', canRetry: true, retrying: true },
    })
    const btn = wrapper.get('[data-retry-turn]')
    expect(btn.attributes('disabled')).toBeDefined()
    expect(btn.text()).toContain('Retrying')
  })
})
