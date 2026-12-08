import { describe, expect, it } from 'vitest'
import { dayLabel, groupTimeline } from '@/features/chat/lib/grouping'
import type { ChatMessage, TimelineItem } from '@/features/chat/types'

/** Local-time ISO strings, so the tests mean the same in any time zone. */
const local = (y: number, mo: number, d: number, h = 12, mi = 0, s = 0) => new Date(y, mo - 1, d, h, mi, s).toISOString()
const now = new Date(2026, 10, 11, 21, 0) // Wed 11 Nov 2026, 9 PM

let n = 0
const message = (authorId: string, at: string, authorKind: ChatMessage['authorKind'] = 'Person'): TimelineItem => {
  const messageId = `m${++n}`
  return { kind: 'message', key: messageId, message: { messageId, threadId: 't1', authorKind, authorId, authorName: authorId, text: 'hi', at, turnId: null } }
}
const shape = (items: TimelineItem[]) =>
  groupTimeline(items, now, 'en-US').map((row) =>
    row.kind === 'day' ? `day:${row.label}` : row.kind === 'remembered' ? 'remembered' : `${row.item.kind}${row.continues ? '+' : ''}`,
  )

describe('dayLabel', () => {
  it('names_today_yesterday_then_the_weekday_then_the_date', () => {
    expect(dayLabel(local(2026, 11, 11, 0, 5), now, 'en-US')).toBe('Today')
    expect(dayLabel(local(2026, 11, 10, 23, 59), now, 'en-US')).toBe('Yesterday')
    expect(dayLabel(local(2026, 11, 7), now, 'en-US')).toBe('Saturday')
    expect(dayLabel(local(2026, 11, 4), now, 'en-US')).toBe('Nov 4')
    expect(dayLabel(local(2025, 12, 24), now, 'en-US')).toBe('Dec 24, 2025')
  })
})

describe('groupTimeline', () => {
  it('an_empty_timeline_has_no_rows', () => {
    expect(groupTimeline([], now)).toEqual([])
  })

  it('messages_from_one_author_moments_apart_continue_a_run', () => {
    expect(shape([message('jeff', local(2026, 11, 11, 9, 0)), message('jeff', local(2026, 11, 11, 9, 2)), message('jeff', local(2026, 11, 11, 9, 6))])).toEqual([
      'day:Today',
      'message',
      'message+',
      'message+',
    ])
  })

  it('another_author_starts_a_new_run', () => {
    expect(shape([message('jeff', local(2026, 11, 11, 9, 0)), message('amanda', local(2026, 11, 11, 9, 1)), message('jeff', local(2026, 11, 11, 9, 2))])).toEqual([
      'day:Today',
      'message',
      'message',
      'message',
    ])
  })

  it('a_person_and_an_agent_with_the_same_id_are_different_authors', () => {
    expect(shape([message('jules', local(2026, 11, 11, 9, 0)), message('jules', local(2026, 11, 11, 9, 1), 'Agent')])).toEqual(['day:Today', 'message', 'message'])
  })

  it('a_gap_longer_than_the_window_starts_a_new_run', () => {
    expect(shape([message('jeff', local(2026, 11, 11, 9, 0)), message('jeff', local(2026, 11, 11, 9, 5)), message('jeff', local(2026, 11, 11, 9, 10, 1))])).toEqual([
      'day:Today',
      'message',
      'message+',
      'message',
    ])
  })

  it('a_new_day_gets_a_day_line_and_never_continues_a_run', () => {
    expect(shape([message('jeff', local(2026, 11, 10, 23, 59)), message('jeff', local(2026, 11, 11, 0, 1))])).toEqual(['day:Yesterday', 'message', 'day:Today', 'message'])
  })

  it('day_lines_have_distinct_keys', () => {
    const rows = groupTimeline([message('jeff', local(2026, 11, 9)), message('jeff', local(2026, 11, 10)), message('jeff', local(2026, 11, 11))], now, 'en-US')
    const keys = rows.map((row) => row.key)
    expect(new Set(keys).size).toBe(keys.length)
  })

  it('a_files_row_keeps_the_agents_group_together', () => {
    const files: TimelineItem = { kind: 'files', key: 'files:u1', turnId: 'u1', parts: [] }
    expect(shape([message('jules', local(2026, 11, 11, 9, 0), 'Agent'), files, message('jules', local(2026, 11, 11, 9, 1), 'Agent')])).toEqual([
      'day:Today',
      'message',
      'files',
      'message+',
    ])
  })

  it('a_card_between_two_messages_breaks_the_run_without_repeating_the_day', () => {
    const approval = { kind: 'approval', key: 'approval:u1:c1', approval: {} } as unknown as TimelineItem
    const typing: TimelineItem = { kind: 'typing', key: 'typing:u2', turnId: 'u2', agent: 'jules', agentName: 'Jules', text: '', narration: [], startedAt: 0 }
    expect(shape([message('jeff', local(2026, 11, 11, 9, 0)), approval, message('jeff', local(2026, 11, 11, 9, 1)), typing])).toEqual([
      'day:Today',
      'message',
      'approval',
      'message',
      'typing',
    ])
  })
})
