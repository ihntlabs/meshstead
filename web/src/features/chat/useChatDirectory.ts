import { useIntervalFn, useTimestamp } from '@vueuse/core'
import { defineStore } from 'pinia'
import { computed, ref, shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import * as chatApi from './api'
import type {
  AgentSummary,
  ChatFolder,
  Listening,
  ListeningChangedEvent,
  MessageAlertEvent,
  NotificationLevel,
  PersonSummary,
  PresenceStatus,
  PromptCacheChangedEvent,
  PromptCacheEntry,
  Room,
  Thread,
} from './types'

export function compareRoomsByActivity(a: Room, b: Room): number {
  const ta = a.lastActivityAt ? Date.parse(a.lastActivityAt) : Number.NaN
  const tb = b.lastActivityAt ? Date.parse(b.lastActivityAt) : Number.NaN
  const aValid = !Number.isNaN(ta)
  const bValid = !Number.isNaN(tb)
  if (aValid && bValid && ta !== tb) return tb - ta
  if (aValid !== bValid) return aValid ? -1 : 1
  return (a.name || '').localeCompare(b.name || '')
}

export function compareThreadsByActivity(a: Thread, b: Thread): number {
  const ta = Date.parse(a.lastMessageAt ?? a.startedAt) || 0
  const tb = Date.parse(b.lastMessageAt ?? b.startedAt) || 0
  return tb - ta
}

export function sortThreads(list: Thread[]): Thread[] {
  return list.toSorted(compareThreadsByActivity)
}

/**
 * Rooms, people, agents, presence, and the open room's thread list.
 * Separated from active-thread message/streaming state in `store.ts`.
 */
export const useChatDirectory = defineStore('chatDirectory', () => {
  const rooms = shallowRef<Room[]>([])
  const folders = shallowRef<ChatFolder[]>([])
  const people = shallowRef<PersonSummary[]>([])
  const presence = shallowRef<Record<string, Exclude<PresenceStatus, 'offline'>>>({})
  const agents = shallowRef<AgentSummary[]>([])
  const threads = shallowRef<Thread[]>([])
  const currentRoomId = ref<string | null>(null)
  /**
   * A room or chat we had open was deleted: the page with it open navigates away. `threadId` null means the whole room is gone.
   * `own` says this person is the one who deleted it (or left it), whose own flow already says so: the page adds no notice
   * of its own. `removed` says the room is gone from this person's directory without a delete: someone took them out of it.
   */
  const departed = ref<{ roomId: string; threadId: string | null; at: number; own?: boolean; removed?: boolean } | null>(null)
  /** Deletes and leaves this person has sent and not yet seen come back, as `thread:<id>`, `room:<id>` or `leave:<id>`; see `beginSelfDelete`. */
  const selfDeleting = new Set<string>()
  const listeningByThread = shallowRef<Record<string, Listening[]>>({})
  // Listening expires on the clock, not on an event; re-check twice a minute.
  const now = useTimestamp({ scheduler: (cb) => useIntervalFn(cb, 30_000) })

  /** Counts directory reads (and a read that sets the rooms some other way), so a reply that is no longer the latest is thrown away. */
  let directorySeq = 0
  /** Counts folder reads and mutations, so a stale listChatFolders reply cannot overwrite a newer mutation or reset. */
  let foldersSeq = 0
  /** Counts thread-list reads and mutations, so a delayed listThreads reply cannot overwrite a newer off-record toggle or refresh. */
  let threadsSeq = 0
  /** Incremented only on resetDirectory() so in-flight mutations from a previous person never pollute a new session while concurrent same-person mutations both apply. */
  let resetEpoch = 0

  let onDepartHook: (() => Promise<void>) | null = null
  function registerDepartHook(hook: () => Promise<void>) {
    onDepartHook = hook
  }

  const currentRoom = computed(() => rooms.value.find((r) => r.id === currentRoomId.value) ?? null)
  const sortedFolders = computed(() =>
    folders.value.toSorted(
      (a, b) => a.name.localeCompare(b.name, undefined, { sensitivity: 'base' }) || a.id.localeCompare(b.id),
    ),
  )

  function setFolders(next: ChatFolder[]) {
    foldersSeq++
    folders.value = next.map((f) => ({ id: f.id, name: f.name }))
  }

  /** The shared rooms, split by whether they are archived: the room list shows one side, the archive the other. */
  const activeRooms = computed(() => rooms.value.filter((r) => !r.archivedAt).toSorted(compareRoomsByActivity))
  const archivedRooms = computed(() => rooms.value.filter((r) => r.archivedAt))
  const personName = (id: string) => people.value.find((p) => p.id === id)?.displayName ?? 'Someone'
  const presenceOf = (personId: string | null | undefined): PresenceStatus =>
    (personId ? presence.value[personId] ?? 'offline' : 'offline')
  const agentName = (id: string) => agents.value.find((a) => a.id === id)?.displayName ?? id

  function onPresenceSnapshot(payload: { people?: { personId: string; status: PresenceStatus }[] }) {
    const next: Record<string, Exclude<PresenceStatus, 'offline'>> = {}
    for (const p of payload.people ?? []) {
      if (p.status === 'online' || p.status === 'away') next[p.personId] = p.status
    }
    presence.value = next
  }

  function onPresenceChanged(payload: { personId: string; status: PresenceStatus }) {
    const next = { ...presence.value }
    if (payload.status === 'online' || payload.status === 'away') next[payload.personId] = payload.status
    else delete next[payload.personId]
    presence.value = next
  }

  function onListeningChanged(e: ListeningChangedEvent) {
    now.value = Date.now()
    listeningByThread.value = { ...listeningByThread.value, [e.threadId]: e.listening }
  }

  function stampEntry(entry: PromptCacheEntry, atMs = Date.now()): PromptCacheEntry {
    return entry.clientDeadlineMs != null
      ? entry
      : { ...entry, clientDeadlineMs: atMs + Math.max(0, entry.expiresInSeconds) * 1000 }
  }

  function stampThreadsCache(list: Thread[]): Thread[] {
    const atMs = Date.now()
    return list.map((t) =>
      t.promptCache?.length
        ? { ...t, promptCache: t.promptCache.map((e) => stampEntry(e, atMs)) }
        : t,
    )
  }

  function onPromptCacheChanged(e: PromptCacheChangedEvent) {
    threads.value = threads.value.map((t) => {
      if (t.id !== e.threadId) return t
      if (e.cleared || !e.entry) return { ...t, promptCache: [] }
      const stamped = stampEntry(e.entry)
      const rest = (t.promptCache ?? []).filter((c) => c.agent !== stamped.agent)
      return { ...t, promptCache: [stamped, ...rest] }
    })
  }

  function rememberListening(list: Thread[]) {
    const next = { ...listeningByThread.value }
    for (const t of list) next[t.id] = t.listening ?? []
    listeningByThread.value = next
  }

  /** Drops one chat from the room's list; the thread is kept if it is not there (it is in another room). */
  function removeThread(threadId: string) {
    threadsSeq++
    threads.value = threads.value.filter((t) => t.id !== threadId)
  }

  function setThreadOffRecord(threadId: string, offRecord: boolean) {
    threadsSeq++
    threads.value = threads.value.map((t) => (t.id === threadId ? { ...t, offRecord } : t))
  }

  function setThreadTitle(threadId: string, title: string) {
    threadsSeq++
    threads.value = threads.value.map((t) => (t.id === threadId ? { ...t, title } : t))
  }

  function touchRoomActivity(roomId: string, at: string) {
    rooms.value = rooms.value.map((r) => (r.id === roomId ? { ...r, lastActivityAt: at } : r))
  }

  function touchThreadActivity(threadId: string, at: string, opts?: { hasUnread?: boolean }) {
    threadsSeq++
    threads.value = sortThreads(
      threads.value.map((t) =>
        t.id === threadId
          ? { ...t, lastMessageAt: at, ...(opts?.hasUnread !== undefined ? { hasUnread: opts.hasUnread } : {}) }
          : t,
      ),
    )
  }

  function setThreadYoloState(threadId: string, personId: string, active: boolean, until: string | null) {
    threadsSeq++
    threads.value = threads.value.map((t) => {
      if (t.id !== threadId) return t
      const rest = (t.yolo ?? []).filter((y) => y.personId !== personId)
      return { ...t, yolo: active && until ? [...rest, { personId, until }] : rest }
    })
  }

  function isMuted(target?: { notificationLevel?: NotificationLevel; mutedUntil?: string | null } | null): boolean {
    if (!target || target.notificationLevel !== 'Muted') return false
    return !target.mutedUntil || Date.parse(target.mutedUntil) > now.value
  }

  function setThreadMuteState(threadId: string, level: NotificationLevel, mutedUntil: string | null) {
    threadsSeq++
    threads.value = threads.value.map((t) => (t.id === threadId ? { ...t, notificationLevel: level, mutedUntil } : t))
  }

  function setRoomMuteState(roomId: string, level: NotificationLevel, mutedUntil: string | null) {
    directorySeq++
    rooms.value = rooms.value.map((r) => (r.id === roomId ? { ...r, notificationLevel: level, mutedUntil } : r))
  }

  async function markThreadRead(threadId: string, lastReadAt?: string | null, lastReadMessageId?: string | null) {
    const wasUnread = threads.value.some((t) => t.id === threadId && t.hasUnread)
    if (wasUnread) {
      threads.value = threads.value.map((t) => (t.id === threadId ? { ...t, hasUnread: false } : t))
      if (currentRoomId.value) {
        const anyUnreadLeft = threads.value.some((t) => t.hasUnread)
        rooms.value = rooms.value.map((r) =>
          r.id === currentRoomId.value
            ? { ...r, unreadCount: anyUnreadLeft ? Math.max(0, (r.unreadCount ?? 0) - 1) : 0 }
            : r,
        )
      }
    }
    await chatApi
      .markThreadRead(threadId, { lastReadAt: lastReadAt ?? null, lastReadMessageId: lastReadMessageId ?? null })
      .catch(() => {})
  }

  function beginSelfDelete(kind: 'thread' | 'room' | 'leave', id: string) {
    selfDeleting.add(`${kind}:${id}`)
  }

  function endSelfDelete(kind: 'thread' | 'room' | 'leave', id: string) {
    selfDeleting.delete(`${kind}:${id}`)
  }

  /** The open room is no longer this person's to be in: close its thread and the room, and tell the page to go home. */
  async function depart(roomId: string, flags: { own: boolean; removed?: boolean }) {
    departed.value = { roomId, threadId: null, at: Date.now(), own: flags.own, removed: flags.removed }
    await onDepartHook?.()
    currentRoomId.value = null
    threads.value = []
  }

  async function loadDirectory() {
    const seq = ++directorySeq
    // The room open when the read STARTS is the one it can speak for: a room opened after that was never in what was asked.
    const openAtStart = currentRoomId.value
    const [r, p, a] = await Promise.all([chatApi.listRooms(), chatApi.listPeople(), chatApi.listAgents()])
    // A newer read has started (or the rooms were set by a newer answer): this one is stale, and not even its lists are used.
    if (seq !== directorySeq) return
    ;[rooms.value, people.value, agents.value] = [r, p, a]
    const byId = new Map<string, ChatFolder>(folders.value.map((f) => [f.id, f]))
    for (const room of r) {
      if (room.folderId && room.folderName) {
        byId.set(room.folderId, { id: room.folderId, name: room.folderName })
      }
    }
    foldersSeq++
    folders.value = [...byId.values()]
    // Only an answer that came back says the open room is gone (a failed read throws above and leaves everything as it was).
    // An archived room is still listed, so it stays. Whoever left or deleted it themselves has their own toast; anyone else
    // was taken out of it, or it was deleted, and is told once.
    if (openAtStart && currentRoomId.value === openAtStart && !r.some((x) => x.id === openAtStart)) {
      const own = selfDeleting.has(`leave:${openAtStart}`) || selfDeleting.has(`room:${openAtStart}`)
      await depart(openAtStart, { own, removed: true })
    }
  }

  /** A directory read nobody waits for: a failure is dropped (the next event or reload corrects it), never an unhandled rejection. */
  function readDirectory() {
    void loadDirectory().catch(() => {})
  }

  async function openRoom(roomId: string | null) {
    if (roomId === currentRoomId.value && (roomId === null || threads.value.length)) return
    const seq = ++threadsSeq
    currentRoomId.value = roomId
    if (!roomId) {
      threads.value = []
      return
    }
    const list = await chatApi.listThreads(roomId)
    if (seq !== threadsSeq || currentRoomId.value !== roomId) return
    threads.value = sortThreads(stampThreadsCache(list))
    rememberListening(list)
  }

  /** Re-reads the room's threads (and who is listening in each) under a sequence guard. False when the read failed. */
  async function refreshThreads(roomId = currentRoomId.value): Promise<boolean> {
    if (!roomId) return true
    const seq = ++threadsSeq
    try {
      const list = await chatApi.listThreads(roomId)
      if (seq === threadsSeq && currentRoomId.value === roomId) {
        threads.value = sortThreads(stampThreadsCache(list))
        rememberListening(list)
      }
      return true
    } catch {
      // Best-effort; the next push or reload corrects it.
      return false
    }
  }

  /** Re-reads the open room's chats (and who is listening in each). False when the read failed; nothing changes then. */
  function refreshListening(): Promise<boolean> {
    return refreshThreads(currentRoomId.value)
  }

  async function openPrivateRoom(agentId: string) {
    const { roomId } = await chatApi.openPrivateRoom(agentId)
    if (!rooms.value.some((r) => r.id === roomId)) await loadDirectory()
    return roomId
  }

  async function openDirectRoom(personId: string) {
    const { roomId } = await chatApi.openDirectRoom(personId)
    if (!rooms.value.some((r) => r.id === roomId)) await loadDirectory()
    return roomId
  }

  async function ensureMainThread(roomId: string) {
    const { threadId } = await chatApi.openMainThread(roomId)
    rooms.value = rooms.value.map((r) => (r.id === roomId ? { ...r, mainThreadId: threadId } : r))
    void refreshListening()
    return threadId
  }

  async function startThread(title: string) {
    const roomId = currentRoomId.value
    if (!roomId) throw new Error('No room is open.')
    const { threadId } = await chatApi.startThread(roomId, title)
    const seq = ++threadsSeq
    const list = await chatApi.listThreads(roomId)
    if (seq === threadsSeq && currentRoomId.value === roomId) {
      threads.value = sortThreads(list)
      rememberListening(list)
    }
    return threadId
  }

  function handleMessageAlert(e: MessageAlertEvent, currentThreadId: string | null, navigate?: (path: string) => void) {
    if (e.threadId === currentThreadId) return

    if (e.roomId === currentRoomId.value) {
      if (threads.value.some((t) => t.id === e.threadId)) {
        touchThreadActivity(e.threadId, e.at, { hasUnread: true })
        const unreadThreads = threads.value.filter((t) => t.hasUnread).length
        rooms.value = rooms.value.map((r) =>
          r.id === e.roomId ? { ...r, lastActivityAt: e.at, unreadCount: Math.max(unreadThreads, r.unreadCount ?? 0, 1) } : r,
        )
      } else {
        void refreshListening()
        rooms.value = rooms.value.map((r) =>
          r.id === e.roomId ? { ...r, lastActivityAt: e.at, unreadCount: Math.max(1, r.unreadCount ?? 0) } : r,
        )
      }
    } else if (rooms.value.some((r) => r.id === e.roomId)) {
      rooms.value = rooms.value.map((r) =>
        r.id === e.roomId ? { ...r, lastActivityAt: e.at, unreadCount: Math.max(1, r.unreadCount ?? 0) } : r,
      )
    }

    readDirectory()

    if (e.notify && (typeof document === 'undefined' || document.visibilityState === 'visible')) {
      const targetPath =
        e.roomKind === 'Direct' || e.isMainThread ? `/rooms/${e.roomId}` : `/rooms/${e.roomId}/threads/${e.threadId}`
      const router = useChatDirectory().router
      const go = navigate ?? (router ? (path: string) => void router.push(path) : undefined)
      toast(e.title, {
        description: e.preview || undefined,
        action: go ? { label: 'Open', onClick: () => go(targetPath) } : undefined,
      })
    }
  }

  async function loadFolders() {
    const seq = ++foldersSeq
    const list = await chatApi.listChatFolders()
    if (seq !== foldersSeq) return
    folders.value = list.map((f) => ({ id: f.id, name: f.name }))
  }

  async function createFolder(name: string): Promise<ChatFolder> {
    const epoch = resetEpoch
    const res = await chatApi.createChatFolder(name)
    const created: ChatFolder = { id: res.id, name: res.name }
    if (epoch !== resetEpoch) return created
    directorySeq++
    foldersSeq++
    folders.value = [...folders.value.filter((f) => f.id !== created.id), created]
    return created
  }

  async function renameFolder(folderId: string, name: string): Promise<ChatFolder> {
    const epoch = resetEpoch
    const res = await chatApi.renameChatFolder(folderId, name)
    const updated: ChatFolder = { id: res.id, name: res.name }
    if (epoch !== resetEpoch) return updated
    directorySeq++
    foldersSeq++
    const exists = folders.value.some((f) => f.id === updated.id)
    folders.value = exists
      ? folders.value.map((f) => (f.id === updated.id ? updated : f))
      : [...folders.value, updated]
    rooms.value = rooms.value.map((r) =>
      r.folderId === folderId ? { ...r, folderName: updated.name } : r,
    )
    return updated
  }

  async function deleteFolder(folderId: string): Promise<void> {
    const epoch = resetEpoch
    await chatApi.deleteChatFolder(folderId)
    if (epoch !== resetEpoch) return
    directorySeq++
    foldersSeq++
    folders.value = folders.value.filter((f) => f.id !== folderId)
    rooms.value = rooms.value.map((r) =>
      r.folderId === folderId ? { ...r, folderId: null, folderName: null } : r,
    )
  }

  async function setRoomPinned(roomId: string, pinned: boolean): Promise<void> {
    const epoch = resetEpoch
    if (pinned) await chatApi.pinRoom(roomId)
    else await chatApi.unpinRoom(roomId)
    if (epoch !== resetEpoch) return
    directorySeq++
    rooms.value = rooms.value
      .map((r) => (r.id === roomId ? { ...r, pinnedAt: pinned ? (r.pinnedAt ?? new Date().toISOString()) : null } : r))
      .toSorted(compareRoomsByActivity)
  }

  async function assignRoomFolder(roomId: string, folderId: string | null): Promise<void> {
    const epoch = resetEpoch
    if (folderId) await chatApi.setRoomFolder(roomId, folderId)
    else await chatApi.clearRoomFolder(roomId)
    if (epoch !== resetEpoch) return
    directorySeq++
    const folderName = folderId ? (folders.value.find((f) => f.id === folderId)?.name ?? null) : null
    rooms.value = rooms.value.map((r) => (r.id === roomId ? { ...r, folderId, folderName } : r))
  }

  async function setThreadPinned(threadId: string, pinned: boolean): Promise<void> {
    const epoch = resetEpoch
    if (pinned) await chatApi.pinThread(threadId)
    else await chatApi.unpinThread(threadId)
    if (epoch !== resetEpoch) return
    threadsSeq++
    threads.value = threads.value.map((t) =>
      t.id === threadId ? { ...t, pinnedAt: pinned ? (t.pinnedAt ?? new Date().toISOString()) : null } : t,
    )
  }

  function resetDirectory() {
    resetEpoch++
    directorySeq++
    foldersSeq++
    threadsSeq++
    selfDeleting.clear()
    departed.value = null
    rooms.value = []
    folders.value = []
    people.value = []
    presence.value = {}
    agents.value = []
    threads.value = []
    currentRoomId.value = null
    listeningByThread.value = {}
  }

  return {
    rooms,
    folders,
    sortedFolders,
    people,
    presence,
    agents,
    threads,
    currentRoomId,
    departed,
    selfDeleting,
    listeningByThread,
    now,
    currentRoom,
    activeRooms,
    archivedRooms,
    personName,
    presenceOf,
    agentName,
    registerDepartHook,
    onPresenceSnapshot,
    onPresenceChanged,
    onListeningChanged,
    onPromptCacheChanged,
    rememberListening,
    removeThread,
    setThreadOffRecord,
    setThreadTitle,
    touchRoomActivity,
    touchThreadActivity,
    setThreadYoloState,
    isMuted,
    setThreadMuteState,
    setRoomMuteState,
    markThreadRead,
    beginSelfDelete,
    endSelfDelete,
    depart,
    loadDirectory,
    readDirectory,
    openRoom,
    refreshThreads,
    refreshListening,
    openPrivateRoom,
    openDirectRoom,
    ensureMainThread,
    startThread,
    handleMessageAlert,
    setFolders,
    loadFolders,
    createFolder,
    renameFolder,
    deleteFolder,
    setRoomPinned,
    assignRoomFolder,
    setThreadPinned,
    resetDirectory,
  }
})
