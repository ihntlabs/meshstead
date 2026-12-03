export type McpPreset = {
  id: string
  label: string
  badge: string
  slug: string
  name: string
  url: string
  authKind: 'none' | 'bearer' | 'header'
  authHeaderName?: string
  description: string
}

export const mcpPresets: McpPreset[] = [
  {
    id: 'mslearn',
    label: 'Microsoft Learn',
    badge: 'No key',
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
    slug: '',
    name: '',
    url: 'http://',
    authKind: 'none',
    description: 'Self-hosted MCP container (Playwright MCP, or a stdio server bridged with mcp-proxy / supergateway).',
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
