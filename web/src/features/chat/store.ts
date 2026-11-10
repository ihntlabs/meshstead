import { defineStore } from 'pinia'
import { computed, ref, shallowRef, watch } from 'vue'
import { useSession } from '@/features/auth/store'
import { createHub } from '@/shared/realtime/hub'
import * as chatApi from './api'
import type {
  AgentSummary,
  ChatMessage,
  Listening,
  ListeningChangedEvent,
  PersonSummary,
  Room,
  Thread,
  TimelineItem,
  TurnCompletedEvent,
  TurnDeltaEvent,
  TurnFailedEvent,
  TurnStartedEvent,
} from './types'

type Typing = { turnId: string; agent: string; text: string }
type Failure = { turnId: string; message: string; detail?: string }

/** Rooms, the open thread, and its live turn — fed by the API and the chat hub. */
export const useChat = defineStore('chat', () => {
  const rooms = ref<Room[]>([])
  const people = ref<PersonSummary[]>([])
  const agents = ref<AgentSummary[]>([])
  const threads = ref<Thread[]>([])
  const currentRoomId = ref<string | null>(null)
  const currentThreadId = ref<string | null>(null)
  const messages = ref<ChatMessage[]>([])
  const typing = ref<Typing[]>([])
  const failures = ref<Failure[]>([])
  const sending = ref(false)
  const loadingThread = ref(false)
  const hub = shallowRef<ReturnType<typeof createHub> | null>(null)
  const listeningByThread = ref<Record<string, Listening[]>>({})
  // Listening expires on the clock, not on an event; re-check twice a minute.
  const now = ref(Date.now())
  setInterval(() => (now.value = Date.now()), 30_000)

  const currentRoom = computed(() => rooms.value.find((r) => r.id === currentRoomId.value) ?? null)
  const currentThread = computed(() => threads.value.find((t) => t.id === currentThreadId.value) ?? null)
  const personName = (id: string) => people.value.find((p) => p.id === id)?.displayName ?? 'Someone'
  const agentName = (id: string) => agents.value.find((a) => a.id === id)?.displayName ?? id

  const timeline = computed<TimelineItem[]>(() => [
    ...messages.value.map((m) => ({ kind: 'message' as const, key: m.messageId, message: m })),
    ...failures.value.map((f) => ({ kind: 'failed' as const, key: `failed:${f.turnId}`, turnId: f.turnId, message: f.message, detail: f.detail })),
    ...typing.value.map((t) => ({ kind: 'typing' as const, key: `typing:${t.turnId}`, turnId: t.turnId, agentName: agentName(t.agent), text: t.text })),
  ])

  /** Agents listening in the open thread right now. */
  const listening = computed(() =>
    (currentThreadId.value ? (listeningByThread.value[currentThreadId.value] ?? []) : []).filter((l) => Date.parse(l.expiresAt) > now.value),
  )

  /** True while an agent is answering in the open thread. */
  const answering = computed(() => typing.value.length > 0)
  /** The composer stays usable during and after a turn: new messages queue behind the running turn. */
  const composerDisabled = computed(() => sending.value || (!currentThreadId.value && !currentRoomId.value))

  // --- hub events -----------------------------------------------------------------------------

  function addMessage(m: ChatMessage) {
    if (!messages.value.some((x) => x.messageId === m.messageId)) messages.value.push(m)
  }

  function onMessagePosted(m: ChatMessage) {
    if (m.threadId !== currentThreadId.value) return
    if (m.turnId) typing.value = typing.value.filter((t) => t.turnId !== m.turnId)
    addMessage(m)
  }

  function onTurnStarted(e: TurnStartedEvent) {
    if (e.threadId !== currentThreadId.value) return
    if (!typing.value.some((t) => t.turnId === e.turnId)) typing.value.push({ turnId: e.turnId, agent: e.agent, text: '' })
  }

  function onTurnDelta(e: TurnDeltaEvent) {
    const bubble = typing.value.find((t) => t.turnId === e.turnId)
    if (bubble) bubble.text += e.text
  }

  function onTurnCompleted(e: TurnCompletedEvent) {
    typing.value = typing.value.filter((t) => t.turnId !== e.turnId)
  }

  function onTurnFailed(e: TurnFailedEvent) {
    if (!typing.value.some((t) => t.turnId === e.turnId)) return
    typing.value = typing.value.filter((t) => t.turnId !== e.turnId)
    failures.value.push({ turnId: e.turnId, message: e.message, detail: e.detail })
  }

  function onListeningChanged(e: ListeningChangedEvent) {
    now.value = Date.now()
    listeningByThread.value = { ...listeningByThread.value, [e.threadId]: e.listening }
  }

  function rememberListening(list: Thread[]) {
    const next = { ...listeningByThread.value }
    for (const t of list) next[t.id] = t.listening ?? []
    listeningByThread.value = next
  }

  async function sendAway(agentId: string) {
    const threadId = currentThreadId.value
    if (!threadId) return
    await chatApi.sendAway(threadId, agentId)
    onListeningChanged({ threadId, listening: (listeningByThread.value[threadId] ?? []).filter((l) => l.agent !== agentId) })
  }

  function connect() {
    hub.value ??= createHub(
      {
        messagePosted: onMessagePosted as (p: never) => void,
        turnStarted: onTurnStarted as (p: never) => void,
        turnDelta: onTurnDelta as (p: never) => void,
        turnCompleted: onTurnCompleted as (p: never) => void,
        turnFailed: onTurnFailed as (p: never) => void,
        listeningChanged: onListeningChanged as (p: never) => void,
      },
      () => {
        // Anything said while we were away arrives with the reload.
        if (currentThreadId.value) void openThread(currentThreadId.value, true)
      },
    )
  }

  // --- loading --------------------------------------------------------------------------------

  async function loadDirectory() {
    ;[rooms.value, people.value, agents.value] = await Promise.all([chatApi.listRooms(), chatApi.listPeople(), chatApi.listAgents()])
  }

  async function openRoom(roomId: string | null) {
    if (roomId === currentRoomId.value && (roomId === null || threads.value.length)) return
    currentRoomId.value = roomId
    threads.value = roomId ? await chatApi.listThreads(roomId) : []
    rememberListening(threads.value)
  }

  async function openThread(threadId: string | null, reload = false) {
    if (threadId === currentThreadId.value && !reload) return
    const previous = currentThreadId.value
    currentThreadId.value = threadId
    if (!reload) {
      typing.value = []
      failures.value = []
      messages.value = []
    }
    if (previous && previous !== threadId) void hub.value?.leave(previous).catch(() => {})
    if (!threadId) return

    loadingThread.value = !reload
    try {
      connect()
      await hub.value!.join(threadId).catch(() => {}) // live updates are a bonus; history below is authoritative
      // Who's listening may have changed while this client wasn't joined to the thread (another
      // thread was open, or the connection dropped): re-read it rather than trust the last push.
      void refreshListening()
      const history = await chatApi.readMessages(threadId)
      if (currentThreadId.value === threadId) {
        const seen = new Set(history.map((m) => m.messageId))
        messages.value = [...history, ...messages.value.filter((m) => !seen.has(m.messageId) && m.threadId === threadId)]
      }
    } finally {
      loadingThread.value = false
    }
  }

  async function refreshListening() {
    const roomId = currentRoomId.value
    if (!roomId) return
    try {
      const list = await chatApi.listThreads(roomId)
      if (currentRoomId.value === roomId) {
        threads.value = list
        rememberListening(list)
      }
    } catch {
      // Best-effort; the next push or reload corrects it.
    }
  }

  async function openPrivateRoom(agentId: string) {
    const { roomId } = await chatApi.openPrivateRoom(agentId)
    if (!rooms.value.some((r) => r.id === roomId)) rooms.value = await chatApi.listRooms()
    return roomId
  }

  async function startThread(title: string) {
    if (!currentRoomId.value) throw new Error('No room is open.')
    const { threadId } = await chatApi.startThread(currentRoomId.value, title)
    threads.value = await chatApi.listThreads(currentRoomId.value)
    rememberListening(threads.value)
    return threadId
  }

  /** Sends as the signed-in person. With no thread open, starts one titled from the message. Returns the thread id. */
  async function send(text: string): Promise<string> {
    sending.value = true
    try {
      const threadId = currentThreadId.value ?? (await startThread(titleFrom(text)))
      if (threadId !== currentThreadId.value) await openThread(threadId)
      const { messageId } = await chatApi.postMessage(threadId, text)
      const me = useSession().me
      addMessage({
        messageId,
        threadId,
        authorKind: 'Person',
        authorId: me?.personId ?? '',
        authorName: me?.displayName ?? personName(me?.personId ?? ''),
        text,
        at: new Date().toISOString(),
        turnId: null,
      })
      return threadId
    } finally {
      sending.value = false
    }
  }

  /** Forget everything about the previous person: state and the hub connection their cookie opened. */
  function reset() {
    const old = hub.value
    hub.value = null
    void old?.stop().catch(() => {})
    rooms.value = []
    people.value = []
    agents.value = []
    threads.value = []
    currentRoomId.value = null
    currentThreadId.value = null
    messages.value = []
    typing.value = []
    failures.value = []
    listeningByThread.value = {}
  }

  // A shared device: when the signed-in person changes or signs out, nothing of theirs stays.
  const session = useSession()
  watch(
    () => session.me?.personId ?? null,
    (now, before) => {
      if (now !== before) reset()
    },
  )

  return {
    reset,
    rooms, people, agents, threads, currentRoomId, currentThreadId, messages, sending, loadingThread,
    currentRoom, currentThread, timeline, answering, composerDisabled, personName, agentName, listening,
    onMessagePosted, onTurnStarted, onTurnDelta, onTurnCompleted, onTurnFailed, onListeningChanged,
    loadDirectory, openRoom, openThread, openPrivateRoom, startThread, send, sendAway,
  }
})

export function titleFrom(text: string): string {
  const firstLine = text.trim().split('\n')[0] ?? ''
  return firstLine.length > 60 ? `${firstLine.slice(0, 57).trimEnd()}…` : firstLine || 'New conversation'
}
