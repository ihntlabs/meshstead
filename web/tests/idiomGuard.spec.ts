import { readdirSync, readFileSync } from 'node:fs'
import { join, relative, resolve } from 'node:path'
import { describe, expect, it } from 'vitest'

const srcDir = resolve(import.meta.dirname, '../src')
const featuresDir = join(srcDir, 'features')
const sharedUiDir = join(srcDir, 'shared/ui')

const RAW_TAILWIND_PALETTE_RE =
  /(?:^|\s|["'`])(?:[a-z-]+:)*(bg|text|border|ring|fill|stroke)-(slate|gray|zinc|neutral|stone|red|orange|amber|yellow|lime|green|emerald|teal|cyan|sky|blue|indigo|violet|purple|fuchsia|pink|rose|black|white)(?:-|\/|\b)/

const QUERY_CLIENT_IMPORT_RE = /from\s+['"]@\/shared\/query\/client['"]/

function walkFeatureFiles(dir: string): string[] {
  const results: string[] = []
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const fullPath = join(dir, entry.name)
    if (entry.isDirectory()) {
      results.push(...walkFeatureFiles(fullPath))
    } else if (/\.(vue|ts|tsx)$/.test(entry.name)) {
      results.push(fullPath)
    }
  }
  return results.sort()
}

function toSrcRelative(fullPath: string): string {
  return relative(srcDir, fullPath).replaceAll('\\', '/')
}

describe('frontend idiom guards (web/src/features/** & web/src/shared/ui/**)', () => {
  const featureFiles = walkFeatureFiles(featuresDir)
  const sharedUiFiles = walkFeatureFiles(sharedUiDir)

  it('regex catches raw Tailwind palette classes without false-positives on semantic tokens', () => {
    expect(RAW_TAILWIND_PALETTE_RE.test('class="bg-emerald-500"')).toBe(true)
    expect(RAW_TAILWIND_PALETTE_RE.test('dark:text-amber-400')).toBe(true)
    expect(RAW_TAILWIND_PALETTE_RE.test('bg-black/40 text-white/80')).toBe(true)

    expect(RAW_TAILWIND_PALETTE_RE.test('class="bg-primary/10"')).toBe(false)
    expect(RAW_TAILWIND_PALETTE_RE.test('text-destructive/80 border-border/50')).toBe(false)
    expect(RAW_TAILWIND_PALETTE_RE.test('bg-status-success text-muted-foreground')).toBe(false)
  })

  it('forbids raw Tailwind palette color utilities', () => {
    const offendingFiles: string[] = []
    for (const file of [...featureFiles, ...sharedUiFiles]) {
      const content = readFileSync(file, 'utf8')
      if (RAW_TAILWIND_PALETTE_RE.test(content)) {
        offendingFiles.push(toSrcRelative(file))
      }
    }

    expect(offendingFiles).toEqual([])
  })

  it('forbids direct imports of @/shared/query/client outside allowlisted store files', () => {
    const permanentAllowlist = new Set([
      // Sign-out cache clear runs outside component setup.
      'features/auth/store.ts',
      // SignalR hub invalidation runs inside the store outside component setup.
      'features/chat/store.ts',
    ])

    const offendingFiles: string[] = []

    for (const file of featureFiles) {
      const content = readFileSync(file, 'utf8')
      if (QUERY_CLIENT_IMPORT_RE.test(content)) {
        offendingFiles.push(toSrcRelative(file))
      }
    }

    const unexpected = offendingFiles.filter((f) => !permanentAllowlist.has(f))
    expect(unexpected).toEqual([])

    const stale = [...permanentAllowlist].filter((f) => !offendingFiles.includes(f))
    expect(stale).toEqual([])
  })

  it('forbids uncleaned setInterval() calls', () => {
    const offendingFiles: string[] = []
    for (const file of featureFiles) {
      const content = readFileSync(file, 'utf8')
      if (content.includes('setInterval(') && !content.includes('clearInterval(')) {
        offendingFiles.push(toSrcRelative(file))
      }
    }

    expect(offendingFiles).toEqual([])
  })
})
