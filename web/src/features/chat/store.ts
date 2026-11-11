import { defineStore } from 'pinia'
import { computed, ref, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { createHub } from '@/shared/realtime/hub'
import * as chatApi from './api'
import type {
  AgentSummary,
  Approval,
  ApprovalDecidedForYouEvent,
  ApprovalRequestedEvent,
  ApprovalResolvedEvent,
  ChatMessage,
  Listening,
  ListeningChangedEvent,
  PersonSummary,
  Room,
  Thread,
  TimelineItem,
  ToolFinishedEvent,
  ToolStartedEvent,
  TurnCompletedEvent,
  TurnDeltaEvent,
  TurnFailedEvent,
  TurnResetEvent,
  TurnStartedEvent,
} from './types'

type Typing = { turnId: string; agent: string; text: string; tool?: string }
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
  const approvals = ref<Approval[]>([])
  const failures = ref<Failure[]>([])
  // Tool events can arrive out of order: finished call ids per turn, so a late start can't stick a line.
  const finishedCalls = new Map<string, Set<string>>()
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
    ...approvals.value.map((a) => ({ kind: 'approval' as const, key: `approval:${a.turnId}:${a.callId}`, approval: a })),
    ...failures.value.map((f) => ({ kind: 'failed' as const, key: `failed:${f.turnId}`, turnId: f.turnId, message: f.message, detail: f.detail })),
    ...typing.value.map((t) => ({ kind: 'typing' as const, key: `typing:${t.turnId}`, turnId: t.turnId, agentName: agentName(t.agent), text: t.text, tool: t.tool })),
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
    finishedCalls.delete(e.turnId)
  }

  function onTurnFailed(e: TurnFailedEvent) {
    if (!typing.value.some((t) => t.turnId === e.turnId)) return
    typing.value = typing.value.filter((t) => t.turnId !== e.turnId)
    finishedCalls.delete(e.turnId)
    failures.value.push({ turnId: e.turnId, message: e.message, detail: e.detail })
  }

  function onToolStarted(e: ToolStartedEvent) {
    if (finishedCalls.get(e.turnId)?.has(e.callId)) return
    const bubble = typing.value.find((t) => t.turnId === e.turnId)
    if (bubble) {
      // Streamed text alongside tool calls is never posted as a reply: drop it.
      bubble.text = ''
      bubble.tool = e.tool
    }
  }

  function onToolFinished(e: ToolFinishedEvent) {
    const set = finishedCalls.get(e.turnId) ?? new Set<string>()
    set.add(e.callId)
    finishedCalls.set(e.turnId, set)
    const bubble = typing.value.find((t) => t.turnId === e.turnId)
    if (bubble) bubble.tool = undefined
  }

  function onTurnReset(e: TurnResetEvent) {
    const bubble = typing.value.find((t) => t.turnId === e.turnId)
    if (bubble) bubble.text = ''
  }

  function onApprovalRequested(e: ApprovalRequestedEvent) {
    if (e.threadId !== currentThreadId.value) return
    const { threadId: _threadId, ...approval } = e
    if (!approvals.value.some((x) => x.turnId === e.turnId && x.callId === e.callId)) approvals.value.push(approval)
    typing.value = typing.value.filter((t) => t.turnId !== e.turnId)
  }

  function onApprovalResolved(e: ApprovalResolvedEvent) {
    approvals.value = approvals.value.filter((x) => !(x.turnId === e.turnId && x.callId === e.callId))
  }

  function onApprovalDecidedForYou(e: ApprovalDecidedForYouEvent) {
    toast.info(`${e.byName} ${e.granted ? 'approved' : 'declined'} ${e.tool} for you.`)
  }

  async function approve(a: Approval) {
    const threadId = currentThreadId.value
    if (!threadId) return
    try {
      await chatApi.grantApproval(threadId, a.turnId, a.callId)
      approvals.value = approvals.value.filter((x) => !(x.turnId === a.turnId && x.callId === a.callId))
    } catch (e) {
      toast.error(e instanceof ApiError ? e.message : 'That could not be approved.')
      if (currentThreadId.value === threadId) approvals.value = await chatApi.listApprovals(threadId).catch(() => approvals.value)
    }
  }

  async function deny(a: Approval) {
    const threadId = currentThreadId.value
    if (!threadId) return
    try {
      await chatApi.denyApproval(threadId, a.turnId, a.callId)
      approvals.value = approvals.value.filter((x) => !(x.turnId === a.turnId && x.callId === a.callId))
    } catch (e) {
      toast.error(e instanceof ApiError ? e.message : 'That could not be declined.')
      if (currentThreadId.value === threadId) approvals.value = await chatApi.listApprovals(threadId).catch(() => approvals.value)
    }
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
        toolStarted: onToolStarted as (p: never) => void,
        toolFinished: onToolFinished as (p: never) => void,
        approvalRequested: onApprovalRequested as (p: never) => void,
        approvalResolved: onApprovalResolved as (p: never) => void,
        approvalDecidedForYou: onApprovalDecidedForYou as (p: never) => void,
        turnReset: onTurnReset as (p: never) => void,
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
      approvals.value = []
      failures.value = []
      messages.value = []
      finishedCalls.clear()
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
      const pending = await chatApi.listApprovals(threadId).catch(() => [])
      if (currentThreadId.value === threadId) approvals.value = pending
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
    approvals.value = []
    failures.value = []
    finishedCalls.clear()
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
    approvals, onToolStarted, onToolFinished, onTurnReset, onApprovalRequested, onApprovalResolved, onApprovalDecidedForYou, approve, deny,
    loadDirectory, openRoom, openThread, openPrivateRoom, startThread, send, sendAway,
  }
})

export function titleFrom(text: string): string {
  const firstLine = text.trim().split('\n')[0] ?? ''
  return firstLine.length > 60 ? `${firstLine.slice(0, 57).trimEnd()}…` : firstLine || 'New conversation'
}
