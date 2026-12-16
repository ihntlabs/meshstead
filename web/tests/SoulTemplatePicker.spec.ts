import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import SoulTemplatePicker from '@/features/admin/components/SoulTemplatePicker.vue'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

const templates = [
  { id: 'coder', title: 'Coder', summary: 'Writes and runs code.', suggestedTools: ['terminal', 'write_file'], soul: 'You write careful code.' },
  { id: 'listkeeper', title: 'List keeper', summary: 'Keeps the lists tidy.', suggestedTools: [], soul: 'You keep the lists tidy.' },
]

function mountPicker(soul = '', tools: string[] = []) {
  const stub = stubApi({ 'GET /api/admin/soul-templates': { status: 200, body: templates } })
  const wrapper = mount(SoulTemplatePicker, { props: { soul, tools }, attachTo: document.body, global: { plugins: [queryPlugin(testQueryClient())] } })
  return { wrapper, ...stub }
}

/** The confirmation dialog teleports to document.body, so look for its buttons there. */
function dialogButton(attr: string) {
  return document.querySelector(`[data-${attr}]`) as HTMLButtonElement | null
}

async function loaded({ wrapper, ...stub } = mountPicker()) {
  for (let i = 0; i < 3; i++) await flush()
  return { wrapper, ...stub }
}

describe('SoulTemplatePicker', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('shows_the_label_and_the_templates_with_their_titles_and_summaries', async () => {
    const { wrapper, calls } = await loaded()

    expect(calls).toContain('GET /api/admin/soul-templates')
    expect(wrapper.find('[data-soul-templates-panel]').exists()).toBe(false)
    await wrapper.get('[data-browse-soul-templates]').trigger('click')
    await flush()

    expect(wrapper.text()).toContain('Browse persona templates')
    expect(wrapper.text()).toContain('Coder')
    expect(wrapper.text()).toContain('Writes and runs code.')
    expect(wrapper.text()).toContain('List keeper')
    expect(wrapper.text()).toContain('Keeps the lists tidy.')
  })

  it('fills_an_empty_persona_without_asking', async () => {
    const { wrapper } = await loaded(mountPicker())
    await wrapper.get('[data-browse-soul-templates]').trigger('click')

    await wrapper.findAll('[data-use-soul]')[0].trigger('click')

    expect(wrapper.emitted('update:soul')).toEqual([[templates[0].soul]])
    expect(dialogButton('replace')).toBeNull()
    // The applied template then says what it works best with; none are ticked, so the button offers both.
    expect(wrapper.text()).toContain('Recommended tools: terminal, write_file')
    expect(wrapper.get('[data-turn-on]').text()).toBe('Enable recommended')
  })

  it('applying_a_template_suggests_its_summary_as_the_role', async () => {
    const { wrapper } = await loaded(mountPicker())
    await wrapper.get('[data-browse-soul-templates]').trigger('click')

    await wrapper.findAll('[data-use-soul]')[0].trigger('click')

    expect(wrapper.emitted('update:role')).toEqual([[templates[0].summary]])
  })

  it('asks_before_replacing_an_existing_persona', async () => {
    const { wrapper } = await loaded(mountPicker('Write me first.'))
    await wrapper.get('[data-browse-soul-templates]').trigger('click')

    await wrapper.findAll('[data-use-soul]')[0].trigger('click')
    await flush()
    expect(wrapper.emitted('update:soul')).toBeUndefined()
    expect(dialogButton('replace')).not.toBeNull()
    expect(dialogButton('cancel')).not.toBeNull()

    // Cancel leaves the persona alone and says nothing new.
    await dialogButton('cancel')!.click()
    await flush()
    expect(wrapper.emitted('update:soul')).toBeUndefined()
    expect(wrapper.emitted('update:role')).toBeUndefined()
    expect(wrapper.text()).not.toContain('Recommended tools')

    // And Replace does the replacing.
    await wrapper.findAll('[data-use-soul]')[0].trigger('click')
    await flush()
    await dialogButton('replace')!.click()
    await flush()
    expect(wrapper.emitted('update:soul')).toEqual([[templates[0].soul]])
  })

  it('a_whitespace_only_persona_counts_as_blank_and_needs_no_confirmation', async () => {
    const { wrapper } = await loaded(mountPicker('   \n  '))
    await wrapper.get('[data-browse-soul-templates]').trigger('click')

    await wrapper.findAll('[data-use-soul]')[0].trigger('click')

    expect(wrapper.emitted('update:soul')).toEqual([[templates[0].soul]])
    expect(dialogButton('replace')).toBeNull()
  })

  it('choosing_a_template_never_ticks_tools', async () => {
    // Choosing applies the soul and says nothing to the tools.
    const { wrapper } = await loaded(mountPicker())
    await wrapper.get('[data-browse-soul-templates]').trigger('click')
    await wrapper.findAll('[data-use-soul]')[0].trigger('click')
    expect(wrapper.emitted('turnOn')).toBeUndefined()

    // One of the two suggested tools already ticked: "Turn these on" offers only the missing one.
    const some = await loaded(mountPicker('', ['terminal']))
    await some.wrapper.get('[data-browse-soul-templates]').trigger('click')
    await some.wrapper.findAll('[data-use-soul]')[0].trigger('click')
    expect(some.wrapper.get('[data-turn-on]')).toBeTruthy()
    await some.wrapper.get('[data-turn-on]').trigger('click')
    expect(some.wrapper.emitted('turnOn')).toEqual([[['write_file']]])

    // All suggested tools already ticked: no "Turn these on" button at all.
    const all = await loaded(mountPicker('', ['terminal', 'write_file']))
    await all.wrapper.get('[data-browse-soul-templates]').trigger('click')
    await all.wrapper.findAll('[data-use-soul]')[0].trigger('click')
    expect(all.wrapper.text()).toContain('Recommended tools: terminal, write_file')
    expect(all.wrapper.find('[data-turn-on]').exists()).toBe(false)
  })
})
