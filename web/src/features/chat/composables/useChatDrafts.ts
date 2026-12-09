import { computed, shallowRef, watch, type Ref, type WritableComputedRef } from 'vue'

const STORAGE_PREFIX = 'meshstead:chat-drafts:v1:'
const MAX_STORED_DRAFTS = 50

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

function readStoredMap(personId: string | null | undefined): Record<string, string> {
  if (!personId || typeof localStorage === 'undefined') return {}
  try {
    const raw = localStorage.getItem(storageKeyFor(personId))
    if (!raw) return {}
    const parsed: unknown = JSON.parse(raw)
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return {}
    const result: Record<string, string> = {}
    for (const [key, value] of Object.entries(parsed)) {
      if (typeof value === 'string' && value.length > 0) {
        result[key] = value
      }
    }
    return result
  } catch {
    return {}
  }
}

function writeStoredMap(personId: string, map: Record<string, string>) {
  if (typeof localStorage === 'undefined') return
  try {
    const entries = Object.entries(map)
    if (entries.length === 0) {
      localStorage.removeItem(storageKeyFor(personId))
    } else {
      localStorage.setItem(storageKeyFor(personId), JSON.stringify(map))
    }
  } catch {
    // Ignore storage quota / private browsing errors; in-memory state still works.
  }
}

function trimToMaxEntries(map: Record<string, string>): Record<string, string> {
  const entries = Object.entries(map)
  if (entries.length <= MAX_STORED_DRAFTS) return map
  return Object.fromEntries(entries.slice(entries.length - MAX_STORED_DRAFTS))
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

  const storedDrafts = shallowRef<Record<string, string>>({})
  const memoryDrafts = shallowRef<Record<string, string>>({})

  const activeDraftKey = computed<string | null>(() => {
    if (threadId.value) return `thread:${threadId.value}`
    if (roomId.value) return `room:${roomId.value}:new`
    return null
  })

  watch(
    () => personId.value ?? null,
    (next) => {
      memoryDrafts.value = {}
      storedDrafts.value = readStoredMap(next)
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
        if (pid) writeStoredMap(pid, nextStored)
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
        writeStoredMap(pid, nextStored)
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
    writeStoredMap(pid, trimmed)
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
