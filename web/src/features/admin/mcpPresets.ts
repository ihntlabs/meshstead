const SECRET_ENV_WORDS = new Set([
  'SECRET', 'SECRETS', 'TOKEN', 'TOKENS', 'KEY', 'KEYS', 'PASSWORD', 'PASSWD', 'PASS',
  'AUTH', 'CREDENTIAL', 'CREDENTIALS', 'PAT', 'JWT', 'COOKIE', 'COOKIES',
  'PRIVATE', 'SIGNING', 'BEARER', 'APIKEY',
])

export function looksLikeSecretEnvKey(key: string): boolean {
  if (!key.trim()) return false
  return key
    .trim()
    .toUpperCase()
    .split('_')
    .some((part) => SECRET_ENV_WORDS.has(part))
}

/** Splits CLI args on whitespace or newlines while preserving single- or double-quoted tokens. */
export function parseMcpArgs(raw: string): string[] {
  const args: string[] = []
  let current = ''
  let quote: '"' | "'" | null = null
  let inToken = false

  for (let i = 0; i < raw.length; i++) {
    const ch = raw[i]
    if (quote) {
      if (ch === '\\' && quote === '"' && i + 1 < raw.length && (raw[i + 1] === '"' || raw[i + 1] === '\\')) {
        current += raw[++i]
      } else if (ch === quote) {
        quote = null
      } else {
        current += ch
      }
      continue
    }
    if (ch === '"' || ch === "'") {
      quote = ch
      inToken = true
    } else if (/\s/.test(ch)) {
      if (inToken) {
        args.push(current)
        current = ''
        inToken = false
      }
    } else {
      current += ch
      inToken = true
    }
  }
  if (inToken) args.push(current)
  return args
}

export function formatMcpArgs(args: readonly string[] | undefined): string {
  if (!args?.length) return ''
  return args.map((a) => (/\s/.test(a) || a === '' ? JSON.stringify(a) : a)).join('\n')
}

export type McpPreset = {
  id: string
  label: string
  badge: string
  transport: 'http' | 'stdio'
  slug: string
  name: string
  url: string
  authKind: 'none' | 'bearer' | 'header'
  authHeaderName?: string
  command?: string
  args?: string[]
  envKeys?: string[]
  description: string
}

export const mcpPresets: McpPreset[] = [
  {
    id: 'mslearn',
    label: 'Microsoft Learn',
    badge: 'No key',
    transport: 'http',
    slug: 'mslearn',
    name: 'Microsoft Learn',
    url: 'https://learn.microsoft.com/api/mcp',
    authKind: 'none',
    description: 'Official Microsoft & .NET docs. Ready to connect with zero setup.',
  },
  {
    id: 'context7',
    label: 'Context7 Docs',
    badge: 'API key',
    transport: 'http',
    slug: 'context7',
    name: 'Context7',
    url: 'https://mcp.context7.com/mcp',
    authKind: 'bearer',
    description: 'Up-to-date library documentation and code examples.',
  },
  {
    id: 'remote',
    label: 'Custom remote',
    badge: 'HTTPS',
    transport: 'http',
    slug: '',
    name: '',
    url: '',
    authKind: 'bearer',
    description: 'Any hosted Streamable HTTP MCP endpoint (Linear, GitHub MCP, Notion, Cloudflare, etc.).',
  },
  {
    id: 'local',
    label: 'Local / LAN container',
    badge: 'LAN',
    transport: 'http',
    slug: '',
    name: '',
    url: 'http://',
    authKind: 'none',
    description: 'Self-hosted HTTP MCP container on your LAN.',
  },
  {
    id: 'everything',
    label: 'MCP Everything (demo)',
    badge: 'No key',
    transport: 'stdio',
    slug: 'everything',
    name: 'MCP Everything',
    url: '',
    authKind: 'none',
    command: 'npx',
    args: ['-y', '@modelcontextprotocol/server-everything'],
    description: 'Reference MCP demo server running inside an isolated microVM sandbox.',
  },
  {
    id: 'playwright',
    label: 'Playwright Browser',
    badge: 'Browser',
    transport: 'stdio',
    slug: 'playwright',
    name: 'Playwright Browser',
    url: '',
    authKind: 'none',
    command: 'npx',
    args: ['-y', '@playwright/mcp@latest'],
    description: 'Headless browser automation running inside an isolated microVM sandbox.',
  },
  {
    id: 'custom_stdio',
    label: 'Custom npx / uvx',
    badge: 'Command',
    transport: 'stdio',
    slug: '',
    name: '',
    url: '',
    authKind: 'none',
    command: 'npx',
    args: ['-y', ''],
    description: 'Run any community stdio MCP package safely inside an isolated microVM sandbox.',
  },
]

const MAX_SLUG_LEN = 20

/**
 * Derives a valid MCP slug (`^[a-z][a-z0-9_]{1,19}$`) from a display name, avoiding collisions with existing servers.
 */
export function slugifyMcpName(name: string, existingSlugs: string[] = []): string {
  let clean = name
    .trim()
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '_')
    .replace(/^_+|_+$/g, '')

  if (!clean) return ''
  if (/^[0-9]/.test(clean)) clean = `s_${clean}`
  if (clean.length < 2) clean = `${clean}_1`

  const base = clean.slice(0, MAX_SLUG_LEN).replace(/_+$/g, '') || 'mcp'
  const taken = new Set(existingSlugs.map((s) => s.toLowerCase()))
  if (!taken.has(base)) return base

  for (let i = 2; i < 1000; i += 1) {
    const suffix = `_${i}`
    const stem = base.slice(0, MAX_SLUG_LEN - suffix.length).replace(/_+$/g, '') || 'm'
    const candidate = `${stem}${suffix}`
    if (!taken.has(candidate)) return candidate
  }
  return base
}

export type ParsedMcpSnippet =
  | {
      ok: true
      transport: 'stdio'
      name: string
      command: string
      args: string[]
      env: Array<{ key: string; value: string }>
    }
  | {
      ok: true
      transport: 'http'
      name: string
      url: string
      authKind: 'none' | 'bearer' | 'header'
      authHeaderName?: string
      secret?: string
    }
  | {
      ok: false
      error: string
    }

function titleFromKey(key: string): string {
  return key
    .replace(/[-_]+/g, ' ')
    .replace(/\b\w/g, (ch) => ch.toUpperCase())
    .trim()
}

/**
 * Parses a pasted Claude Desktop / Cursor `mcpServers` JSON snippet or single server object
 * into structured form fields for IntegrationsPage.
 */
export function parseMcpJsonSnippet(raw: string): ParsedMcpSnippet {
  let parsed: unknown
  try {
    parsed = JSON.parse(raw)
  } catch {
    return { ok: false, error: 'Enter valid JSON (for example, an mcpServers snippet from a README).' }
  }

  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed))
    return { ok: false, error: 'Expected a JSON object.' }

  const obj = parsed as Record<string, unknown>
  let name = ''
  let target: Record<string, unknown> = obj

  if (obj.mcpServers && typeof obj.mcpServers === 'object' && !Array.isArray(obj.mcpServers)) {
    const entries = Object.entries(obj.mcpServers as Record<string, unknown>)
    if (entries.length === 0)
      return { ok: false, error: 'mcpServers contains no server entries.' }
    const [firstKey, firstVal] = entries[0]!
    if (!firstVal || typeof firstVal !== 'object' || Array.isArray(firstVal))
      return { ok: false, error: `Server "${firstKey}" must be a JSON object.` }
    name = titleFromKey(firstKey)
    target = firstVal as Record<string, unknown>
  } else if (typeof obj.name === 'string') {
    name = obj.name.trim()
  }

  if (typeof target.command === 'string' && target.command.trim() !== '') {
    const args = Array.isArray(target.args) ? target.args.filter((a): a is string => typeof a === 'string') : []
    const env: Array<{ key: string; value: string }> = []
    if (target.env && typeof target.env === 'object' && !Array.isArray(target.env)) {
      for (const [k, v] of Object.entries(target.env as Record<string, unknown>)) {
        if (typeof v === 'string') env.push({ key: k, value: v })
      }
    }
    return {
      ok: true,
      transport: 'stdio',
      name,
      command: target.command.trim(),
      args,
      env,
    }
  }

  if (typeof target.url === 'string' && target.url.trim() !== '') {
    let authKind: 'none' | 'bearer' | 'header' = 'none'
    let authHeaderName: string | undefined
    let secret: string | undefined

    if (target.headers && typeof target.headers === 'object' && !Array.isArray(target.headers)) {
      for (const [hk, hv] of Object.entries(target.headers as Record<string, unknown>)) {
        if (typeof hv !== 'string') continue
        if (hk.toLowerCase() === 'authorization' && /^Bearer\s+/i.test(hv)) {
          authKind = 'bearer'
          secret = hv.replace(/^Bearer\s+/i, '')
          break
        }
        authKind = 'header'
        authHeaderName = hk
        secret = hv
        break
      }
    }

    return {
      ok: true,
      transport: 'http',
      name,
      url: target.url.trim(),
      authKind,
      authHeaderName,
      secret,
    }
  }

  return { ok: false, error: 'JSON object must contain either a "command" (stdio) or a "url" (HTTP) field.' }
}
