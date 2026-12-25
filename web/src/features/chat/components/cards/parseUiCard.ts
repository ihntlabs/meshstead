import { isInternalSpaPath, stripInvisible } from '@/shared/lib/markdown'
import type { TurnPart } from '../../types'
import type {
  UiCardAction,
  UiCardActionStyle,
  UiCardBlock,
  UiCardKeyValueItem,
  UiCardListItem,
  UiCardListStatus,
  UiCardMetricItem,
  UiCardPartData,
  UiCardTone,
} from './types'

const TONES = new Set<UiCardTone>(['neutral', 'info', 'success', 'warning', 'danger'])
const LIST_STATUSES = new Set<UiCardListStatus>(['pending', 'in_progress', 'done', 'error'])
const ACTION_STYLES = new Set<UiCardActionStyle>(['primary', 'secondary', 'outline', 'danger'])

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function asNonEmptyString(value: unknown): string | null {
  if (typeof value !== 'string') return null
  const trimmed = value.trim()
  return trimmed.length > 0 ? value : null
}

function asOptionalString(value: unknown): string | undefined {
  if (value === undefined || value === null) return undefined
  return typeof value === 'string' && value.length > 0 ? value : undefined
}

function asTone(value: unknown): UiCardTone | undefined {
  if (typeof value === 'string' && TONES.has(value as UiCardTone)) return value as UiCardTone
  return undefined
}

function asActionStyle(value: unknown): UiCardActionStyle | undefined {
  if (typeof value !== 'string') return undefined
  if (ACTION_STYLES.has(value as UiCardActionStyle)) return value as UiCardActionStyle
  if (value === 'default') return 'primary'
  if (value === 'destructive') return 'danger'
  return undefined
}

function hasControlChars(value: string): boolean {
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i)
    if (code <= 0x1f || code === 0x7f) return true
  }
  return false
}

/**
 * Validates that a card or MCP App URL is safe to open:
 * allows allowlisted internal SPA paths, https:// URLs, or http://localhost / http://127.0.0.1,
 * and rejects user:pass@, control characters, and invisible/bidi spoofing characters.
 */
export function isSafeCardUrl(raw: string): boolean {
  if (typeof raw !== 'string') return false
  const trimmed = raw.trim()
  if (!trimmed || trimmed !== raw) return false
  if (hasControlChars(trimmed) || stripInvisible(trimmed) !== trimmed) return false
  if (isInternalSpaPath(trimmed)) return true

  let parsed: URL
  try {
    parsed = new URL(trimmed)
  } catch {
    return false
  }

  if (parsed.username || parsed.password) return false
  if (!parsed.hostname) return false

  if (parsed.protocol === 'https:') return true
  if (parsed.protocol === 'http:') {
    const host = parsed.hostname.toLowerCase()
    return host === 'localhost' || host === '127.0.0.1' || host === '[::1]'
  }
  return false
}

function parseBlock(raw: unknown): UiCardBlock | null {
  if (!isRecord(raw) || typeof raw.type !== 'string') return null

  switch (raw.type) {
    case 'metrics': {
      if (!Array.isArray(raw.items)) return null
      const items: UiCardMetricItem[] = []
      for (const item of raw.items) {
        if (!isRecord(item)) return null
        const label = asNonEmptyString(item.label)
        const value = asNonEmptyString(item.value)
        if (!label || !value) return null
        items.push({
          label,
          value,
          delta: asOptionalString(item.delta),
          tone: asTone(item.tone),
        })
      }
      return items.length > 0 ? { type: 'metrics', items } : null
    }

    case 'key_value': {
      if (!Array.isArray(raw.items)) return null
      const items: UiCardKeyValueItem[] = []
      for (const item of raw.items) {
        if (!isRecord(item)) return null
        const label = asNonEmptyString(item.label)
        if (!label || typeof item.value !== 'string') return null
        items.push({
          label,
          value: item.value,
          mono: typeof item.mono === 'boolean' ? item.mono : undefined,
        })
      }
      return items.length > 0 ? { type: 'key_value', items } : null
    }

    case 'table': {
      if (!Array.isArray(raw.columns) || !Array.isArray(raw.rows)) return null
      if (raw.columns.length === 0 || !raw.columns.every((c) => typeof c === 'string')) return null
      const rows: string[][] = []
      for (const row of raw.rows) {
        if (!Array.isArray(row) || !row.every((cell) => typeof cell === 'string')) return null
        rows.push(row)
      }
      if (rows.length === 0) return null
      return { type: 'table', columns: raw.columns, rows }
    }

    case 'list': {
      if (!Array.isArray(raw.items)) return null
      const items: UiCardListItem[] = []
      for (const item of raw.items) {
        if (!isRecord(item)) return null
        const title = asNonEmptyString(item.title)
        if (!title) return null
        const status =
          typeof item.status === 'string' && LIST_STATUSES.has(item.status as UiCardListStatus)
            ? (item.status as UiCardListStatus)
            : undefined
        items.push({
          title,
          detail: asOptionalString(item.detail),
          badge: asOptionalString(item.badge),
          tone: asTone(item.tone),
          status,
        })
      }
      return items.length > 0 ? { type: 'list', items } : null
    }

    case 'callout': {
      const text = asNonEmptyString(raw.text)
      if (!text) return null
      return { type: 'callout', text, tone: asTone(raw.tone) }
    }

    case 'text': {
      const markdown = asNonEmptyString(raw.markdown)
      if (!markdown) return null
      return { type: 'text', markdown }
    }

    default:
      return null
  }
}

function parseAction(raw: unknown): UiCardAction | null {
  if (!isRecord(raw) || typeof raw.type !== 'string') return null
  const label = asNonEmptyString(raw.label)
  if (!label) return null
  const style = asActionStyle(raw.style)

  switch (raw.type) {
    case 'send_prompt': {
      const prompt = asNonEmptyString(raw.prompt)
      return prompt ? { type: 'send_prompt', label, prompt, style } : null
    }
    case 'open_url': {
      const url = asNonEmptyString(raw.url)
      if (!url || !isSafeCardUrl(url)) return null
      return { type: 'open_url', label, url, style }
    }
    case 'copy': {
      const text = asNonEmptyString(raw.text)
      return text ? { type: 'copy', label, text, style } : null
    }
    default:
      return null
  }
}

const MAX_CARD_KEY_CHARS = 64

function asOptionalCardKey(value: unknown): string | undefined {
  if (typeof value !== 'string') return undefined
  const trimmed = value.trim()
  if (!trimmed || trimmed.length > MAX_CARD_KEY_CHARS) return undefined
  if (hasControlChars(trimmed) || stripInvisible(trimmed) !== trimmed) return undefined
  return trimmed
}

/** Parses a `ui-card` v1 TurnPart strictly; returns null for unknown versions or malformed payloads. */
export function parseUiCardPart(part: TurnPart): UiCardPartData | null {
  const inner = part.part
  if (inner.kind !== 'ui-card' || inner.kindVersion !== 1 || !isRecord(inner.data)) return null

  const d = inner.data
  const title = asNonEmptyString(d.title)
  if (!title || !Array.isArray(d.blocks)) return null

  const blocks: UiCardBlock[] = []
  for (const rawBlock of d.blocks) {
    const parsed = parseBlock(rawBlock)
    if (!parsed) return null
    blocks.push(parsed)
  }

  let actions: UiCardAction[] | undefined
  if (Array.isArray(d.actions)) {
    const parsedActions: UiCardAction[] = []
    for (const rawAction of d.actions) {
      const parsed = parseAction(rawAction)
      if (parsed) parsedActions.push(parsed)
    }
    if (parsedActions.length > 0) actions = parsedActions
  }

  return {
    title,
    subtitle: asOptionalString(d.subtitle),
    tone: asTone(d.tone),
    badge: asOptionalString(d.badge),
    cardKey: asOptionalCardKey(d.cardKey),
    blocks,
    actions,
    footer: asOptionalString(d.footer),
    untrusted: typeof d.untrusted === 'boolean' ? d.untrusted : undefined,
  }
}
