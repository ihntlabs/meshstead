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

    expect(wrapper.get('summary').text()).toBe('Platform system prompt')
    expect(wrapper.text()).toContain(view.nameLine)
    expect(wrapper.text()).toContain('The core of it')
    expect(wrapper.text()).toContain('You are in Meshstead.')
    expect(wrapper.text()).toContain('The tools')
    expect(wrapper.get('[data-tail-example]').text()).toContain(view.tailExample)
  })

  it('shows_the_listening_example', async () => {
    const { wrapper } = mountPanel()
    for (let i = 0; i < 3; i++) await flush()

    expect(wrapper.text()).toContain('Passive thread listening prompt:')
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

  it('omits_the_budget_strip_gracefully_when_budget_is_absent', async () => {
    const { wrapper } = mountPanel()
    for (let i = 0; i < 3; i++) await flush()

    expect(wrapper.find('[data-harness-budget]').exists()).toBe(false)
    expect(wrapper.find('[data-harness-budget-summary-pill]').exists()).toBe(false)
    expect(wrapper.find('[data-block-tokens]').exists()).toBe(false)
  })

  it('renders_the_harness_token_budget_strip_and_per_block_badges', async () => {
    const withBudget = {
      ...view,
      budget: {
        systemPromptChars: 4800,
        systemPromptTokens: 1200,
        skillsIndexChars: 400,
        skillsIndexTokens: 100,
        eagerToolCount: 12,
        foldedToolCount: 28,
        eagerToolSchemaChars: 8400,
        eagerToolSchemaTokens: 2100,
        totalBaselineTokens: 3400,
        blocks: [
          { key: 'core', title: 'The core of it', chars: 2000, estimatedTokens: 500 },
          { key: 'tools', title: 'The tools', chars: 1600, estimatedTokens: 400 },
        ],
      },
    }
    stubApi({ 'GET /api/agents/jules/platform-prompt': { status: 200, body: withBudget } })
    const wrapper = mount(PlatformPromptPanel, {
      props: { agentId: 'jules' },
      attachTo: document.body,
      global: { plugins: [queryPlugin(testQueryClient())] },
    })
    for (let i = 0; i < 3; i++) await flush()

    const strip = wrapper.get('[data-harness-budget]')
    expect(strip.text()).toContain('System prompt')
    expect(strip.text()).toContain('Eager tools (12 eager / 28 folded)')
    expect(strip.text()).toContain('Skills index')
    expect(strip.text()).toContain('Total baseline')
    expect(wrapper.get('[data-budget-system]').text()).toBe('~1,200 tok')
    expect(wrapper.get('[data-budget-tools]').text()).toBe('~2,100 tok')
    expect(wrapper.get('[data-budget-skills]').text()).toBe('~100 tok')
    expect(wrapper.get('[data-budget-total]').text()).toBe('~3,400 tok')
    expect(wrapper.get('[data-budget-total]').classes()).toContain('text-status-success')
    expect(wrapper.get('[data-harness-budget-summary-pill]').text()).toBe('~3,400 tok baseline')

    const blockBadges = wrapper.findAll('[data-block-tokens]').map((el) => el.text())
    expect(blockBadges).toEqual(['~500 tok', '~400 tok'])
    expect(wrapper.findAll('input, textarea, [contenteditable]')).toHaveLength(0)
  })
})
