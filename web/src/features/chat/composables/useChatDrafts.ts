import { tryOnScopeDispose, useEventListener, useStorage, watchDebounced, type StorageLike } from '@vueuse/core'
import { computed, shallowRef, watch, type Ref, type WritableComputedRef } from 'vue'

const STORAGE_PREFIX = 'meshstead:chat-drafts:v1:'
const MAX_STORED_DRAFTS = 50
const PERSIST_DEBOUNCE_MS = 150

export interface UseChatDraftsOptions {
  personId: Ref<string | null | undefined>
  roomId: Ref<string | null | undefined>
  threadId: Ref<string | null | undefined>
  offRecord: Ref<boolean>
}

export interface UseChatDraftsReturn {
  draft: WritableComputedRef<string>
  activeDraftKey: Ref<string | null>
  getDraft: (key: string) => string
  setDraft: (key: string, value: string) => void
  setPendingDraftOverride: (roomId: string, text: string) => void
}

function storageKeyFor(personId: string): string {
  return `${STORAGE_PREFIX}${personId}`
}

function trimToMaxEntries(map: Record<string, string>): Record<string, string> {
  const entries = Object.entries(map)
  if (entries.length <= MAX_STORED_DRAFTS) return map
  return Object.fromEntries(entries.slice(entries.length - MAX_STORED_DRAFTS))
}

function sanitizeDraftMap(raw: unknown): Record<string, string> {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return {}
  const result: Record<string, string> = {}
  for (const [key, value] of Object.entries(raw)) {
    if (typeof value === 'string' && value.length > 0) {
      result[key] = value
    }
  }
  return trimToMaxEntries(result)
}

const noopSafeStorage: StorageLike = {
  getItem(key) {
    if (!key || typeof localStorage === 'undefined') return null
    try {
      return localStorage.getItem(key)
    } catch {
      return null
    }
  },
  setItem(key, value) {
    if (!key || typeof localStorage === 'undefined') return
    try {
      if (value === '{}') localStorage.removeItem(key)
      else localStorage.setItem(key, value)
    } catch {
      // Ignore storage quota / private browsing errors; in-memory state still works.
    }
  },
  removeItem(key) {
    if (!key || typeof localStorage === 'undefined') return
    try {
      localStorage.removeItem(key)
    } catch {
      // Ignore storage errors.
    }
  },
}

/** Clear persisted chat drafts for `personId`, or all persons when `personId` is omitted. */
export function clearStoredChatDrafts(personId?: string) {
  if (typeof localStorage === 'undefined') return
  try {
    if (personId) {
      localStorage.removeItem(storageKeyFor(personId))
      return
    }
    const keysToRemove: string[] = []
    for (let i = 0; i < localStorage.length; i++) {
      const k = localStorage.key(i)
      if (k && k.startsWith(STORAGE_PREFIX)) keysToRemove.push(k)
    }
    for (const k of keysToRemove) localStorage.removeItem(k)
  } catch {
    // Ignore storage errors.
  }
}

export function useChatDrafts(options: UseChatDraftsOptions): UseChatDraftsReturn {
  const { personId, roomId, threadId, offRecord } = options

  const persistedDrafts = useStorage<Record<string, string>>(
    () => (personId.value ? storageKeyFor(personId.value) : ''),
    {},
    noopSafeStorage,
    {
      writeDefaults: false,
      listenToStorageChanges: false,
      shallow: true,
      flush: 'sync',
      serializer: {
        read: (raw) => {
          try {
            return sanitizeDraftMap(JSON.parse(raw))
          } catch {
            return {}
          }
        },
        write: (val) => JSON.stringify(trimToMaxEntries(val)),
      },
    },
  )

  const storedDrafts = shallowRef<Record<string, string>>({})
  const memoryDrafts = shallowRef<Record<string, string>>({})
  let persistGeneration = 0
  const pendingWrite = shallowRef<{ gen: number; map: Record<string, string> } | null>(null)

  function flushPendingNow() {
    const pending = pendingWrite.value
    if (!pending) return
    pendingWrite.value = null
    if (pending.gen !== persistGeneration || !personId.value) return
    persistedDrafts.value = pending.map
  }

  watchDebounced(
    pendingWrite,
    (pending) => {
      if (pending) flushPendingNow()
    },
    { debounce: PERSIST_DEBOUNCE_MS, flush: 'sync' },
  )

  if (typeof window !== 'undefined') {
    useEventListener(window, 'pagehide', flushPendingNow)
  }
  tryOnScopeDispose(flushPendingNow)

  const activeDraftKey = computed<string | null>(() => {
    if (threadId.value) return `thread:${threadId.value}`
    if (roomId.value) return `room:${roomId.value}:new`
    return null
  })

  watch(
    () => personId.value ?? null,
    (next) => {
      persistGeneration += 1
      memoryDrafts.value = {}
      storedDrafts.value = next ? sanitizeDraftMap(persistedDrafts.value) : {}
    },
    { immediate: true, flush: 'sync' },
  )

  watch(
    [activeDraftKey, offRecord],
    ([key, isOffRecord]) => {
      if (!isOffRecord || !key) return
      const pid = personId.value
      const existingStored = storedDrafts.value[key]
      if (existingStored !== undefined) {
        if (memoryDrafts.value[key] === undefined) {
          memoryDrafts.value = { ...memoryDrafts.value, [key]: existingStored }
        }
        const nextStored = { ...storedDrafts.value }
        delete nextStored[key]
        storedDrafts.value = nextStored
        if (pid) {
          persistGeneration += 1
          persistedDrafts.value = nextStored
        }
      }
    },
    { immediate: true, flush: 'sync' },
  )

  function getDraft(key: string): string {
    if (!key) return ''
    if (key === activeDraftKey.value && offRecord.value) {
      return memoryDrafts.value[key] ?? ''
    }
    return memoryDrafts.value[key] ?? storedDrafts.value[key] ?? ''
  }

  function setDraft(key: string, value: string) {
    if (!key) return
    const pid = personId.value
    const isMemoryOnly = !pid || (key === activeDraftKey.value && offRecord.value)

    if (isMemoryOnly) {
      const nextMemory = { ...memoryDrafts.value }
      if (value === '') delete nextMemory[key]
      else nextMemory[key] = value
      memoryDrafts.value = nextMemory

      if (pid && key in storedDrafts.value) {
        const nextStored = { ...storedDrafts.value }
        delete nextStored[key]
        storedDrafts.value = nextStored
        persistGeneration += 1
        pendingWrite.value = null
        persistedDrafts.value = nextStored
      }
      return
    }

    if (key in memoryDrafts.value) {
      const nextMemory = { ...memoryDrafts.value }
      delete nextMemory[key]
      memoryDrafts.value = nextMemory
    }

    const nextStored = { ...storedDrafts.value }
    delete nextStored[key]
    if (value !== '') {
      nextStored[key] = value
    }
    const trimmed = trimToMaxEntries(nextStored)
    storedDrafts.value = trimmed
    const gen = ++persistGeneration
    pendingWrite.value = { gen, map: trimmed }
  }

  function setPendingDraftOverride(targetRoomId: string, text: string) {
    const key = activeDraftKey.value && roomId.value === targetRoomId
      ? activeDraftKey.value
      : `room:${targetRoomId}:new`
    setDraft(key, text)
  }

  const draft = computed<string>({
    get: () => (activeDraftKey.value ? getDraft(activeDraftKey.value) : ''),
    set: (value) => {
      if (!activeDraftKey.value) return
      setDraft(activeDraftKey.value, value)
    },
  })

  return {
    draft,
    activeDraftKey,
    getDraft,
    setDraft,
    setPendingDraftOverride,
  }
}
