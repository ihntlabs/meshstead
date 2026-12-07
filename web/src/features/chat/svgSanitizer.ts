const BLOCKED_ELEMENTS = new Set([
  'script',
  'foreignobject',
  'iframe',
  'object',
  'embed',
  'applet',
  'audio',
  'video',
  'source',
  'link',
  'meta',
  'base',
  'form',
  'input',
  'button',
  'textarea',
  'select',
])

const REF_ATTRIBUTES = new Set(['href', 'xlink:href', 'src', 'action', 'formaction'])

function startsLikeSvg(raw: string): boolean {
  let s = raw.replace(/^\uFEFF/, '').trimStart()
  while (s.length > 0) {
    if (s.startsWith('<?')) {
      const end = s.indexOf('?>')
      if (end < 0) return false
      s = s.slice(end + 2).trimStart()
      continue
    }
    if (s.startsWith('<!--')) {
      const end = s.indexOf('-->')
      if (end < 0) return false
      s = s.slice(end + 3).trimStart()
      continue
    }
    if (/^<!doctype\b/i.test(s)) {
      const end = s.indexOf('>')
      if (end < 0) return false
      s = s.slice(end + 1).trimStart()
      continue
    }
    break
  }
  return /^<svg(?=[\s>/])/i.test(s)
}

function hasUnsafeCssUrl(value: string): boolean {
  const urlMatches = value.matchAll(/url\(\s*(['"]?)([^)'"]*)\1\s*\)/gi)
  for (const match of urlMatches) {
    const target = (match[2] ?? '').trim()
    if (!target.startsWith('#')) return true
  }
  return /expression\s*\(|javascript\s*:/i.test(value)
}

function sanitizeStyleText(css: string): string {
  let cleaned = css.replace(/@import\b[^;]*;?/gi, '')
  cleaned = cleaned.replace(/url\(\s*(['"]?)([^)'"]*)\1\s*\)/gi, (full, _q, target: string) =>
    target.trim().startsWith('#') ? full : 'none',
  )
  return cleaned.trim()
}

const HTML_ENTITIES: Record<string, string> = {
  nbsp: '&#160;',
  deg: '&#176;',
  middot: '&#183;',
  ndash: '&#8211;',
  mdash: '&#8212;',
  copy: '&#169;',
  times: '&#215;',
}

function normalizeXmlEntities(raw: string): string {
  return raw
    .replace(/&([a-z]+);/gi, (full, name: string) => HTML_ENTITIES[name.toLowerCase()] ?? full)
    .replace(/&(?!amp;|lt;|gt;|quot;|apos;|#\d+;|#x[0-9a-f]+;)/gi, '&amp;')
}

/**
 * Parses and sanitizes an SVG document for safe `<img>` blob rendering.
 * Returns `null` for non-SVG text, malformed XML, or empty input.
 */
export function sanitizeSvg(raw: string): string | null {
  if (!raw || !startsLikeSvg(raw)) return null
  if (typeof DOMParser === 'undefined' || typeof XMLSerializer === 'undefined') return null

  const normalized = normalizeXmlEntities(raw.replace(/^\uFEFF/, '').trim())
  const doc = new DOMParser().parseFromString(normalized, 'image/svg+xml')
  if (doc.getElementsByTagName('parsererror').length > 0) return null

  const root = doc.documentElement
  if (!root || root.localName.toLowerCase() !== 'svg') return null

  const all = [root, ...Array.from(root.getElementsByTagName('*'))]
  for (const el of all) {
    if (!el.parentNode && el !== root) continue
    const tag = el.localName.toLowerCase()

    if (BLOCKED_ELEMENTS.has(tag)) {
      el.parentNode?.removeChild(el)
      continue
    }

    if (tag === 'style') {
      const rawCss = el.textContent ?? ''
      const sanitizedCss = sanitizeStyleText(rawCss)
      if (!sanitizedCss || /expression\s*\(|javascript\s*:/i.test(sanitizedCss)) {
        el.parentNode?.removeChild(el)
        continue
      }
      el.textContent = sanitizedCss
    }

    for (const attr of Array.from(el.attributes)) {
      const name = attr.name.toLowerCase()
      const value = attr.value

      if (name.startsWith('on')) {
        el.removeAttribute(attr.name)
        continue
      }

      if (REF_ATTRIBUTES.has(name) || name.endsWith(':href')) {
        if (!value.trim().startsWith('#')) {
          el.removeAttribute(attr.name)
        }
        continue
      }

      if (name === 'style' || /url\s*\(/i.test(value)) {
        if (hasUnsafeCssUrl(value)) {
          el.removeAttribute(attr.name)
        }
      }
    }
  }

  if (!root.getAttribute('xmlns')) {
    root.setAttribute('xmlns', 'http://www.w3.org/2000/svg')
  }

  return new XMLSerializer().serializeToString(root)
}
