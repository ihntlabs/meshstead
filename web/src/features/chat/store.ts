import { useLocalStorage } from '@vueuse/core'
import { defineStore, storeToRefs } from 'pinia'
import { computed, ref, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { cancelNodeCall, listPendingNodeApprovals, type NodeApprovalBanner } from '@/features/settings/devicesApi'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { queryClient } from '@/shared/query/client'
import { keys } from '@/shared/query/keys'
import * as chatApi from './api'
import { listThreadUiParts } from './uiPartsApi'
import { clearPendingDraft } from './lib/pendingDraft'
import { useChatDirectory } from './useChatDirectory'
import { useChatHub } from './useChatHub'
import type {
  ActivePreview,
  AdminConfigRequest,
  AdminConfigSubmitPayload,
  Approval,
  ApprovalDecidedForYouEvent,
  ApprovalMode,
  ApprovalRequestedEvent,
  ApprovalResolvedEvent,
  BackgroundProcessActivity,
  ChatMessage,
  ChecklistItem,
  Checkpoint,
  CheckpointsChangedEvent,
  ComposerAttachment,
  EgressApprovalDecision,
  EgressApprovalRequest,
  MailCalConfigRequest,
  MailCalConfigSubmitPayload,
  McpElicitation,
  McpElicitationRespondPayload,
  MessageAlertEvent,
  MessageAttachment,
  MessageDeletedEvent,
  MessageEditedEvent,
  MessageReactionGroup,
  MessageReactionsChangedEvent,
  MessageSupersededEvent,
  ReasoningEffort,
  RoomChangedEvent,
  RoomDeletedEvent,
  RunningTurn,
  SteeringNote,
  StoppedTurnInfo,
  SubagentRunActivity,
  ThreadActivityChangedEvent,
  ThreadChangedEvent,
  ThreadDeletedEvent,
  TimelineItem,
  ToolFinishedEvent,
  ToolStartedEvent,
  TurnChecklistUpdatedEvent,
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

/** Active thread state, timeline assembly, and facade over `useChatDirectory` + `useChatHub`. */
export const useChat = defineStore('chat', () => {
  const dir = useChatDirectory()
  const hubStore = useChatHub()
  const {
    rooms,
    folders,
    sortedFolders,
    people,
    presence,
    agents,
    threads,
    currentRoomId,
    departed,
    now,
    currentRoom,
    activeRooms,
    archivedRooms,
  } = storeToRefs(dir)

  const membersPanelPreferredOpen = useLocalStorage<boolean>(MEMBERS_PANEL_STORAGE_KEY, true, { flush: 'sync' })
  function setMembersPanelPreferredOpen(open: boolean) {
    membersPanelPreferredOpen.value = open
  }

  const currentThreadId = ref<string | null>(null)
  const messages = shallowRef<ChatMessage[]>([])
  const typing = ref<Typing[]>([])
  const turnChecklists = shallowRef<Record<string, { turnId: string; agent: string; tasks: ChecklistItem[]; arrivedAt: number }>>({})
  const activeChecklists = computed(() =>
    Object.values(turnChecklists.value).filter((entry) => entry.tasks.length > 0),
  )
  const approvals = shallowRef<Approval[]>([])
  const vaultRequests = shallowRef<VaultRequest[]>([])
  const pendingVaultRequests = ref(new Set<string>())
  const vaultErrors = ref<Record<string, string>>({})
  const adminConfigRequests = shallowRef<AdminConfigRequest[]>([])
  const pendingAdminConfigRequests = ref(new Set<string>())
  const adminConfigErrors = ref<Record<string, string>>({})
  const mailCalConfigRequests = shallowRef<MailCalConfigRequest[]>([])
  const pendingMailCalConfigRequests = ref(new Set<string>())
  const mailCalConfigErrors = ref<Record<string, string>>({})
  const egressApprovals = shallowRef<EgressApprovalRequest[]>([])
  const pendingEgressApprovals = ref(new Set<string>())
  const egressApprovalErrors = ref<Record<string, string>>({})
  const mcpElicitations = shallowRef<McpElicitation[]>([])
  const pendingMcpElicitations = ref(new Set<string>())
  const mcpElicitationErrors = ref<Record<string, string>>({})
  const nodeApprovals = shallowRef<NodeApprovalBanner[]>([])
  const cancellingNodeCalls = shallowRef<ReadonlySet<string>>(new Set())
  const checkpoints = shallowRef<Checkpoint[]>([])
  const subagentRuns = shallowRef<SubagentRunActivity[]>([])
  const backgroundProcesses = shallowRef<BackgroundProcessActivity[]>([])
  const undoError = ref<string | null>(null)
  /** An undo or redo is on its way: the buttons go quiet and a second tap does nothing. */
  const undoBusy = ref(false)
  const failures = shallowRef<Failure[]>([])
  /**
   * Turn IDs currently in `typing` or `failures`. Stored as a `shallowRef` updated ONLY when turns are added/removed
   * so `turnDelta` token streaming never invalidates `historicalTimeline`.
   */
  const liveTurnIds = shallowRef<ReadonlySet<string>>(new Set())
  function syncLiveTurnIds() {
    const next = new Set<string>()
    for (const t of typing.value) next.add(t.turnId)
    for (const f of failures.value) next.add(f.turnId)
    if (next.size === liveTurnIds.value.size && [...next].every((id) => liveTurnIds.value.has(id))) return
    liveTurnIds.value = next
  }

  /** The parts a turn has drawn (files and the like), per turn id; deduplicated by part and in the thread's order. */
  const parts = shallowRef<Record<string, TurnPart[]>>({})
  /** Most recent live agent-shared desktop screen pushed over SignalR on the active thread. */
  const latestLiveScreen = ref<{ partId: string; threadId: string; agent: string; viewOnly: boolean } | null>(null)
  // Tool events can arrive out of order: started and finished call ids per turn, so a late start can't stick a line.
  const startedCalls = new Map<string, Set<string>>()
  const finishedCalls = new Map<string, Set<string>>()
  // Turns this client has heard end (completed, failed or answered) in the open thread: a running-turns list read before the end must not bring one back.
  const endedTurns = new Set<string>()
  const sending = ref(false)
  const loadingThread = ref(false)
  const hasOlderMessages = ref(false)
  const loadingOlder = ref(false)
  const retryingTurnIds = shallowRef<Set<string>>(new Set())
  const escalatingTurnIds = shallowRef<Set<string>>(new Set())
  const selectedAttemptBySlot = shallowRef<Record<string, string>>({})
  const stashedAttemptsByTurn = shallowRef<ReadonlyMap<string, ChatMessage>>(new Map())
  const stoppedTurns = shallowRef<StoppedTurnInfo[]>([])
  const locallyStoppedTurnIds = shallowRef<ReadonlySet<string>>(new Set())
  const regeneratingTurnIds = shallowRef<ReadonlySet<string>>(new Set())
  const branchingMessageIds = shallowRef<ReadonlySet<string>>(new Set())
  const pendingFocusMessageId = ref<{ threadId: string; messageId: string } | null>(null)
  const focusedMessageId = ref<string | null>(null)
  // A decision in flight, keyed `${turnId}:${callId}`: the card's buttons go quiet while it runs.
  const pendingApprovals = ref(new Set<string>())

  function setSelectedAttempt(slotKey: string, messageId: string) {
    if (selectedAttemptBySlot.value[slotKey] === messageId) return
    selectedAttemptBySlot.value = { ...selectedAttemptBySlot.value, [slotKey]: messageId }
  }

  function setFocusedMessageId(messageId: string | null) {
    focusedMessageId.value = messageId
  }

  const hiddenAttemptTurnIds = computed<ReadonlySet<string>>(() => {
    const hidden = new Set<string>()
    for (const m of messages.value) {
      if (!m.attempts || m.attempts.length <= 1) continue
      const slot = attemptSlotKey(m)
      const chosenId = selectedAttemptBySlot.value[slot]
      const active = (chosenId ? m.attempts.find((a) => a.messageId === chosenId) : undefined)
        ?? m.attempts[m.attempts.length - 1]!
      for (const a of m.attempts) {
        if (a.turnId && a.messageId !== active.messageId && a.turnId !== active.turnId) {
          hidden.add(a.turnId)
        }
      }
    }
    for (const stashed of stashedAttemptsByTurn.value.values()) {
      if (stashed.turnId) hidden.add(stashed.turnId)
      if (stashed.attempts) {
        for (const a of stashed.attempts) {
          if (a.turnId) hidden.add(a.turnId)
        }
      }
    }
    return hidden
  })

  const currentThread = computed(() => threads.value.find((t) => t.id === currentThreadId.value) ?? null)

  function hasOtherActiveTurn(turnId: string): boolean {
    return typing.value.some((t) => t.turnId !== turnId && !t.queued && !approvals.value.some((a) => a.turnId === t.turnId))
  }

  /**
   * Historical timeline items (`messages`, `parts` anchored to messages or unanchored, and `vaultRequests`).
   * Intentionally isolated from `typing` / `approvals` / `failures` so `turnDelta` tokens never recompute history.
   */
  const historicalTimeline = computed<TimelineItem[]>(() => {
    const items: TimelineItem[] = messages.value.map((m) => ({ kind: 'message' as const, key: m.messageId, message: m }))
    const liveIds = liveTurnIds.value
    const unanchored: { turnId: string; list: TurnPart[] }[] = []

    const hiddenTurns = hiddenAttemptTurnIds.value
    for (const [turnId, list] of Object.entries(parts.value)) {
      if (!list.length || hiddenTurns.has(turnId)) continue
      const afterMessage = items.reduce((last, item, i) => {
        if (item.kind !== 'message') return last
        if (item.message.turnId === turnId) return i
        if (item.message.attempts?.some((a) => a.turnId === turnId)) return i
        return last
      }, -1)
      if (afterMessage >= 0) {
        items.splice(afterMessage + 1, 0, { kind: 'files', key: `files:${turnId}`, turnId, parts: list })
      } else if (!liveIds.has(turnId)) {
        unanchored.push({ turnId, list })
      }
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
      const newer = items.findIndex((item) => item.kind === 'message' && Date.parse(item.message.at) > t)
      items.splice(newer >= 0 ? newer : items.length, 0, { kind: 'files', key: `files:${turnId}`, turnId, parts: list })
    }

    // Vault cards sit chronologically in the thread by createdAt (after messages/files of the turn that created them,
    // before any later user/agent replies or live turns, and updated in place upon submission or cancellation).
    for (const vr of vaultRequests.value.toSorted((a, b) => Date.parse(a.createdAt) - Date.parse(b.createdAt))) {
      const created = Date.parse(vr.createdAt)
      const at = items.findIndex((item) => item.kind === 'message' && Date.parse(item.message.at) > created)
      items.splice(at >= 0 ? at : items.length, 0, { kind: 'vault', key: `vault:${vr.id}`, vaultRequest: vr })
    }

    for (const cr of adminConfigRequests.value.toSorted((a, b) => Date.parse(a.createdAt) - Date.parse(b.createdAt))) {
      const created = Date.parse(cr.createdAt)
      const at = items.findIndex((item) => item.kind === 'message' && Date.parse(item.message.at) > created)
      items.splice(at >= 0 ? at : items.length, 0, { kind: 'adminConfig', key: `admin-config:${cr.id}`, adminConfigRequest: cr })
    }

    for (const mc of mailCalConfigRequests.value.toSorted((a, b) => Date.parse(a.createdAt) - Date.parse(b.createdAt))) {
      const created = Date.parse(mc.createdAt)
      const at = items.findIndex((item) => item.kind === 'message' && Date.parse(item.message.at) > created)
      items.splice(at >= 0 ? at : items.length, 0, { kind: 'mailCalConfig', key: `mail-cal-config:${mc.id}`, mailCalConfigRequest: mc })
    }

    for (const ea of egressApprovals.value.toSorted((a, b) => Date.parse(a.createdAt) - Date.parse(b.createdAt))) {
      const created = Date.parse(ea.createdAt)
      const at = items.findIndex((item) => item.kind === 'message' && Date.parse(item.message.at) > created)
      items.splice(at >= 0 ? at : items.length, 0, { kind: 'egressApproval', key: `egress-approval:${ea.id}`, egressApproval: ea })
    }

    for (const el of mcpElicitations.value.toSorted((a, b) => Date.parse(a.createdAt) - Date.parse(b.createdAt))) {
      const created = Date.parse(el.createdAt)
      const at = items.findIndex((item) => item.kind === 'message' && Date.parse(item.message.at) > created)
      items.splice(at >= 0 ? at : items.length, 0, { kind: 'mcpElicitation', key: `mcp-elicitation:${el.id}`, elicitation: el })
    }

    return items
  })

  /**
   * Live tail of the timeline (`typing`, `approvals`, `failures`, and `parts` belonging to active/failed turns with no posted message yet).
   * A turn's bubble stays while its approval card is up, and sits above the card so the log reads top to bottom.
   */
  const liveTimeline = computed<TimelineItem[]>(() => {
    const bubble = (t: Typing) => {
      const asks = approvals.value.filter((a) => a.turnId === t.turnId)
      const waiting = asks.length
        ? (asks.some((a) => a.canApprove) ? ('you' as const) : ('someone' as const))
        : (t.queued && !t.tool && !t.text ? ('queued' as const) : undefined)
      // A turn the browser rebuilt from the list, with no tool and no card in this viewer's hands (a parked turn whose card they may not see), has
      // nothing honest to say but that it is working: never "thinking" with a clock that has run for hours.
      const neutral = !!t.rebuilt && !t.tool && !waiting
      return { kind: 'typing' as const, key: `typing:${t.turnId}`, turnId: t.turnId, agent: t.agent, agentName: dir.agentName(t.agent), listening: t.listening, text: t.text, narration: t.narration, steering: t.steering, tool: t.tool, startedAt: t.startedAt, step: t.step, waiting, neutral }
    }
    const asking = new Set(approvals.value.map((a) => a.turnId))
    const items: TimelineItem[] = [
      ...typing.value.filter((t) => asking.has(t.turnId)).map(bubble),
      ...approvals.value.map((a) => ({ kind: 'approval' as const, key: `approval:${a.turnId}:${a.callId}`, approval: a })),
      ...failures.value.map((f) => ({ kind: 'failed' as const, key: `failed:${f.turnId}`, turnId: f.turnId, message: f.message, detail: f.detail })),
      ...typing.value.filter((t) => !asking.has(t.turnId)).map(bubble),
    ]

    const messageTurnIds = new Set<string>()
    for (const m of messages.value) {
      if (m.turnId) messageTurnIds.add(m.turnId)
      if (m.attempts) {
        for (const a of m.attempts) {
          if (a.turnId) messageTurnIds.add(a.turnId)
        }
      }
    }

    const hiddenTurns = hiddenAttemptTurnIds.value
    for (const [turnId, list] of Object.entries(parts.value)) {
      if (!list.length || messageTurnIds.has(turnId) || hiddenTurns.has(turnId)) continue
      const afterTyping = items.findIndex((item) => item.kind === 'typing' && item.turnId === turnId)
      const afterFailed = items.findIndex((item) => item.kind === 'failed' && item.turnId === turnId)
      const at = afterTyping >= 0 ? afterTyping : afterFailed
      if (at >= 0) items.splice(at + 1, 0, { kind: 'files', key: `files:${turnId}`, turnId, parts: list })
    }

    return items
  })

  const timeline = computed<TimelineItem[]>(() => [...historicalTimeline.value, ...liveTimeline.value])

  /** Agents listening in the open thread right now. */
  const listening = computed(() =>
    (currentThreadId.value ? (dir.listeningByThread[currentThreadId.value] ?? []) : []).filter((l) => Date.parse(l.expiresAt) > now.value),
  )

  /** True while an agent is answering in the open thread. */
  const answering = computed(() => typing.value.length > 0)
  /** The composer stays usable during and after a turn: new messages queue behind the running turn. */
  const composerDisabled = computed(() => sending.value || (!currentThreadId.value && !currentRoomId.value) || currentRoom.value?.archivedAt != null)

  // --- hub events -----------------------------------------------------------------------------

  function onMessageAlert(e: MessageAlertEvent) {
    const selfRouter = useChat().router
    dir.handleMessageAlert(e, currentThreadId.value, selfRouter ? (path) => void selfRouter.push(path) : undefined)
  }

  function addMessage(m: ChatMessage) {
    if (!messages.value.some((x) => x.messageId === m.messageId)) {
      messages.value = [...messages.value, m]
    }
  }

  function removePartsForTurns(turnIds: ReadonlySet<string>) {
    if (!turnIds.size) return
    let changed = false
    const next: Record<string, TurnPart[]> = {}
    for (const [tid, list] of Object.entries(parts.value)) {
      if (turnIds.has(tid)) {
        changed = true
      } else {
        next[tid] = list
      }
    }
    if (changed) parts.value = next
  }

  function restoreStashedAttempt(turnId: string) {
    const stashed = stashedAttemptsByTurn.value.get(turnId)
    if (!stashed) return
    const nextStash = new Map(stashedAttemptsByTurn.value)
    nextStash.delete(turnId)
    stashedAttemptsByTurn.value = nextStash
    if (stashed.threadId !== currentThreadId.value) return
    const alreadyPresent = messages.value.some((m) => m.messageId === stashed.messageId)
    const replacementPosted = messages.value.some((m) => m.turnId === turnId && !m.superseded)
    if (!alreadyPresent && !replacementPosted) {
      // Preserve the original attempt's turnId so its TurnParts stay anchored instead of floating unanchored.
      const restored: ChatMessage = {
        ...stashed,
        superseded: true,
        attempts: stashed.attempts?.length
          ? stashed.attempts.map((a) => (a.messageId === stashed.messageId ? { ...a, superseded: true } : a))
          : undefined,
      }
      messages.value = [...messages.value, restored]
    }
  }

  function applyMessageSuperseded(e: MessageSupersededEvent) {
    if (e.threadId !== currentThreadId.value) return
    if (e.kind === 'EditResend') {
      const retiredTurnIds = new Set<string>()
      for (const m of messages.value) {
        if (m.messageId === e.messageId) {
          if (m.turnId) retiredTurnIds.add(m.turnId)
          if (m.attempts) {
            for (const a of m.attempts) {
              if (a.turnId) retiredTurnIds.add(a.turnId)
            }
          }
        } else if (m.attempts) {
          for (const a of m.attempts) {
            if (a.messageId === e.messageId && a.turnId) retiredTurnIds.add(a.turnId)
          }
        }
      }
      if (stashedAttemptsByTurn.value.size > 0) {
        const nextStash = new Map(stashedAttemptsByTurn.value)
        let changed = false
        for (const [tid, msg] of nextStash) {
          if (msg.messageId === e.messageId) {
            if (msg.turnId) retiredTurnIds.add(msg.turnId)
            nextStash.delete(tid)
            changed = true
          }
        }
        if (changed) stashedAttemptsByTurn.value = nextStash
      }
      removePartsForTurns(retiredTurnIds)
      messages.value = messages.value
        .filter((m) => m.messageId !== e.messageId)
        .map((m) => (m.attempts?.some((a) => a.messageId === e.messageId)
          ? { ...m, attempts: m.attempts.filter((a) => a.messageId !== e.messageId) }
          : m))
      const slotEntries = Object.entries(selectedAttemptBySlot.value)
      if (slotEntries.some(([, mid]) => mid === e.messageId)) {
        const nextSlots: Record<string, string> = {}
        for (const [slot, mid] of slotEntries) {
          if (mid !== e.messageId) nextSlots[slot] = mid
        }
        selectedAttemptBySlot.value = nextSlots
      }
      return
    }

    // Regenerate: stash the superseded reply until the replacement posts, fails, or stops.
    if (e.replacementTurnId && messages.value.some((m) => m.turnId === e.replacementTurnId && !m.superseded)) {
      return
    }
    const target = messages.value.find((m) => m.messageId === e.messageId)
    if (!target) return
    if (e.replacementTurnId && !stashedAttemptsByTurn.value.has(e.replacementTurnId)) {
      const nextStash = new Map(stashedAttemptsByTurn.value)
      nextStash.set(e.replacementTurnId, target)
      stashedAttemptsByTurn.value = nextStash
    }
    messages.value = messages.value.filter((m) => m.messageId !== e.messageId)
  }

  function onMessageSuperseded(e: MessageSupersededEvent) {
    applyMessageSuperseded(e)
  }

  function onMessagePosted(m: ChatMessage) {
    if (m.threadId !== currentThreadId.value) return
    if (m.turnId) {
      endedTurns.add(m.turnId)
      typing.value = typing.value.filter((t) => t.turnId !== m.turnId)
      clearTurnChecklist(m.turnId)
      if (stashedAttemptsByTurn.value.has(m.turnId)) {
        const nextStash = new Map(stashedAttemptsByTurn.value)
        nextStash.delete(m.turnId)
        stashedAttemptsByTurn.value = nextStash
      }
      syncLiveTurnIds()
    }
    if (m.authorKind === 'Agent' && stoppedTurns.value.some((s) => s.agent === m.authorId)) {
      stoppedTurns.value = stoppedTurns.value.filter((s) => s.agent !== m.authorId)
    }
    if (m.authorKind === 'Agent' && m.inReplyTo) {
      const slotMatches = (x: ChatMessage) =>
        x.authorKind === 'Agent' && x.authorId === m.authorId && x.inReplyTo === m.inReplyTo
      const existingIdx = messages.value.findIndex((x) => x.messageId === m.messageId || slotMatches(x))
      if (existingIdx >= 0) {
        const next = messages.value.filter((x, idx) => idx === existingIdx || !slotMatches(x))
        const targetIdx = next.findIndex((x) => x.messageId === m.messageId || slotMatches(x))
        if (targetIdx >= 0) next[targetIdx] = m
        messages.value = next
      } else {
        messages.value = [...messages.value, m]
      }
      if (m.attempts && m.attempts.length > 1) {
        setSelectedAttempt(attemptSlotKey(m), m.messageId)
      }
    } else {
      addMessage(m)
    }
    dir.touchThreadActivity(m.threadId, m.at, { hasUnread: false })
    if (currentRoomId.value) dir.touchRoomActivity(currentRoomId.value, m.at)
    void dir.markThreadRead(m.threadId, m.at, m.messageId)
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

  function patchMessageReactions(list: ChatMessage[], messageId: string, reactions: MessageReactionGroup[]): ChatMessage[] {
    return list.map((m) => {
      const nextAttempts = m.attempts?.some((a) => a.messageId === messageId)
        ? m.attempts.map((a) => (a.messageId === messageId ? { ...a, reactions } : a))
        : m.attempts
      if (m.messageId === messageId) return { ...m, reactions, attempts: nextAttempts }
      if (nextAttempts !== m.attempts) return { ...m, attempts: nextAttempts }
      return m
    })
  }

  function onMessageReactionsChanged(e: MessageReactionsChangedEvent) {
    if (e.threadId !== currentThreadId.value) return
    messages.value = patchMessageReactions(messages.value, e.messageId, e.reactions)
  }

  async function toggleReaction(threadId: string, messageId: string, emoji: string) {
    const owner = messages.value.find(
      (m) => m.threadId === threadId && (m.messageId === messageId || m.attempts?.some((a) => a.messageId === messageId)),
    )
    const targetAttempt = owner?.attempts?.find((a) => a.messageId === messageId)
    const previousReactions = (owner?.messageId === messageId ? owner.reactions : targetAttempt?.reactions) ?? []
    const meId = session.me?.personId
    const meName = session.me?.displayName ?? 'You'
    const existingGroup = previousReactions.find((g) => g.emoji === emoji)
    const alreadyReacted = Boolean(meId && existingGroup?.reactors.some((r) => r.kind === 'Person' && r.id === meId))

    if (owner && meId && threadId === currentThreadId.value) {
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
      messages.value = patchMessageReactions(messages.value, messageId, optimistic)
    }

    try {
      const res = alreadyReacted
        ? await chatApi.removeMessageReaction(threadId, messageId, emoji)
        : await chatApi.addMessageReaction(threadId, messageId, emoji)
      if (res.threadId === currentThreadId.value) {
        messages.value = patchMessageReactions(messages.value, res.messageId, res.reactions)
      }
      return res
    } catch (err) {
      if (owner && threadId === currentThreadId.value) {
        messages.value = patchMessageReactions(messages.value, messageId, previousReactions)
      }
      throw err
    }
  }

  function onTurnStarted(e: TurnStartedEvent) {
    if (e.threadId !== currentThreadId.value) return
    if (stoppedTurns.value.some((s) => s.agent === e.agent)) {
      stoppedTurns.value = stoppedTurns.value.filter((s) => s.agent !== e.agent)
    }
    const existing = typing.value.find((t) => t.turnId === e.turnId)
    if (existing) {
      existing.queued = false
      existing.rebuilt = false
    } else {
      typing.value.push({ turnId: e.turnId, agent: e.agent, text: '', narration: [], steering: [], listening: e.listening, startedAt: timeOf(e.startedAt), arrivedAt: Date.now() })
      syncLiveTurnIds()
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

  function clearTurnChecklist(turnId: string) {
    if (!(turnId in turnChecklists.value)) return
    const { [turnId]: _, ...rest } = turnChecklists.value
    turnChecklists.value = rest
  }

  function onTurnChecklistUpdated(e: TurnChecklistUpdatedEvent) {
    if (e.threadId !== currentThreadId.value) return
    if (endedTurns.has(e.turnId)) return
    if (!e.tasks || e.tasks.length === 0) {
      clearTurnChecklist(e.turnId)
      return
    }
    turnChecklists.value = {
      ...turnChecklists.value,
      [e.turnId]: { turnId: e.turnId, agent: e.agent, tasks: [...e.tasks], arrivedAt: Date.now() },
    }
  }

  function onTurnCompleted(e: TurnCompletedEvent) {
    endedTurns.add(e.turnId)
    const bubble = typing.value.find((t) => t.turnId === e.turnId)
    const hadStash = stashedAttemptsByTurn.value.has(e.turnId)
    restoreStashedAttempt(e.turnId)
    if (locallyStoppedTurnIds.value.has(e.turnId)) {
      const nextStopped = new Set(locallyStoppedTurnIds.value)
      nextStopped.delete(e.turnId)
      locallyStoppedTurnIds.value = nextStopped
      if (bubble && !hadStash && !messages.value.some((m) => m.turnId === e.turnId)) {
        if (!stoppedTurns.value.some((s) => s.turnId === e.turnId || s.agent === bubble.agent)) {
          stoppedTurns.value = [
            ...stoppedTurns.value,
            { turnId: e.turnId, agent: bubble.agent, agentName: dir.agentName(bubble.agent) },
          ]
        }
      }
    }
    typing.value = typing.value.filter((t) => t.turnId !== e.turnId)
    clearTurnChecklist(e.turnId)
    syncLiveTurnIds()
    startedCalls.delete(e.turnId)
    finishedCalls.delete(e.turnId)
    if (currentThreadId.value) void reloadCheckpoints(currentThreadId.value)
  }

  function onTurnFailed(e: TurnFailedEvent) {
    endedTurns.add(e.turnId)
    startedCalls.delete(e.turnId)
    finishedCalls.delete(e.turnId)
    clearTurnChecklist(e.turnId)
    if (locallyStoppedTurnIds.value.has(e.turnId)) {
      const nextStopped = new Set(locallyStoppedTurnIds.value)
      nextStopped.delete(e.turnId)
      locallyStoppedTurnIds.value = nextStopped
    }
    // Restore stashed attempt BEFORE the !typing.some guard so a turn failing before turnStarted still restores the prior reply.
    restoreStashedAttempt(e.turnId)
    if (currentThreadId.value) void reloadCheckpoints(currentThreadId.value)
    if (!typing.value.some((t) => t.turnId === e.turnId)) return
    typing.value = typing.value.filter((t) => t.turnId !== e.turnId)
    failures.value = [...failures.value, { turnId: e.turnId, message: e.message, detail: e.detail }]
    syncLiveTurnIds()
  }

  function onToolStarted(e: ToolStartedEvent) {
    if (finishedCalls.get(e.turnId)?.has(e.callId)) return
    const started = startedCalls.get(e.turnId) ?? new Set<string>()
    started.add(e.callId)
    startedCalls.set(e.turnId, started)
    const bubble = typing.value.find((t) => t.turnId === e.turnId)
    if (bubble) {
      const said = bubble.text.trim()
      if (said) bubble.narration.push(said)
      bubble.text = ''
      bubble.tool = e.tool
      bubble.rebuilt = false
      bubble.queued = false
      bubble.step = e.step
    }
  }

  function onToolFinished(e: ToolFinishedEvent) {
    const finished = finishedCalls.get(e.turnId) ?? new Set<string>()
    finished.add(e.callId)
    finishedCalls.set(e.turnId, finished)
    const bubble = typing.value.find((t) => t.turnId === e.turnId)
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
    if (!approvals.value.some((x) => x.turnId === e.turnId && x.callId === e.callId)) {
      approvals.value = [...approvals.value, approval]
    }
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

  function onAdminConfigRequest(cr: AdminConfigRequest) {
    if (cr.threadId !== currentThreadId.value) return
    const idx = adminConfigRequests.value.findIndex((x) => x.id === cr.id)
    if (idx >= 0) {
      const next = [...adminConfigRequests.value]
      next[idx] = cr
      adminConfigRequests.value = next
    } else {
      adminConfigRequests.value = [...adminConfigRequests.value, cr]
    }
  }

  function onMailCalConfigRequest(mc: MailCalConfigRequest) {
    if (mc.threadId !== currentThreadId.value) return
    const idx = mailCalConfigRequests.value.findIndex((x) => x.id === mc.id)
    if (idx >= 0) {
      const next = [...mailCalConfigRequests.value]
      next[idx] = mc
      mailCalConfigRequests.value = next
    } else {
      mailCalConfigRequests.value = [...mailCalConfigRequests.value, mc]
    }
  }

  function onEgressApprovalRequest(ea: EgressApprovalRequest) {
    if (ea.threadId !== currentThreadId.value) return
    const idx = egressApprovals.value.findIndex((x) => x.id === ea.id)
    if (idx >= 0) {
      const next = [...egressApprovals.value]
      next[idx] = ea
      egressApprovals.value = next
    } else {
      egressApprovals.value = [...egressApprovals.value, ea]
    }
  }

  const isVaultPending = (id: string) => pendingVaultRequests.value.has(id)
  const vaultError = (id: string) => vaultErrors.value[id] ?? null
  const isAdminConfigPending = (id: string) => pendingAdminConfigRequests.value.has(id)
  const adminConfigError = (id: string) => adminConfigErrors.value[id] ?? null
  const isMailCalConfigPending = (id: string) => pendingMailCalConfigRequests.value.has(id)
  const mailCalConfigError = (id: string) => mailCalConfigErrors.value[id] ?? null
  const isEgressApprovalPending = (id: string) => pendingEgressApprovals.value.has(id)
  const egressApprovalError = (id: string) => egressApprovalErrors.value[id] ?? null
  const isMcpElicitationPending = (id: string) => pendingMcpElicitations.value.has(id)
  const isNodeCallCancelling = (callKey: string) => cancellingNodeCalls.value.has(callKey)

  function onNodeApprovalStatus(banner: NodeApprovalBanner) {
    if (banner.threadId !== currentThreadId.value) return
    if (banner.state === 'awaiting_approval') {
      const idx = nodeApprovals.value.findIndex((b) => b.callKey === banner.callKey)
      if (idx >= 0) {
        const next = [...nodeApprovals.value]
        next[idx] = banner
        nodeApprovals.value = next
      } else {
        nodeApprovals.value = [...nodeApprovals.value, banner]
      }
      return
    }
    if (nodeApprovals.value.some((b) => b.callKey === banner.callKey)) {
      nodeApprovals.value = nodeApprovals.value.filter((b) => b.callKey !== banner.callKey)
    }
  }

  async function cancelNodeApproval(banner: NodeApprovalBanner) {
    if (cancellingNodeCalls.value.has(banner.callKey)) return
    cancellingNodeCalls.value = new Set([...cancellingNodeCalls.value, banner.callKey])
    try {
      await cancelNodeCall(banner.deviceId, banner.callKey)
      nodeApprovals.value = nodeApprovals.value.filter((b) => b.callKey !== banner.callKey)
    } finally {
      const next = new Set(cancellingNodeCalls.value)
      next.delete(banner.callKey)
      cancellingNodeCalls.value = next
    }
  }
  const mcpElicitationError = (id: string) => mcpElicitationErrors.value[id] ?? null
  const isPending = (a: Approval) => pendingApprovals.value.has(`${a.turnId}:${a.callId}`)

  function onMcpElicitation(el: McpElicitation) {
    if (el.threadId !== currentThreadId.value) return
    const idx = mcpElicitations.value.findIndex((x) => x.id === el.id)
    if (idx >= 0) {
      const next = [...mcpElicitations.value]
      next[idx] = el
      mcpElicitations.value = next
    } else {
      mcpElicitations.value = [...mcpElicitations.value, el]
    }
  }

  async function reloadApprovals(threadId: string) {
    const fresh = await chatApi.listApprovals(threadId).catch(() => null)
    if (fresh && currentThreadId.value === threadId) approvals.value = fresh
  }

  function reconcileRunning(listed: RunningTurn[], askedAt: number) {
    const named = new Set(listed.map((l) => l.turnId))
    for (const gone of typing.value.filter((t) => !named.has(t.turnId) && t.arrivedAt < askedAt)) {
      startedCalls.delete(gone.turnId)
      finishedCalls.delete(gone.turnId)
    }
    typing.value = typing.value.filter((t) => named.has(t.turnId) || t.arrivedAt >= askedAt)
    const nextChecklists: Record<string, { turnId: string; agent: string; tasks: ChecklistItem[]; arrivedAt: number }> = { ...turnChecklists.value }
    let checklistsChanged = false
    for (const [turnId, entry] of Object.entries(nextChecklists)) {
      if (!named.has(turnId) && entry.arrivedAt < askedAt) {
        delete nextChecklists[turnId]
        checklistsChanged = true
      }
    }
    for (const l of listed) {
      if (endedTurns.has(l.turnId)) continue
      if (l.checklist && l.checklist.length > 0) {
        nextChecklists[l.turnId] = { turnId: l.turnId, agent: l.agent, tasks: [...l.checklist], arrivedAt: Date.now() }
        checklistsChanged = true
      } else if (nextChecklists[l.turnId] && nextChecklists[l.turnId]!.arrivedAt < askedAt) {
        delete nextChecklists[l.turnId]
        checklistsChanged = true
      }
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
    if (checklistsChanged) turnChecklists.value = nextChecklists
    syncLiveTurnIds()
  }

  async function reloadCheckpoints(threadId: string) {
    const fresh = await chatApi.listCheckpoints(threadId).catch(() => null)
    if (!fresh || currentThreadId.value !== threadId) return
    if (fresh[0]?.turnId !== checkpoints.value[0]?.turnId) undoError.value = null
    checkpoints.value = fresh
  }

  function clearUndoError() {
    undoError.value = null
  }

  function ownWords(e: unknown, fallback: string): string {
    if (!(e instanceof ApiError)) return fallback
    const said = e.message.trim()
    return !said || /^Request failed \(\d+\)$/.test(said) || BARE_STATUS.has(said.toLowerCase()) ? fallback : said
  }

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
      await reloadCheckpoints(threadId)
      if (currentThreadId.value === threadId) undoError.value = failure
      undoBusy.value = false
    }
  }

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
      await reloadCheckpoints(threadId)
      if (currentThreadId.value === threadId) undoError.value = failure
      undoBusy.value = false
    }
  }

  async function approve(a: Approval, mode: ApprovalMode = 'once'): Promise<boolean> {
    const threadId = currentThreadId.value
    if (!threadId) return false
    pendingApprovals.value.add(`${a.turnId}:${a.callId}`)
    try {
      await chatApi.grantApproval(threadId, a.turnId, a.callId, mode)
      approvals.value = approvals.value.filter((x) => !(x.turnId === a.turnId && x.callId === a.callId))
      return true
    } catch (e) {
      toast.error(e instanceof ApiError ? e.message : 'That could not be approved.')
      await reloadApprovals(threadId)
      return false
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

  async function submitAdminConfigRequest(id: string, payload: AdminConfigSubmitPayload) {
    const threadId = currentThreadId.value
    if (!threadId) return
    pendingAdminConfigRequests.value.add(id)
    const { [id]: _, ...restErrors } = adminConfigErrors.value
    adminConfigErrors.value = restErrors
    try {
      await chatApi.submitAdminConfigRequest(id, payload)
      const fresh = await chatApi.listAdminConfigRequests(threadId).catch(() => null)
      if (Array.isArray(fresh) && currentThreadId.value === threadId) adminConfigRequests.value = fresh
    } catch (e) {
      const message = e instanceof ApiError ? e.message : 'Configuration could not be saved.'
      adminConfigErrors.value = { ...adminConfigErrors.value, [id]: message }
      toast.error(message)
    } finally {
      pendingAdminConfigRequests.value.delete(id)
    }
  }

  async function cancelAdminConfigRequest(id: string) {
    const threadId = currentThreadId.value
    if (!threadId) return
    pendingAdminConfigRequests.value.add(id)
    const { [id]: _, ...restErrors } = adminConfigErrors.value
    adminConfigErrors.value = restErrors
    try {
      await chatApi.cancelAdminConfigRequest(id)
      const fresh = await chatApi.listAdminConfigRequests(threadId).catch(() => null)
      if (Array.isArray(fresh) && currentThreadId.value === threadId) adminConfigRequests.value = fresh
    } catch (e) {
      const message = e instanceof ApiError ? e.message : 'Configuration request could not be cancelled.'
      adminConfigErrors.value = { ...adminConfigErrors.value, [id]: message }
      toast.error(message)
    } finally {
      pendingAdminConfigRequests.value.delete(id)
    }
  }

  async function submitMailCalConfigRequest(id: string, payload: MailCalConfigSubmitPayload) {
    const threadId = currentThreadId.value
    if (!threadId) return
    pendingMailCalConfigRequests.value.add(id)
    const { [id]: _, ...restErrors } = mailCalConfigErrors.value
    mailCalConfigErrors.value = restErrors
    try {
      await chatApi.submitMailCalConfigRequest(threadId, id, payload)
      const fresh = await chatApi.listMailCalConfigRequests(threadId).catch(() => null)
      if (Array.isArray(fresh) && currentThreadId.value === threadId) mailCalConfigRequests.value = fresh
      void queryClient.invalidateQueries({ queryKey: keys.mailCal.root() })
    } catch (e) {
      const message = e instanceof ApiError ? e.message : 'Mail/calendar connection failed.'
      mailCalConfigErrors.value = { ...mailCalConfigErrors.value, [id]: message }
      toast.error(message)
    } finally {
      pendingMailCalConfigRequests.value.delete(id)
    }
  }

  async function cancelMailCalConfigRequest(id: string) {
    const threadId = currentThreadId.value
    if (!threadId) return
    pendingMailCalConfigRequests.value.add(id)
    const { [id]: _, ...restErrors } = mailCalConfigErrors.value
    mailCalConfigErrors.value = restErrors
    try {
      await chatApi.cancelMailCalConfigRequest(threadId, id)
      const fresh = await chatApi.listMailCalConfigRequests(threadId).catch(() => null)
      if (Array.isArray(fresh) && currentThreadId.value === threadId) mailCalConfigRequests.value = fresh
    } catch (e) {
      const message = e instanceof ApiError ? e.message : 'Mail/calendar request could not be cancelled.'
      mailCalConfigErrors.value = { ...mailCalConfigErrors.value, [id]: message }
      toast.error(message)
    } finally {
      pendingMailCalConfigRequests.value.delete(id)
    }
  }

  async function decideEgressApproval(id: string, decision: EgressApprovalDecision) {
    const threadId = currentThreadId.value
    if (!threadId || pendingEgressApprovals.value.has(id)) return
    pendingEgressApprovals.value = new Set(pendingEgressApprovals.value).add(id)
    const { [id]: _, ...restErrors } = egressApprovalErrors.value
    egressApprovalErrors.value = restErrors
    try {
      const updated = await chatApi.decideEgressApproval(id, decision)
      onEgressApprovalRequest(updated)
      void queryClient.invalidateQueries({ queryKey: keys.sandbox.grants() })
    } catch (e) {
      const message = e instanceof ApiError ? e.message : 'Outbound access decision failed.'
      egressApprovalErrors.value = { ...egressApprovalErrors.value, [id]: message }
      toast.error(message)
    } finally {
      const next = new Set(pendingEgressApprovals.value)
      next.delete(id)
      pendingEgressApprovals.value = next
    }
  }

  async function respondMcpElicitation(id: string, payload: McpElicitationRespondPayload) {
    const threadId = currentThreadId.value
    if (!threadId) return
    pendingMcpElicitations.value.add(id)
    const { [id]: _, ...restErrors } = mcpElicitationErrors.value
    mcpElicitationErrors.value = restErrors
    try {
      const updated = await chatApi.respondMcpElicitation(id, payload)
      onMcpElicitation(updated)
    } catch (e) {
      const message = e instanceof ApiError ? e.message : 'Response could not be sent.'
      mcpElicitationErrors.value = { ...mcpElicitationErrors.value, [id]: message }
      toast.error(message)
    } finally {
      pendingMcpElicitations.value.delete(id)
    }
  }

  function onCheckpointsChanged(e: CheckpointsChangedEvent) {
    if (e.threadId === currentThreadId.value) void reloadCheckpoints(e.threadId)
  }

  let activitySeq = 0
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

  function onThreadChanged(e: ThreadChangedEvent) {
    if (e.roomId === currentRoomId.value) void dir.refreshListening()
    void queryClient.invalidateQueries({ queryKey: keys.memories.remembered(e.threadId) })
  }

  async function onThreadDeleted(e: ThreadDeletedEvent) {
    dir.removeThread(e.threadId)
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.hiddenThreads(e.roomId) })
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.adminThreads(e.roomId) })
    if (currentThreadId.value !== e.threadId) return
    departed.value = { roomId: e.roomId, threadId: e.threadId, at: Date.now(), own: dir.selfDeleting.has(`thread:${e.threadId}`) }
    await openThread(null)
  }

  async function onRoomChanged(e: RoomChangedEvent) {
    dir.readDirectory()
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.notices(e.roomId) })
    void queryClient.invalidateQueries({ queryKey: keys.rooms.all() })
    if (e.roomId === currentRoomId.value) void dir.refreshListening()
  }

  async function onRoomDeleted(e: RoomDeletedEvent) {
    dir.readDirectory()
    void queryClient.invalidateQueries({ queryKey: keys.rooms.all() })
    if (e.roomId !== currentRoomId.value) return
    await dir.depart(e.roomId, { own: dir.selfDeleting.has(`room:${e.roomId}`) })
  }

  async function onRoomLeft(roomId: string) {
    if (roomId !== currentRoomId.value) return
    await dir.depart(roomId, { own: true })
  }

  async function stopTurn(turnId: string) {
    const threadId = currentThreadId.value
    if (!threadId) return
    await chatApi.stopTurn(threadId, turnId)
    if (!locallyStoppedTurnIds.value.has(turnId)) {
      locallyStoppedTurnIds.value = new Set(locallyStoppedTurnIds.value).add(turnId)
    }
  }

  async function retryTurn(turnId: string) {
    const threadId = currentThreadId.value
    if (!threadId || retryingTurnIds.value.has(turnId)) return
    const next = new Set(retryingTurnIds.value)
    next.add(turnId)
    retryingTurnIds.value = next
    try {
      await chatApi.retryTurn(threadId, turnId)
      failures.value = failures.value.filter((f) => f.turnId !== turnId)
      syncLiveTurnIds()
    } catch (e) {
      toast.error(e instanceof ApiError ? e.message : 'Could not retry response. Try again.')
    } finally {
      const after = new Set(retryingTurnIds.value)
      after.delete(turnId)
      retryingTurnIds.value = after
    }
  }

  async function escalateTurn(turnId: string) {
    const threadId = currentThreadId.value
    if (!threadId || escalatingTurnIds.value.has(turnId)) return
    const next = new Set(escalatingTurnIds.value)
    next.add(turnId)
    escalatingTurnIds.value = next
    try {
      await chatApi.escalateTurn(threadId, turnId)
    } catch (e) {
      toast.error(e instanceof ApiError ? e.message : 'Could not retry with stronger model. Try again.')
    } finally {
      const after = new Set(escalatingTurnIds.value)
      after.delete(turnId)
      escalatingTurnIds.value = after
    }
  }

  async function regenerateTurn(turnId: string) {
    const roomId = currentRoomId.value
    const threadId = currentThreadId.value
    if (!threadId || regeneratingTurnIds.value.has(turnId)) return null
    regeneratingTurnIds.value = new Set(regeneratingTurnIds.value).add(turnId)
    try {
      const res = await chatApi.regenerateTurn(threadId, turnId)
      if (res.outcome === 'InPlace' && currentThreadId.value === threadId) {
        if (failures.value.some((f) => f.turnId === turnId)) {
          failures.value = failures.value.filter((f) => f.turnId !== turnId)
          syncLiveTurnIds()
        }
        if (res.supersededMessageId) {
          applyMessageSuperseded({
            messageId: res.supersededMessageId,
            threadId,
            kind: 'Regenerate',
            replacementTurnId: res.turnId,
          })
        }
        if (stoppedTurns.value.some((s) => s.turnId === turnId)) {
          stoppedTurns.value = stoppedTurns.value.filter((s) => s.turnId !== turnId)
        }
      } else if (res.outcome === 'Branched') {
        await dir.refreshThreads(roomId)
        if (currentRoomId.value === roomId && currentThreadId.value === threadId) {
          await selectThread(res.threadId)
        }
        toast.success('Branched to a new thread')
      }
      return res
    } catch (e) {
      toast.error(e instanceof ApiError ? e.message : 'Could not regenerate reply. Try again.')
      return null
    } finally {
      const after = new Set(regeneratingTurnIds.value)
      after.delete(turnId)
      regeneratingTurnIds.value = after
    }
  }

  async function branchThread(messageId: string, title?: string) {
    const roomId = currentRoomId.value
    const threadId = currentThreadId.value
    if (!threadId || branchingMessageIds.value.has(messageId)) return null
    branchingMessageIds.value = new Set(branchingMessageIds.value).add(messageId)
    try {
      const res = await chatApi.branchThread(threadId, messageId, title)
      await dir.refreshThreads(roomId)
      if (currentRoomId.value === roomId && currentThreadId.value === threadId) {
        await selectThread(res.threadId)
      }
      toast.success('Branched to a new thread')
      return res
    } catch (e) {
      toast.error(e instanceof ApiError ? e.message : 'Could not branch conversation.')
      return null
    } finally {
      const after = new Set(branchingMessageIds.value)
      after.delete(messageId)
      branchingMessageIds.value = after
    }
  }

  async function editAndResendMessage(messageId: string, text: string, branchTitle?: string) {
    const roomId = currentRoomId.value
    const threadId = currentThreadId.value
    if (!threadId) return null
    const res = await chatApi.editAndResendMessage(threadId, messageId, text, branchTitle)
    if (res.outcome === 'InPlace' && currentThreadId.value === threadId) {
      for (const retiredId of res.supersededMessageIds ?? []) {
        applyMessageSuperseded({ messageId: retiredId, threadId, kind: 'EditResend' })
      }
      messages.value = messages.value.map((m) =>
        m.messageId === res.messageId ? { ...m, text: res.text, editedAt: res.editedAt } : m,
      )
    } else if (res.outcome === 'Branched') {
      await dir.refreshThreads(roomId)
      if (currentRoomId.value === roomId && currentThreadId.value === threadId) {
        await selectThread(res.threadId)
      }
      toast.success('Branched to a new thread')
    }
    return res
  }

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
    dir.onListeningChanged({ threadId, listening: (dir.listeningByThread[threadId] ?? []).filter((l) => l.agent !== agentId) })
  }

  async function afterReconnect() {
    await dir.loadDirectory().catch(() => {})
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
    hubStore.connect(
      {
        messagePosted: onMessagePosted as (p: never) => void,
        messageEdited: onMessageEdited as (p: never) => void,
        messageDeleted: onMessageDeleted as (p: never) => void,
        messageSuperseded: onMessageSuperseded as (p: never) => void,
        messageReactionsChanged: onMessageReactionsChanged as (p: never) => void,
        turnStarted: onTurnStarted as (p: never) => void,
        turnSteered: onTurnSteered as (p: never) => void,
        turnDelta: onTurnDelta as (p: never) => void,
        turnCompleted: onTurnCompleted as (p: never) => void,
        turnFailed: onTurnFailed as (p: never) => void,
        listeningChanged: dir.onListeningChanged as (p: never) => void,
        promptCacheChanged: dir.onPromptCacheChanged as (p: never) => void,
        checkpointsChanged: onCheckpointsChanged as (p: never) => void,
        toolStarted: onToolStarted as (p: never) => void,
        toolFinished: onToolFinished as (p: never) => void,
        turnChecklistUpdated: onTurnChecklistUpdated as (p: never) => void,
        approvalRequested: onApprovalRequested as (p: never) => void,
        approvalResolved: onApprovalResolved as (p: never) => void,
        approvalDecidedForYou: onApprovalDecidedForYou as (p: never) => void,
        vaultRequested: onVaultRequest as (p: never) => void,
        vaultRequestUpdated: onVaultRequest as (p: never) => void,
        adminConfigRequested: onAdminConfigRequest as (p: never) => void,
        adminConfigRequestUpdated: onAdminConfigRequest as (p: never) => void,
        mailCalConfigRequestCreated: onMailCalConfigRequest as (p: never) => void,
        mailCalConfigRequestUpdated: onMailCalConfigRequest as (p: never) => void,
        egressApprovalRequestCreated: onEgressApprovalRequest as (p: never) => void,
        egressApprovalRequestUpdated: onEgressApprovalRequest as (p: never) => void,
        mcpElicitationRequested: onMcpElicitation as (p: never) => void,
        mcpElicitationUpdated: onMcpElicitation as (p: never) => void,
        nodeApprovalStatus: onNodeApprovalStatus as (p: never) => void,
        turnReset: onTurnReset as (p: never) => void,
        turnPart: onTurnPart as (p: never) => void,
        threadDeleted: onThreadDeleted as (p: never) => void,
        threadChanged: onThreadChanged as (p: never) => void,
        threadActivityChanged: onThreadActivityChanged as (p: never) => void,
        roomChanged: onRoomChanged as (p: never) => void,
        roomDeleted: onRoomDeleted as (p: never) => void,
        presenceSnapshot: dir.onPresenceSnapshot as (p: never) => void,
        presenceChanged: dir.onPresenceChanged as (p: never) => void,
        devicesChanged: (() => { void dir.loadDirectory().catch(() => {}) }) as (p: never) => void,
        messageAlert: onMessageAlert as (p: never) => void,
      },
      () => void afterReconnect(),
      { queryClient },
    )
  }

  let runningAsks = 0

  async function stopPreviewWorkspace(target: { roomId: string; threadId?: string | null; reference?: string | null; agent?: string | null }) {
    await chatApi.stopPreview(target)
    await queryClient.invalidateQueries({ queryKey: keys.chat.activePreviews() })
  }

  async function stopAllActivePreviews() {
    const cached = queryClient.getQueryData<ActivePreview[]>(keys.chat.activePreviews())
    const list = cached ?? (await chatApi.listActivePreviews().catch(() => []))
    await Promise.allSettled(
      list.map((p) => chatApi.stopPreview({ roomId: p.roomId, threadId: p.threadId, reference: p.reference, agent: p.agent })),
    )
    await queryClient.invalidateQueries({ queryKey: keys.chat.activePreviews() })
  }

  async function stopBackgroundProcess(threadId: string, processId: string) {
    await chatApi.stopBackgroundProcess(threadId, processId)
    if (threadId === currentThreadId.value) {
      await reloadActivity(threadId)
    }
    void queryClient.invalidateQueries({ queryKey: keys.chat.activePreviews() })
  }

  async function selectThread(threadId: string, focusMessageId?: string | null) {
    if (focusMessageId) {
      if (threadId === currentThreadId.value) {
        focusedMessageId.value = focusMessageId
      } else {
        pendingFocusMessageId.value = { threadId, messageId: focusMessageId }
      }
    }
    const selfRouter = useChat().router
    if (selfRouter && currentRoomId.value) {
      await selfRouter.push(`/rooms/${currentRoomId.value}/threads/${threadId}`)
      return
    }
    await openThread(threadId)
  }

  async function openThread(threadId: string | null, reload = false) {
    if (threadId === currentThreadId.value && !reload) return
    const asked = ++runningAsks
    const previous = currentThreadId.value
    currentThreadId.value = threadId
    if (!reload) {
      typing.value = []
      turnChecklists.value = {}
      approvals.value = []
      vaultRequests.value = []
      pendingVaultRequests.value.clear()
      vaultErrors.value = {}
      adminConfigRequests.value = []
      pendingAdminConfigRequests.value.clear()
      adminConfigErrors.value = {}
      mailCalConfigRequests.value = []
      pendingMailCalConfigRequests.value.clear()
      mailCalConfigErrors.value = {}
      egressApprovals.value = []
      pendingEgressApprovals.value.clear()
      egressApprovalErrors.value = {}
      mcpElicitations.value = []
      pendingMcpElicitations.value.clear()
      mcpElicitationErrors.value = {}
      nodeApprovals.value = []
      cancellingNodeCalls.value = new Set()
      checkpoints.value = []
      subagentRuns.value = []
      backgroundProcesses.value = []
      undoError.value = null
      failures.value = []
      retryingTurnIds.value = new Set()
      escalatingTurnIds.value = new Set()
      stoppedTurns.value = []
      locallyStoppedTurnIds.value = new Set()
      selectedAttemptBySlot.value = {}
      stashedAttemptsByTurn.value = new Map()
      regeneratingTurnIds.value = new Set()
      branchingMessageIds.value = new Set()
      if (pendingFocusMessageId.value?.threadId !== threadId) {
        focusedMessageId.value = null
      }
      syncLiveTurnIds()
      hasOlderMessages.value = false
      loadingOlder.value = false
      messages.value = []
      parts.value = {}
      startedCalls.clear()
      finishedCalls.clear()
      endedTurns.clear()
    }
    if (previous && previous !== threadId) void hubStore.leave(previous).catch(() => {})
    if (!threadId) return

    loadingThread.value = !reload
    try {
      connect()
      await hubStore.join(threadId).catch(() => {})
      void dir.refreshListening()
      const rows = await chatApi.readMessages(threadId, 101)
      if (currentThreadId.value === threadId) {
        const hasMore = rows.length > 100
        const rawHistory = hasMore ? rows.slice(1) : rows
        // Hydrate stoppedTurns directly from the fetch response (not merged messages).
        stoppedTurns.value = rows.at(-1)?.stoppedTurns ?? []
        const tailFallbacks = rawHistory.at(-1)?.fallbackReplies ?? []
        const history = tailFallbacks.length ? [...rawHistory, ...tailFallbacks] : rawHistory
        hasOlderMessages.value = hasMore
        const seen = new Set(history.map((m) => m.messageId))
        messages.value = [...history, ...messages.value.filter((m) => !seen.has(m.messageId) && m.threadId === threadId)]
        if (stashedAttemptsByTurn.value.size > 0) {
          const nextStash = new Map(stashedAttemptsByTurn.value)
          let changed = false
          for (const [replacementTurnId, stashed] of nextStash) {
            const stashedSlot = attemptSlotKey(stashed)
            const replacementPresent = messages.value.some((m) => m.turnId === replacementTurnId && !m.superseded)
            const activeSlotReply = messages.value.some(
              (m) => m.authorKind === 'Agent' && !m.superseded && attemptSlotKey(m) === stashedSlot,
            )
            if (replacementPresent || activeSlotReply) {
              nextStash.delete(replacementTurnId)
              changed = true
            }
          }
          if (changed) stashedAttemptsByTurn.value = nextStash
        }
        if (pendingFocusMessageId.value?.threadId === threadId) {
          focusedMessageId.value = pendingFocusMessageId.value.messageId
          pendingFocusMessageId.value = null
        }
        const latest = messages.value[messages.value.length - 1]
        if (latest || threads.value.some((t) => t.id === threadId && t.hasUnread)) {
          void dir.markThreadRead(threadId, latest?.at ?? null, latest?.messageId ?? null)
        }
      }
      const pending = await chatApi.listApprovals(threadId).catch(() => null)
      if (pending && currentThreadId.value === threadId) approvals.value = pending
      const vaults = await chatApi.listVaultRequests(threadId).catch(() => null)
      if (vaults && currentThreadId.value === threadId) vaultRequests.value = vaults
      if (dir.currentRoom?.kind === 'Private') {
        const adminConfigs = await chatApi.listAdminConfigRequests(threadId).catch(() => null)
        if (Array.isArray(adminConfigs) && currentThreadId.value === threadId) adminConfigRequests.value = adminConfigs
        const mailCalConfigs = await chatApi.listMailCalConfigRequests(threadId).catch(() => null)
        if (Array.isArray(mailCalConfigs) && currentThreadId.value === threadId) mailCalConfigRequests.value = mailCalConfigs
      }
      const elicitations = await chatApi.listMcpElicitations(threadId).catch(() => null)
      if (Array.isArray(elicitations) && currentThreadId.value === threadId) mcpElicitations.value = elicitations
      const egressList = await chatApi.listEgressApprovals(threadId).catch(() => null)
      if (Array.isArray(egressList) && currentThreadId.value === threadId) egressApprovals.value = egressList
      if (dir.currentRoom?.kind === 'Private') {
        const pendingNodes = await listPendingNodeApprovals(threadId).catch(() => null)
        if (Array.isArray(pendingNodes) && currentThreadId.value === threadId) {
          nodeApprovals.value = pendingNodes.filter((b) => b.state === 'awaiting_approval')
        }
      }
      const askedAt = Date.now()
      const running = await chatApi.listRunningTurns(threadId).catch(() => null)
      if (running && currentThreadId.value === threadId && asked === runningAsks) reconcileRunning(running, askedAt)
      const [files, previews, citations, uiParts] = await Promise.all([
        chatApi.listFiles(threadId).catch(() => null),
        chatApi.listThreadPreviews(threadId).catch(() => null),
        chatApi.listThreadCitations(threadId).catch(() => null),
        listThreadUiParts(threadId).catch(() => null),
      ])
      if ((files || previews || citations || uiParts) && currentThreadId.value === threadId) {
        const fetched = [
          ...(Array.isArray(files) ? files : []),
          ...(Array.isArray(previews) ? previews : []),
          ...(Array.isArray(citations) ? citations : []),
          ...(Array.isArray(uiParts) ? uiParts : []),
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

  async function loadOlderMessages() {
    const threadId = currentThreadId.value
    if (!threadId || loadingOlder.value || !hasOlderMessages.value) return
    const oldest = messages.value[0]
    if (!oldest || oldest.version == null) {
      hasOlderMessages.value = false
      return
    }
    loadingOlder.value = true
    try {
      const rows = await chatApi.readMessages(threadId, 101, oldest.version)
      if (currentThreadId.value !== threadId) return
      const hasMore = rows.length > 100
      const page = hasMore ? rows.slice(1) : rows
      hasOlderMessages.value = hasMore
      if (!page.length) return
      const seen = new Set(messages.value.map((m) => m.messageId))
      const older = page.filter((m) => !seen.has(m.messageId))
      if (older.length) {
        messages.value = [...older, ...messages.value]
      }
    } finally {
      loadingOlder.value = false
    }
  }

  dir.registerDepartHook(() => openThread(null))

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

  async function send(text: string, pendingAttachments?: ComposerAttachment[], options?: { asNewThread?: boolean; reasoningEffort?: ReasoningEffort }): Promise<string> {
    sending.value = true
    try {
      const fallbackTitle = pendingAttachments?.[0]?.fileName || 'New conversation'
      const useMainStream = !options?.asNewThread && (currentRoom.value?.kind === 'Direct' || currentRoom.value?.kind === 'Shared')
      const threadId = options?.asNewThread
        ? await dir.startThread(text.trim() ? titleFrom(text) : fallbackTitle)
        : (currentThreadId.value
          ?? (useMainStream ? await dir.ensureMainThread(currentRoomId.value!) : await dir.startThread(text.trim() ? titleFrom(text) : fallbackTitle)))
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

      const { messageId } = await chatApi.postMessage(
        threadId,
        text,
        attachmentIds.length ? attachmentIds : undefined,
        options?.reasoningEffort,
      )
      const me = useSession().me
      addMessage({
        messageId,
        threadId,
        authorKind: 'Person',
        authorId: me?.personId ?? '',
        authorName: me?.displayName ?? dir.personName(me?.personId ?? ''),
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

  function reset() {
    dir.resetDirectory()
    hubStore.stop()
    currentThreadId.value = null
    hasOlderMessages.value = false
    loadingOlder.value = false
    messages.value = []
    parts.value = {}
    latestLiveScreen.value = null
    clearPendingDraft()
    typing.value = []
    turnChecklists.value = {}
    approvals.value = []
    vaultRequests.value = []
    pendingVaultRequests.value.clear()
    vaultErrors.value = {}
    adminConfigRequests.value = []
    pendingAdminConfigRequests.value.clear()
    adminConfigErrors.value = {}
    mailCalConfigRequests.value = []
    pendingMailCalConfigRequests.value.clear()
    mailCalConfigErrors.value = {}
    egressApprovals.value = []
    pendingEgressApprovals.value.clear()
    egressApprovalErrors.value = {}
    mcpElicitations.value = []
    pendingMcpElicitations.value.clear()
    mcpElicitationErrors.value = {}
    nodeApprovals.value = []
    cancellingNodeCalls.value = new Set()
    checkpoints.value = []
    subagentRuns.value = []
    backgroundProcesses.value = []
    activitySeq++
    undoError.value = null
    failures.value = []
    retryingTurnIds.value = new Set()
    escalatingTurnIds.value = new Set()
    selectedAttemptBySlot.value = {}
    stashedAttemptsByTurn.value = new Map()
    stoppedTurns.value = []
    locallyStoppedTurnIds.value = new Set()
    regeneratingTurnIds.value = new Set()
    branchingMessageIds.value = new Set()
    pendingFocusMessageId.value = null
    focusedMessageId.value = null
    syncLiveTurnIds()
    startedCalls.clear()
    finishedCalls.clear()
    endedTurns.clear()
    pendingApprovals.value.clear()
    queryClient.removeQueries({ queryKey: keys.chat.root() })
    queryClient.removeQueries({ queryKey: keys.voice.status() })
    queryClient.removeQueries({ queryKey: keys.gifs.status() })
  }

  const session = useSession()
  const activeThreadYolos = computed(() =>
    (currentThread.value?.yolo ?? []).filter((y) => Date.parse(y.until) > now.value),
  )
  const myThreadYolo = computed(() =>
    activeThreadYolos.value.find((y) => y.personId === session.me?.personId) ?? null,
  )
  watch(
    () => session.me?.personId ?? null,
    (nowId, before) => {
      if (nowId !== before) reset()
    },
  )
  watch(
    () => session.me?.chatFolders,
    (next) => {
      if (next !== undefined) dir.setFolders(next)
    },
    { immediate: true },
  )
  watch(
    () => session.me?.personId ?? null,
    (person) => {
      if (!person) return
      connect()
      void hubStore.start()
    },
    { immediate: true },
  )

  return {
    reset,
    rooms,
    folders,
    sortedFolders,
    people,
    presence,
    presenceOf: dir.presenceOf,
    agents,
    threads,
    currentRoomId,
    currentThreadId,
    departed,
    messages,
    sending,
    loadingThread,
    hasOlderMessages,
    loadingOlder,
    retryingTurnIds,
    escalatingTurnIds,
    selectedAttemptBySlot,
    stashedAttemptsByTurn,
    stoppedTurns,
    regeneratingTurnIds,
    branchingMessageIds,
    focusedMessageId,
    setSelectedAttempt,
    setFocusedMessageId,
    currentRoom,
    currentThread,
    activeRooms,
    archivedRooms,
    historicalTimeline,
    liveTimeline,
    timeline,
    answering,
    composerDisabled,
    personName: dir.personName,
    agentName: dir.agentName,
    listening,
    onMessagePosted,
    onMessageEdited,
    editMessage,
    editAndResendMessage,
    onMessageDeleted,
    onMessageSuperseded,
    deleteMessage,
    branchThread,
    regenerateTurn,
    onMessageReactionsChanged,
    toggleReaction,
    onTurnStarted,
    onTurnSteered,
    onTurnDelta,
    onTurnCompleted,
    onTurnFailed,
    onListeningChanged: dir.onListeningChanged,
    onThreadDeleted,
    onThreadChanged,
    onRoomChanged,
    onRoomDeleted,
    onRoomLeft,
    onPresenceSnapshot: dir.onPresenceSnapshot,
    onPresenceChanged: dir.onPresenceChanged,
    onMessageAlert,
    removeThread: dir.removeThread,
    setThreadOffRecord: dir.setThreadOffRecord,
    setThreadTitle: dir.setThreadTitle,
    setThreadYoloState: dir.setThreadYoloState,
    isMuted: dir.isMuted,
    setThreadMuteState: dir.setThreadMuteState,
    setRoomMuteState: dir.setRoomMuteState,
    setFolders: dir.setFolders,
    loadFolders: dir.loadFolders,
    createFolder: dir.createFolder,
    renameFolder: dir.renameFolder,
    deleteFolder: dir.deleteFolder,
    setRoomPinned: dir.setRoomPinned,
    assignRoomFolder: dir.assignRoomFolder,
    setThreadPinned: dir.setThreadPinned,
    markThreadRead: dir.markThreadRead,
    beginSelfDelete: dir.beginSelfDelete,
    endSelfDelete: dir.endSelfDelete,
    refreshListening: dir.refreshListening,
    activeThreadYolos,
    myThreadYolo,
    now,
    membersPanelPreferredOpen,
    setMembersPanelPreferredOpen,
    parts,
    onTurnPart,
    latestLiveScreen,
    approvals,
    isPending,
    onToolStarted,
    onToolFinished,
    turnChecklists,
    activeChecklists,
    onTurnChecklistUpdated,
    onTurnReset,
    onApprovalRequested,
    onApprovalResolved,
    onApprovalDecidedForYou,
    approve,
    deny,
    vaultRequests,
    isVaultPending,
    vaultError,
    onVaultRequest,
    submitVaultRequest,
    cancelVaultRequest,
    adminConfigRequests,
    isAdminConfigPending,
    adminConfigError,
    onAdminConfigRequest,
    submitAdminConfigRequest,
    cancelAdminConfigRequest,
    mailCalConfigRequests,
    isMailCalConfigPending,
    mailCalConfigError,
    onMailCalConfigRequest,
    submitMailCalConfigRequest,
    cancelMailCalConfigRequest,
    egressApprovals,
    isEgressApprovalPending,
    egressApprovalError,
    onEgressApprovalRequest,
    decideEgressApproval,
    mcpElicitations,
    isMcpElicitationPending,
    mcpElicitationError,
    onMcpElicitation,
    respondMcpElicitation,
    nodeApprovals,
    isNodeCallCancelling,
    onNodeApprovalStatus,
    cancelNodeApproval,
    checkpoints,
    undoError,
    undoBusy,
    clearUndoError,
    reloadCheckpoints,
    onCheckpointsChanged,
    undo,
    redo,
    subagentRuns,
    backgroundProcesses,
    reloadActivity,
    onThreadActivityChanged,
    loadDirectory: dir.loadDirectory,
    stopPreviewWorkspace,
    stopAllActivePreviews,
    stopBackgroundProcess,
    openRoom: dir.openRoom,
    openThread,
    selectThread,
    loadOlderMessages,
    openPrivateRoom: dir.openPrivateRoom,
    openDirectRoom: dir.openDirectRoom,
    ensureMainThread: dir.ensureMainThread,
    startThread: dir.startThread,
    send,
    sendAway,
    stopTurn,
    retryTurn,
    escalateTurn,
    steerTurn,
  }
})

export function attemptSlotKey(message: Pick<ChatMessage, 'inReplyTo' | 'authorId' | 'messageId'>): string {
  return `${message.inReplyTo ?? message.messageId}:${message.authorId}`
}

export function titleFrom(text: string): string {
  const firstLine = text.trim().split('\n')[0] ?? ''
  return firstLine.length > 60 ? `${firstLine.slice(0, 57).trimEnd()}…` : firstLine || 'New conversation'
}
