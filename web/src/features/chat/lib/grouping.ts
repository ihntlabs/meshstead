import type { TimelineItem } from '../types'

/** Messages from one author this close together read as one run: one name, one avatar. */
export const GROUP_WINDOW_MS = 5 * 60_000

export type TimelineRow =
  | { kind: 'day'; key: string; label: string; iso: string }
  /** `continues`: this message carries on the run above it, so it shows no name or avatar of its own. */
  | { kind: 'item'; key: string; item: TimelineItem; continues: boolean }

const startOfDay = (d: Date) => new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime()

/** "Today", "Yesterday", "Tuesday" this week, "Nov 2" this year, "Nov 2, 2025" before that. */
export function dayLabel(iso: string, now = new Date(), locale?: string): string {
  const d = new Date(iso)
  const days = Math.round((startOfDay(now) - startOfDay(d)) / 86_400_000)
  if (days === 0) return 'Today'
  if (days === 1) return 'Yesterday'
  if (days > 1 && days < 7) return new Intl.DateTimeFormat(locale, { weekday: 'long' }).format(d)
  const sameYear = d.getFullYear() === now.getFullYear()
  return new Intl.DateTimeFormat(locale, sameYear ? { month: 'short', day: 'numeric' } : { month: 'short', day: 'numeric', year: 'numeric' }).format(d)
}

/**
 * The timeline as it is drawn: a day line wherever the date changes, and each message marked when
 * it continues a run (same author, same day, within GROUP_WINDOW_MS of the one before).
 */
export function groupTimeline(items: TimelineItem[], now = new Date(), locale?: string): TimelineRow[] {
  const rows: TimelineRow[] = []
  let previous: TimelineItem | null = null
  let lastDay: number | null = null
  for (const item of items) {
    let continues = false
    if (item.kind === 'message') {
      const at = new Date(item.message.at)
      const day = startOfDay(at)
      const newDay = day !== lastDay
      if (newDay) rows.push({ kind: 'day', key: `day:${day}`, label: dayLabel(item.message.at, now, locale), iso: item.message.at })
      lastDay = day
      // A run is unbroken: the row right above must be a message too (a card in between ends it).
      const before = previous?.kind === 'message' ? previous.message : null
      continues =
        !newDay &&
        before !== null &&
        before.authorKind === item.message.authorKind &&
        before.authorId === item.message.authorId &&
        Math.abs(at.getTime() - new Date(before.at).getTime()) <= GROUP_WINDOW_MS
    }
    rows.push({ kind: 'item', key: item.key, item, continues })
    previous = item
  }
  return rows
}
