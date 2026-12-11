import { mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import PromptCachePill from '@/features/chat/components/PromptCachePill.vue'
import type { PromptCacheEntry } from '@/features/chat/types'

function makeEntry(overrides: Partial<PromptCacheEntry> = {}): PromptCacheEntry {
  return {
    agent: 'jules',
    tier: 'interactive',
    ttlSeconds: 3600,
    warmUntil: new Date(Date.now() + 125_000).toISOString(),
    expiresInSeconds: 125,
    provider: 'anthropic',
    model: 'claude-sonnet-4-20250514',
    lastCacheCreationTokens: 8500,
    lastCacheReadTokens: 12000,
    ...overrides,
  }
}

describe('PromptCachePill', () => {
  beforeEach(() => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-12-11T12:00:00Z'))
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('renders nothing when no warm entries exist', () => {
    const wrapper = mount(PromptCachePill, {
      props: { entries: [] },
    })
    expect(wrapper.find('[data-prompt-cache-pill]').exists()).toBe(false)
  })

  it('renders warm countdown with tabular-nums and no aria-live', async () => {
    const wrapper = mount(PromptCachePill, {
      props: {
        entries: [makeEntry({ expiresInSeconds: 125 })],
        agentName: (id) => (id === 'jules' ? 'Jules' : id),
      },
    })

    const pill = wrapper.find('[data-prompt-cache-pill]')
    expect(pill.exists()).toBe(true)
    expect(pill.text()).toContain('02:05')
    expect(pill.find('.tabular-nums').exists()).toBe(true)
    expect(pill.attributes('aria-live')).toBeUndefined()
    expect(pill.find('[aria-live]').exists()).toBe(false)

    await vi.advanceTimersByTimeAsync(5000)
    expect(pill.text()).toContain('02:00')

    // Expires completely after remaining 120s
    await vi.advanceTimersByTimeAsync(120_000)
    expect(wrapper.find('[data-prompt-cache-pill]').exists()).toBe(false)
  })
})
