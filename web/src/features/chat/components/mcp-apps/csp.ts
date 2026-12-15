import type { McpAppCsp } from './types'

const ALLOWED_PUBLIC_SCHEMES = new Set(['https:', 'wss:'])
const ALLOWED_LOCALHOST_SCHEMES = new Set(['http:', 'https:', 'ws:', 'wss:'])
const DNS_LABEL_RE = /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/
const IPV4_RE = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/
const LEADING_DOCTYPE_RE = /^\uFEFF?\s*(?:<!doctype\s+html(?:\s+[^>]*)?>)?/i

export function isWindowLocalhost(): boolean {
  if (typeof window === 'undefined') return false
  return window.location.hostname.toLowerCase() === 'localhost'
}

function isBlockedIpv4(host: string): boolean {
  const m = IPV4_RE.exec(host)
  if (!m) return false
  const octets = m.slice(1).map((n) => Number(n))
  if (octets.some((n) => Number.isNaN(n) || n < 0 || n > 255)) return true
  const [a, b] = octets as [number, number, number, number]
  // 0.0.0.0/8, 10.0.0.0/8, 100.64.0.0/10 (CGNAT), 127.0.0.0/8 (loopback),
  // 169.254.0.0/16 (link-local), 172.16.0.0/12 (RFC1918), 192.168.0.0/16 (RFC1918),
  // 224.0.0.0/4+ (multicast/reserved)
  if (a === 0 || a === 10 || a === 127 || a >= 224) return true
  if (a === 100 && b >= 64 && b <= 127) return true
  if (a === 169 && b === 254) return true
  if (a === 172 && b >= 16 && b <= 31) return true
  if (a === 192 && b === 168) return true
  return false
}

function isBlockedHost(host: string, allowLocalhost: boolean): boolean {
  if (!host) return true
  if (host === 'localhost') return !allowLocalhost
  if (host.endsWith('.localhost') || host.endsWith('.local') || host.endsWith('.internal')) return true
  // Reject IPv6 literals (loopback [::1], ULA fc00::/7, link-local fe80::/10, IPv4-mapped ::ffff:...)
  if (host.includes(':') || host.startsWith('[')) return true
  // Reject all numeric/hex/octal single-label hosts and private/loopback IPv4 literals
  if (/^\d+$/.test(host) || /^0x[0-9a-f]+$/i.test(host)) return true
  if (IPV4_RE.test(host)) return isBlockedIpv4(host)

  const labels = host.split('.')
  if (labels.length < 2) return true
  // Reject all-numeric last label (e.g. malformed or non-standard IPv4 forms like 127.1)
  if (/^\d+$/.test(labels[labels.length - 1]!)) return true
  return !labels.every((label) => DNS_LABEL_RE.test(label))
}

/**
 * Validates and normalizes an untrusted CSP origin token from `_meta.ui.csp`.
 * Allows only bare origins (`https://host[:port]`, `https://*.host[:port]`, `wss://...`),
 * plus `http(s)/ws(s)://localhost[:port]` only when `allowLocalhost` is true.
 * Rejects paths, query/hash, directives, wildcards alone, `data:`/`blob:`, and RFC1918/loopback IPs.
 */
export function sanitizeCspOrigin(raw: string, allowLocalhost = isWindowLocalhost()): string | null {
  if (typeof raw !== 'string') return null
  const value = raw.trim()
  if (!value) return null
  if (/[\s;'"<>]/.test(value)) return null
  if (value === '*' || value.startsWith("'")) return null

  const schemeMatch = /^([a-z][a-z0-9+.-]*):\/\/(.*)$/i.exec(value)
  if (!schemeMatch) return null
  const scheme = `${schemeMatch[1]!.toLowerCase()}:`
  const rest = schemeMatch[2]!
  if (!rest || rest.includes('@') || rest.includes('?') || rest.includes('#')) return null

  // Allow no path at all (or at most a single trailing slash).
  const slashIdx = rest.indexOf('/')
  if (slashIdx !== -1 && slashIdx !== rest.length - 1) return null
  const authority = slashIdx === -1 ? rest : rest.slice(0, slashIdx)
  if (!authority) return null

  const isWildcard = authority.startsWith('*.')
  const authorityToParse = isWildcard ? `sub.${authority.slice(2)}` : authority

  let parsed: URL
  try {
    parsed = new URL(`${scheme}//${authorityToParse}`)
  } catch {
    return null
  }

  if (parsed.username || parsed.password || parsed.search || parsed.hash) return null
  if (parsed.pathname !== '/' && parsed.pathname !== '') return null

  const parsedHost = parsed.hostname.toLowerCase()
  const baseHost = isWildcard ? parsedHost.slice('sub.'.length) : parsedHost
  if (!baseHost || baseHost.includes('*')) return null

  if (baseHost === 'localhost') {
    if (isWildcard || !allowLocalhost || !ALLOWED_LOCALHOST_SCHEMES.has(scheme)) return null
  } else {
    if (!ALLOWED_PUBLIC_SCHEMES.has(scheme)) return null
    if (isWildcard && IPV4_RE.test(baseHost)) return null
    if (isBlockedHost(baseHost, false)) return null
  }

  const port = parsed.port ? `:${parsed.port}` : ''
  return isWildcard ? `${scheme}//*.${baseHost}${port}` : `${scheme}//${baseHost}${port}`
}

function sanitizeDomainList(domains: string[] | null | undefined, allowLocalhost: boolean): string[] {
  if (!domains?.length) return []
  const seen = new Set<string>()
  const result: string[] = []
  for (const item of domains) {
    const clean = sanitizeCspOrigin(item, allowLocalhost)
    if (clean && !seen.has(clean)) {
      seen.add(clean)
      result.push(clean)
    }
  }
  return result
}

function formatDirective(name: string, sources: string[]): string {
  return `${name} ${sources.length > 0 ? sources.join(' ') : "'none'"}`
}

/** Builds a strict SEP-1865 Content-Security-Policy string for an opaque sandboxed `srcdoc` iframe. */
export function buildMcpAppCsp(csp?: McpAppCsp | null, allowLocalhost = isWindowLocalhost()): string {
  const resource = sanitizeDomainList(csp?.resourceDomains, allowLocalhost)
  const connect = sanitizeDomainList(csp?.connectDomains, allowLocalhost)
  const frame = sanitizeDomainList(csp?.frameDomains, allowLocalhost)
  const baseUri = sanitizeDomainList(csp?.baseUriDomains, allowLocalhost)

  return [
    "default-src 'none'",
    formatDirective('script-src', ["'unsafe-inline'", ...resource]),
    formatDirective('style-src', ["'unsafe-inline'", ...resource]),
    formatDirective('img-src', ['data:', 'blob:', ...resource]),
    formatDirective('font-src', ['data:', ...resource]),
    formatDirective('media-src', ['data:', 'blob:', ...resource]),
    formatDirective('connect-src', connect),
    formatDirective('frame-src', frame),
    formatDirective('base-uri', baseUri),
    "form-action 'none'",
    "object-src 'none'",
  ].join('; ')
}

export function escapeHtmlAttribute(value: string): string {
  return value
    .replaceAll('&', '&amp;')
    .replaceAll('"', '&quot;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
}

/**
 * Prepends `<!doctype html><meta http-equiv="Content-Security-Policy" content="...">` at char 0
 * before any server bytes (stripping an optional leading doctype) so pre-`<head>` scripts or
 * commented `<head>` tags cannot execute before CSP applies.
 */
export function injectCspIntoSrcdoc(
  html: string,
  csp?: McpAppCsp | null,
  allowLocalhost = isWindowLocalhost(),
): string {
  const policy = buildMcpAppCsp(csp, allowLocalhost)
  const body = html.replace(LEADING_DOCTYPE_RE, '')
  return `<!doctype html><meta http-equiv="Content-Security-Policy" content="${escapeHtmlAttribute(policy)}">${body}`
}
