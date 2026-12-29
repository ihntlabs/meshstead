import type { QueryClient } from '@tanstack/vue-query'
import { toast } from 'vue-sonner'
import { addSharedListItem, listSharedLists } from '@/features/lists/api'
import { keys } from '@/shared/query/keys'
import {
  deleteAppFile,
  deleteAppStateEntry,
  execAppDb,
  getAppFileBlob,
  getAppState,
  listAppFiles,
  putAppStateEntry,
  queryAppDb,
  uploadAppFile,
} from '../api'
import type { AppBridgeSharedList, UploadAppFileInput } from '../types'
import {
  APP_STATE_KEY_RE,
  MAX_APP_DB_PARAMS,
  MAX_APP_DB_SQL_LENGTH,
  MAX_APP_FILE_BYTES,
  MAX_APP_LIST_BATCH,
  MAX_APP_LIST_TEXT_LENGTH,
  MAX_APP_LIST_WRITES_PER_MIN,
  MAX_APP_STATE_VALUE_BYTES,
} from './appSdkShim'

export const MAX_DATA_URL_CACHE_ENTRIES = 16
export const MAX_DATA_URL_CACHE_BYTES = 64 * 1024 * 1024

const MAX_FILE_NAME_LENGTH = 120
const LIST_WRITE_WINDOW_MS = 60_000
const SAFE_ID_RE = /^[a-zA-Z0-9-]{1,64}$/
const BASE64_BODY_RE = /^[A-Za-z0-9+/]+={0,2}$/

const textEncoder = new TextEncoder()

export type BridgeHandlerResult = { ok: true; result: unknown } | { ok: false; error: string }

export type AppListsConsentAction = 'lists.list' | 'lists.addItem' | 'lists.addItems'

export interface AppListsConsentRequest {
  appId: string
  action: AppListsConsentAction
}

function validateStorageKey(raw: unknown): string | null {
  if (typeof raw !== 'string') return null
  return APP_STATE_KEY_RE.test(raw) ? raw : null
}

function validateJsonValue(value: unknown): { ok: true; value: unknown } | { ok: false; error: string } {
  if (value === undefined) {
    return { ok: false, error: 'Value cannot be undefined.' }
  }
  let serialized: string
  try {
    serialized = JSON.stringify(value)
  } catch {
    return { ok: false, error: 'Value must be JSON-serializable.' }
  }
  if (serialized === undefined) {
    return { ok: false, error: 'Value must be JSON-serializable.' }
  }
  const bytes = textEncoder.encode(serialized).byteLength
  if (bytes > MAX_APP_STATE_VALUE_BYTES) {
    return { ok: false, error: `Value exceeds ${MAX_APP_STATE_VALUE_BYTES} bytes.` }
  }
  return { ok: true, value: JSON.parse(serialized) }
}

function validateSqlPayload(
  payload: Record<string, unknown>,
): { ok: true; sql: string; params: unknown[] } | { ok: false; error: string } {
  const sql = typeof payload.sql === 'string' ? payload.sql.trim() : ''
  if (!sql) return { ok: false, error: 'SQL statement is required.' }
  if (sql.length > MAX_APP_DB_SQL_LENGTH) {
    return { ok: false, error: `SQL exceeds ${MAX_APP_DB_SQL_LENGTH} characters.` }
  }
  if (payload.params === undefined || payload.params === null) {
    return { ok: true, sql, params: [] }
  }
  if (!Array.isArray(payload.params)) {
    return { ok: false, error: 'SQL params must be an array.' }
  }
  if (payload.params.length > MAX_APP_DB_PARAMS) {
    return { ok: false, error: `SQL supports at most ${MAX_APP_DB_PARAMS} params.` }
  }
  return { ok: true, sql, params: payload.params }
}

function validateSafeId(raw: unknown, label: string): { ok: true; id: string } | { ok: false; error: string } {
  if (typeof raw !== 'string') return { ok: false, error: `Invalid ${label}.` }
  const id = raw.trim()
  if (!SAFE_ID_RE.test(id)) return { ok: false, error: `Invalid ${label}.` }
  return { ok: true, id }
}

function estimateBase64Bytes(base64: string): number {
  const clean = base64.replace(/\s+/g, '')
  if (!clean || clean.length % 4 !== 0 || !BASE64_BODY_RE.test(clean)) return -1
  const padding = clean.endsWith('==') ? 2 : clean.endsWith('=') ? 1 : 0
  return Math.floor((clean.length * 3) / 4) - padding
}

function validateFileUpload(
  payload: Record<string, unknown>,
  maxFileBytes = MAX_APP_FILE_BYTES,
): { ok: true; input: UploadAppFileInput } | { ok: false; error: string } {
  const rawName = typeof payload.fileName === 'string' ? payload.fileName.trim() : ''
  if (!rawName || rawName.length > MAX_FILE_NAME_LENGTH) {
    return { ok: false, error: `File name must be 1 to ${MAX_FILE_NAME_LENGTH} characters.` }
  }
  const rawBase64 = typeof payload.dataBase64 === 'string' ? payload.dataBase64.trim() : ''
  if (!rawBase64) return { ok: false, error: 'File content is required.' }
  const maxBase64Len = Math.ceil(maxFileBytes / 3) * 4 + 4
  if (rawBase64.length > maxBase64Len) {
    return { ok: false, error: `File exceeds ${maxFileBytes} bytes.` }
  }
  const decodedBytes = estimateBase64Bytes(rawBase64)
  if (decodedBytes <= 0) return { ok: false, error: 'Invalid base64 file data.' }
  if (decodedBytes > maxFileBytes) {
    return { ok: false, error: `File exceeds ${maxFileBytes} bytes.` }
  }
  const contentType = typeof payload.contentType === 'string' && payload.contentType.trim()
    ? payload.contentType.trim()
    : undefined
  return { ok: true, input: { fileName: rawName, contentType, dataBase64: rawBase64.replace(/\s+/g, '') } }
}

function validateListItemText(raw: unknown): { ok: true; text: string } | { ok: false; error: string } {
  if (typeof raw !== 'string') return { ok: false, error: 'List item text must be a string.' }
  const text = raw.trim()
  if (!text || text.length > MAX_APP_LIST_TEXT_LENGTH) {
    return { ok: false, error: `List item must be 1 to ${MAX_APP_LIST_TEXT_LENGTH} characters.` }
  }
  return { ok: true, text }
}

function truncateText(value: string, max: number): string {
  return value.length <= max ? value : `${value.slice(0, max - 1)}…`
}

function blobToDataUrl(blob: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onload = () => resolve(String(reader.result ?? ''))
    reader.onerror = () => reject(new Error('Could not decode file data.'))
    reader.readAsDataURL(blob)
  })
}

export interface BoundedDataUrlCache {
  get(key: string): string | undefined
  set(key: string, dataUrl: string): void
  delete(key: string): void
  clear(): void
  stats(): { entries: number; bytes: number }
}

export function createBoundedDataUrlCache(
  maxEntries = MAX_DATA_URL_CACHE_ENTRIES,
  maxBytes = MAX_DATA_URL_CACHE_BYTES,
): BoundedDataUrlCache {
  const entries = new Map<string, { dataUrl: string; bytes: number }>()
  let totalBytes = 0

  return {
    get(key) {
      const hit = entries.get(key)
      if (!hit) return undefined
      entries.delete(key)
      entries.set(key, hit)
      return hit.dataUrl
    },
    set(key, dataUrl) {
      const bytes = textEncoder.encode(dataUrl).byteLength
      if (bytes > maxBytes) return
      const existing = entries.get(key)
      if (existing) {
        totalBytes -= existing.bytes
        entries.delete(key)
      }
      entries.set(key, { dataUrl, bytes })
      totalBytes += bytes
      while (entries.size > maxEntries || totalBytes > maxBytes) {
        const oldestKey = entries.keys().next().value
        if (oldestKey === undefined) break
        const oldest = entries.get(oldestKey)!
        entries.delete(oldestKey)
        totalBytes -= oldest.bytes
      }
    },
    delete(key) {
      const existing = entries.get(key)
      if (!existing) return
      totalBytes -= existing.bytes
      entries.delete(key)
    },
    clear() {
      entries.clear()
      totalBytes = 0
    },
    stats() {
      return { entries: entries.size, bytes: totalBytes }
    },
  }
}

export interface AppBridgeHandlerContext {
  queryClient: QueryClient | null
  onStateMutated?: (entries: Record<string, unknown>) => void
  dataUrlCache?: BoundedDataUrlCache
  getMaxFileBytes?: () => number
  requestListsConsent?: (request: AppListsConsentRequest) => Promise<boolean>
}

export type AppBridgeContext = AppBridgeHandlerContext

export interface AppBridgeHandlers {
  handle(appId: string, action: string, payload: Record<string, unknown>): Promise<BridgeHandlerResult>
  hydrateState(entries: Record<string, unknown>): void
  reset(entries?: Record<string, unknown>): void
  clearCaches(): void
  revokeListsConsentSession(): void
}

export function createAppBridgeHandlers(ctx: AppBridgeHandlerContext): AppBridgeHandlers {
  let cacheLoaded = false
  let stateCache: Record<string, unknown> = {}
  const dataUrlCache = ctx.dataUrlCache ?? createBoundedDataUrlCache()
  let listWriteTimestamps: number[] = []
  let pendingListsConsent: Promise<boolean> | null = null
  let listsConsentGrantedInSession = false
  let listsConsentDeniedInSession = false
  let listsConsentGeneration = 0

  function hydrateState(entries: Record<string, unknown>) {
    stateCache = { ...entries }
    cacheLoaded = true
  }

  async function ensureState(appId: string): Promise<Record<string, unknown>> {
    if (!cacheLoaded) {
      const res = await getAppState(appId)
      stateCache = { ...(res.entries ?? {}) }
      cacheLoaded = true
    }
    return stateCache
  }

  function pruneListWrites(now: number) {
    const cutoff = now - LIST_WRITE_WINDOW_MS
    if (listWriteTimestamps.length > 0 && listWriteTimestamps[0]! < cutoff) {
      listWriteTimestamps = listWriteTimestamps.filter((ts) => ts >= cutoff)
    }
  }

  function checkListWriteCapacity(count: number): BridgeHandlerResult | null {
    const now = Date.now()
    pruneListWrites(now)
    if (listWriteTimestamps.length + count > MAX_APP_LIST_WRITES_PER_MIN) {
      return {
        ok: false,
        error: `List write limit reached (${MAX_APP_LIST_WRITES_PER_MIN} items per minute).`,
      }
    }
    return null
  }

  function invalidateLists(listId: string) {
    if (!ctx.queryClient) return
    void ctx.queryClient.invalidateQueries({ queryKey: keys.lists.all() })
    void ctx.queryClient.invalidateQueries({ queryKey: keys.lists.detail(listId) })
  }

  function revokeListsConsentSession() {
    listsConsentGeneration += 1
    listsConsentGrantedInSession = false
    listsConsentDeniedInSession = false
    pendingListsConsent = null
  }

  async function ensureListsConsent(
    appId: string,
    action: AppListsConsentAction,
  ): Promise<BridgeHandlerResult | null> {
    if (!ctx.requestListsConsent) {
      return { ok: false, error: 'Shared Lists access requires viewer consent.' }
    }
    if (listsConsentGrantedInSession) return null
    if (listsConsentDeniedInSession) {
      return { ok: false, error: 'Shared Lists access was denied for this app session.' }
    }
    const gen = listsConsentGeneration
    if (!pendingListsConsent) {
      const requestConsent = ctx.requestListsConsent
      let rawPromise: Promise<boolean>
      try {
        rawPromise = Promise.resolve(requestConsent({ appId, action }))
      } catch {
        rawPromise = Promise.resolve(false)
      }
      const current = rawPromise
        .catch(() => false)
        .finally(() => {
          if (gen === listsConsentGeneration && pendingListsConsent === current) {
            pendingListsConsent = null
          }
        })
      pendingListsConsent = current
    }
    const granted = await pendingListsConsent
    if (gen !== listsConsentGeneration) {
      return { ok: false, error: 'Shared Lists access was reset.' }
    }
    if (granted) {
      listsConsentGrantedInSession = true
      return null
    }
    listsConsentDeniedInSession = true
    return { ok: false, error: 'Shared Lists access was denied by the viewer.' }
  }

  function clearCaches() {
    dataUrlCache.clear()
  }

  function reset(entries?: Record<string, unknown>) {
    clearCaches()
    listWriteTimestamps = []
    revokeListsConsentSession()
    if (entries) {
      hydrateState(entries)
    } else {
      stateCache = {}
      cacheLoaded = false
    }
  }

  async function handle(appId: string, action: string, payload: Record<string, unknown>): Promise<BridgeHandlerResult> {
    switch (action) {
      case 'storage.get': {
        const key = validateStorageKey(payload.key)
        if (!key) return { ok: false, error: 'Invalid storage key.' }
        const entries = await ensureState(appId)
        return { ok: true, result: Object.prototype.hasOwnProperty.call(entries, key) ? entries[key] : null }
      }
      case 'storage.list': {
        const res = await getAppState(appId)
        hydrateState(res.entries ?? {})
        return { ok: true, result: { ...stateCache } }
      }
      case 'storage.set': {
        const key = validateStorageKey(payload.key)
        if (!key) return { ok: false, error: 'Invalid storage key.' }
        const validated = validateJsonValue(payload.value)
        if (!validated.ok) return { ok: false, error: validated.error }
        await putAppStateEntry(appId, key, validated.value)
        stateCache = { ...stateCache, [key]: validated.value }
        cacheLoaded = true
        ctx.onStateMutated?.({ ...stateCache })
        return { ok: true, result: null }
      }
      case 'storage.delete': {
        const key = validateStorageKey(payload.key)
        if (!key) return { ok: false, error: 'Invalid storage key.' }
        await deleteAppStateEntry(appId, key)
        const next = { ...stateCache }
        delete next[key]
        stateCache = next
        cacheLoaded = true
        ctx.onStateMutated?.({ ...stateCache })
        return { ok: true, result: null }
      }
      case 'db.query': {
        const validated = validateSqlPayload(payload)
        if (!validated.ok) return { ok: false, error: validated.error }
        const result = await queryAppDb(appId, validated.sql, validated.params)
        return { ok: true, result }
      }
      case 'db.exec': {
        const validated = validateSqlPayload(payload)
        if (!validated.ok) return { ok: false, error: validated.error }
        const result = await execAppDb(appId, validated.sql, validated.params)
        return { ok: true, result }
      }
      case 'files.list': {
        const files = await listAppFiles(appId)
        return { ok: true, result: files }
      }
      case 'files.upload': {
        const validated = validateFileUpload(payload, ctx.getMaxFileBytes?.() ?? MAX_APP_FILE_BYTES)
        if (!validated.ok) return { ok: false, error: validated.error }
        const file = await uploadAppFile(appId, validated.input)
        return { ok: true, result: file }
      }
      case 'files.getDataUrl': {
        const fileIdCheck = validateSafeId(payload.fileId, 'file id')
        if (!fileIdCheck.ok) return { ok: false, error: fileIdCheck.error }
        const cacheKey = `${appId}:${fileIdCheck.id}`
        const cached = dataUrlCache.get(cacheKey)
        if (cached) return { ok: true, result: cached }
        const blob = await getAppFileBlob(appId, fileIdCheck.id)
        const dataUrl = await blobToDataUrl(blob)
        dataUrlCache.set(cacheKey, dataUrl)
        return { ok: true, result: dataUrl }
      }
      case 'files.delete': {
        const fileIdCheck = validateSafeId(payload.fileId, 'file id')
        if (!fileIdCheck.ok) return { ok: false, error: fileIdCheck.error }
        await deleteAppFile(appId, fileIdCheck.id)
        dataUrlCache.delete(`${appId}:${fileIdCheck.id}`)
        return { ok: true, result: null }
      }
      case 'lists.list': {
        const consentError = await ensureListsConsent(appId, 'lists.list')
        if (consentError) return consentError
        const lists = await listSharedLists()
        const visible: AppBridgeSharedList[] = lists
          .filter((l) => !l.roomArchived)
          .map((l) => ({
            id: l.id,
            name: l.name,
            scopeKind: l.scopeKind,
            roomName: l.roomName,
            totalCount: l.totalCount,
            doneCount: l.doneCount,
          }))
        return { ok: true, result: visible }
      }
      case 'lists.addItem': {
        const listIdCheck = validateSafeId(payload.listId, 'list id')
        if (!listIdCheck.ok) return { ok: false, error: listIdCheck.error }
        const textCheck = validateListItemText(payload.text)
        if (!textCheck.ok) return { ok: false, error: textCheck.error }
        const consentError = await ensureListsConsent(appId, 'lists.addItem')
        if (consentError) return consentError
        const limited = checkListWriteCapacity(1)
        if (limited) return limited
        const updated = await addSharedListItem(listIdCheck.id, textCheck.text)
        listWriteTimestamps.push(Date.now())
        invalidateLists(listIdCheck.id)
        toast.success(`Added "${truncateText(textCheck.text, 40)}" to ${updated.name}.`)
        return {
          ok: true,
          result: { id: updated.id, name: updated.name, totalCount: updated.items.length },
        }
      }
      case 'lists.addItems': {
        const listIdCheck = validateSafeId(payload.listId, 'list id')
        if (!listIdCheck.ok) return { ok: false, error: listIdCheck.error }
        if (!Array.isArray(payload.texts)) return { ok: false, error: 'texts must be an array.' }
        if (payload.texts.length === 0 || payload.texts.length > MAX_APP_LIST_BATCH) {
          return { ok: false, error: `Provide 1 to ${MAX_APP_LIST_BATCH} list items.` }
        }
        const cleaned: string[] = []
        for (const rawItem of payload.texts) {
          const itemCheck = validateListItemText(rawItem)
          if (!itemCheck.ok) return { ok: false, error: itemCheck.error }
          cleaned.push(itemCheck.text)
        }
        const consentError = await ensureListsConsent(appId, 'lists.addItems')
        if (consentError) return consentError
        const limited = checkListWriteCapacity(cleaned.length)
        if (limited) return limited
        const batchGen = listsConsentGeneration
        let last = null
        let added = 0
        try {
          for (const text of cleaned) {
            if (batchGen !== listsConsentGeneration) {
              if (added > 0) {
                invalidateLists(listIdCheck.id)
                toast.success(`Added ${added} item${added === 1 ? '' : 's'} to ${last?.name ?? 'list'}.`)
              }
              return { ok: false, error: 'Shared Lists access was revoked.' }
            }
            last = await addSharedListItem(listIdCheck.id, text)
            listWriteTimestamps.push(Date.now())
            added += 1
          }
        } catch (err) {
          if (added > 0) {
            invalidateLists(listIdCheck.id)
            toast.success(`Added ${added} item${added === 1 ? '' : 's'} to ${last?.name ?? 'list'}.`)
          }
          throw err
        }
        invalidateLists(listIdCheck.id)
        toast.success(`Added ${added} item${added === 1 ? '' : 's'} to ${last!.name}.`)
        return {
          ok: true,
          result: { id: last!.id, name: last!.name, addedCount: added, totalCount: last!.items.length },
        }
      }
      default:
        return { ok: false, error: `Unsupported action: ${action}` }
    }
  }

  return { handle, hydrateState, reset, clearCaches, revokeListsConsentSession }
}
