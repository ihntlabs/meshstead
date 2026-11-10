import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import Composer from '@/features/chat/components/Composer.vue'

const agents = [
  { id: 'carlos', displayName: 'Carlos' },
  { id: 'sage', displayName: 'Sage' },
]

describe('mention menu', () => {
  it('typing_at_offers_room_agents_and_inserts_the_id', async () => {
    const wrapper = mount(Composer, { props: { agents }, attachTo: document.body })
    const box = wrapper.get('textarea')

    await box.setValue('hey @ca')
    expect(wrapper.text()).toContain('Carlos')
    expect(wrapper.text()).not.toContain('Sage')

    await box.trigger('keydown', { key: 'Enter' })
    expect((box.element as HTMLTextAreaElement).value).toBe('hey @carlos ')
    expect(wrapper.emitted('send')).toBeUndefined() // Enter picked the agent, it didn't send
    wrapper.unmount()
  })

  it('no_menu_without_an_at', async () => {
    const wrapper = mount(Composer, { props: { agents } })
    await wrapper.get('textarea').setValue('jeff@ca')
    expect(wrapper.text()).not.toContain('Carlos')
  })
})
