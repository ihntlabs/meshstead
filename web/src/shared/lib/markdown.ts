import DOMPurify from 'dompurify'
import hljs from 'highlight.js/lib/core'
import bash from 'highlight.js/lib/languages/bash'
import csharp from 'highlight.js/lib/languages/csharp'
import css from 'highlight.js/lib/languages/css'
import javascript from 'highlight.js/lib/languages/javascript'
import json from 'highlight.js/lib/languages/json'
import markdownLang from 'highlight.js/lib/languages/markdown'
import python from 'highlight.js/lib/languages/python'
import sql from 'highlight.js/lib/languages/sql'
import typescript from 'highlight.js/lib/languages/typescript'
import xml from 'highlight.js/lib/languages/xml'
import yaml from 'highlight.js/lib/languages/yaml'
import MarkdownIt from 'markdown-it'

for (const [name, lang] of Object.entries({ bash, csharp, css, javascript, json, markdown: markdownLang, python, sql, typescript, xml, yaml }))
  hljs.registerLanguage(name, lang)
hljs.registerAliases(['sh', 'shell', 'zsh'], { languageName: 'bash' })
hljs.registerAliases(['cs', 'c#'], { languageName: 'csharp' })
hljs.registerAliases(['ts', 'vue'], { languageName: 'typescript' })
hljs.registerAliases(['js'], { languageName: 'javascript' })
hljs.registerAliases(['html'], { languageName: 'xml' })
hljs.registerAliases(['yml'], { languageName: 'yaml' })

// Raw HTML in a message is never markup: html:false escapes it, and DOMPurify cleans what remains.
const md = new MarkdownIt({
  html: false,
  linkify: true,
  breaks: true,
  typographer: true,
  highlight(code, lang) {
    if (lang && hljs.getLanguage(lang)) return hljs.highlight(code, { language: lang, ignoreIllegals: true }).value
    return ''
  },
})

// --- Invisible characters ----------------------------------------------------------------------
// Unicode Tag characters, zero-width characters and bidi controls render as nothing (or reorder what
// does render), so they can smuggle instructions or disguise a link. Stripped from addresses; shown
// as a visible marker in text.
const INVISIBLE = '\u{E0000}-\u{E007F}\u200B-\u200F\u2060-\u2064\u202A-\u202E\u2066-\u2069'
const INVISIBLE_ANY = new RegExp(`[${INVISIBLE}]`, 'gu')
// The same characters percent-encoded as UTF-8, as they appear in a normalized href.
const INVISIBLE_ENCODED = /%F3%A0%8[01]%[89AB][0-9A-F]|%E2%80%8[B-F]|%E2%81%A[0-4]|%E2%80%A[A-E]|%E2%81%A[6-9]/gi
// Text is scanned for runs, letting two legitimate uses through: emoji joined by a zero-width joiner
// (a family emoji) and the tag sequence that spells a subdivision flag (Scotland's).
const INVISIBLE_RUNS = new RegExp(
  `(\u{1F3F4}[\u{E0061}-\u{E007A}]{1,7}\u{E007F})|(\\p{Extended_Pictographic}(?:\\uFE0F|\\p{Emoji_Modifier})?\\u200D(?=\\p{Extended_Pictographic}))|([${INVISIBLE}]+)`,
  'gu',
)

export function stripInvisible(value: string): string {
  return value.replace(INVISIBLE_ANY, '').replace(INVISIBLE_ENCODED, '')
}

const codePoint = (c: string) => `U+${c.codePointAt(0)!.toString(16).toUpperCase().padStart(4, '0')}`

/** One marker per run: "⟦U+200B⟧", "⟦U+200B U+200C⟧", or "⟦U+E0069 … 6 hidden⟧" for longer runs. */
function invisibleMarker(run: string): HTMLElement {
  const chars = [...run]
  const marker = document.createElement('span')
  marker.className = 'md-invisible'
  marker.textContent = chars.length <= 2 ? `⟦${chars.map(codePoint).join(' ')}⟧` : `⟦${codePoint(chars[0]!)} … ${chars.length} hidden⟧`
  // Tag characters mirror printable ASCII: say what they spell.
  const tags = chars.every((c) => c.codePointAt(0)! >= 0xe0020 && c.codePointAt(0)! <= 0xe007e)
  const spelled = tags ? ` that read "${chars.map((c) => String.fromCharCode(c.codePointAt(0)! - 0xe0000)).join('')}"` : ''
  marker.title = `${chars.length === 1 ? 'A hidden character' : `${chars.length} hidden characters`}${spelled}: ${chars.map(codePoint).join(' ')}`
  return marker
}

/** Marks invisible runs in text nodes and strips them from every attribute. */
function exposeInvisible(root: DocumentFragment) {
  for (const el of root.querySelectorAll('*'))
    for (const attr of [...el.attributes]) {
      const clean = stripInvisible(attr.value)
      if (clean !== attr.value) el.setAttribute(attr.name, clean)
    }
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT)
  const texts: Text[] = []
  while (walker.nextNode()) texts.push(walker.currentNode as Text)
  for (const node of texts) {
    const value = node.data
    // matchAll copies the regex's lastIndex, so the shared regex is never test()ed first.
    const parts: (string | HTMLElement)[] = []
    let last = 0
    for (const m of value.matchAll(INVISIBLE_RUNS)) {
      if (!m[3]) continue // an emoji joiner or a flag: left as it is
      parts.push(value.slice(last, m.index), invisibleMarker(m[3]))
      last = m.index! + m[0].length
    }
    if (!parts.length) continue
    parts.push(value.slice(last))
    node.replaceWith(...parts.filter((p) => p !== ''))
  }
}

// Addresses lose invisible characters before markdown-it percent-encodes them (links and images alike).
const normalizeLink = md.normalizeLink.bind(md)
md.normalizeLink = (url) => stripInvisible(normalizeLink(stripInvisible(url)))

// --- Links -----------------------------------------------------------------------------------------
const UUID_PATTERN = '[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}'
const INTERNAL_SPA_ROUTE_RE = new RegExp(`^\\/(?:apps|boards|lists)(?:\\/${UUID_PATTERN})?$`, 'i')
const INTERNAL_SPA_ROOM_RE = new RegExp(`^\\/rooms\\/${UUID_PATTERN}(?:\\/threads\\/${UUID_PATTERN})?$`, 'i')
const BARE_INTERNAL_PATH_RE = new RegExp(
  `(^|[\\s([<"'])(\\/(?:(?:apps|boards|lists)\\/${UUID_PATTERN}|rooms\\/${UUID_PATTERN}(?:\\/threads\\/${UUID_PATTERN})?))(?=$|[\\s)\\]>.,;:!"']|\\?(?=$|[\\s)\\]>]))`,
  'gi',
)
function hasControlChars(value: string): boolean {
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i)
    if (code <= 0x1f || code === 0x7f) return true
  }
  return false
}

/** Allowlist for clean root-relative internal SPA paths (no query, hash, backslash, @, whitespace, or /admin/*). */
export function isInternalSpaPath(href: string): boolean {
  if (typeof href !== 'string' || !href.startsWith('/') || href.startsWith('//')) return false
  if (hasControlChars(href) || /[\s?#\\@]/.test(href)) return false
  if (stripInvisible(href) !== href) return false
  return INTERNAL_SPA_ROUTE_RE.test(href) || INTERNAL_SPA_ROOM_RE.test(href)
}

/** Only https:, mailto:, and allowlisted internal SPA paths stay links; anything else is text. */
export function isAllowedHref(href: string): boolean {
  if (isInternalSpaPath(href)) return true
  try {
    const { protocol } = new URL(href)
    return protocol === 'https:' || protocol === 'mailto:'
  } catch {
    return false
  }
}

const LINK_REL = 'noopener noreferrer nofollow'
const hostOf = (url: string) => {
  try {
    return new URL(url).host.toLowerCase().replace(/^www\./, '')
  } catch {
    return null
  }
}

/** The host a link's visible text names, if the text is itself a URL or a bare domain ("paypal.com/login"). */
function hostNamedBy(text: string): string | null {
  const t = text.trim()
  if (/\s/.test(t) || !t) return null
  if (/^[a-z][a-z\d+.-]*:\/\//i.test(t)) return hostOf(t)
  if (/^(?:[a-z\d](?:[a-z\d-]*[a-z\d])?\.)+[a-z]{2,}(?::\d+)?(?:[/?#]\S*)?$/i.test(t)) return hostOf(`https://${t}`)
  return null
}

md.renderer.rules.link_open = (tokens, idx, options, _env, self) => {
  const token = tokens[idx]!
  const href = String(token.attrGet('href') ?? '')
  let close = -1
  for (let i = idx + 1, depth = 0; i < tokens.length; i++) {
    const type = tokens[i]!.type
    if (type === 'link_open') depth++
    else if (type === 'link_close' && depth-- === 0) {
      close = i
      break
    }
  }
  const closer = close >= 0 ? tokens[close]! : null
  if (!isAllowedHref(href)) {
    if (closer) closer.meta = { ...closer.meta, drop: true }
    return ''
  }
  if (isInternalSpaPath(href)) {
    token.attrSet('data-internal-href', href)
    return self.renderToken(tokens, idx, options)
  }
  // Link text that reads as one address but goes to another: say where it really goes.
  const text = tokens.slice(idx + 1, close < 0 ? undefined : close).map((t) => (t.type === 'text' || t.type === 'code_inline' ? t.content : '')).join('')
  const named = hostNamedBy(stripInvisible(text))
  const real = hostOf(href)
  if (closer && named && real && named !== real) closer.meta = { ...closer.meta, realHost: new URL(href).host }
  token.attrSet('target', '_blank')
  token.attrSet('rel', LINK_REL)
  return self.renderToken(tokens, idx, options)
}

md.renderer.rules.link_close = (tokens, idx, options, _env, self) => {
  const meta = tokens[idx]!.meta as { drop?: boolean; realHost?: string } | null
  if (meta?.drop) return ''
  const realHost = meta?.realHost ? `<span class="md-link-host">goes to ${md.utils.escapeHtml(meta.realHost)}</span>` : ''
  return self.renderToken(tokens, idx, options) + realHost
}

/**
 * Where an image's address points, for deciding whether showing it would make the browser reach out.
 * `same`: this site. `remote`: another http(s) host, or a data: image — shown only after a tap.
 * `refused`: any other scheme, never shown.
 */
type ImageSource = { kind: 'same' } | { kind: 'remote'; host: string } | { kind: 'refused' }

export function classifyImageSource(src: string): ImageSource {
  let url: URL
  try {
    url = new URL(src, location.href)
  } catch {
    return { kind: 'refused' }
  }
  if (url.protocol === 'data:') return { kind: 'remote', host: '' }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') return { kind: 'refused' }
  return url.origin === location.origin ? { kind: 'same' } : { kind: 'remote', host: url.host }
}

type RenderEnv = { loadedImages?: ReadonlySet<string>; allowKlipyGifs?: boolean }

export function isTrustedKlipyGif(src: string): boolean {
  try {
    const url = new URL(src)
    if (url.protocol !== 'https:') return false
    const host = url.hostname.toLowerCase()
    return host === 'klipy.com' || host.endsWith('.klipy.com')
  } catch {
    return false
  }
}

// A remote image is a card until the reader taps "Tap to load": an <img> pointing elsewhere would be
// fetched by itself, and its address can carry anything the agent was steered into writing there.
md.renderer.rules.image = (tokens, idx, _options, rawEnv) => {
  const env = (rawEnv ?? {}) as RenderEnv
  const token = tokens[idx]!
  const src = String(token.attrGet('src') ?? '')
  const alt = String(token.children?.length ? md.renderer.renderInlineAsText(token.children, md.options, env) : token.content)
  const esc = md.utils.escapeHtml
  const source = classifyImageSource(src)
  if (source.kind === 'refused') return esc(alt)
  if (source.kind === 'same' || env.loadedImages?.has(src) || (env.allowKlipyGifs && isTrustedKlipyGif(src)))
    return `<button type="button" class="md-image" data-view-image data-src="${esc(src)}" data-alt="${esc(alt)}" aria-label="${esc(alt ? `View image: ${alt}` : 'View image')}"><img src="${esc(src)}" alt="${esc(alt)}" loading="lazy" decoding="async" referrerpolicy="no-referrer"></button>`
  const from = source.host ? `Image from ${source.host}` : 'Message image'
  return (
    `<span class="md-remote-image">` +
    `<span class="md-remote-image-icon" aria-hidden="true"></span>` +
    `<span class="md-remote-image-text"><span class="md-remote-image-alt">${esc(alt || 'Image')}</span><span class="md-remote-image-host">${esc(from)}</span></span>` +
    `<button type="button" class="md-remote-image-load" data-load-image data-src="${esc(src)}">Click to load</button>` +
    `</span>`
  )
}

// Set only for the duration of one sanitize call (it is synchronous): the images the reader has asked for.
let allowedImages: ReadonlySet<string> = new Set()
let allowKlipyInSanitize = false

DOMPurify.addHook('afterSanitizeAttributes', (node) => {
  // Belt and braces for links: keep only https:, mailto:, or allowlisted internal SPA paths.
  if (node.tagName === 'A') {
    const href = stripInvisible(node.getAttribute('href') ?? '')
    if (isInternalSpaPath(href)) {
      node.setAttribute('href', href)
      node.setAttribute('data-internal-href', href)
      node.removeAttribute('target')
      node.removeAttribute('rel')
    } else {
      node.removeAttribute('data-internal-href')
      if (isAllowedHref(href)) node.setAttribute('href', href)
      else node.removeAttribute('href')
      node.setAttribute('target', '_blank')
      node.setAttribute('rel', LINK_REL)
    }
  }
  // Belt and braces: whatever produced it, an <img> reaching off-site without a tap loses its address.
  if (node.tagName === 'IMG') {
    node.removeAttribute('srcset')
    const src = node.getAttribute('src') ?? ''
    if (classifyImageSource(src).kind !== 'same' && !allowedImages.has(src) && !(allowKlipyInSanitize && isTrustedKlipyGif(src)))
      node.removeAttribute('src')
  }
})

/** Auto-linkifies bare UUID-bearing internal SPA paths in text nodes, skipping code blocks and links. */
function linkifyInternalPaths(root: DocumentFragment) {
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT)
  const texts: Text[] = []
  while (walker.nextNode()) {
    const node = walker.currentNode as Text
    if (node.parentElement?.closest('code, pre, a')) continue
    texts.push(node)
  }
  for (const node of texts) {
    const value = node.data
    const parts: (string | HTMLElement)[] = []
    let last = 0
    for (const m of value.matchAll(BARE_INTERNAL_PATH_RE)) {
      const lead = m[1] ?? ''
      const path = m[2]!
      if (!isInternalSpaPath(path)) continue
      const pathStart = m.index! + lead.length
      if (pathStart > last) parts.push(value.slice(last, pathStart))
      const a = document.createElement('a')
      a.setAttribute('href', path)
      a.setAttribute('data-internal-href', path)
      a.textContent = path
      parts.push(a)
      last = pathStart + path.length
    }
    if (!parts.length) continue
    if (last < value.length) parts.push(value.slice(last))
    node.replaceWith(...parts)
  }
}

/** Highlights `@mention` tokens in plain text nodes, skipping code blocks and links. */
function highlightMentions(root: DocumentFragment, mentionNames: readonly string[] = []) {
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT)
  const texts: Text[] = []
  while (walker.nextNode()) {
    const node = walker.currentNode as Text
    if (node.parentElement?.closest('code, pre, a')) continue
    texts.push(node)
  }
  const names = [...new Set(mentionNames.map((n) => n.trim()).filter(Boolean))]
    .sort((a, b) => b.length - a.length)
    .map((n) => n.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'))
  const tokenPattern = names.length ? `(?:${names.join('|')}|[\\w-]+)` : '[\\w-]+'
  const mentionRe = new RegExp(`(^|[\\s(])(@${tokenPattern})(?![\\w-])`, 'gi')
  for (const node of texts) {
    const value = node.data
    const parts: (string | HTMLElement)[] = []
    let last = 0
    for (const m of value.matchAll(mentionRe)) {
      const lead = m[1] ?? ''
      const token = m[2]!
      const tokenStart = m.index! + lead.length
      if (tokenStart > last) parts.push(value.slice(last, tokenStart))
      const span = document.createElement('span')
      span.className = 'md-mention'
      span.textContent = token
      parts.push(span)
      last = tokenStart + token.length
    }
    if (!parts.length) continue
    if (last < value.length) parts.push(value.slice(last))
    node.replaceWith(...parts)
  }
}

function wrapCodeBlocks(root: DocumentFragment) {
  for (const pre of [...root.querySelectorAll('pre')]) {
    const code = pre.querySelector('code')
    const langClass = [...(code?.classList ?? [])].find((c) => c.startsWith('language-'))
    const lang = langClass ? langClass.slice('language-'.length) : ''
    const wrap = document.createElement('div')
    wrap.className = 'md-code-wrap'
    const bar = document.createElement('div')
    bar.className = 'md-code-bar'
    const langEl = document.createElement('span')
    langEl.className = 'md-code-lang'
    langEl.textContent = lang
    const btn = document.createElement('button')
    btn.type = 'button'
    btn.className = 'md-code-copy'
    btn.setAttribute('data-copy-code', '')
    btn.setAttribute('aria-label', 'Copy code')
    btn.textContent = 'Copy'
    bar.append(langEl, btn)
    pre.replaceWith(wrap)
    wrap.append(bar, pre)
  }
}

/** `loadedImages`: remote image addresses the reader tapped to load; every other remote image stays a card. */
export function renderMarkdown(
  text: string,
  loadedImages: ReadonlySet<string> = new Set(),
  mentionNames: readonly string[] = [],
  allowKlipyGifs = false,
  options?: { codeCopy?: boolean },
): string {
  const env: RenderEnv = { loadedImages, allowKlipyGifs }
  allowedImages = loadedImages
  allowKlipyInSanitize = allowKlipyGifs
  try {
    const fragment = DOMPurify.sanitize(md.render(text, env), { USE_PROFILES: { html: true }, RETURN_DOM_FRAGMENT: true })
    exposeInvisible(fragment)
    linkifyInternalPaths(fragment)
    highlightMentions(fragment, mentionNames)
    if (options?.codeCopy) wrapCodeBlocks(fragment)
    const out = document.createElement('div')
    out.append(fragment)
    return out.innerHTML
  } finally {
    allowedImages = new Set()
    allowKlipyInSanitize = false
  }
}
