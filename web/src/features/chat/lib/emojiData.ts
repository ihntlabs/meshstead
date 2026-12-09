export type SkinTone = 0 | 1 | 2 | 3 | 4 | 5

export interface EmojiSkin {
  unicode: string
  tone: Exclude<SkinTone, 0>
}

export interface EmojiEntry {
  unicode: string
  hexcode: string
  label: string
  shortcodes: string[]
  tags: string[]
  group: number
  order: number
  skins?: EmojiSkin[]
}

export interface EmojiCategory {
  id: 'recent' | number
  label: string
}

export const QUICK_REACT_EMOJIS = ['👍', '❤️', '😂', '👀', '🎉', '🔥'] as const

export const EMOJI_CATEGORIES: EmojiCategory[] = [
  { id: 'recent', label: 'Recent' },
  { id: 0, label: 'Smileys & Emotion' },
  { id: 1, label: 'People & Body' },
  { id: 3, label: 'Animals & Nature' },
  { id: 4, label: 'Food & Drink' },
  { id: 5, label: 'Travel & Places' },
  { id: 6, label: 'Activities' },
  { id: 7, label: 'Objects' },
  { id: 8, label: 'Symbols' },
  { id: 9, label: 'Flags' },
]

interface RawCompactEmoji {
  hexcode: string
  label: string
  unicode: string
  group?: number
  order?: number
  tags?: string[]
  skins?: Array<{
    hexcode: string
    label: string
    unicode: string
    group?: number
    order?: number
  }>
}

type ShortcodeMap = Record<string, string | string[]>

const CATEGORY_GROUP_SET = new Set<number>([0, 1, 3, 4, 5, 6, 7, 8, 9])

let cachedPromise: Promise<EmojiEntry[]> | null = null

function normalizeShortcodes(value: string | string[] | undefined): string[] {
  if (!value) return []
  return Array.isArray(value) ? value : [value]
}

export function loadEmojiData(): Promise<EmojiEntry[]> {
  if (cachedPromise) return cachedPromise
  cachedPromise = (async () => {
    const [compactMod, emojibaseMod, githubMod] = await Promise.all([
      import('emojibase-data/en/compact.json'),
      import('emojibase-data/en/shortcodes/emojibase.json'),
      import('emojibase-data/en/shortcodes/github.json').catch(() => null),
    ])

    const rawList = (compactMod.default ?? compactMod) as RawCompactEmoji[]
    const emojibaseCodes = (emojibaseMod.default ?? emojibaseMod) as ShortcodeMap
    const githubCodes = ((githubMod?.default ?? githubMod) ?? {}) as ShortcodeMap

    const entries: EmojiEntry[] = []
    for (const raw of rawList) {
      if (raw.group === undefined || !CATEGORY_GROUP_SET.has(raw.group)) continue
      const codeSet = new Set<string>([
        ...normalizeShortcodes(emojibaseCodes[raw.hexcode]),
        ...normalizeShortcodes(githubCodes[raw.hexcode]),
      ])
      const skins: EmojiSkin[] | undefined = raw.skins?.length
        ? raw.skins.slice(0, 5).map((s, idx) => ({
            unicode: s.unicode,
            tone: (idx + 1) as Exclude<SkinTone, 0>,
          }))
        : undefined
      entries.push({
        unicode: raw.unicode,
        hexcode: raw.hexcode,
        label: raw.label,
        shortcodes: [...codeSet],
        tags: raw.tags ?? [],
        group: raw.group,
        order: raw.order ?? Number.MAX_SAFE_INTEGER,
        ...(skins ? { skins } : {}),
      })
    }

    entries.sort((a, b) => a.order - b.order)
    return entries
  })()
  return cachedPromise
}

export function applySkinTone(entry: EmojiEntry, tone: SkinTone): string {
  if (tone === 0 || !entry.skins?.length) return entry.unicode
  return entry.skins.find((s) => s.tone === tone)?.unicode ?? entry.unicode
}

export function searchEmojis(entries: readonly EmojiEntry[], query: string, limit = 48): EmojiEntry[] {
  const q = query.trim().toLowerCase().replace(/^:+|:+$/g, '')
  if (!q) return entries.slice(0, limit)

  const exactShortcode: EmojiEntry[] = []
  const prefixShortcode: EmojiEntry[] = []
  const prefixLabel: EmojiEntry[] = []
  const substringMatch: EmojiEntry[] = []

  for (const entry of entries) {
    const shortcodes = entry.shortcodes.map((s) => s.toLowerCase())
    const label = entry.label.toLowerCase()

    if (shortcodes.some((s) => s === q)) {
      exactShortcode.push(entry)
    } else if (shortcodes.some((s) => s.startsWith(q))) {
      prefixShortcode.push(entry)
    } else if (label.startsWith(q)) {
      prefixLabel.push(entry)
    } else if (
      shortcodes.some((s) => s.includes(q)) ||
      label.includes(q) ||
      entry.tags.some((t) => t.toLowerCase().includes(q))
    ) {
      substringMatch.push(entry)
    }
  }

  return [...exactShortcode, ...prefixShortcode, ...prefixLabel, ...substringMatch].slice(0, limit)
}

const EMOJI_GRAPHEME_RE = /^(?:\p{Extended_Pictographic}|[\u{1F1E6}-\u{1F1FF}]{2}|[0-9#*]\uFE0F?\u20E3)/u
const FALLBACK_EMOJI_SEQ_RE =
  /^(?:(?:\p{Extended_Pictographic}(?:\uFE0F|\p{Emoji_Modifier})?(?:\u200D\p{Extended_Pictographic}(?:\uFE0F|\p{Emoji_Modifier})?)*)|[\u{1F1E6}-\u{1F1FF}]{2}|[0-9#*]\uFE0F?\u20E3)+$/u

export function isJumboEmojiOnly(text: string): boolean {
  const trimmed = text.trim()
  if (!trimmed) return false

  if (typeof Intl !== 'undefined' && typeof Intl.Segmenter === 'function') {
    const segmenter = new Intl.Segmenter(undefined, { granularity: 'grapheme' })
    const segments: string[] = []
    for (const { segment } of segmenter.segment(trimmed)) {
      if (/^\s+$/.test(segment)) continue
      segments.push(segment)
      if (segments.length > 3) return false
    }
    return segments.length >= 1 && segments.length <= 3 && segments.every((s) => EMOJI_GRAPHEME_RE.test(s))
  }

  const compact = trimmed.replace(/\s+/g, '')
  if (!FALLBACK_EMOJI_SEQ_RE.test(compact)) return false
  const matches = compact.match(
    /(?:\p{Extended_Pictographic}(?:\uFE0F|\p{Emoji_Modifier})?(?:\u200D\p{Extended_Pictographic}(?:\uFE0F|\p{Emoji_Modifier})?)*)|[\u{1F1E6}-\u{1F1FF}]{2}|[0-9#*]\uFE0F?\u20E3/gu,
  )
  return Boolean(matches && matches.length >= 1 && matches.length <= 3)
}
