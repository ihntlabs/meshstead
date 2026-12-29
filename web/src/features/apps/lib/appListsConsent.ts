const STORAGE_KEY = 'meshstead.app.lists-consent.v1'

type ConsentMap = Record<string, string[]>

function readStore(): ConsentMap {
  if (typeof localStorage === 'undefined') return {}
  try {
    const raw = localStorage.getItem(STORAGE_KEY)
    if (!raw) return {}
    const parsed: unknown = JSON.parse(raw)
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return {}
    const result: ConsentMap = {}
    for (const [key, value] of Object.entries(parsed)) {
      if (Array.isArray(value)) {
        result[key] = value.filter((item): item is string => typeof item === 'string' && item.length > 0)
      }
    }
    return result
  } catch {
    return {}
  }
}

function writeStore(map: ConsentMap): void {
  if (typeof localStorage === 'undefined') return
  try {
    localStorage.setItem(STORAGE_KEY, JSON.stringify(map))
  } catch {
    // Ignore storage quota or privacy-mode errors; in-session consent still applies.
  }
}

export function hasListsConsent(personId: string, appId: string): boolean {
  if (!personId || !appId) return false
  const map = readStore()
  return Boolean(map[personId]?.includes(appId))
}

export function grantListsConsent(personId: string, appId: string): void {
  if (!personId || !appId) return
  const map = readStore()
  const existing = map[personId] ?? []
  if (existing.includes(appId)) return
  map[personId] = [...existing, appId]
  writeStore(map)
}

export function revokeListsConsent(personId: string, appId: string): void {
  if (!personId || !appId) return
  const map = readStore()
  const existing = map[personId]
  if (!existing || !existing.includes(appId)) return
  const next = existing.filter((id) => id !== appId)
  if (next.length > 0) {
    map[personId] = next
  } else {
    delete map[personId]
  }
  writeStore(map)
}
