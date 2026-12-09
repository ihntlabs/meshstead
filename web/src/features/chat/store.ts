import { defineStore } from 'pinia'
import { computed, ref, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { queryClient } from '@/shared/query/client'
import { keys } from '@/shared/query/keys'
import { createHub } from '@/shared/realtime/hub'
import * as chatApi from './api'
import { getVoiceStatus, type VoiceStatus } from '@/features/voice/voiceApi'
import type {
  ActivePreview,
  AgentSummary,
  Approval,
  ApprovalDecidedForYouEvent,
  ApprovalMode,
  ApprovalRequestedEvent,
  ApprovalResolvedEvent,
  BackgroundProcessActivity,
  BoardChangedEvent,
  ChatMessage,
  Checkpoint,
  CheckpointsChangedEvent,
  ComposerAttachment,
  GifStatus,
  Listening,
  ListeningChangedEvent,
  MessageDeletedEvent,
  MessageEditedEvent,
  MessageAlertEvent,
  MessageAttachment,
  MessageReactionGroup,
  MessageReactionsChangedEvent,
  NotificationLevel,
  PersonSummary,
  PresenceStatus,
  PreviewConfig,
  Room,
  RoomChangedEvent,
  RoomDeletedEvent,
  RunningTurn,
  SteeringNote,
  SubagentRunActivity,
  Thread,
  ThreadActivityChangedEvent,
  ThreadChangedEvent,
  ThreadDeletedEvent,
  TimelineItem,
  ToolFinishedEvent,
  ToolStartedEvent,
  TurnCompletedEvent,
  TurnDeltaEvent,
  TurnFailedEvent,
  TurnPart,
  TurnResetEvent,
  TurnStartedEvent,
  TurnSteeredEvent,
  VaultRequest,
  VaultSubmitPayload,
} from './types'

/**
 * A turn in progress: `narration` is what the agent said between tool calls, oldest first; `text` is streaming now. `startedAt` is when
 * the turn began (the server's clock when it said, else when the browser heard of it); `arrivedAt` is when the browser first heard of
 * it, which a reconnect reads to tell a bubble the server's list could not know of from one that has gone.
 */
type Typing = { turnId: string; agent: string; text: string; narration: string[]; steering: SteeringNote[]; tool?: string; listening?: boolean; startedAt: number; step?: number; arrivedAt: number; rebuilt?: boolean; queued?: boolean }

function appendSteeringNote(list: SteeringNote[], note: SteeringNote) {
  if (!list.some((n) => n.at === note.at && n.by === note.by && n.text === note.text)) {
    list.push(note)
  }
}
/** A time the server sent, as milliseconds; now when it sent none (an older server) or sent something unreadable. */
const timeOf = (iso?: string | null) => {
  const t = iso ? Date.parse(iso) : Number.NaN
  return Number.isNaN(t) ? Date.now() : t
}
type Failure = { turnId: string; message: string; detail?: string }

/** HTTP reason phrases: an error whose whole message is one of these says nothing a person can act on. */
const BARE_STATUS = new Set(
  ['bad request', 'unauthorized', 'forbidden', 'not found', 'method not allowed', 'conflict', 'gone', 'precondition failed',
    'payload too large', 'unprocessable entity', 'unprocessable content', 'too many requests', 'internal server error',
    'not implemented', 'bad gateway', 'service unavailable', 'gateway timeout'],
)

const MEMBERS_PANEL_STORAGE_KEY = 'meshstead.chat.membersPanelOpen'

function readMembersPanelPreferredOpen(): boolean {
  try {
    return localStorage.getItem(MEMBERS_PANEL_STORAGE_KEY) !== 'false'
  } catch {
    return true
  }
}

/** Rooms, the open thread, and its live turn — fed by the API and the chat hub. */
export const useChat = defineStore('chat', () => {
  const membersPanelPreferredOpen = ref<boolean>(readMembersPanelPreferredOpen())
  function setMembersPanelPreferredOpen(open: boolean) {
    membersPanelPreferredOpen.value = open
    try {
      localStorage.setItem(MEMBERS_PANEL_STORAGE_KEY, String(open))
    } catch {
      // Ignore storage errors (e.g. private browsing)
    }
  }
  const rooms = ref<Room[]>([])
  const people = ref<PersonSummary[]>([])
  const presence = ref<Record<string, Exclude<PresenceStatus, 'offline'>>>({})
  const agents = ref<AgentSummary[]>([])
  const threads = ref<Thread[]>([])
  const currentRoomId = ref<string | null>(null)
  const currentThreadId = ref<string | null>(null)
  /**
   * A room or chat we had open was deleted: the page with it open navigates away. `threadId` null means the whole room is gone.
   * `own` says this person is the one who deleted it (or left it), whose own flow already says so: the page adds no notice
   * of its own. `removed` says the room is gone from this person's directory without a delete: someone took them out of it.
   */
  const departed = ref<{ roomId: string; threadId: string | null; at: number; own?: boolean; removed?: boolean } | null>(null)
  /** Deletes and leaves this person has sent and not yet seen come back, as `thread:<id>`, `room:<id>` or `leave:<id>`; see `beginSelfDelete`. */
  const selfDeleting = new Set<string>()
  const messages = ref<ChatMessage[]>([])
  const typing = ref<Typing[]>([])
  const approvals = ref<Approval[]>([])
  const vaultRequests = ref<VaultRequest[]>([])
  const pendingVaultRequests = ref(new Set<string>())
  const vaultErrors = ref<Record<string, string>>({})
  const checkpoints = ref<Checkpoint[]>([])
  const subagentRuns = ref<SubagentRunActivity[]>([])
  const backgroundProcesses = ref<BackgroundProcessActivity[]>([])
  const boardChangedListeners = new Set<(event: BoardChangedEvent) => void>()
  const undoError = ref<string | null>(null)
  /** An undo or redo is on its way: the buttons go quiet and a second tap does nothing. */
  const undoBusy = ref(false)
  const failures = ref<Failure[]>([])
  /** The parts a turn has drawn (files and the like), per turn id; deduplicated by part and in the thread's order. */
  const parts = ref<Record<string, TurnPart[]>>({})
  /** Most recent live agent-shared desktop screen pushed over SignalR on the active thread. */
  const latestLiveScreen = ref<{ partId: string; threadId: string; agent: string; viewOnly: boolean } | null>(null)
  // Tool events can arrive out of order: started and finished call ids per turn, so a late start can't stick a line.
  const startedCalls = new Map<string, Set<string>>()
  const finishedCalls = new Map<string, Set<string>>()
  // Turns this client has heard end (completed, failed or answered) in the open thread: a running-turns list read before the end must not bring one back.
  const endedTurns = new Set<string>()
  const sending = ref(false)
  const loadingThread = ref(false)
  // A decision in flight, keyed `${turnId}:${callId}`: the card's buttons go quiet while it runs.
  const pendingApprovals = ref(new Set<string>())
  const hub = shallowRef<ReturnType<typeof createHub> | null>(null)
  const previewConfig = ref<PreviewConfig>({ enabled: false, wildcard: false })
  let previewConfigLoaded = false
  const voiceStatus = ref<VoiceStatus>({ sttEnabled: false, ttsEnabled: false, maxAudioBytes: 25 * 1024 * 1024 })
  let voiceStatusLoaded = false
  const gifStatus = ref<GifStatus>({ enabled: false })
  let gifStatusLoaded = false
  const activePreviews = ref<ActivePreview[]>([])
  const listeningByThread = ref<Record<string, Listening[]>>({})
  let alertNavigator: ((path: string) => void) | null = null
  function setAlertNavigator(fn: ((path: string) => void) | null) {
    alertNavigator = fn
  }
  // Listening expires on the clock, not on an event; re-check twice a minute.
  const now = ref(Date.now())
  setInterval(() => (now.value = Date.now()), 30_000)

  const currentRoom = computed(() => rooms.value.find((r) => r.id === currentRoomId.value) ?? null)
  const currentThread = computed(() => threads.value.find((t) => t.id === currentThreadId.value) ?? null)
  /** The shared rooms, split by whether they are archived: the room list shows one side, the archive the other. */
  const activeRooms = computed(() => rooms.value.filter((r) => !r.archivedAt))
  const archivedRooms = computed(() => rooms.value.filter((r) => r.archivedAt))
  const personName = (id: string) => people.value.find((p) => p.id === id)?.displayName ?? 'Someone'
  const presenceOf = (personId: string | null | undefined): PresenceStatus =>
    (personId ? presence.value[personId] ?? 'offline' : 'offline')
  const agentName = (id: string) => agents.value.find((a) => a.id === id)?.displayName ?? id

  function hasOtherActiveTurn(turnId: string): boolean {
    return typing.value.some((t) => t.turnId !== turnId && !t.queued && !approvals.value.some((a) => a.turnId === t.turnId))
  }

  /**
   * A turn's bubble stays while its approval card is up, and sits above the card so the log reads top
   * to bottom: what the agent said, then what it's asking. `waiting` says whose decision it waits on.
   */
  const timeline = computed<TimelineItem[]>(() => {
    const bubble = (t: Typing) => {
      const asks = approvals.value.filter((a) => a.turnId === t.turnId)
      const waiting = asks.length
        ? (asks.some((a) => a.canApprove) ? ('you' as const) : ('someone' as const))
        : (t.queued && !t.tool && !t.text ? ('queued' as const) : undefined)
      // A turn the browser rebuilt from the list, with no tool and no card in this viewer's hands (a parked turn whose card they may not see), has
      // nothing honest to say but that it is working: never "thinking" with a clock that has run for hours.
      const neutral = !!t.rebuilt && !t.tool && !waiting
      return { kind: 'typing' as const, key: `typing:${t.turnId}`, turnId: t.turnId, agent: t.agent, agentName: agentName(t.agent), listening: t.listening, text: t.text, narration: t.narration, steering: t.steering, tool: t.tool, startedAt: t.startedAt, step: t.step, waiting, neutral }
    }
    const asking = new Set(approvals.value.map((a) => a.turnId))
    const items: TimelineItem[] = [
      ...messages.value.map((m) => ({ kind: 'message' as const, key: m.messageId, message: m })),
      ...typing.value.filter((t) => asking.has(t.turnId)).map(bubble),
      ...approvals.value.map((a) => ({ kind: 'approval' as const, key: `approval:${a.turnId}:${a.callId}`, approval: a })),
      ...failures.value.map((f) => ({ kind: 'failed' as const, key: `failed:${f.turnId}`, turnId: f.turnId, message: f.message, detail: f.detail })),
      ...typing.value.filter((t) => !asking.has(t.turnId)).map(bubble),
    ]
    // A turn's files sit straight after its last message; with none, after its bubble, then its failure.
    const unanchored: { turnId: string; list: TurnPart[] }[] = []
    for (const [turnId, list] of Object.entries(parts.value)) {
      if (!list.length) continue
      const afterMessage = items.reduce((last, item, i) => (item.kind === 'message' && item.message.turnId === turnId ? i : last), -1)
      const afterTyping = items.findIndex((item) => item.kind === 'typing' && item.turnId === turnId)
      const afterFailed = items.findIndex((item) => item.kind === 'failed' && item.turnId === turnId)
      const at = afterMessage >= 0 ? afterMessage : afterTyping >= 0 ? afterTyping : afterFailed
      if (at >= 0) items.splice(at + 1, 0, { kind: 'files', key: `files:${turnId}`, turnId, parts: list })
      else unanchored.push({ turnId, list })
    }
    // With nothing of its turn loaded (its answer is older than the last 100 messages, or it failed before this reload), a
    // turn's files sit by time among the messages: after the last one no newer than its first file, ahead of what is live
    // now. A file older than the oldest loaded message belongs to history that isn't loaded, so it isn't shown.
    const oldest = messages.value.reduce((min, m) => Math.min(min, Date.parse(m.at)), Infinity)
    const shown = unanchored
      .map(({ turnId, list }) => ({ turnId, list: oldest === Infinity ? list : list.filter((p) => Date.parse(p.at) >= oldest) }))
      .filter((row) => row.list.length)
      .sort((a, b) => Date.parse(a.list[0]!.at) - Date.parse(b.list[0]!.at) || a.list[0]!.seq - b.list[0]!.seq)
    for (const { turnId, list } of shown) {
      const t = Date.parse(list[0]!.at)
      const newer = items.findIndex((item) =>
        item.kind === 'message' ? Date.parse(item.message.at) > t : item.kind === 'typing' || item.kind === 'approval' || item.kind === 'failed')
      items.splice(newer >= 0 ? newer : items.length, 0, { kind: 'files', key: `files:${turnId}`, turnId, parts: list })
    }
    // Vault cards sit chronologically in the thread by createdAt (after messages/files of the turn that created them,
    // before any later user/agent replies, and updated in place upon submission or cancellation).
    for (const vr of [...vaultRequests.value].sort((a, b) => Date.parse(a.createdAt) - Date.parse(b.createdAt))) {
      const created = Date.parse(vr.createdAt)
      const at = items.findIndex((item) =>
        item.kind === 'message' ? Date.parse(item.message.at) > created
        : item.kind === 'typing' || item.kind === 'approval' || item.kind === 'failed')
      items.splice(at >= 0 ? at : items.length, 0, { kind: 'vault', key: `vault:${vr.id}`, vaultRequest: vr })
    }
    return items
  })

  /** Agents listening in the open thread right now. */
  const listening = computed(() =>
    (currentThreadId.value ? (listeningByThread.value[currentThreadId.value] ?? []) : []).filter((l) => Date.parse(l.expiresAt) > now.value),
  )

  /** True while an agent is answering in the open thread. */
  const answering = computed(() => typing.value.length > 0)
  /** The composer stays usable during and after a turn: new messages queue behind the running turn. */
  const composerDisabled = computed(() => sending.value || (!currentThreadId.value && !currentRoomId.value) || currentRoom.value?.archivedAt != null)

  // --- hub events -----------------------------------------------------------------------------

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

  function onMessageAlert(e: MessageAlertEvent) {
    if (e.threadId === currentThreadId.value) return

    if (e.roomId === currentRoomId.value) {
      if (threads.value.some((t) => t.id === e.threadId)) {
        threadsSeq++
        threads.value = threads.value.map((t) =>
          t.id === e.threadId ? { ...t, hasUnread: true, lastMessageAt: e.at } : t,
        )
        const unreadThreads = threads.value.filter((t) => t.hasUnread).length
        rooms.value = rooms.value.map((r) =>
          r.id === e.roomId ? { ...r, unreadCount: Math.max(unreadThreads, r.unreadCount ?? 0, 1) } : r,
        )
      } else {
        void refreshListening()
        rooms.value = rooms.value.map((r) =>
          r.id === e.roomId ? { ...r, unreadCount: Math.max(1, r.unreadCount ?? 0) } : r,
        )
      }
    } else if (rooms.value.some((r) => r.id === e.roomId)) {
      rooms.value = rooms.value.map((r) =>
        r.id === e.roomId ? { ...r, unreadCount: Math.max(1, r.unreadCount ?? 0) } : r,
      )
    }

    readDirectory()

    if (e.notify && (typeof document === 'undefined' || document.visibilityState === 'visible')) {
      const targetPath =
        e.roomKind === 'Direct' || e.isMainThread ? `/rooms/${e.roomId}` : `/rooms/${e.roomId}/threads/${e.threadId}`
      toast(e.title, {
        description: e.preview || undefined,
        action: alertNavigator ? { label: 'Open', onClick: () => alertNavigator!(targetPath) } : undefined,
      })
    }
  }

  function addMessage(m: ChatMessage) {
    if (!messages.value.some((x) => x.messageId === m.messageId)) messages.value.push(m)
  }

  function onMessagePosted(m: ChatMessage) {
    if (m.threadId !== currentThreadId.value) return
    if (m.turnId) {
      endedTurns.add(m.turnId)
      typing.value = typing.value.filter((t) => t.turnId !== m.turnId)
    }
    addMessage(m)
    threads.value = threads.value.map((t) => (t.id === m.threadId ? { ...t, lastMessageAt: m.at, hasUnread: false } : t))
    void markThreadRead(m.threadId, m.at, m.messageId)
  }

  function onMessageEdited(e: MessageEditedEvent) {
    if (e.threadId !== currentThreadId.value) return
    messages.value = messages.value.map((m) =>
      m.messageId === e.messageId ? { ...m, text: e.text, editedAt: e.editedAt } : m,
    )
  }

  async function editMessage(threadId: string, messageId: string, text: string) {
    const res = await chatApi.editMessage(threadId, messageId, text)
    if (threadId === currentThreadId.value) {
      messages.value = messages.value.map((m) =>
        m.messageId === res.messageId ? { ...m, text: res.text, editedAt: res.editedAt } : m,
      )
    }
    return res
  }

  function onMessageDeleted(e: MessageDeletedEvent) {
    if (e.threadId !== currentThreadId.value) return
    messages.value = messages.value.filter((m) => m.messageId !== e.messageId)
  }

  async function deleteMessage(threadId: string, messageId: string) {
    await chatApi.deleteMessage(threadId, messageId)
    if (threadId === currentThreadId.value) {
      messages.value = messages.value.filter((m) => m.messageId !== messageId)
    }
  }

  function onMessageReactionsChanged(e: MessageReactionsChangedEvent) {
    if (e.threadId !== currentThreadId.value) return
    messages.value = messages.value.map((m) =>
      m.messageId === e.messageId ? { ...m, reactions: e.reactions } : m,
    )
  }

  async function toggleReaction(threadId: string, messageId: string, emoji: string) {
    const target = messages.value.find((m) => m.messageId === messageId && m.threadId === threadId)
    const previousReactions = target?.reactions ?? []
    const meId = session.me?.personId
    const meName = session.me?.displayName ?? 'You'
    const existingGroup = previousReactions.find((g) => g.emoji === emoji)
    const alreadyReacted = Boolean(meId && existingGroup?.reactors.some((r) => r.kind === 'Person' && r.id === meId))

    if (target && meId && threadId === currentThreadId.value) {
      let optimistic: MessageReactionGroup[]
      if (alreadyReacted) {
        optimistic = previousReactions
          .map((g) =>
            g.emoji === emoji
              ? { ...g, reactors: g.reactors.filter((r) => !(r.kind === 'Person' && r.id === meId)) }
              : g,
          )
          .filter((g) => g.reactors.length > 0)
      } else if (existingGroup) {
        optimistic = previousReactions.map((g) =>
          g.emoji === emoji
            ? { ...g, reactors: [...g.reactors, { kind: 'Person', id: meId, name: meName }] }
            : g,
        )
      } else {
        optimistic = [...previousReactions, { emoji, reactors: [{ kind: 'Person', id: meId, name: meName }] }]
      }
      messages.value = messages.value.map((m) =>
        m.messageId === messageId ? { ...m, reactions: optimistic } : m,
      )
    }

    try {
      const res = alreadyReacted
        ? await chatApi.removeMessageReaction(threadId, messageId, emoji)
        : await chatApi.addMessageReaction(threadId, messageId, emoji)
      if (res.threadId === currentThreadId.value) {
        messages.value = messages.value.map((m) =>
          m.messageId === res.messageId ? { ...m, reactions: res.reactions } : m,
        )
      }
      return res
    } catch (err) {
      if (target && threadId === currentThreadId.value) {
        messages.value = messages.value.map((m) =>
          m.messageId === messageId ? { ...m, reactions: previousReactions } : m,
        )
      }
      throw err
    }
  }

  function onTurnStarted(e: TurnStartedEvent) {
    if (e.threadId !== currentThreadId.value) return
    const existing = typing.value.find((t) => t.turnId === e.turnId)
    if (existing) {
      existing.queued = false
      existing.rebuilt = false
    } else {
      typing.value.push({ turnId: e.turnId, agent: e.agent, text: '', narration: [], steering: [], listening: e.listening, startedAt: timeOf(e.startedAt), arrivedAt: Date.now() })
    }
  }

  function onTurnSteered(e: TurnSteeredEvent) {
    if (e.threadId !== currentThreadId.value) return
    const bubble = typing.value.find((t) => t.turnId === e.turnId)
    if (bubble) appendSteeringNote(bubble.steering, { by: e.by, byName: e.byName, text: e.text, at: e.at })
  }

  function onTurnDelta(e: TurnDeltaEvent) {
    const bubble = typing.value.find((t) => t.turnId === e.turnId)
    if (bubble) {
      bubble.queued = false
      bubble.text += e.text
    }
  }

  function onTurnCompleted(e: TurnCompletedEvent) {
    endedTurns.add(e.turnId)
    typing.value = typing.value.filter((t) => t.turnId !== e.turnId)
    startedCalls.delete(e.turnId)
    finishedCalls.delete(e.turnId)
    if (currentThreadId.value) void reloadCheckpoints(currentThreadId.value)
  }

  function onTurnFailed(e: TurnFailedEvent) {
    endedTurns.add(e.turnId)
    // Forgive the turn even without a bubble: a reset turn may run the same calls again.
    startedCalls.delete(e.turnId)
    finishedCalls.delete(e.turnId)
    // Every finished turn may have changed files, bubble or not.
    if (currentThreadId.value) void reloadCheckpoints(currentThreadId.value)
    if (!typing.value.some((t) => t.turnId === e.turnId)) return
    typing.value = typing.value.filter((t) => t.turnId !== e.turnId)
    failures.value.push({ turnId: e.turnId, message: e.message, detail: e.detail })
  }

  function onToolStarted(e: ToolStartedEvent) {
    if (finishedCalls.get(e.turnId)?.has(e.callId)) return
    const started = startedCalls.get(e.turnId) ?? new Set<string>()
    started.add(e.callId)
    startedCalls.set(e.turnId, started)
    const bubble = typing.value.find((t) => t.turnId === e.turnId)
    if (bubble) {
      // Streamed text alongside tool calls is never posted as a reply, but it tells the reader what the
      // agent is doing: keep it on the bubble as a narration line, and start the live text afresh.
      const said = bubble.text.trim()
      if (said) bubble.narration.push(said)
      bubble.text = ''
      bubble.tool = e.tool
      // This client has now heard the turn work live: it is no longer one the browser knows nothing of.
      bubble.rebuilt = false
      bubble.queued = false
      // The step the event names, or none: a server that sends no step (before it does) must not leave an older number on the line.
      bubble.step = e.step
    }
  }

  function onToolFinished(e: ToolFinishedEvent) {
    const finished = finishedCalls.get(e.turnId) ?? new Set<string>()
    finished.add(e.callId)
    finishedCalls.set(e.turnId, finished)
    const bubble = typing.value.find((t) => t.turnId === e.turnId)
    // The line stays while any other call of this turn is still running.
    if (bubble && Array.from(startedCalls.get(e.turnId) ?? new Set<string>()).every((id) => finished.has(id))) {
      bubble.tool = undefined
      if (!approvals.value.some((a) => a.turnId === e.turnId) && hasOtherActiveTurn(e.turnId)) {
        bubble.queued = true
      }
    }
  }

  function onTurnPart(e: TurnPart) {
    if (e.threadId !== currentThreadId.value) return
    const list = [...(parts.value[e.turnId] ?? [])]
    if (!list.some((p) => p.part.partId === e.part.partId)) list.push(e)
    list.sort((a, b) => a.seq - b.seq)
    parts.value = { ...parts.value, [e.turnId]: list }

    if (e.part.kind === 'preview' && typeof e.part.data === 'object' && e.part.data !== null) {
      const data = e.part.data as { agent?: unknown; port?: unknown; path?: unknown }
      if (data.port === 6080 && typeof data.path === 'string' && data.path.startsWith('/vnc.html')) {
        latestLiveScreen.value = {
          partId: e.part.partId,
          threadId: e.threadId,
          agent: typeof data.agent === 'string' ? data.agent : '',
          viewOnly: !data.path.includes('view_only=0'),
        }
      }
    }
  }

  function onTurnReset(e: TurnResetEvent) {
    const bubble = typing.value.find((t) => t.turnId === e.turnId)
    if (bubble) {
      bubble.text = ''
      bubble.narration = []
    }
  }

  function onApprovalRequested(e: ApprovalRequestedEvent) {
    if (e.threadId !== currentThreadId.value) return
    const { threadId: _threadId, ...approval } = e
    if (!approvals.value.some((x) => x.turnId === e.turnId && x.callId === e.callId)) approvals.value.push(approval)
    // The turn pauses for a decision, it doesn't end: keep its bubble and what it has said so far (the
    // live text becomes a narration line, as when a tool starts), and drop the live text and tool line.
    const bubble = typing.value.find((t) => t.turnId === e.turnId)
    if (bubble) {
      const said = bubble.text.trim()
      if (said) bubble.narration.push(said)
      bubble.text = ''
      bubble.tool = undefined
    }
  }

  function onApprovalResolved(e: ApprovalResolvedEvent) {
    approvals.value = approvals.value.filter((x) => !(x.turnId === e.turnId && x.callId === e.callId))
    // A card that was held and is now decided: the turn was heard live, so it is not neutral once the card is gone.
    const bubble = typing.value.find((t) => t.turnId === e.turnId)
    if (bubble) {
      bubble.rebuilt = false
      if (!approvals.value.some((a) => a.turnId === e.turnId) && !bubble.tool && hasOtherActiveTurn(e.turnId)) {
        bubble.queued = true
      }
    }
  }

  function onApprovalDecidedForYou(e: ApprovalDecidedForYouEvent) {
    toast.info(`${e.byName} ${e.granted ? 'approved' : 'declined'} ${e.tool} for you.`)
  }

  function onVaultRequest(vr: VaultRequest) {
    if (vr.threadId !== currentThreadId.value) return
    const idx = vaultRequests.value.findIndex((x) => x.id === vr.id)
    if (idx >= 0) {
      const next = [...vaultRequests.value]
      next[idx] = vr
      vaultRequests.value = next
    } else {
      vaultRequests.value = [...vaultRequests.value, vr]
    }
  }

  const isVaultPending = (id: string) => pendingVaultRequests.value.has(id)
  const vaultError = (id: string) => vaultErrors.value[id] ?? null

  /** The card's buttons are quiet while its decision is in flight. */
  const isPending = (a: Approval) => pendingApprovals.value.has(`${a.turnId}:${a.callId}`)

  /** Re-reads the thread's approvals; a late answer never lands in a thread we've moved on from. */
  async function reloadApprovals(threadId: string) {
    const fresh = await chatApi.listApprovals(threadId).catch(() => null)
    if (fresh && currentThreadId.value === threadId) approvals.value = fresh
  }

  /**
   * Sets the bubbles right by the turns the server says are running, read in answer to a request sent at `askedAt`. A listed turn
   * takes the server's start, step and kind (and its tool, when the bubble has none of its own); one with no bubble gets one, unless
   * this client has heard it end since. A bubble the list does not name has ended while we were away, unless it came up after the
   * request was sent: the list could not have known of it.
   */
  function reconcileRunning(listed: RunningTurn[], askedAt: number) {
    const named = new Set(listed.map((l) => l.turnId))
    for (const gone of typing.value.filter((t) => !named.has(t.turnId) && t.arrivedAt < askedAt)) {
      startedCalls.delete(gone.turnId)
      finishedCalls.delete(gone.turnId)
    }
    typing.value = typing.value.filter((t) => named.has(t.turnId) || t.arrivedAt >= askedAt)
    for (const l of listed) {
      if (endedTurns.has(l.turnId)) continue
      const bubble = typing.value.find((t) => t.turnId === l.turnId)
      if (bubble) {
        bubble.startedAt = timeOf(l.startedAt)
        bubble.step = Math.max(bubble.step ?? 0, l.step)
        bubble.listening = l.listening
        if (!bubble.tool && l.tool) bubble.tool = l.tool
        for (const note of l.steering ?? []) appendSteeringNote(bubble.steering, note)
      } else {
        const steering: SteeringNote[] = []
        for (const note of l.steering ?? []) appendSteeringNote(steering, note)
        typing.value.push({ turnId: l.turnId, agent: l.agent, text: '', narration: [], steering, listening: l.listening, tool: l.tool ?? undefined, startedAt: timeOf(l.startedAt), step: l.step, arrivedAt: Date.now(), rebuilt: true })
      }
    }
  }

  /** Re-reads the thread's checkpoints; a late answer never lands in a thread we've moved on from. */
  async function reloadCheckpoints(threadId: string) {
    const fresh = await chatApi.listCheckpoints(threadId).catch(() => null)
    if (!fresh || currentThreadId.value !== threadId) return
    // A different newest checkpoint is a different question: an error about the old one no longer applies.
    if (fresh[0]?.turnId !== checkpoints.value[0]?.turnId) undoError.value = null
    checkpoints.value = fresh
  }

  /** The confirmation opening or closing starts afresh. */
  function clearUndoError() {
    undoError.value = null
  }

  /** The server's own words, unless all it sent was a status line; then ours. */
  function ownWords(e: unknown, fallback: string): string {
    if (!(e instanceof ApiError)) return fallback
    const said = e.message.trim()
    return !said || /^Request failed \(\d+\)$/.test(said) || BARE_STATUS.has(said.toLowerCase()) ? fallback : said
  }

  /** Puts the turn's files back; on the server's own words when it can't. */
  async function undo(c: Checkpoint) {
    const threadId = currentThreadId.value
    if (!threadId || undoBusy.value) return
    undoBusy.value = true
    let failure: string | null = null
    try {
      await chatApi.undoCheckpoint(threadId, c.turnId)
    } catch (e) {
      failure = ownWords(e, 'That could not be undone.')
    } finally {
      // Reload first: its head-changed clearing must not swallow this undo's own outcome.
      await reloadCheckpoints(threadId)
      if (currentThreadId.value === threadId) undoError.value = failure
      undoBusy.value = false
    }
  }

  /** Puts back what the undo removed; only the latest undo, so it happens at once. */
  async function redo(c: Checkpoint) {
    const threadId = currentThreadId.value
    if (!threadId || undoBusy.value) return
    undoBusy.value = true
    let failure: string | null = null
    try {
      await chatApi.redoCheckpoint(threadId, c.turnId)
    } catch (e) {
      failure = ownWords(e, 'That could not be redone.')
    } finally {
      // Reload first: its head-changed clearing must not swallow this redo's own outcome.
      await reloadCheckpoints(threadId)
      if (currentThreadId.value === threadId) undoError.value = failure
      undoBusy.value = false
    }
  }

  async function approve(a: Approval, mode: ApprovalMode = 'once') {
    const threadId = currentThreadId.value
    if (!threadId) return
    pendingApprovals.value.add(`${a.turnId}:${a.callId}`)
    try {
      await chatApi.grantApproval(threadId, a.turnId, a.callId, mode)
      approvals.value = approvals.value.filter((x) => !(x.turnId === a.turnId && x.callId === a.callId))
    } catch (e) {
      toast.error(e instanceof ApiError ? e.message : 'That could not be approved.')
      await reloadApprovals(threadId)
    } finally {
      pendingApprovals.value.delete(`${a.turnId}:${a.callId}`)
    }
  }

  async function deny(a: Approval) {
    const threadId = currentThreadId.value
    if (!threadId) return
    pendingApprovals.value.add(`${a.turnId}:${a.callId}`)
    try {
      await chatApi.denyApproval(threadId, a.turnId, a.callId)
      approvals.value = approvals.value.filter((x) => !(x.turnId === a.turnId && x.callId === a.callId))
    } catch (e) {
      toast.error(e instanceof ApiError ? e.message : 'That could not be declined.')
      await reloadApprovals(threadId)
    } finally {
      pendingApprovals.value.delete(`${a.turnId}:${a.callId}`)
    }
  }

  async function submitVaultRequest(id: string, payload: VaultSubmitPayload) {
    const threadId = currentThreadId.value
    if (!threadId) return
    pendingVaultRequests.value.add(id)
    const { [id]: _, ...restErrors } = vaultErrors.value
    vaultErrors.value = restErrors
    try {
      const updated = await chatApi.submitVaultRequest(id, payload)
      onVaultRequest(updated)
    } catch (e) {
      const message = e instanceof ApiError ? e.message : 'Credentials could not be saved.'
      vaultErrors.value = { ...vaultErrors.value, [id]: message }
      toast.error(message)
    } finally {
      pendingVaultRequests.value.delete(id)
    }
  }

  async function cancelVaultRequest(id: string) {
    const threadId = currentThreadId.value
    if (!threadId) return
    pendingVaultRequests.value.add(id)
    const { [id]: _, ...restErrors } = vaultErrors.value
    vaultErrors.value = restErrors
    try {
      const updated = await chatApi.cancelVaultRequest(id)
      onVaultRequest(updated)
    } catch (e) {
      const message = e instanceof ApiError ? e.message : 'Vault request could not be cancelled.'
      vaultErrors.value = { ...vaultErrors.value, [id]: message }
      toast.error(message)
    } finally {
      pendingVaultRequests.value.delete(id)
    }
  }

  function onCheckpointsChanged(e: CheckpointsChangedEvent) {
    if (e.threadId === currentThreadId.value) void reloadCheckpoints(e.threadId)
  }

  let activitySeq = 0
  /** Re-reads active/recent subagent runs and background processes for the open thread. */
  async function reloadActivity(threadId: string) {
    const seq = ++activitySeq
    const fresh = await chatApi.getThreadActivity(threadId).catch(() => null)
    if (!fresh || currentThreadId.value !== threadId || seq !== activitySeq) return
    if (Array.isArray(fresh.subagentRuns)) subagentRuns.value = fresh.subagentRuns
    if (Array.isArray(fresh.processes)) backgroundProcesses.value = fresh.processes
  }

  function onThreadActivityChanged(e: ThreadActivityChangedEvent) {
    if (e.threadId === currentThreadId.value) void reloadActivity(e.threadId)
  }

  function onBoardChanged(listener: (event: BoardChangedEvent) => void): () => void {
    boardChangedListeners.add(listener)
    return () => boardChangedListeners.delete(listener)
  }

  function onBoardChangedEvent(e: BoardChangedEvent) {
    for (const listener of boardChangedListeners) listener(e)
  }

  function onListeningChanged(e: ListeningChangedEvent) {
    now.value = Date.now()
    listeningByThread.value = { ...listeningByThread.value, [e.threadId]: e.listening }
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

  function onThreadChanged(e: ThreadChangedEvent) {
    if (e.roomId === currentRoomId.value) void refreshListening()
    // Something remembered in the chat is told as a chat change: its lines are read again.
    void queryClient.invalidateQueries({ queryKey: keys.memories.remembered(e.threadId) })
  }

  /**
   * Marks a delete (or a leave) this person is about to send, before it is sent: the hub's event, or a directory read it
   * prompts, can beat the HTTP response, and whichever arrives first raises `departed`, which must already know the person
   * asked for it. Keyed per id: another room's departure is not this person's doing.
   */
  function beginSelfDelete(kind: 'thread' | 'room' | 'leave', id: string) {
    selfDeleting.add(`${kind}:${id}`)
  }
  /** The request came back (done or refused): the mark has served, whether or not a departure used it. */
  function endSelfDelete(kind: 'thread' | 'room' | 'leave', id: string) {
    selfDeleting.delete(`${kind}:${id}`)
  }

  /** A chat is gone to everyone: drop it from the list, and if it was the open one, close it and tell the page to come back to its room. */
  async function onThreadDeleted(e: ThreadDeletedEvent) {
    removeThread(e.threadId)
    // A deleted chat must not stay under Hidden (where Unhide would fail) or in an admin's list of the room's chats.
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.hiddenThreads(e.roomId) })
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.adminThreads(e.roomId) })
    if (currentThreadId.value !== e.threadId) return
    departed.value = { roomId: e.roomId, threadId: e.threadId, at: Date.now(), own: selfDeleting.has(`thread:${e.threadId}`) }
    await openThread(null)
  }

  /** A shared room changed: it is told to every member (before and after the change) and its owner, so the directory is re-read, and the open room's thread list too. */
  async function onRoomChanged(e: RoomChangedEvent) {
    readDirectory()
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.notices(e.roomId) })
    // Another admin's Rooms page lists this room too.
    void queryClient.invalidateQueries({ queryKey: keys.rooms.all() })
    if (e.roomId === currentRoomId.value) void refreshListening()
  }

  /** The open room is no longer this person's to be in: close its thread and the room, and tell the page to go home. */
  async function depart(roomId: string, flags: { own: boolean; removed?: boolean }) {
    departed.value = { roomId, threadId: null, at: Date.now(), own: flags.own, removed: flags.removed }
    await openThread(null)
    currentRoomId.value = null
    threads.value = []
  }

  /** A room is gone to everyone: the directory is re-read, and if it was the open one, close its thread and tell the page to go home. */
  async function onRoomDeleted(e: RoomDeletedEvent) {
    readDirectory()
    void queryClient.invalidateQueries({ queryKey: keys.rooms.all() })
    if (e.roomId !== currentRoomId.value) return
    await depart(e.roomId, { own: selfDeleting.has(`room:${e.roomId}`) })
  }

  /** This person left the open room (the server said so): the page goes home, and the leave flow's own toast is the only one. */
  async function onRoomLeft(roomId: string) {
    if (roomId !== currentRoomId.value) return
    await depart(roomId, { own: true })
  }

  function rememberListening(list: Thread[]) {
    const next = { ...listeningByThread.value }
    for (const t of list) next[t.id] = t.listening ?? []
    listeningByThread.value = next
  }

  /** Stops a turn running in the open thread. The bubble goes when the turn's end arrives. */
  async function stopTurn(turnId: string) {
    const threadId = currentThreadId.value
    if (!threadId) return
    await chatApi.stopTurn(threadId, turnId)
  }

  /** Steers a turn running in the open thread with an additional mid-flight instruction. */
  async function steerTurn(turnId: string, text: string) {
    const threadId = currentThreadId.value
    if (!threadId) return
    const res = await chatApi.steerTurn(threadId, turnId, text)
    const bubble = typing.value.find((t) => t.turnId === (res.turnId || turnId))
    if (bubble) appendSteeringNote(bubble.steering, { by: res.by, byName: res.byName, text: res.text, at: res.at })
    return res
  }

  async function sendAway(agentId: string) {
    const threadId = currentThreadId.value
    if (!threadId) return
    await chatApi.sendAway(threadId, agentId)
    onListeningChanged({ threadId, listening: (listeningByThread.value[threadId] ?? []).filter((l) => l.agent !== agentId) })
  }

  /**
   * The connection came back. A room or chat can be gone, or this person taken out of it, while it was down and no event
   * reached them, so the directory is read again first (it sends them home from a room they are no longer in) and the open
   * chat is re-read after it. A chat that is not there any more is the same as a delete heard live: one departure, one notice.
   * Anything said while we were away arrives with that reload.
   */
  async function afterReconnect() {
    await loadDirectory().catch(() => {})
    const threadId = currentThreadId.value
    if (!threadId) return
    try {
      await openThread(threadId, true)
    } catch (e) {
      if (e instanceof ApiError && e.status === 404 && currentThreadId.value === threadId)
        await onThreadDeleted({ roomId: currentRoomId.value ?? '', threadId })
    }
  }

  function connect() {
    hub.value ??= createHub(
      {
        messagePosted: onMessagePosted as (p: never) => void,
        messageEdited: onMessageEdited as (p: never) => void,
        messageDeleted: onMessageDeleted as (p: never) => void,
        messageReactionsChanged: onMessageReactionsChanged as (p: never) => void,
        turnStarted: onTurnStarted as (p: never) => void,
        turnSteered: onTurnSteered as (p: never) => void,
        turnDelta: onTurnDelta as (p: never) => void,
        turnCompleted: onTurnCompleted as (p: never) => void,
        turnFailed: onTurnFailed as (p: never) => void,
        listeningChanged: onListeningChanged as (p: never) => void,
        checkpointsChanged: onCheckpointsChanged as (p: never) => void,
        toolStarted: onToolStarted as (p: never) => void,
        toolFinished: onToolFinished as (p: never) => void,
        approvalRequested: onApprovalRequested as (p: never) => void,
        approvalResolved: onApprovalResolved as (p: never) => void,
        approvalDecidedForYou: onApprovalDecidedForYou as (p: never) => void,
        vaultRequested: onVaultRequest as (p: never) => void,
        vaultRequestUpdated: onVaultRequest as (p: never) => void,
        turnReset: onTurnReset as (p: never) => void,
        turnPart: onTurnPart as (p: never) => void,
        threadDeleted: onThreadDeleted as (p: never) => void,
        threadChanged: onThreadChanged as (p: never) => void,
        threadActivityChanged: onThreadActivityChanged as (p: never) => void,
        boardChanged: onBoardChangedEvent as (p: never) => void,
        roomChanged: onRoomChanged as (p: never) => void,
        roomDeleted: onRoomDeleted as (p: never) => void,
        presenceSnapshot: onPresenceSnapshot as (p: never) => void,
        presenceChanged: onPresenceChanged as (p: never) => void,
        messageAlert: onMessageAlert as (p: never) => void,
      },
      () => void afterReconnect(),
      { queryClient },
    )
  }

  // --- loading --------------------------------------------------------------------------------

  /** Counts directory reads (and a read that sets the rooms some other way), so a reply that is no longer the latest is thrown away. */
  let directorySeq = 0
  /** Counts thread-list reads and mutations, so a delayed listThreads reply cannot overwrite a newer off-record toggle or refresh. */
  let threadsSeq = 0
  /** Counts reads of the running turns, so an answer that is no longer the newest is thrown away. */
  let runningAsks = 0

  async function loadDirectory() {
    const seq = ++directorySeq
    // The room open when the read STARTS is the one it can speak for: a room opened after that was never in what was asked.
    const openAtStart = currentRoomId.value
    const [r, p, a] = await Promise.all([chatApi.listRooms(), chatApi.listPeople(), chatApi.listAgents()])
    // A newer read has started (or the rooms were set by a newer answer): this one is stale, and not even its lists are used.
    if (seq !== directorySeq) return
    ;[rooms.value, people.value, agents.value] = [r, p, a]
    // Only an answer that came back says the open room is gone (a failed read throws above and leaves everything as it was).
    // An archived room is still listed, so it stays. Whoever left or deleted it themselves has their own toast; anyone else
    // was taken out of it, or it was deleted, and is told once.
    if (openAtStart && currentRoomId.value === openAtStart && !r.some((x) => x.id === openAtStart)) {
      const own = selfDeleting.has(`leave:${openAtStart}`) || selfDeleting.has(`room:${openAtStart}`)
      await depart(openAtStart, { own, removed: true })
    }
    void loadPreviewConfig()
    void loadVoiceStatus()
    void loadGifStatus()
    void loadActivePreviews()
  }

  async function loadPreviewConfig() {
    if (previewConfigLoaded) return
    try {
      previewConfig.value = await chatApi.getPreviewConfig()
      previewConfigLoaded = true
    } catch {
      // Keep disabled until a fetch succeeds.
    }
  }

  async function loadVoiceStatus(force = false) {
    if (voiceStatusLoaded && !force) return
    try {
      voiceStatus.value = await getVoiceStatus()
      voiceStatusLoaded = true
    } catch {
      // Keep disabled until a fetch succeeds.
    }
  }

  async function loadGifStatus(force = false) {
    if (gifStatusLoaded && !force) return
    try {
      gifStatus.value = await chatApi.getGifStatus()
      gifStatusLoaded = true
    } catch {
      // Keep disabled until a fetch succeeds.
    }
  }

  async function loadActivePreviews() {
    try {
      activePreviews.value = await chatApi.listActivePreviews()
    } catch {
      // Non-fatal background refresh.
    }
  }

  async function stopPreviewWorkspace(target: { roomId: string; threadId?: string | null; reference?: string | null; agent?: string | null }) {
    await chatApi.stopPreview(target)
    await loadActivePreviews()
  }

  async function stopAllActivePreviews() {
    const list = [...activePreviews.value]
    await Promise.allSettled(
      list.map((p) => chatApi.stopPreview({ roomId: p.roomId, threadId: p.threadId, reference: p.reference, agent: p.agent })),
    )
    await loadActivePreviews()
  }

  async function stopBackgroundProcess(threadId: string, processId: string) {
    await chatApi.stopBackgroundProcess(threadId, processId)
    if (threadId === currentThreadId.value) {
      await reloadActivity(threadId)
    }
    void loadActivePreviews()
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
    threads.value = list
    rememberListening(list)
  }

  async function openThread(threadId: string | null, reload = false) {
    if (threadId === currentThreadId.value && !reload) return
    // Asked first: a reload that fails before it reads the list still stands in the way of an older list on its way.
    const asked = ++runningAsks
    const previous = currentThreadId.value
    currentThreadId.value = threadId
    if (!reload) {
      typing.value = []
      approvals.value = []
      vaultRequests.value = []
      pendingVaultRequests.value.clear()
      vaultErrors.value = {}
      checkpoints.value = []
      subagentRuns.value = []
      backgroundProcesses.value = []
      undoError.value = null
      failures.value = []
      messages.value = []
      parts.value = {}
      startedCalls.clear()
      finishedCalls.clear()
      endedTurns.clear()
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
        const latest = messages.value[messages.value.length - 1]
        if (latest || threads.value.some((t) => t.id === threadId && t.hasUnread)) {
          void markThreadRead(threadId, latest?.at ?? null, latest?.messageId ?? null)
        }
      }
      // A failed load keeps what we already show: the next push or reload corrects it.
      const pending = await chatApi.listApprovals(threadId).catch(() => null)
      if (pending && currentThreadId.value === threadId) approvals.value = pending
      const vaults = await chatApi.listVaultRequests(threadId).catch(() => null)
      if (vaults && currentThreadId.value === threadId) vaultRequests.value = vaults
      // What is running now, so a reload or a reconnect shows the status line of a turn it missed the start of, and drops one it
      // missed the end of. Asked after the approvals (a parked turn says what it waits for through them); a failed read changes nothing.
      // Only the newest ask is answered: a slow list from an earlier visit or reconnect names turns that may have ended since.
      const askedAt = Date.now()
      const running = await chatApi.listRunningTurns(threadId).catch(() => null)
      if (running && currentThreadId.value === threadId && asked === runningAsks) reconcileRunning(running, askedAt)
      // The turn's files, live-preview cards, and knowledge citations as they stand now.
      const [files, previews, citations] = await Promise.all([
        chatApi.listFiles(threadId).catch(() => null),
        chatApi.listThreadPreviews(threadId).catch(() => null),
        chatApi.listThreadCitations(threadId).catch(() => null),
      ])
      // The server's list replaces what is shown, so a part the viewer may no longer see goes. The only live parts kept are
      // ones newer than everything in it: pushed while the list was on its way.
      if ((files || previews || citations) && currentThreadId.value === threadId) {
        const fetched = [
          ...(Array.isArray(files) ? files : []),
          ...(Array.isArray(previews) ? previews : []),
          ...(Array.isArray(citations) ? citations : []),
        ]
        const newest = fetched.reduce((max, p) => Math.max(max, p.seq), -Infinity)
        parts.value = filesByTurn([...fetched, ...Object.values(parts.value).flat().filter((p) => p.seq > newest)])
      }
      void reloadCheckpoints(threadId)
      void reloadActivity(threadId)
    } finally {
      loadingThread.value = false
    }
  }

  /** A thread's parts grouped by their turn, in the thread's stream order. */
  function filesByTurn(files: TurnPart[]): Record<string, TurnPart[]> {
    const next: Record<string, TurnPart[]> = {}
    const seen = new Set<string>()
    for (const p of files) {
      if (seen.has(p.part.partId)) continue
      seen.add(p.part.partId)
      ;(next[p.turnId] ??= []).push(p)
    }
    for (const list of Object.values(next)) list.sort((a, b) => a.seq - b.seq)
    return next
  }

  /** Re-reads the open room's chats (and who is listening in each). False when the read failed; nothing changes then. */
  async function refreshListening(): Promise<boolean> {
    const roomId = currentRoomId.value
    if (!roomId) return true
    const seq = ++threadsSeq
    try {
      const list = await chatApi.listThreads(roomId)
      if (seq === threadsSeq && currentRoomId.value === roomId) {
        threads.value = list
        rememberListening(list)
      }
      return true
    } catch {
      // Best-effort; the next push or reload corrects it.
      return false
    }
  }

  async function openPrivateRoom(agentId: string) {
    const { roomId } = await chatApi.openPrivateRoom(agentId)
    // A read started now is the latest started, so it outranks every read still on its way (which began before this room
    // existed) without throwing away what a newer one carries: people and agents too.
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
      threads.value = list
      rememberListening(list)
    }
    return threadId
  }

  /** Sends as the signed-in person. With no thread open, opens the room's main stream for Direct/Shared rooms or starts a new thread. Returns the thread id. */
  async function send(text: string, pendingAttachments?: ComposerAttachment[], options?: { asNewThread?: boolean }): Promise<string> {
    sending.value = true
    try {
      const fallbackTitle = pendingAttachments?.[0]?.fileName || 'New conversation'
      const useMainStream = !options?.asNewThread && (currentRoom.value?.kind === 'Direct' || currentRoom.value?.kind === 'Shared')
      const threadId = options?.asNewThread
        ? await startThread(text.trim() ? titleFrom(text) : fallbackTitle)
        : (currentThreadId.value
          ?? (useMainStream ? await ensureMainThread(currentRoomId.value!) : await startThread(text.trim() ? titleFrom(text) : fallbackTitle)))
      if (threadId !== currentThreadId.value) await openThread(threadId)

      const messageAttachments: MessageAttachment[] = []
      const attachmentIds: string[] = []
      for (const item of pendingAttachments ?? []) {
        if (item.attachmentId) {
          attachmentIds.push(item.attachmentId)
          messageAttachments.push({
            attachmentId: item.attachmentId,
            fileName: item.fileName,
            mediaType: item.mediaType,
            kind: item.kind,
            size: item.size,
          })
        } else {
          const uploaded = await chatApi.uploadAttachment(threadId, item.file)
          attachmentIds.push(uploaded.attachmentId)
          messageAttachments.push({
            attachmentId: uploaded.attachmentId,
            fileName: uploaded.fileName,
            mediaType: uploaded.mediaType,
            kind: uploaded.kind,
            size: uploaded.size,
            fileExtension: uploaded.fileExtension,
          })
        }
      }

      const { messageId } = await chatApi.postMessage(threadId, text, attachmentIds.length ? attachmentIds : undefined)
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
        attachments: messageAttachments.length ? messageAttachments : undefined,
      })
      return threadId
    } finally {
      sending.value = false
    }
  }

  /** Forget everything about the previous person: state and the hub connection their cookie opened. */
  function reset() {
    // A directory or thread-list read still on its way began for the previous person and must not land in the next one's sidebar.
    directorySeq++
    threadsSeq++
    selfDeleting.clear()
    departed.value = null
    const old = hub.value
    hub.value = null
    void old?.stop().catch(() => {})
    rooms.value = []
    people.value = []
    presence.value = {}
    agents.value = []
    threads.value = []
    currentRoomId.value = null
    currentThreadId.value = null
    messages.value = []
    parts.value = {}
    typing.value = []
    approvals.value = []
    vaultRequests.value = []
    pendingVaultRequests.value.clear()
    vaultErrors.value = {}
    checkpoints.value = []
    subagentRuns.value = []
    backgroundProcesses.value = []
    activitySeq++
    undoError.value = null
    failures.value = []
    startedCalls.clear()
    finishedCalls.clear()
    endedTurns.clear()
    pendingApprovals.value.clear()
    listeningByThread.value = {}
    previewConfig.value = { enabled: false, wildcard: false }
    previewConfigLoaded = false
    voiceStatus.value = { sttEnabled: false, ttsEnabled: false, maxAudioBytes: 25 * 1024 * 1024 }
    voiceStatusLoaded = false
    gifStatus.value = { enabled: false }
    gifStatusLoaded = false
    activePreviews.value = []
  }

  // A shared device: when the signed-in person changes or signs out, nothing of theirs stays.
  const session = useSession()
  const activeThreadYolos = computed(() =>
    (currentThread.value?.yolo ?? []).filter((y) => Date.parse(y.until) > now.value),
  )
  const myThreadYolo = computed(() =>
    activeThreadYolos.value.find((y) => y.personId === session.me?.personId) ?? null,
  )
  watch(
    () => session.me?.personId ?? null,
    (now, before) => {
      if (now !== before) reset()
    },
  )
  // Connected for being signed in, not for opening a thread: events meant for the person (a rule taken back, a
  // reconnect that makes cached answers stale) must reach a page opened directly, with no thread open. This runs
  // after the reset above when the person changes, so the new person gets a new connection.
  watch(
    () => session.me?.personId ?? null,
    (person) => {
      if (!person) return
      connect()
      void hub.value?.start()
    },
    { immediate: true },
  )

  return {
    reset,
    rooms, people, presence, presenceOf, agents, threads, currentRoomId, currentThreadId, departed, messages, sending, loadingThread,
    currentRoom, currentThread, activeRooms, archivedRooms, timeline, answering, composerDisabled, personName, agentName, listening,
    onMessagePosted, onMessageEdited, editMessage, onMessageDeleted, deleteMessage, onMessageReactionsChanged, toggleReaction, onTurnStarted, onTurnSteered, onTurnDelta, onTurnCompleted, onTurnFailed, onListeningChanged,
    onThreadDeleted, onThreadChanged, onRoomChanged, onRoomDeleted, onRoomLeft, onPresenceSnapshot, onPresenceChanged, onMessageAlert, setAlertNavigator, removeThread, setThreadOffRecord, setThreadTitle, setThreadYoloState, isMuted, setThreadMuteState, setRoomMuteState, markThreadRead, beginSelfDelete, endSelfDelete, refreshListening,
    activeThreadYolos, myThreadYolo, now,
    membersPanelPreferredOpen, setMembersPanelPreferredOpen,
    parts, onTurnPart, latestLiveScreen,
    approvals, isPending, onToolStarted, onToolFinished, onTurnReset, onApprovalRequested, onApprovalResolved, onApprovalDecidedForYou, approve, deny,
    vaultRequests, isVaultPending, vaultError, onVaultRequest, submitVaultRequest, cancelVaultRequest,
    checkpoints, undoError, undoBusy, clearUndoError, reloadCheckpoints, onCheckpointsChanged, undo, redo,
    subagentRuns, backgroundProcesses, reloadActivity, onThreadActivityChanged, onBoardChanged,
    loadDirectory, loadPreviewConfig, previewConfig, loadVoiceStatus, voiceStatus, loadGifStatus, gifStatus, activePreviews, loadActivePreviews, stopPreviewWorkspace, stopAllActivePreviews, stopBackgroundProcess, openRoom, openThread, openPrivateRoom, openDirectRoom, ensureMainThread, startThread, send, sendAway, stopTurn, steerTurn,
  }
})

export function titleFrom(text: string): string {
  const firstLine = text.trim().split('\n')[0] ?? ''
  return firstLine.length > 60 ? `${firstLine.slice(0, 57).trimEnd()}…` : firstLine || 'New conversation'
}
