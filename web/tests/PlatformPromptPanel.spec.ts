import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import PlatformPromptPanel from '@/features/admin/components/PlatformPromptPanel.vue'
import { flush, queryPlugin, stubApi, stubApiDeferred, testQueryClient } from './helpers'

const view = {
  nameLine: 'You are Jules, one of the agents in the Acme org.',
  blocks: [
    { key: 'core', title: 'The core of it', text: 'You are in Meshstead.' },
    { key: 'tools', title: 'The tools', text: 'You may use tools.\nBe careful.' },
  ],
  tailExample: '## This turn\nYou are talking with {speaker}.',
  listeningExample: "This message didn't name you.\nOn this message: {who has answered}.\nStay quiet if another agent has it covered.",
}

function mountPanel() {
  const stub = stubApi({ 'GET /api/agents/jules/platform-prompt': { status: 200, body: view } })
  const wrapper = mount(PlatformPromptPanel, { props: { agentId: 'jules' }, attachTo: document.body, global: { plugins: [queryPlugin(testQueryClient())] } })
  return { wrapper, ...stub }
}

describe('PlatformPromptPanel', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('asks_for_the_prompt_of_the_agent_it_is_given', async () => {
    const { calls } = mountPanel()
    for (let i = 0; i < 3; i++) await flush()
    expect(calls).toContain('GET /api/agents/jules/platform-prompt')
  })

  it('shows_nothing_until_the_prompt_has_loaded', async () => {
    const { wrapper, release } = await (async () => {
      const stub = stubApiDeferred({ 'GET /api/agents/jules/platform-prompt': { status: 200, body: view } }, 'GET /api/agents/jules/platform-prompt')
      const w = mount(PlatformPromptPanel, { props: { agentId: 'jules' }, attachTo: document.body, global: { plugins: [queryPlugin(testQueryClient())] } })
      for (let i = 0; i < 3; i++) await flush()
      return { wrapper: w, release: stub.release }
    })()

    expect(wrapper.find('details').exists()).toBe(false)

    release({ status: 200, body: view })
    for (let i = 0; i < 3; i++) await flush()
    expect(wrapper.find('details').exists()).toBe(true)
  })

  it('asks_again_when_the_agent_changes', async () => {
    const ada = { ...view, nameLine: 'You are Ada, one of the agents in the Acme org.' }
    const stub = stubApi({
      'GET /api/agents/jules/platform-prompt': { status: 200, body: view },
      'GET /api/agents/ada/platform-prompt': { status: 200, body: ada },
    })
    const wrapper = mount(PlatformPromptPanel, { props: { agentId: 'jules' }, attachTo: document.body, global: { plugins: [queryPlugin(testQueryClient())] } })
    for (let i = 0; i < 3; i++) await flush()

    await wrapper.setProps({ agentId: 'ada' })
    for (let i = 0; i < 3; i++) await flush()

    expect(stub.calls).toContain('GET /api/agents/ada/platform-prompt')
    expect(wrapper.text()).toContain(ada.nameLine)
  })

  it('shows_the_name_line_each_block_and_the_tail_example', async () => {
    const { wrapper } = mountPanel()
    for (let i = 0; i < 3; i++) await flush()

    expect(wrapper.get('summary').text()).toBe('What every agent is told')
    expect(wrapper.text()).toContain(view.nameLine)
    expect(wrapper.text()).toContain('The core of it')
    expect(wrapper.text()).toContain('You are in Meshstead.')
    expect(wrapper.text()).toContain('The tools')
    expect(wrapper.get('[data-tail-example]').text()).toContain(view.tailExample)
  })

  it('shows_the_listening_example', async () => {
    const { wrapper } = mountPanel()
    for (let i = 0; i < 3; i++) await flush()

    expect(wrapper.text()).toContain('On a turn it may pass, it is also told:')
    const example = wrapper.get('[data-listening-example]')
    expect(example.text()).toBe(view.listeningExample)
    expect(example.classes()).toContain('whitespace-pre-wrap')
  })

  it('a_blocks_text_keeps_its_lines', async () => {
    const { wrapper } = mountPanel()
    for (let i = 0; i < 3; i++) await flush()

    const toolsText = wrapper.findAll('[data-block]')[1].find('[data-block-text]')
    expect(toolsText.text()).toBe(view.blocks[1].text)
    expect(toolsText.classes()).toContain('whitespace-pre-wrap')
  })

  it('the_panel_is_read_only', async () => {
    const { wrapper } = mountPanel()
    for (let i = 0; i < 3; i++) await flush()

    for (const block of view.blocks) expect(wrapper.text()).toContain(block.title)
    expect(wrapper.findAll('input, textarea, [contenteditable]')).toHaveLength(0)
  })
})
