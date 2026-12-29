<script setup lang="ts">
import { ArrowDown, PauseCircle, WifiOff, Zap } from '@lucide/vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, nextTick, onBeforeUnmount, ref, useTemplateRef, type VNode, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { Button } from '@/shared/ui/button'
import { Skeleton } from '@/shared/ui/skeleton'
import { Spinner } from '@/shared/ui/spinner'
import { useSession } from '@/features/auth/store'
import { useVoiceConversation } from '@/features/voice/useVoiceConversation'
import { groupTimeline, interleaveRemembered } from '../lib/grouping'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { continueThread, listRemembered, setThreadYolo } from '../api'
import { sendAwayWithNotice } from '../lib/sendAway'
import { takePendingDraft } from '../lib/pendingDraft'
import { getAdminOnboarding } from '@/features/admin/api'
import { adminStarterPrompts, starterPrompts } from '../lib/starters'
import { useGifStatusQuery, usePreviewConfigQuery, useVoiceStatusQuery } from '../composables/useChatConfig'
import { useChatDrafts } from '../composables/useChatDrafts'
import { useConversationScroll } from '../composables/useConversationScroll'
import { useChat } from '../store'
import AdminConfigRequestCard from './AdminConfigRequestCard.vue'
import ApprovalCard from './ApprovalCard.vue'
import BackgroundProcessPill from './BackgroundProcessPill.vue'
import Composer from './Composer.vue'
import EgressApprovalCard from './EgressApprovalCard.vue'
import EmptyConversation from './EmptyConversation.vue'
import FailedTurn from './FailedTurn.vue'
import ListeningChips from './ListeningChips.vue'
import MailCalConfigRequestCard from './MailCalConfigRequestCard.vue'
import McpElicitationCard from './McpElicitationCard.vue'
import MessageView from './MessageView.vue'
import NodeApprovalBanner from './NodeApprovalBanner.vue'
import RememberedLines from './RememberedLines.vue'
import type { SlashCommand } from './SlashCommandMenu.vue'
import ShareExcerptDialog from './ShareExcerptDialog.vue'
import SubagentRunCard from './SubagentRunCard.vue'
import SubagentWorktreeHud from './SubagentWorktreeHud.vue'
import ThreadContinuationBanner from './ThreadContinuationBanner.vue'
import TypingBubble from './TypingBubble.vue'
import { parseUiCardPart } from './cards/parseUiCard'
import TurnChecklist from './TurnChecklist.vue'
import TurnFiles from './TurnFiles.vue'
import VaultRequestCard from './VaultRequestCard.vue'
import VoiceCallBar from './VoiceCallBar.vue'
import YoloCoveragePopover from './YoloCoveragePopover.vue'

import type { AdminConfigSubmitPayload, Approval, ChatMessage, Checkpoint, ComposerAttachment, MailCalConfigSubmitPayload, PreviewTarget, ReasoningEffort, VaultSubmitPayload } from '../types'

const emit = defineEmits<{ send: [text: string, attachments?: ComposerAttachment[], reasoningEffort?: ReasoningEffort]; checkpointsChanged: []; openPreview: [target: PreviewTarget, newTab: boolean] }>()
const route = useRoute()
const router = useRouter()
const chat = useChat()
const session = useSession()
const voiceStatusQuery = useVoiceStatusQuery()
const previewConfigQuery = usePreviewConfigQuery()
const gifStatusQuery = useGifStatusQuery()
const voiceStatus = computed(() => voiceStatusQuery.data.value)
const previewEnabled = computed(() => previewConfigQuery.data.value?.enabled ?? false)
const gifsEnabled = computed(() => gifStatusQuery.data.value?.enabled ?? false)
const voiceCallEnabled = computed(() => Boolean(voiceStatus.value?.sttEnabled && voiceStatus.value?.ttsEnabled))
const checkpointByMessageId = computed(() => {
  const byTurn = new Map<string, Checkpoint>()
  for (const cp of chat.checkpoints) byTurn.set(cp.turnId, cp)
  const lastMsgForTurn = new Map<string, string>()
  for (const m of chat.messages) {
    if (m.turnId && byTurn.has(m.turnId)) lastMsgForTurn.set(m.turnId, m.messageId)
  }
  const map = new Map<string, Checkpoint>()
  for (const [turnId, msgId] of lastMsgForTurn) {
    const cp = byTurn.get(turnId)
    if (cp) map.set(msgId, cp)
  }
  return map
})
const activeTypingTurns = computed(() =>
  chat.liveTimeline.filter((item): item is Extract<typeof item, { kind: 'typing' }> => item.kind === 'typing'),
)
const failedTurns = computed(() =>
  chat.liveTimeline.filter((item): item is Extract<typeof item, { kind: 'failed' }> => item.kind === 'failed'),
)
const currentPrivateAgent = computed(() => {
  const room = chat.currentRoom
  if (!room || room.kind !== 'Private' || room.agents.length === 0) return null
  return chat.agents.find((a) => a.id === room.agents[0]) ?? null
})
const bridgedUnavailable = computed(() => {
  const agent = currentPrivateAgent.value
  if (!agent || agent.runtime !== 'ExternalAcp') return null
  const ext = agent.external
  if (!ext) return null
  if (!ext.deviceOnline) {
    return {
      kind: 'offline' as const,
      placeholder: `${ext.deviceName} is offline.`,
      message: `${ext.deviceName} is offline. Start meshstead-node on your workstation to chat with @${agent.displayName}.`,
    }
  }
  if (ext.devicePaused) {
    return {
      kind: 'paused' as const,
      placeholder: `${ext.deviceName} is paused.`,
      message: `${ext.deviceName} is paused. Resume it on your workstation or in Settings to chat with @${agent.displayName}.`,
    }
  }
  return null
})
const composerIsDisabled = computed(() => chat.composerDisabled || Boolean(bridgedUnavailable.value))
const voiceCall = useVoiceConversation({
  typing: activeTypingTurns,
  messages: computed(() => chat.messages),
  failures: failedTurns,
  currentThreadId: computed(() => chat.currentThreadId),
  currentRoomId: computed(() => chat.currentRoomId),
  disabled: composerIsDisabled,
  sttKind: computed(() => voiceStatus.value?.sttKind ?? 'provider'),
  send: (text) => emit('send', text),
  stopActiveTurns: async () => {
    for (const turn of activeTypingTurns.value) {
      await stop(turn.turnId)
    }
  },
  onError: (msg) => toast.error(msg),
})
const scroller = useTemplateRef<HTMLElement>('scroller')
const scrollContent = useTemplateRef<HTMLElement>('scrollContent')
const composer = useTemplateRef<InstanceType<typeof Composer>>('composerEl')

function scrollToSubagentRun(runId: string) {
  const el = scroller.value?.querySelector<HTMLElement>(`[data-subagent-run-id="${CSS.escape(runId)}"]`)
  el?.scrollIntoView({ behavior: 'smooth', block: 'center' })
}
const {
  draft,
  activeDraftKey,
  getDraft,
  setDraft,
  setPendingDraftOverride,
} = useChatDrafts({
  personId: computed(() => session.me?.personId ?? null),
  roomId: computed(() => chat.currentRoomId),
  threadId: computed(() => chat.currentThreadId),
  offRecord: computed(() => chat.currentThread?.offRecord ?? false),
})

interface PendingSend {
  key: string | null
  roomId: string | null
  threadId: string | null
  text: string
  attachments: ComposerAttachment[]
}
const pendingSends: PendingSend[] = []

function handleComposerSend(text: string, attachments?: ComposerAttachment[], reasoningEffort?: ReasoningEffort) {
  pendingSends.push({
    key: activeDraftKey.value,
    roomId: chat.currentRoomId,
    threadId: chat.currentThreadId,
    text,
    attachments: attachments ?? [],
  })
  if (reasoningEffort) emit('send', text, attachments?.length ? attachments : undefined, reasoningEffort)
  else if (attachments?.length) emit('send', text, attachments)
  else emit('send', text)
}

function takePendingSend(text?: string, attachments?: ComposerAttachment[]): PendingSend | undefined {
  if (pendingSends.length === 0) return undefined
  if (text === undefined && attachments === undefined) return pendingSends.shift()
  const idx = pendingSends.findIndex((p) => {
    if (attachments?.length) return p.attachments === attachments && p.text === text
    return p.text === text && p.attachments.length === 0
  })
  const matched = idx >= 0 ? idx : 0
  return pendingSends.splice(matched, 1)[0]
}

function settleSend(ok: boolean, text?: string, attachments?: ComposerAttachment[]) {
  const pending = takePendingSend(text, attachments)
  if (!pending) return
  if (ok) {
    if (pending.attachments.length) {
      composer.value?.commitSentAttachments(pending.attachments)
    }
    return
  }
  const createdThreadFromNew =
    pending.threadId === null && chat.currentThreadId !== null && chat.currentRoomId === pending.roomId
  const restoreKey = createdThreadFromNew ? activeDraftKey.value : pending.key
  if (restoreKey && pending.text && !getDraft(restoreKey)) {
    setDraft(restoreKey, pending.text)
  }
  if (pending.attachments.length) {
    if (chat.currentThreadId === pending.threadId || createdThreadFromNew) {
      composer.value?.restoreAttachments(pending.attachments)
    } else {
      composer.value?.commitSentAttachments(pending.attachments)
    }
  }
}

/** Agents that can be @mentioned here: the room's agents, in shared rooms only. */
const mentionable = computed(() => {
  const room = chat.currentRoom
  return room?.kind === 'Shared' ? chat.agents.filter((a) => room.agents.includes(a.id)) : []
})

/** People that can be @mentioned here: other people in shared or direct rooms. */
const mentionablePeople = computed(() => {
  const room = chat.currentRoom
  if (!room || (room.kind !== 'Shared' && room.kind !== 'Direct')) return []
  return chat.people.filter((p) => room.people.includes(p.id) && p.id !== session.me?.personId)
})

const mentionNames = computed(() => {
  const names = new Set<string>()
  for (const p of chat.people) if (p.displayName) names.add(p.displayName)
  for (const a of chat.agents) {
    if (a.id) names.add(a.id)
    if (a.displayName) names.add(a.displayName)
  }
  return [...names]
})

const slashCommands = computed<SlashCommand[]>(() => {
  if (chat.currentRoom?.archivedAt) return []
  const yoloDisabledByRoom = chat.currentRoom?.kind === 'Shared' && chat.currentRoom.allowMemberYolo === false
  const cmds: SlashCommand[] = []
  if (!yoloDisabledByRoom) {
    cmds.push(
      { command: '/yolo', description: chat.myThreadYolo ? 'Extend auto-approve for 8 hours' : 'Enable auto-approve for 8 hours' },
      { command: '/yolo 1h', description: chat.myThreadYolo ? 'Extend auto-approve for 1 hour' : 'Enable auto-approve for 1 hour' },
      { command: '/yolo 8h', description: chat.myThreadYolo ? 'Extend auto-approve for 8 hours' : 'Enable auto-approve for 8 hours' },
    )
  }
  cmds.push(
    { command: '/yolo off', description: 'Disable auto-approve' },
    { command: '/new', description: 'Start a new thread' },
  )
  if (chat.answering) {
    cmds.push(
      { command: '/steer ', description: 'Steer the active response', needsArgument: true },
      { command: '/stop', description: 'Stop the active response' },
    )
  }
  return cmds
})

const queryClient = useQueryClient()

const remembered = useQuery(
  {
    queryKey: computed(() => keys.memories.remembered(chat.currentThreadId ?? '')),
    queryFn: async () => {
      try {
        const res = await listRemembered(chat.currentThreadId!)
        return Array.isArray(res) ? res : []
      } catch (e) {
        if (e instanceof ApiError && e.status === 404) return []
        throw e
      }
    },
    enabled: computed(() => Boolean(chat.currentThreadId && chat.messages.length)),
  },
  queryClient,
)

const historicalRows = computed(() => interleaveRemembered(groupTimeline(chat.historicalTimeline), remembered.data.value ?? []))
const liveRows = computed(() => groupTimeline(chat.liveTimeline))

/** Tracks ui-card partIds superseded by a later card sharing the same non-empty `cardKey` across the thread. */
const supersededCardPartIds = computed(() => {
  const latestByKey = new Map<string, string>()
  const superseded = new Set<string>()
  const visit = (timeline: typeof chat.historicalTimeline) => {
    for (const item of timeline) {
      if (item.kind !== 'files') continue
      for (const p of item.parts) {
        const card = parseUiCardPart(p)
        if (!card?.cardKey) continue
        const prev = latestByKey.get(card.cardKey)
        if (prev && prev !== p.part.partId) superseded.add(prev)
        latestByKey.set(card.cardKey, p.part.partId)
      }
    }
  }
  visit(chat.historicalTimeline)
  visit(chat.liveTimeline)
  return superseded
})

function supersededMemoKey(parts: { part: { partId: string } }[]): string {
  let key = ''
  for (const p of parts) {
    if (supersededCardPartIds.value.has(p.part.partId)) key += `${p.part.partId},`
  }
  return key
}

const onVaultSubmit = (id: string, payload: VaultSubmitPayload) => chat.submitVaultRequest(id, payload)
const onAdminConfigSubmit = (id: string, payload: AdminConfigSubmitPayload) => chat.submitAdminConfigRequest(id, payload)
const onMailCalConfigSubmit = (id: string, payload: MailCalConfigSubmitPayload) => chat.submitMailCalConfigRequest(id, payload)

const sharingMessageIds = ref<string[] | null>(null)
const canShareFromPrivate = computed(
  () =>
    chat.currentRoom?.kind === 'Private'
    && !chat.currentRoom.archivedAt
    && chat.rooms.some((r) => r.kind === 'Shared' && !r.archivedAt),
)

/** Turns Stop was pressed on that have not ended. A failed press is taken back off, so it can be pressed again. */
const stopping = ref(new Set<string>())
async function stop(turnId: string) {
  stopping.value = new Set([...stopping.value, turnId])
  try {
    await chat.stopTurn(turnId)
  } catch (e) {
    const next = new Set(stopping.value)
    next.delete(turnId)
    stopping.value = next
    toast.error(e instanceof ApiError ? e.message : 'Could not stop response. Try again.')
  }
}
function steerTurn(agentId: string) {
  draft.value = activeTypingTurns.value.length > 1 ? `/steer @${agentId} ` : '/steer '
  void composer.value?.focus()
}

const replyToAgentMap = computed(() => {
  const byId = new Map<string, ChatMessage>()
  for (const m of chat.messages) byId.set(m.messageId, m)
  const map = new Map<string, string>()
  for (const m of chat.messages) {
    if (m.authorKind !== 'Agent') continue
    const parent = m.inReplyTo ? byId.get(m.inReplyTo) : undefined
    if (parent?.authorKind === 'Agent') map.set(m.messageId, parent.authorName)
    else if ((m.agentHop ?? 0) > 0) map.set(m.messageId, '')
  }
  return map
})

const escalationByMessageId = computed(() => {
  const map = new Map<string, { label: string | null }>()
  if (chat.currentRoom?.archivedAt) return map
  const meId = session.me?.personId
  if (!meId) return map
  const isPrivate = chat.currentRoom?.kind === 'Private'
  const byId = new Map<string, ChatMessage>()
  for (const m of chat.messages) byId.set(m.messageId, m)
  const agentById = new Map(chat.agents.map((a) => [a.id, a]))
  for (const m of chat.messages) {
    if (m.authorKind !== 'Agent' || !m.turnId || m.job || (m.agentHop ?? 0) > 0) continue
    if (m.fallback?.startsWith('Escalated to ')) continue
    const agent = agentById.get(m.authorId)
    if (!agent || agent.runtime === 'ExternalAcp' || agent.runtime === 'ExternalA2a') continue
    if (!agent.hasEscalationModel && !agent.escalationModel?.model) continue
    const parent = m.inReplyTo ? byId.get(m.inReplyTo) : undefined
    const isOriginalSpeaker = parent
      ? parent.authorKind === 'Person' && parent.authorId === meId
      : isPrivate
    if (!isOriginalSpeaker) continue
    map.set(m.messageId, { label: agent.escalationModelLabel || agent.escalationModel?.model || null })
  }
  return map
})

const starters = computed(() => starterPrompts(chat.currentRoom))
const isAdminEmptyPrivate = computed(
  () =>
    session.me?.role === 'Admin'
    && chat.currentRoom?.kind === 'Private'
    && !chat.historicalTimeline.length
    && !chat.liveTimeline.length,
)
const onboardingQuery = useQuery({
  queryKey: keys.adminOrg.onboarding(),
  queryFn: getAdminOnboarding,
  enabled: isAdminEmptyPrivate,
})
const adminStarters = computed(() =>
  adminStarterPrompts(chat.currentRoom, onboardingQuery.data.value, session.me?.role === 'Admin'),
)

const yoloUpdating = ref(false)
async function turnOffYolo() {
  const tid = chat.currentThreadId
  const pid = session.me?.personId
  if (!tid || !pid || yoloUpdating.value) return
  yoloUpdating.value = true
  try {
    const res = await setThreadYolo(tid, false)
    chat.setThreadYoloState(tid, pid, res.active, res.until)
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not update auto-approve.')
  } finally {
    yoloUpdating.value = false
  }
}

async function extendYolo(durationMinutes: number) {
  const tid = chat.currentThreadId
  const pid = session.me?.personId
  if (!tid || !pid || yoloUpdating.value) return
  yoloUpdating.value = true
  try {
    const res = await setThreadYolo(tid, true, durationMinutes)
    chat.setThreadYoloState(tid, pid, res.active, res.until)
    toast.success(`Auto-approve extended for ${durationMinutes === 60 ? '1 hour' : '8 hours'}.`)
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not update auto-approve.')
  } finally {
    yoloUpdating.value = false
  }
}

async function approveAndYolo(approval: Approval, durationMinutes: number) {
  const tid = chat.currentThreadId
  const pid = session.me?.personId
  if (!tid || !pid || yoloUpdating.value) return
  yoloUpdating.value = true
  try {
    const res = await setThreadYolo(tid, true, durationMinutes)
    chat.setThreadYoloState(tid, pid, res.active, res.until)
    const approved = await chat.approve(approval, approval.canAllowTurn && approval.turnLabel ? 'turn' : 'once')
    if (approved) {
      toast.success(`Approved & auto-approve enabled for ${durationMinutes === 60 ? '1 hour' : '8 hours'}.`)
    }
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not enable auto-approve.')
  } finally {
    yoloUpdating.value = false
  }
}

const roomAllowsYolo = computed(() => !(chat.currentRoom?.kind === 'Shared' && chat.currentRoom.allowMemberYolo === false))

async function cancelNodeApproval(banner: Parameters<typeof chat.cancelNodeApproval>[0]) {
  try {
    await chat.cancelNodeApproval(banner)
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not cancel local device approval.')
  }
}
const yoloTime = (iso: string) => new Date(iso).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' })
const yoloSummary = computed(() =>
  chat.activeThreadYolos
    .map((y) =>
      y.personId === session.me?.personId
        ? `Auto-approve on until ${yoloTime(y.until)}`
        : `Auto-approve (${chat.personName(y.personId)}) until ${yoloTime(y.until)}`,
    )
    .join(' · '),
)

/** Puts `@token ` into the composer draft and focuses it. */
function insertMention(token: string) {
  const mention = `@${token} `
  const current = draft.value
  draft.value = !current
    ? mention
    : /\s$/.test(current)
      ? `${current}${mention}`
      : `${current} ${mention}`
  void composer.value?.focus()
}

defineExpose({ insertMention, settleSend })

/** A starter prompt fills the composer and hands over the caret. Sending stays the reader's call. */
function useStarter(text: string) {
  draft.value = text
  void composer.value?.focus()
}

function onTurnActionPrompt(text: string, autoSend: boolean) {
  if (autoSend && !composerIsDisabled.value) handleComposerSend(text)
  else { draft.value = text; void composer.value?.focus() }
}

/**
 * Words another page left for this room (Jobs "Edit in chat" or Web Share Target): typed into the active composer draft as
 * soon as the room's landing thread has settled, once, and the caret waits at the end of them.
 */
watch(
  [() => chat.currentRoomId, () => chat.currentThreadId, () => chat.loadingThread, () => chat.currentRoom?.mainThreadId],
  ([room, threadId, loadingThread, mainThreadId]) => {
    if (!room || !activeDraftKey.value || loadingThread) return
    const current = chat.currentRoom
    if (
      current?.id === room &&
      (current.kind === 'Direct' || current.kind === 'Shared') &&
      !threadId &&
      (mainThreadId || chat.threads.some((t) => t.isMain))
    ) {
      return
    }
    const waiting = takePendingDraft(room)
    if (waiting === null) return
    const existing = getDraft(activeDraftKey.value)
    setPendingDraftOverride(room, existing ? `${existing}\n\n${waiting}` : waiting)
    void nextTick(() => composer.value?.focus())
  },
  { immediate: true },
)

async function onLoadOlder() {
  unpin()
  const el = scroller.value
  const prevHeight = el?.scrollHeight ?? 0
  const prevTop = el?.scrollTop ?? 0
  await chat.loadOlderMessages()
  await nextTick()
  if (el) {
    el.scrollTop = prevTop + (el.scrollHeight - prevHeight)
  }
}

const HIGHLIGHT_CLASSES = ['ring-2', 'ring-primary/50', 'rounded-2xl', 'transition-shadow']
let highlightTimer: ReturnType<typeof setTimeout> | null = null
let highlightedEl: HTMLElement | null = null
let handledTargetKey: string | null = null

function clearHighlight() {
  if (highlightTimer) {
    clearTimeout(highlightTimer)
    highlightTimer = null
  }
  if (highlightedEl) {
    highlightedEl.classList.remove(...HIGHLIGHT_CLASSES)
    highlightedEl = null
  }
}

onBeforeUnmount(() => {
  clearHighlight()
})

const targetMessageId = computed(() => {
  const raw = route?.query?.messageId
  return typeof raw === 'string' && raw ? raw : null
})

function hasPendingTarget() {
  const messageId = targetMessageId.value
  if (!messageId) return false
  return handledTargetKey !== `${chat.currentThreadId ?? ''}:${messageId}`
}

watch(
  [targetMessageId, () => chat.currentThreadId, () => chat.messages],
  async ([messageId, threadId]) => {
    if (!messageId) {
      handledTargetKey = null
      return
    }
    const key = `${threadId ?? ''}:${messageId}`
    if (handledTargetKey === key) return
    await nextTick()
    if (targetMessageId.value !== messageId || chat.currentThreadId !== threadId || handledTargetKey === key) return
    const escaped =
      typeof CSS !== 'undefined' && typeof CSS.escape === 'function'
        ? CSS.escape(messageId)
        : messageId.replace(/"/g, '\\"')
    const el = scroller.value?.querySelector<HTMLElement>(`[data-message-id="${escaped}"]`)
    if (!el) return
    handledTargetKey = key
    clearHighlight()
    el.scrollIntoView?.({ block: 'center', behavior: 'smooth' })
    el.classList.add(...HIGHLIGHT_CLASSES)
    highlightedEl = el
    highlightTimer = setTimeout(() => {
      el.classList.remove(...HIGHLIGHT_CLASSES)
      if (highlightedEl === el) highlightedEl = null
      highlightTimer = null
    }, 2000)
    if (router && route?.query && 'messageId' in route.query) {
      const rest = { ...route.query }
      delete rest.messageId
      void router.replace({ query: rest })
    }
  },
  { immediate: true },
)

function targetPersonName(personId: string): string | undefined {
  return chat.people.find((p) => p.id === personId)?.displayName
}

/**
 * Rows animate in only when they arrive live. A thread opening (or reloading) lays its history
 * down at once: `live` is off for that render and back on right after.
 *
 * The mark is set as the row mounts, not with a <TransitionGroup>: a transition group keeps a
 * leaving row in the page for a frame, so the typing bubble and the reply that replaces it would
 * both show for a moment. This way the swap is one patch.
 */
const live = ref(false)
watch(
  () => [chat.currentThreadId, chat.loadingThread] as const,
  ([, loading]) => {
    live.value = false
    if (!loading) void nextTick(() => (live.value = true))
  },
  { immediate: true },
)

function arrive(vnode: VNode) {
  if (live.value && vnode.el instanceof HTMLElement) vnode.el.dataset.arrive = ''
}

async function onEditMessage(messageId: string, text: string) {
  if (!chat.currentThreadId) return
  try {
    await chat.editMessage(chat.currentThreadId, messageId, text)
  } catch (err) {
    toast.error(err instanceof Error ? err.message : 'Could not edit message.')
  }
}

async function onDeleteMessage(messageId: string) {
  if (!chat.currentThreadId) return
  try {
    await chat.deleteMessage(chat.currentThreadId, messageId)
  } catch (err) {
    toast.error(err instanceof Error ? err.message : 'Could not delete message.')
  }
}

async function onToggleReaction(messageId: string, emoji: string) {
  if (!chat.currentThreadId) return
  try {
    await chat.toggleReaction(chat.currentThreadId, messageId, emoji)
  } catch (err) {
    toast.error(err instanceof Error ? err.message : 'Could not update reaction.')
  }
}

async function onEscalateTurn(turnId: string) {
  await chat.escalateTurn(turnId)
}

const stoppingProcessId = ref<string | null>(null)
const continuingThread = ref(false)
async function onContinueThread() {
  const originRoomId = chat.currentRoomId
  const originThreadId = chat.currentThreadId
  if (!originThreadId || continuingThread.value) return
  continuingThread.value = true
  try {
    const res = await continueThread(originThreadId)
    if (chat.currentRoomId === originRoomId) {
      await chat.refreshListening()
      if (chat.currentRoomId === originRoomId && chat.currentThreadId === originThreadId) {
        await chat.selectThread(res.threadId)
      }
    }
    toast.success(res.carriedSummary ? 'Continued in a fresh thread with summary.' : 'Continued in a fresh thread.')
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not continue thread.')
  } finally {
    continuingThread.value = false
  }
}
async function onStopProcess(processId: string) {
  const tid = chat.currentThreadId
  if (!tid || stoppingProcessId.value) return
  stoppingProcessId.value = processId
  try {
    await chat.stopBackgroundProcess(tid, processId)
    toast.success('Process stopped.')
  } catch (err) {
    toast.error(err instanceof Error ? err.message : 'Could not stop process.')
  } finally {
    stoppingProcessId.value = null
  }
}

const { away, onScroll, jumpToLatest, unpin } = useConversationScroll({
  scroller,
  content: scrollContent,
  threadId: () => chat.currentThreadId,
  loadingThread: () => chat.loadingThread,
  loadingOlder: () => chat.loadingOlder,
  hasPendingTarget,
  contentSignals: () => [
    historicalRows.value.length,
    chat.liveTimeline.length,
    chat.liveTimeline.at(-1)?.kind === 'typing' ? (chat.liveTimeline.at(-1) as { text: string }).text.length : 0,
    chat.backgroundProcesses.length,
    chat.subagentRuns.length,
  ],
})

/** The thread's checkpoints were re-read (a turn ended or was measured): the page refreshes the files panel's badges. */
watch(
  () => chat.checkpoints,
  () => emit('checkpointsChanged'),
)
</script>

<template>
  <div class="relative flex min-h-0 flex-1 flex-col">
    <div ref="scroller" data-conversation-scroller class="min-h-0 flex-1 overflow-y-auto overscroll-contain" @scroll.passive="onScroll">
      <div ref="scrollContent" class="flex min-h-full flex-col">
        <SubagentWorktreeHud :runs="chat.subagentRuns" @focus-run="scrollToSubagentRun" />
        <!-- Keyed by thread: moving between conversations lets the new one settle in. -->
        <div :key="chat.currentThreadId ?? 'new'" class="thread-in mx-auto flex w-full max-w-[46rem] flex-1 flex-col px-3 py-6 sm:px-8 sm:py-8">
        <div v-if="chat.loadingThread" class="flex flex-col gap-6" aria-busy="true" aria-label="Loading the conversation">
          <div class="flex flex-col items-end gap-2">
            <Skeleton class="h-3 w-14" />
            <Skeleton class="h-11 w-3/5 rounded-2xl rounded-tr-md" />
          </div>
          <div class="flex flex-col gap-2">
            <div class="flex items-center gap-2"><Skeleton class="size-7 rounded-agent" /><Skeleton class="h-3 w-24" /></div>
            <Skeleton class="h-28 w-full rounded-2xl rounded-tl-md sm:w-4/5" />
          </div>
          <div class="flex flex-col items-end gap-2">
            <Skeleton class="h-3 w-14" />
            <Skeleton class="h-16 w-2/3 rounded-2xl rounded-tr-md" />
          </div>
          <div class="flex flex-col gap-2">
            <div class="flex items-center gap-2"><Skeleton class="size-7 rounded-agent" /><Skeleton class="h-3 w-24" /></div>
            <Skeleton class="h-16 w-3/4 rounded-2xl rounded-tl-md sm:w-1/2" />
          </div>
        </div>
        <template v-else>
          <ThreadContinuationBanner
            v-if="chat.currentThread"
            :thread="chat.currentThread"
            :room-archived="Boolean(chat.currentRoom?.archivedAt)"
            :threads="chat.threads"
            :continuing="continuingThread"
            @select-thread="chat.selectThread"
            @continue-thread="onContinueThread"
          />
          <div v-if="chat.hasOlderMessages" class="mb-4 flex justify-center">
            <Button
              type="button"
              variant="outline"
              size="sm"
              data-load-older
              class="rounded-pill px-4 text-xs"
              :disabled="chat.loadingOlder"
              @click="onLoadOlder"
            >
              <Spinner v-if="chat.loadingOlder" class="size-3" />
              {{ chat.loadingOlder ? 'Loading older messages…' : 'Load older messages' }}
            </Button>
          </div>
          <EmptyConversation
            v-if="!chat.historicalTimeline.length && !chat.liveTimeline.length && chat.currentRoom"
            :room-name="chat.currentRoom.name"
            :shared="chat.currentRoom.kind === 'Shared'"
            :direct="chat.currentRoom.kind === 'Direct'"
            :direct-presence="chat.currentRoom.kind === 'Direct' ? chat.presenceOf(chat.currentRoom.people.find((id) => id !== session.me?.personId)) : undefined"
            :agent-names="chat.currentRoom.agents.map(chat.agentName)"
            :starters="starters"
            :admin-starters="adminStarters"
            @pick="useStarter"
          />
          <div
            v-for="row in historicalRows"
            :key="row.key"
            v-memo="row.kind === 'item' && row.item.kind === 'message' ? [row.item.message, row.continues, canShareFromPrivate, chat.currentRoom?.archivedAt, session.me?.personId, session.me?.role, voiceStatus?.ttsEnabled ?? false, mentionNames, replyToAgentMap.get(row.item.message.messageId), row.item.message.authorKind === 'Person' ? chat.presenceOf(row.item.message.authorId) : undefined, checkpointByMessageId.get(row.item.message.messageId), Boolean(escalationByMessageId.get(row.item.message.messageId)), escalationByMessageId.get(row.item.message.messageId)?.label ?? null, Boolean(row.item.message.turnId && chat.escalatingTurnIds.has(row.item.message.turnId))] : row.kind === 'item' && row.item.kind === 'files' ? [row, previewEnabled, supersededMemoKey(row.item.parts)] : [row]"
            :class="row.kind === 'day' ? 'day-line' : row.kind === 'item' ? 'row' : undefined"
            :role="row.kind === 'day' ? 'separator' : undefined"
            :data-continues="row.kind === 'item' && row.continues ? '' : undefined"
            @vue:mounted="row.kind !== 'remembered' ? arrive($event) : undefined"
          >
            <time v-if="row.kind === 'day'" :datetime="row.iso">{{ row.label }}</time>
            <RememberedLines v-else-if="row.kind === 'remembered'" :items="row.items" />
            <template v-else>
              <MessageView
                v-if="row.item.kind === 'message'"
                :message="row.item.message"
                :mine="row.item.message.authorKind === 'Person' && row.item.message.authorId === session.me?.personId"
                :grouped="row.continues"
                :can-share="canShareFromPrivate"
                :can-edit="row.item.message.authorKind === 'Person' && row.item.message.authorId === session.me?.personId && !chat.currentRoom?.archivedAt"
                :can-delete="!chat.currentRoom?.archivedAt && (session.me?.role === 'Admin' || (row.item.message.authorKind === 'Person' && row.item.message.authorId === session.me?.personId))"
                :can-react="!chat.currentRoom?.archivedAt"
                :can-escalate="Boolean(escalationByMessageId.get(row.item.message.messageId))"
                :escalation-label="escalationByMessageId.get(row.item.message.messageId)?.label ?? null"
                :escalating="Boolean(row.item.message.turnId && chat.escalatingTurnIds.has(row.item.message.turnId))"
                :my-person-id="session.me?.personId ?? null"
                :tts-enabled="voiceStatus?.ttsEnabled ?? false"
                :mention-names="mentionNames"
                :reply-to-agent-name="replyToAgentMap.get(row.item.message.messageId)"
                :author-presence="row.item.message.authorKind === 'Person' ? chat.presenceOf(row.item.message.authorId) : undefined"
                :checkpoint="checkpointByMessageId.get(row.item.message.messageId)"
                @share="(id) => (sharingMessageIds = [id])"
                @edit="onEditMessage"
                @delete="onDeleteMessage"
                @toggle-reaction="onToggleReaction"
                @escalate="onEscalateTurn"
              />
              <VaultRequestCard
                v-else-if="row.item.kind === 'vault'"
                :vault-request="row.item.vaultRequest"
                :agent-name="chat.agentName(row.item.vaultRequest.agent)"
                :busy="chat.isVaultPending(row.item.vaultRequest.id)"
                :error="chat.vaultError(row.item.vaultRequest.id)"
                @submit="onVaultSubmit(row.item.vaultRequest.id, $event)"
                @cancel="chat.cancelVaultRequest(row.item.vaultRequest.id)"
              />
              <AdminConfigRequestCard
                v-else-if="row.item.kind === 'adminConfig'"
                :config-request="row.item.adminConfigRequest"
                :agent-name="chat.agentName(row.item.adminConfigRequest.agent)"
                :busy="chat.isAdminConfigPending(row.item.adminConfigRequest.id)"
                :error="chat.adminConfigError(row.item.adminConfigRequest.id)"
                @submit="onAdminConfigSubmit(row.item.adminConfigRequest.id, $event)"
                @cancel="chat.cancelAdminConfigRequest(row.item.adminConfigRequest.id)"
              />
              <MailCalConfigRequestCard
                v-else-if="row.item.kind === 'mailCalConfig'"
                :config-request="row.item.mailCalConfigRequest"
                :agent-name="chat.agentName(row.item.mailCalConfigRequest.agent)"
                :target-name="targetPersonName(row.item.mailCalConfigRequest.targetPersonId)"
                :busy="chat.isMailCalConfigPending(row.item.mailCalConfigRequest.id)"
                :error="chat.mailCalConfigError(row.item.mailCalConfigRequest.id)"
                @submit="onMailCalConfigSubmit(row.item.mailCalConfigRequest.id, $event)"
                @cancel="chat.cancelMailCalConfigRequest(row.item.mailCalConfigRequest.id)"
              />
              <EgressApprovalCard
                v-else-if="row.item.kind === 'egressApproval'"
                :request="row.item.egressApproval"
                :agent-name="chat.agentName(row.item.egressApproval.agent)"
                :busy="chat.isEgressApprovalPending(row.item.egressApproval.id)"
                :error="chat.egressApprovalError(row.item.egressApproval.id)"
                @decide="chat.decideEgressApproval(row.item.egressApproval.id, $event)"
              />
              <McpElicitationCard
                v-else-if="row.item.kind === 'mcpElicitation'"
                :elicitation="row.item.elicitation"
                :busy="chat.isMcpElicitationPending(row.item.elicitation.id)"
                :error="chat.mcpElicitationError(row.item.elicitation.id)"
                @respond="chat.respondMcpElicitation(row.item.elicitation.id, $event)"
              />
              <TurnFiles
                v-else-if="row.item.kind === 'files'"
                :thread-id="chat.currentThreadId ?? ''"
                :parts="row.item.parts"
                :preview-enabled="previewEnabled"
                :superseded-card-ids="supersededCardPartIds"
                @open-preview="(target, newTab) => emit('openPreview', target, newTab)"
                @action-prompt="onTurnActionPrompt"
              />
            </template>
          </div>
          <template v-for="row in liveRows" :key="row.key">
            <div v-if="row.kind === 'item'" class="row" :data-continues="row.continues ? '' : undefined" @vue:mounted="arrive">
              <ApprovalCard
                v-if="row.item.kind === 'approval'"
                :approval="row.item.approval"
                :agent-name="chat.agentName(row.item.approval.agent)"
                :busy="chat.isPending(row.item.approval) || yoloUpdating"
                :show-yolo-action="Boolean(row.item.approval.yoloEligible && !chat.myThreadYolo && roomAllowsYolo)"
                @approve="chat.approve(row.item.approval)"
                @approve-turn="chat.approve(row.item.approval, 'turn')"
                @approve-always="chat.approve(row.item.approval, 'always')"
                @approve-yolo="approveAndYolo(row.item.approval, $event)"
                @deny="chat.deny(row.item.approval)"
                @send-away="sendAwayWithNotice(row.item.approval.agent)"
              />
              <TypingBubble v-else-if="row.item.kind === 'typing'" :agent-name="row.item.agentName" :text="row.item.text" :narration="row.item.narration" :steering="row.item.steering" :tool="row.item.tool" :waiting="row.item.waiting" :listening="row.item.listening" :started-at="row.item.startedAt" :step="row.item.step" :neutral="row.item.neutral" :stopping="stopping.has(row.item.turnId)" @send-away="sendAwayWithNotice(row.item.agent)" @stop="stop(row.item.turnId)" @steer="steerTurn(row.item.agent)" />
              <FailedTurn
                v-else-if="row.item.kind === 'failed'"
                :message="row.item.message"
                :detail="row.item.detail"
                :can-retry="!chat.currentRoom?.archivedAt"
                :retrying="chat.retryingTurnIds.has(row.item.turnId)"
                @retry="chat.retryTurn(row.item.turnId)"
              />
              <TurnFiles
                v-else-if="row.item.kind === 'files'"
                :thread-id="chat.currentThreadId ?? ''"
                :parts="row.item.parts"
                :preview-enabled="previewEnabled"
                :superseded-card-ids="supersededCardPartIds"
                @open-preview="(target, newTab) => emit('openPreview', target, newTab)"
                @action-prompt="onTurnActionPrompt"
              />
            </div>
          </template>
          <section
            v-if="chat.backgroundProcesses.length || chat.subagentRuns.length"
            data-thread-activity
            aria-label="Delegated tasks and background processes"
            class="mt-4 flex flex-col gap-2"
          >
            <div v-if="chat.backgroundProcesses.length" class="flex flex-wrap items-start gap-2">
              <BackgroundProcessPill
                v-for="proc in chat.backgroundProcesses"
                :key="proc.processId"
                :process="proc"
                :stopping="stoppingProcessId === proc.processId"
                @stop="onStopProcess"
              />
            </div>
            <div v-if="chat.subagentRuns.length" class="flex flex-col gap-2">
              <SubagentRunCard
                v-for="run in chat.subagentRuns"
                :key="run.id"
                :run="run"
                :thread-id="chat.currentThreadId ?? undefined"
              />
            </div>
          </section>
        </template>
        <slot name="end" />
        </div>
      </div>
    </div>
    <div class="relative bg-gradient-to-t from-background from-70% to-background/0">
      <Transition name="jump">
        <Button
          v-if="away"
          variant="outline"
          size="icon"
          class="absolute -top-12 left-1/2 -ml-[1.125rem] rounded-pill shadow-lift pointer-coarse:-ml-[1.375rem]"
          aria-label="Jump to the latest message"
          @click="jumpToLatest"
        >
          <ArrowDown />
        </Button>
      </Transition>
      <div class="mx-auto w-full max-w-[46rem] px-3 pt-2 pb-[max(0.75rem,env(safe-area-inset-bottom))] sm:px-8">
        <TurnChecklist
          v-for="cl in chat.activeChecklists"
          :key="cl.turnId"
          :tasks="cl.tasks"
          :agent-name="chat.agentName(cl.agent)"
          class="mb-2"
        />
        <ListeningChips class="mb-2" />
        <NodeApprovalBanner
          :approvals="chat.nodeApprovals"
          :is-cancelling="chat.isNodeCallCancelling"
          @cancel="cancelNodeApproval"
        />
        <p
          v-if="bridgedUnavailable"
          role="status"
          data-bridged-offline-banner
          :data-bridged-unavailable-kind="bridgedUnavailable.kind"
          class="mb-2 flex items-start gap-2 rounded-xl border border-border bg-muted/60 px-3 py-2 text-xs text-muted-foreground"
        >
          <PauseCircle v-if="bridgedUnavailable.kind === 'paused'" class="mt-0.5 size-3.5 shrink-0" aria-hidden="true" />
          <WifiOff v-else class="mt-0.5 size-3.5 shrink-0" aria-hidden="true" />
          <span class="min-w-0 break-words">{{ bridgedUnavailable.message }}</span>
        </p>
        <p v-if="chat.currentThread?.offRecord" role="status" data-off-record class="mb-2 rounded-xl border bg-muted/60 px-3 py-2 text-xs text-muted-foreground">
          Off the record: nothing said here is remembered.
        </p>
        <div
          v-if="chat.activeThreadYolos.length"
          role="status"
          data-yolo-status
          class="mb-2 flex flex-wrap items-center justify-between gap-2 rounded-xl border border-status-warning/40 bg-status-warning/10 px-3 py-2 text-xs text-status-warning"
        >
          <span class="flex min-w-0 items-center gap-1.5">
            <Zap class="size-3.5 shrink-0" />
            <span class="truncate">{{ yoloSummary }}</span>
          </span>
          <div class="flex shrink-0 items-center gap-1">
            <YoloCoveragePopover
              :shared="chat.currentRoom?.kind === 'Shared'"
              :active="Boolean(chat.myThreadYolo)"
              :busy="yoloUpdating"
              @extend="extendYolo"
              @turn-off="turnOffYolo"
            />
            <Button
              v-if="chat.myThreadYolo"
              type="button"
              variant="ghost"
              size="sm"
              data-yolo-off
              class="h-7 px-2 text-xs"
              :disabled="yoloUpdating"
              @click="turnOffYolo"
            >
              Turn off
            </Button>
          </div>
        </div>
        <VoiceCallBar
          v-if="voiceCall.active.value"
          :phase="voiceCall.phase.value"
          :hands-free="voiceCall.handsFree.value"
          :muted="voiceCall.muted.value"
          :speech-detected="voiceCall.speechDetected.value"
          :manual-recording="voiceCall.manualRecording.value"
          :mic-level="voiceCall.micLevel.value"
          @send-now="voiceCall.sendNow()"
          @start-manual-turn="voiceCall.startManualTurn()"
          @interrupt="voiceCall.interrupt()"
          @toggle-mute="voiceCall.toggleMute()"
          @toggle-hands-free="voiceCall.toggleHandsFree()"
          @end="voiceCall.stop()"
        />
        <Composer
          ref="composerEl"
          v-model="draft"
          :thread-id="chat.currentThreadId"
          :agents="mentionable"
          :people="mentionablePeople"
          :commands="slashCommands"
          :disabled="composerIsDisabled"
          :busy="chat.sending"
          :stt-enabled="voiceStatus?.sttEnabled ?? false"
          :stt-kind="voiceStatus?.sttKind ?? 'provider'"
          :voice-call-enabled="voiceCallEnabled"
          :voice-call-active="voiceCall.active.value"
          :gifs-enabled="gifsEnabled"
          :show-reasoning-effort="Boolean(chat.currentRoom?.agents?.length) && currentPrivateAgent?.runtime !== 'ExternalA2a' && currentPrivateAgent?.runtime !== 'ExternalAcp'"
          :placeholder="bridgedUnavailable?.placeholder ?? (chat.currentRoom?.archivedAt ? 'This room is archived.' : chat.currentRoom ? `Message ${chat.currentRoom.name}` : undefined)"
          @toggle-voice-call="voiceCall.toggle()"
          @send="handleComposerSend"
        />
      </div>
    </div>
    <ShareExcerptDialog
      v-if="sharingMessageIds && chat.currentThreadId"
      :thread-id="chat.currentThreadId"
      :message-ids="sharingMessageIds"
      @shared="sharingMessageIds = null"
      @cancel="sharingMessageIds = null"
    />
  </div>
</template>

<style scoped>
/* Rhythm: a new speaker gets air; a run of messages from one speaker sits close together. */
.row { margin-top: 1.25rem; }
.row[data-continues] { margin-top: 0.3125rem; }
.row:first-child, .day-line:first-child { margin-top: 0; }

/* The date, between two hairlines. */
.day-line {
  display: flex;
  align-items: center;
  gap: 0.875rem;
  margin: 1.75rem 0 0.25rem;
  color: var(--muted-foreground);
  font-size: 0.8125rem;
  font-weight: 600;
}
.day-line::before, .day-line::after {
  content: '';
  flex: 1;
  height: 1px;
  background: var(--border);
}
.day-line + .row { margin-top: 1rem; }

/* A row that arrives live rises into place. History laid down on open carries no mark and doesn't move. */
[data-arrive] { animation: rise-in var(--motion-base) var(--ease-settle) both; }

.thread-in { animation: thread-in var(--motion-base) var(--ease-settle) both; }
@keyframes thread-in {
  from { opacity: 0; }
}

.jump-enter-active, .jump-leave-active { transition: opacity var(--motion-quick) ease, translate var(--motion-base) var(--ease-settle); }
.jump-enter-from, .jump-leave-to { opacity: 0; translate: 0 0.5rem; }
</style>
