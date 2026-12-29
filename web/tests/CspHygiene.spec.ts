import { existsSync, readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, expect, it } from 'vitest'

const webRoot = resolve(import.meta.dirname, '..')

function assertNoInlineScriptsOrHandlers(relativePath: string) {
  const html = readFileSync(resolve(webRoot, relativePath), 'utf8')

  const scriptTags = [...html.matchAll(/<script\b([^>]*)>([\s\S]*?)<\/script>/gi)]
  for (const [, attrs = '', body = ''] of scriptTags) {
    expect(attrs, `${relativePath} contains an inline <script> without src`).toMatch(/\bsrc\s*=\s*["'][^"']+["']/i)
    expect(body.trim(), `${relativePath} contains non-empty inline <script> body`).toBe('')
  }

  expect(html, `${relativePath} contains an inline on*= HTML event handler`).not.toMatch(/\son[a-z]+\s*=/i)
}

describe('Main-app CSP HTML hygiene', () => {
  it('index.html has zero inline scripts or event handlers and loads external theme-init.js', () => {
    assertNoInlineScriptsOrHandlers('index.html')

    const indexHtml = readFileSync(resolve(webRoot, 'index.html'), 'utf8')
    expect(indexHtml).toContain('<script src="/theme-init.js"></script>')

    const themeInitPath = resolve(webRoot, 'public/theme-init.js')
    expect(existsSync(themeInitPath)).toBe(true)
    expect(readFileSync(themeInitPath, 'utf8')).toContain('meshstead.theme')
  })

  it('offline.html has zero inline scripts or event handlers and sw.js precaches offline.js', () => {
    assertNoInlineScriptsOrHandlers('public/offline.html')

    const offlineHtml = readFileSync(resolve(webRoot, 'public/offline.html'), 'utf8')
    expect(offlineHtml).toContain('<script src="/offline.js" defer></script>')

    const offlineJsPath = resolve(webRoot, 'public/offline.js')
    expect(existsSync(offlineJsPath)).toBe(true)
    expect(readFileSync(offlineJsPath, 'utf8')).toContain('retry-btn')

    const swJs = readFileSync(resolve(webRoot, 'public/sw.js'), 'utf8')
    expect(swJs).toContain("const SHELL_CACHE = 'meshstead-shell-v2'")
    expect(swJs).toContain("'/offline.js'")
  })
})
