export interface PairDeepLink {
  serverUrl: string
  code: string
  deviceName: string
}

export function parsePairDeepLink(rawUrl: string): PairDeepLink | null {
  let parsed: URL
  try {
    parsed = new URL(rawUrl.trim())
  } catch {
    return null
  }

  if (parsed.protocol.toLowerCase() !== 'meshstead:') {
    return null
  }

  const host = parsed.hostname.toLowerCase()
  const path = parsed.pathname.toLowerCase()
  if (host !== 'pair' && path !== '//pair') {
    return null
  }

  const rawServer = parsed.searchParams.get('server')?.trim() ?? ''
  const rawCode = parsed.searchParams.get('code')?.trim() ?? ''
  const rawName = parsed.searchParams.get('name')?.trim() ?? ''

  if (!rawServer || !rawCode) {
    return null
  }

  let serverParsed: URL
  try {
    serverParsed = new URL(rawServer)
  } catch {
    return null
  }

  if (serverParsed.protocol !== 'http:' && serverParsed.protocol !== 'https:') {
    return null
  }

  return {
    serverUrl: serverParsed.origin,
    code: rawCode,
    deviceName: rawName,
  }
}
