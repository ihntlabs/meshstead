/**
 * What an approval card shows of a call's arguments. Everything it shows is text (never HTML), and every character that would
 * reorder, hide or break what is shown (bidi controls, zero-width and other format characters, line and paragraph separators,
 * control characters other than tab and line breaks, and a carriage return that is not part of CR LF) is written out as a
 * visible `\uXXXX`. By design this also writes out characters ordinary text uses: a zero-width joiner (so an emoji family
 * shows as its parts), a zero-width non-joiner (Persian, Indic scripts) and a soft hyphen. On an approval card, seeing exactly
 * what was sent is worth more than how it looks.
 */

// Format (Cf), line separator (Zl), paragraph separator (Zp), and control characters other than tab, LF and CR.
const INVISIBLE = /[\p{Cf}\p{Zl}\p{Zp}\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F-\u009F]/gu

/** `text` with every invisible or reordering character written out as `\uXXXX` (or `\u{XXXXX}` beyond the BMP). */
export function visible(text: string): string {
  return text
    .replace(INVISIBLE, (c) => {
      const code = c.codePointAt(0)!
      const hex = code.toString(16).toUpperCase()
      return code > 0xffff ? `\\u{${hex}}` : `\\u${hex.padStart(4, '0')}`
    })
    // A lone CR counts as a line (as the server counts it) but a browser lays it out as a space: written out, it can't hide one.
    .replace(/\r(?!\n)/g, '\\u000D')
}

/** The tools whose reason is the dangers, a blank line, and the whole of what will run or be written (the server's CommandRun.Need). */
const SHOWS_WHAT_RUNS = new Set(['terminal', 'execute_code', 'write_file'])

/**
 * A card's reason as it is drawn: what to be warned of, and the whole of what will run or be written, made visible, as words and the
 * white space between them (odd places), so a line breaks between words and an option stays in one piece. Any other card's reason is
 * prose, with nothing shown apart from it.
 */
export function reasonParts(tool: string, reason: string): { lead: string; shown: string[] | null } {
  const at = SHOWS_WHAT_RUNS.has(tool) ? reason.indexOf('\n\n') : -1
  if (at < 0) return { lead: reason, shown: null }
  return { lead: reason.slice(0, at), shown: visible(reason.slice(at + 2)).split(/(\s+)/) }
}

/** The generic arguments block: pretty-printed JSON (or the text as sent when it is not JSON), made visible. */
export function prettyArguments(args: string): string {
  try {
    return visible(JSON.stringify(JSON.parse(args), null, 2))
  } catch {
    return visible(args)
  }
}

/**
 * How much there is to read, as the server's card line says it: `4,812 characters, 38 lines`. Characters are code points; lines
 * are what a line break (CR LF, CR or LF) separates, none for empty text.
 */
export function textSize(text: string): string {
  const chars = [...text].length
  const lines = text.length === 0 ? 0 : text.split(/\r\n|\r|\n/).length
  const n = (count: number, one: string) => `${count.toLocaleString('en-US')} ${count === 1 ? one : `${one}s`}`
  return `${n(chars, 'character')}, ${n(lines, 'line')}`
}

/** The skill_manage arguments a person must read, in the order the card shows them, with their headings. */
const SKILL_TEXTS: [field: string, label: string][] = [
  ['body', 'Steps'],
  ['find', 'Text it replaces'],
  ['replace', 'New text'],
  ['content', 'File content'],
  ['note', 'Note for this conversation'],
]

export type ShownText = { field: string; label: string; size: string; text: string }

/**
 * A skill_manage card's arguments as a person reads them: its long text fields as text with their sizes, and the rest (action,
 * name, description, path, anything else) as pretty JSON, so that nothing sent is left out. Null when the arguments are not a
 * JSON object, or hold none of those fields as text: the card then shows the generic block.
 */
export function skillArguments(args: string): { rest: string | null; texts: ShownText[] } | null {
  let parsed: unknown
  try {
    parsed = JSON.parse(args)
  } catch {
    return null
  }
  if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) return null
  const rest: Record<string, unknown> = { ...(parsed as Record<string, unknown>) }
  const texts: ShownText[] = []
  for (const [field, label] of SKILL_TEXTS) {
    const value = rest[field]
    if (typeof value !== 'string') continue
    texts.push({ field, label, size: textSize(value), text: visible(value) })
    delete rest[field]
  }
  if (texts.length === 0) return null
  return { rest: Object.keys(rest).length > 0 ? visible(JSON.stringify(rest, null, 2)) : null, texts }
}

export type MailPreview = {
  account: string | null
  to: string
  cc: string | null
  subject: string
  body: string
  bodySize: string
}

/**
 * Structured plain-text email preview for `mail_send` and `mail_draft` approval cards. Every field is passed
 * through `visible()` so invisible/reordering Unicode characters are exposed rather than hidden.
 */
export function mailArguments(args: string): MailPreview | null {
  let parsed: unknown
  try {
    parsed = JSON.parse(args)
  } catch {
    return null
  }
  if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) return null
  const obj = parsed as Record<string, unknown>

  const toArr = Array.isArray(obj.to) ? obj.to.filter((x): x is string => typeof x === 'string') : []
  const subject = typeof obj.subject === 'string' ? obj.subject : null
  const body = typeof obj.body === 'string' ? obj.body : null
  if (toArr.length === 0 || subject === null || body === null) return null

  const ccArr = Array.isArray(obj.cc) ? obj.cc.filter((x): x is string => typeof x === 'string') : []
  const account = typeof obj.account === 'string' && obj.account.trim() ? visible(obj.account.trim()) : null
  return {
    account,
    to: visible(toArr.join(', ')),
    cc: ccArr.length > 0 ? visible(ccArr.join(', ')) : null,
    subject: visible(subject),
    body: visible(body),
    bodySize: textSize(body),
  }
}
