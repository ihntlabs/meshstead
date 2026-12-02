import { mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import ChannelRailLayout, { type ChannelRailItem } from '@/features/settings/components/ChannelRailLayout.vue'

const mounted: VueWrapper[] = []

function mountRail(items: ChannelRailItem[], modelValue = items[0]?.id ?? 'telegram') {
  const wrapper = mount(ChannelRailLayout, {
    props: { items, modelValue },
    slots: { default: '<div data-panel-content>Panel body</div>' },
    attachTo: document.body,
  })
  mounted.push(wrapper)
  return wrapper
}

describe('ChannelRailLayout', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
  })

  it('sorts_higher_priority_channels_first_then_alphabetically_and_emits_selection', async () => {
    const wrapper = mountRail([
      { id: 'zulip', label: 'Zulip', statusLabel: 'Not set up', tone: 'muted', priority: 0 },
      { id: 'discord', label: 'Discord', statusLabel: 'Paused', tone: 'paused', priority: 1 },
      { id: 'telegram', label: 'Telegram', statusLabel: 'Connected', tone: 'active', priority: 2 },
      { id: 'irc', label: 'IRC', statusLabel: 'Not set up', tone: 'muted', priority: 0 },
    ], 'telegram')

    const ids = wrapper.findAll('[role="tab"]').map((el) => el.attributes('data-channel-tab'))
    expect(ids).toEqual(['telegram', 'discord', 'irc', 'zulip'])
    expect(wrapper.find('[data-channel-search]').exists()).toBe(false)
    expect(wrapper.get('[data-channel-tab="telegram"]').attributes('aria-selected')).toBe('true')

    await wrapper.get('[data-channel-tab="discord"]').trigger('click')
    expect(wrapper.emitted('update:modelValue')).toEqual([['discord']])
  })

  it('shows_search_filter_when_exceeding_threshold_and_handles_empty_matches', async () => {
    const items: ChannelRailItem[] = [
      { id: 'telegram', label: 'Telegram', statusLabel: 'Connected', tone: 'active', priority: 2 },
      { id: 'discord', label: 'Discord', statusLabel: 'Not set up', tone: 'muted', priority: 0 },
      { id: 'slack', label: 'Slack', statusLabel: 'Not set up', tone: 'muted', priority: 0 },
      { id: 'teams', label: 'Microsoft Teams', statusLabel: 'Not set up', tone: 'muted', priority: 0 },
      { id: 'matrix', label: 'Matrix', statusLabel: 'Not set up', tone: 'muted', priority: 0 },
      { id: 'signal', label: 'Signal', statusLabel: 'Not set up', tone: 'muted', priority: 0 },
    ]
    const wrapper = mountRail(items, 'telegram')

    const search = wrapper.get('[data-channel-search]')
    await search.setValue('disc')
    const filtered = wrapper.findAll('[role="tab"]').map((el) => el.attributes('data-channel-tab'))
    expect(filtered).toEqual(['discord'])

    await search.setValue('nonexistent-chat')
    expect(wrapper.findAll('[role="tab"]')).toHaveLength(0)
    expect(wrapper.get('[data-channel-search-empty]').text()).toContain('No matching channels.')
  })
})
