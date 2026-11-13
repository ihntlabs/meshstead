import { createPinia, setActivePinia } from 'pinia'
import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import ThreadList from '@/features/chat/components/ThreadList.vue'
import { useChat } from '@/features/chat/store'
import { plainTitle } from '@/shared/lib/plainTitle'
import { queryPlugin, testQueryClient } from './helpers'

describe('plainTitle', () => {
  it('drops_bold_italics_and_strikethrough_marks', () => {
    expect(plainTitle('Here is the **deploy plan** for __tonight__')).toBe('Here is the deploy plan for tonight')
    expect(plainTitle('a *quick* and _easy_ ~~old~~ fix')).toBe('a quick and easy old fix')
  })

  it('keeps_inline_code_text_without_backticks', () => {
    expect(plainTitle('run `docker compose up` now')).toBe('run docker compose up now')
    expect(plainTitle('use `**not bold**` here')).toBe('use **not bold** here')
  })

  it('keeps_link_and_image_text', () => {
    expect(plainTitle('read [the docs](https://example.org) and ![a cat](cat.png)')).toBe('read the docs and a cat')
  })

  it('removes_leading_heading_quote_and_list_markers', () => {
    expect(plainTitle('## Deploy plan')).toBe('Deploy plan')
    expect(plainTitle('> - quoted item')).toBe('quoted item')
    expect(plainTitle('1. Back up first')).toBe('Back up first')
    expect(plainTitle('* starred item')).toBe('starred item')
  })

  it('drops_marks_left_unpaired_by_the_60_character_cut', () => {
    expect(plainTitle('Here is the **deploy plan** for tonight, with the `docker…')).toBe('Here is the deploy plan for tonight, with the docker…')
    expect(plainTitle('Here is the **deploy pl…')).toBe('Here is the deploy pl…')
  })

  it('leaves_plain_text_snake_case_and_arithmetic_alone', () => {
    expect(plainTitle('call list_clear on my_list')).toBe('call list_clear on my_list')
    expect(plainTitle('is 2 * 3 more than 5?')).toBe('is 2 * 3 more than 5?')
    expect(plainTitle('#hashtag and -5 degrees')).toBe('#hashtag and -5 degrees')
  })

  it('falls_back_to_the_title_when_nothing_would_be_left', () => {
    expect(plainTitle('**')).toBe('**')
  })
})

describe('ThreadList', () => {
  it('shows_a_bold_title_without_asterisks', () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    chat.threads = [{ id: 't1', title: 'Here is the **deploy plan**', startedAt: '2026-11-11T19:47:00Z', listening: [], canDelete: false }]
    // Each row's menu uses Vue Query, so the list needs a client.
    const wrapper = mount(ThreadList, { global: { plugins: [pinia, queryPlugin(testQueryClient())] } })
    expect(wrapper.text()).toContain('Here is the deploy plan')
    expect(wrapper.text()).not.toContain('*')
  })
})
