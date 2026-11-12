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

type RenderEnv = { loadedImages?: ReadonlySet<string> }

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
  if (source.kind === 'same' || env.loadedImages?.has(src))
    return `<button type="button" class="md-image" data-view-image data-src="${esc(src)}" data-alt="${esc(alt)}" aria-label="${esc(alt ? `View image: ${alt}` : 'View image')}"><img src="${esc(src)}" alt="${esc(alt)}" loading="lazy" decoding="async" referrerpolicy="no-referrer"></button>`
  const from = source.host ? `Image from ${source.host}` : 'Image in this message'
  return (
    `<span class="md-remote-image">` +
    `<span class="md-remote-image-icon" aria-hidden="true"></span>` +
    `<span class="md-remote-image-text"><span class="md-remote-image-alt">${esc(alt || 'Image')}</span><span class="md-remote-image-host">${esc(from)}</span></span>` +
    `<button type="button" class="md-remote-image-load" data-load-image data-src="${esc(src)}">Tap to load</button>` +
    `</span>`
  )
}

// Set only for the duration of one sanitize call (it is synchronous): the images the reader has asked for.
let allowedImages: ReadonlySet<string> = new Set()

DOMPurify.addHook('afterSanitizeAttributes', (node) => {
  if (node.tagName === 'A') {
    node.setAttribute('target', '_blank')
    node.setAttribute('rel', 'noopener noreferrer')
  }
  // Belt and braces: whatever produced it, an <img> reaching off-site without a tap loses its address.
  if (node.tagName === 'IMG') {
    node.removeAttribute('srcset')
    const src = node.getAttribute('src') ?? ''
    if (classifyImageSource(src).kind !== 'same' && !allowedImages.has(src)) node.removeAttribute('src')
  }
})

/** `loadedImages`: remote image addresses the reader tapped to load; every other remote image stays a card. */
export function renderMarkdown(text: string, loadedImages: ReadonlySet<string> = new Set()): string {
  const env: RenderEnv = { loadedImages }
  allowedImages = loadedImages
  try {
    return DOMPurify.sanitize(md.render(text, env), { USE_PROFILES: { html: true } })
  } finally {
    allowedImages = new Set()
  }
}
