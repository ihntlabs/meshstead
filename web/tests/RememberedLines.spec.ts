import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import type { RememberedItem } from '@/features/chat/api'
import RememberedLines from '@/features/chat/components/RememberedLines.vue'
import { groupTimeline, interleaveRemembered } from '@/features/chat/lib/grouping'
import type { ChatMessage, TimelineItem } from '@/features/chat/types'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []
const finn: RememberedItem = { kind: 'learned', id: 'l1', agent: 'jules', text: 'Finn turns 4', at: '2026-11-30T12:00:00Z' }

async function mountLines(items: RememberedItem[], extra: Record<string, Route> = {}) {
  const stub = stubApi({
    'GET /api/threads/t1/remembered': { status: 200, body: items },
    'GET /api/agents': {
      status: 200,
      body: [
        { id: 'jules', displayName: 'Jules' },
        { id: 'bill', displayName: 'Bill' },
        { id: 'scout', displayName: 'Scout' },
        { id: 'nova', displayName: 'Nova' },
      ],
    },
    ...extra,
  })
  const wrapper = mount(RememberedLines, { props: { threadId: 't1' }, global: { plugins: [queryPlugin(testQueryClient())] } })
  mounted.push(wrapper)
  await flush()
  await flush()
  return { wrapper, stub }
}

afterEach(() => mounted.splice(0).forEach((w) => w.unmount()))
beforeEach(() => setActivePinia(createPinia()))

describe('the remembered lines', () => {
  it('says what was remembered', async () => {
    const { wrapper } = await mountLines([finn])
    expect(wrapper.find('[data-remembered]').text()).toBe('Jules remembered: Finn turns 4')
    expect(wrapper.find('[data-remembered-toggle]').exists()).toBe(false)
  })

  it('collapses multiple remembered items from one agent behind a toggle', async () => {
    const { wrapper } = await mountLines([
      finn,
      { kind: 'learned', id: 'l2', agent: 'jules', text: 'Jeff likes espresso', at: '2026-11-30T12:01:00Z' },
    ])

    const toggle = wrapper.get('[data-remembered-toggle]')
    expect(toggle.text()).toBe('Jules remembered 2 items')
    expect(toggle.attributes('aria-expanded')).toBe('false')
    expect(wrapper.findAll('[data-remembered]')).toHaveLength(0)

    await toggle.trigger('click')
    expect(toggle.attributes('aria-expanded')).toBe('true')
    expect(wrapper.findAll('[data-remembered]').map((w) => w.text())).toEqual([
      'Jules remembered: Finn turns 4',
      'Jules remembered: Jeff likes espresso',
    ])

    await toggle.trigger('click')
    expect(toggle.attributes('aria-expanded')).toBe('false')
    expect(wrapper.findAll('[data-remembered]')).toHaveLength(0)
  })

  it('summarizes multiple agents in order and handles 3+ agents cleanly', async () => {
    const { wrapper: two } = await mountLines([
      { kind: 'learned', id: 'b1', agent: 'bill', text: 'Note 1', at: '2026-11-30T12:00:00Z' },
      { kind: 'learned', id: 'b2', agent: 'bill', text: 'Note 2', at: '2026-11-30T12:01:00Z' },
      { kind: 'learned', id: 's1', agent: 'scout', text: 'Note 3', at: '2026-11-30T12:02:00Z' },
    ])
    expect(two.get('[data-remembered-toggle]').text()).toBe('Bill and Scout remembered 3 items')

    const { wrapper: three } = await mountLines([
      { kind: 'learned', id: 'b1', agent: 'bill', text: 'Note 1', at: '2026-11-30T12:00:00Z' },
      { kind: 'learned', id: 's1', agent: 'scout', text: 'Note 2', at: '2026-11-30T12:01:00Z' },
      { kind: 'learned', id: 'n1', agent: 'nova', text: 'Note 3', at: '2026-11-30T12:02:00Z' },
    ])
    expect(three.get('[data-remembered-toggle]').text()).toBe('Bill, Scout, and 1 other remembered 3 items')
  })
})

function makeMessage(id: string, at: string, authorKind: 'Person' | 'Agent', authorId: string, turnId: string | null): TimelineItem {
  const message: ChatMessage = {
    messageId: id,
    threadId: 't1',
    turnId,
    authorKind,
    authorId,
    authorName: authorId,
    text: id,
    attachments: [],
    at,
  }
  return { kind: 'message', key: id, message }
}

describe('interleaveRemembered', () => {
  it('anchors a memory after its turn rather than moving it to the bottom as new messages arrive', () => {
    const timeline: TimelineItem[] = [
      makeMessage('u1', '2026-12-08T01:00:00Z', 'Person', 'p1', null),
      makeMessage('a1', '2026-12-08T01:00:05Z', 'Agent', 'jules', 'turn-1'),
      makeMessage('u2', '2026-12-08T01:05:00Z', 'Person', 'p1', null),
      makeMessage('a2', '2026-12-08T01:05:05Z', 'Agent', 'jules', 'turn-2'),
    ]
    const mem1: RememberedItem = {
      kind: 'learned',
      id: 'l1',
      agent: 'jules',
      text: 'Jeff decided on .NET 10',
      at: '2026-12-08T01:00:06Z',
    }

    const rows = interleaveRemembered(groupTimeline(timeline), [mem1])
    expect(rows.map((r) => (r.kind === 'remembered' ? `mem:${r.items.map((i) => i.id).join(',')}` : r.key))).toEqual([
      `day:${new Date(2026, 11, 8).getTime()}`,
      'u1',
      'a1',
      'mem:l1',
      'u2',
      'a2',
    ])
  })

  it('places mid-turn remember tool calls after the agent reply and its files row', () => {
    const timeline: TimelineItem[] = [
      makeMessage('u1', '2026-12-08T01:00:00Z', 'Person', 'p1', null),
      makeMessage('a1', '2026-12-08T01:00:10Z', 'Agent', 'jules', 'turn-1'),
      { kind: 'files', key: 'files:turn-1', turnId: 'turn-1', parts: [] },
      makeMessage('u2', '2026-12-08T01:05:00Z', 'Person', 'p1', null),
    ]
    const midTurnMem: RememberedItem = {
      kind: 'learned',
      id: 'l1',
      agent: 'jules',
      text: 'Saved mid-turn',
      at: '2026-12-08T01:00:04Z',
    }

    const rows = interleaveRemembered(groupTimeline(timeline), [midTurnMem])
    expect(rows.map((r) => (r.kind === 'remembered' ? 'mem:l1' : r.key))).toEqual([
      `day:${new Date(2026, 11, 8).getTime()}`,
      'u1',
      'a1',
      'files:turn-1',
      'mem:l1',
      'u2',
    ])
  })

  it('groups memories from the same turn and keeps separate turns separate', () => {
    const timeline: TimelineItem[] = [
      makeMessage('u1', '2026-12-08T01:00:00Z', 'Person', 'p1', null),
      makeMessage('a1', '2026-12-08T01:00:10Z', 'Agent', 'jules', 'turn-1'),
      makeMessage('u2', '2026-12-08T01:10:00Z', 'Person', 'p1', null),
      makeMessage('a2', '2026-12-08T01:10:10Z', 'Agent', 'jules', 'turn-2'),
    ]
    const mems: RememberedItem[] = [
      { kind: 'learned', id: 'l1', agent: 'jules', text: 'One', at: '2026-12-08T01:00:04Z' },
      { kind: 'note', id: 'n1', agent: 'jules', text: 'Two', at: '2026-12-08T01:00:11Z' },
      { kind: 'learned', id: 'l2', agent: 'jules', text: 'Three', at: '2026-12-08T01:10:12Z' },
    ]

    const rows = interleaveRemembered(groupTimeline(timeline), mems)
    expect(rows.map((r) => (r.kind === 'remembered' ? `mem:${r.items.map((i) => i.id).join(',')}` : r.key))).toEqual([
      `day:${new Date(2026, 11, 8).getTime()}`,
      'u1',
      'a1',
      'mem:l1,n1',
      'u2',
      'a2',
      'mem:l2',
    ])
  })

  it('omits memories older than a 100-message truncated window', () => {
    const timeline: TimelineItem[] = Array.from({ length: 100 }, (_, i) =>
      makeMessage(`m${i}`, new Date(Date.UTC(2026, 11, 8, 2, i, 0)).toISOString(), 'Person', 'p1', null),
    )
    const oldMem: RememberedItem = {
      kind: 'learned',
      id: 'old',
      agent: 'jules',
      text: 'Before the 100-message window',
      at: '2026-12-08T01:00:00Z',
    }

    const rows = interleaveRemembered(groupTimeline(timeline), [oldMem])
    expect(rows.some((r) => r.kind === 'remembered')).toBe(false)
  })
})
