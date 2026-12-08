import type { RememberedItem } from '../api'
import type { ChatMessage, TimelineItem } from '../types'

/** Messages from one author this close together read as one run: one name, one avatar. */
export const GROUP_WINDOW_MS = 5 * 60_000

export type TimelineRow =
  | { kind: 'day'; key: string; label: string; iso: string }
  /** `continues`: this message carries on the run above it, so it shows no name or avatar of its own. */
  | { kind: 'item'; key: string; item: TimelineItem; continues: boolean }
  | { kind: 'remembered'; key: string; items: RememberedItem[] }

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
  // The last message a row above is, through any files rows: a files row neither starts nor breaks a run,
  // but a card (approval, bubble, failure) in between ends one.
  let lastMessage: ChatMessage | null = null
  let lastDay: number | null = null
  for (const item of items) {
    let continues = false
    if (item.kind === 'message') {
      const at = new Date(item.message.at)
      const day = startOfDay(at)
      const newDay = day !== lastDay
      if (newDay) rows.push({ kind: 'day', key: `day:${day}`, label: dayLabel(item.message.at, now, locale), iso: item.message.at })
      lastDay = day
      // A run is unbroken: the message row right above must be by the same author and not on a new day.
      continues =
        !newDay &&
        lastMessage !== null &&
        lastMessage.authorKind === item.message.authorKind &&
        lastMessage.authorId === item.message.authorId &&
        Math.abs(at.getTime() - new Date(lastMessage.at).getTime()) <= GROUP_WINDOW_MS
      lastMessage = item.message
    } else if (item.kind !== 'files') {
      lastMessage = null
    }
    rows.push({ kind: 'item', key: item.key, item, continues })
  }
  return rows
}

/**
 * Places each remembered item inline after the turn/message where it was saved rather than pinning old
 * memories to the bottom of the conversation.
 */
export function interleaveRemembered(rows: TimelineRow[], remembered: RememberedItem[]): TimelineRow[] {
  if (!remembered.length) return rows

  const messageRowIndices: number[] = []
  for (let i = 0; i < rows.length; i++) {
    const r = rows[i]!
    if (r.kind === 'item' && r.item.kind === 'message') messageRowIndices.push(i)
  }
  if (!messageRowIndices.length) return rows

  const sorted = [...remembered].sort((a, b) => Date.parse(a.at) - Date.parse(b.at))
  const buckets = new Map<number, RememberedItem[]>()

  for (const item of sorted) {
    const itemMs = Date.parse(item.at)
    if (!Number.isFinite(itemMs)) continue

    // Find the latest message at or before the memory was saved.
    let anchorPos = -1
    for (let m = 0; m < messageRowIndices.length; m++) {
      const row = rows[messageRowIndices[m]!]!
      if (row.kind === 'item' && row.item.kind === 'message' && Date.parse(row.item.message.at) <= itemMs) {
        anchorPos = m
      }
    }

    // If the very next message is the agent's reply from the same turn (remember tool runs mid-turn),
    // place the memory line right below that reply instead of between the user's message and the reply.
    const nextPos = anchorPos + 1
    if (nextPos < messageRowIndices.length) {
      const nextRow = rows[messageRowIndices[nextPos]!]!
      if (nextRow.kind === 'item' && nextRow.item.kind === 'message') {
        const nextMsg = nextRow.item.message
        const delta = Date.parse(nextMsg.at) - itemMs
        if (nextMsg.authorKind === 'Agent' && nextMsg.authorId === item.agent && delta >= 0 && delta <= GROUP_WINDOW_MS) {
          anchorPos = nextPos
        }
      }
    }

    let insertAt: number
    if (anchorPos === -1) {
      // If the visible history is capped at the 100-message window, skip older memories before the window.
      if (messageRowIndices.length >= 100) continue
      insertAt = 0
    } else {
      const msgIdx = messageRowIndices[anchorPos]!
      const msgTurnId = (rows[msgIdx] as Extract<TimelineRow, { kind: 'item' }> & { item: Extract<TimelineItem, { kind: 'message' }> }).item.message.turnId
      insertAt = msgIdx + 1
      while (insertAt < rows.length) {
        const next = rows[insertAt]!
        if (next.kind === 'item' && next.item.kind === 'files' && next.item.turnId === msgTurnId) {
          insertAt++
        } else {
          break
        }
      }
    }

    const bucket = buckets.get(insertAt)
    if (bucket) bucket.push(item)
    else buckets.set(insertAt, [item])
  }

  if (!buckets.size) return rows

  const result: TimelineRow[] = []
  for (let i = 0; i <= rows.length; i++) {
    const bucket = buckets.get(i)
    if (bucket?.length) {
      result.push({
        kind: 'remembered',
        key: `remembered:${bucket.map((x) => `${x.kind}:${x.id}`).join(',')}`,
        items: bucket,
      })
    }
    if (i < rows.length) result.push(rows[i]!)
  }
  return result
}
