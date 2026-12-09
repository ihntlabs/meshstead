<script setup lang="ts">
import { ArrowDown, Zap } from '@lucide/vue'
import { useQuery } from '@tanstack/vue-query'
import { computed, nextTick, ref, useTemplateRef, type VNode, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Skeleton } from '@/shared/ui/skeleton'
import { useSession } from '@/features/auth/store'
import { useVoiceConversation } from '@/features/voice/useVoiceConversation'
import { groupTimeline, interleaveRemembered } from '../lib/grouping'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { queryClient } from '@/shared/query/client'
import { keys } from '@/shared/query/keys'
import { listRemembered, setThreadYolo } from '../api'
import { sendAwayWithNotice } from '../lib/sendAway'
import { takePendingDraft } from '../lib/pendingDraft'
import { starterPrompts } from '../lib/starters'
import { useChat } from '../store'
import ApprovalCard from './ApprovalCard.vue'
import BackgroundProcessPill from './BackgroundProcessPill.vue'
import Composer from './Composer.vue'
import EmptyConversation from './EmptyConversation.vue'
import FailedTurn from './FailedTurn.vue'
import ListeningChips from './ListeningChips.vue'
import MessageView from './MessageView.vue'
import RememberedLines from './RememberedLines.vue'
import type { SlashCommand } from './SlashCommandMenu.vue'
import ShareExcerptDialog from './ShareExcerptDialog.vue'
import SubagentRunCard from './SubagentRunCard.vue'
import TypingBubble from './TypingBubble.vue'
import TurnFiles from './TurnFiles.vue'
import VaultRequestCard from './VaultRequestCard.vue'
import VoiceCallBar from './VoiceCallBar.vue'

import type { ChatMessage, Checkpoint, ComposerAttachment, PreviewTarget, VaultSubmitPayload } from '../types'

const emit = defineEmits<{ send: [text: string, attachments?: ComposerAttachment[]]; checkpointsChanged: []; openPreview: [target: PreviewTarget, newTab: boolean] }>()
const chat = useChat()
const session = useSession()
const voiceStatus = computed(() => chat.voiceStatus)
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
  chat.timeline.filter((item): item is Extract<typeof item, { kind: 'typing' }> => item.kind === 'typing'),
)
const failedTurns = computed(() =>
  chat.timeline.filter((item): item is Extract<typeof item, { kind: 'failed' }> => item.kind === 'failed'),
)
const voiceCall = useVoiceConversation({
  typing: activeTypingTurns,
  messages: computed(() => chat.messages),
  failures: failedTurns,
  currentThreadId: computed(() => chat.currentThreadId),
  currentRoomId: computed(() => chat.currentRoomId),
  disabled: computed(() => chat.composerDisabled),
  sttKind: computed(() => voiceStatus.value?.sttKind ?? 'provider'),
  send: (text) => emit('send', text),
  stopActiveTurns: async () => {
    for (const turn of activeTypingTurns.value) {
      await stop(turn.turnId)
    }
  },
  onError: (msg) => toast.error(msg),
})
const scroller = ref<HTMLElement | null>(null)
const composer = useTemplateRef<InstanceType<typeof Composer>>('composerEl')
const draft = ref('')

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
  const cmds: SlashCommand[] = [
    { command: '/yolo', description: chat.myThreadYolo ? 'Extend auto-approve for 8 hours' : 'Enable auto-approve for 8 hours' },
    { command: '/yolo off', description: 'Disable auto-approve' },
    { command: '/new', description: 'Start a new thread' },
  ]
  if (chat.answering) {
    cmds.push(
      { command: '/steer ', description: 'Steer the active response', needsArgument: true },
      { command: '/stop', description: 'Stop the active response' },
    )
  }
  return cmds
})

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

const rows = computed(() => interleaveRemembered(groupTimeline(chat.timeline), remembered.data.value ?? []))

const onVaultSubmit = (id: string, payload: VaultSubmitPayload) => chat.submitVaultRequest(id, payload)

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

function replyToAgentName(message: ChatMessage): string | undefined {
  if (message.authorKind !== 'Agent') return undefined
  const parent = message.inReplyTo ? chat.messages.find((m) => m.messageId === message.inReplyTo) : undefined
  if (parent?.authorKind === 'Agent') return parent.authorName
  if ((message.agentHop ?? 0) > 0) return ''
  return undefined
}

const starters = computed(() => starterPrompts(chat.currentRoom))

const turningOffYolo = ref(false)
async function turnOffYolo() {
  const tid = chat.currentThreadId
  const pid = session.me?.personId
  if (!tid || !pid || turningOffYolo.value) return
  turningOffYolo.value = true
  try {
    const res = await setThreadYolo(tid, false)
    chat.setThreadYoloState(tid, pid, res.active, res.until)
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not update auto-approve.')
  } finally {
    turningOffYolo.value = false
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

defineExpose({ insertMention })

/** A starter prompt fills the composer and hands over the caret. Sending stays the reader's call. */
function useStarter(text: string) {
  draft.value = text
  void composer.value?.focus()
}

/**
 * Words another page left for this room (the Jobs page's "Edit in chat"): typed in as soon as the room is the one open, once,
 * and the caret waits at the end of them.
 */
watch(
  () => chat.currentRoomId,
  (room) => {
    const waiting = takePendingDraft(room)
    if (waiting === null) return
    draft.value = waiting
    void nextTick(() => composer.value?.focus())
  },
  { immediate: true },
)

/** Follow the conversation only when the reader is already near the bottom. */
function nearBottom() {
  const el = scroller.value
  return !el || el.scrollHeight - el.scrollTop - el.clientHeight < 160
}
const away = ref(false)
function onScroll() {
  away.value = !nearBottom()
}
function jumpToLatest() {
  scroller.value?.scrollTo({ top: scroller.value.scrollHeight, behavior: 'smooth' })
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

const stoppingProcessId = ref<string | null>(null)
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

watch(
  () => [chat.timeline.length, chat.timeline.at(-1)?.kind === 'typing' ? (chat.timeline.at(-1) as { text: string }).text.length : 0, chat.currentThreadId],
  async (_, old) => {
    const threadChanged = old && old[2] !== chat.currentThreadId
    const follow = threadChanged || nearBottom()
    await nextTick()
    if (follow && scroller.value) scroller.value.scrollTo({ top: scroller.value.scrollHeight, behavior: threadChanged ? 'auto' : 'smooth' })
    onScroll()
  },
)

/** The thread's checkpoints were re-read (a turn ended or was measured): the page refreshes the files panel's badges. */
watch(
  () => chat.checkpoints,
  () => emit('checkpointsChanged'),
)
</script>

<template>
  <div class="relative flex min-h-0 flex-1 flex-col">
    <div ref="scroller" class="min-h-0 flex-1 overflow-y-auto overscroll-contain" @scroll.passive="onScroll">
      <!-- Keyed by thread: moving between conversations lets the new one settle in. -->
      <div :key="chat.currentThreadId ?? 'new'" class="thread-in mx-auto flex min-h-full w-full max-w-[46rem] flex-col px-3 py-6 sm:px-8 sm:py-8">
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
          <EmptyConversation
            v-if="!chat.timeline.length && chat.currentRoom"
            :room-name="chat.currentRoom.name"
            :shared="chat.currentRoom.kind === 'Shared'"
            :direct="chat.currentRoom.kind === 'Direct'"
            :direct-presence="chat.currentRoom.kind === 'Direct' ? chat.presenceOf(chat.currentRoom.people.find((id) => id !== session.me?.personId)) : undefined"
            :agent-names="chat.currentRoom.agents.map(chat.agentName)"
            :starters="starters"
            @pick="useStarter"
          />
          <template v-for="row in rows" :key="row.key">
            <div v-if="row.kind === 'day'" class="day-line" role="separator" @vue:mounted="arrive">
              <time :datetime="row.iso">{{ row.label }}</time>
            </div>
            <RememberedLines v-else-if="row.kind === 'remembered'" :items="row.items" />
            <div v-else class="row" :data-continues="row.continues ? '' : undefined" @vue:mounted="arrive">
              <MessageView
                v-if="row.item.kind === 'message'"
                :message="row.item.message"
                :mine="row.item.message.authorKind === 'Person' && row.item.message.authorId === session.me?.personId"
                :grouped="row.continues"
                :can-share="canShareFromPrivate"
                :can-edit="row.item.message.authorKind === 'Person' && row.item.message.authorId === session.me?.personId && !chat.currentRoom?.archivedAt"
                :can-delete="!chat.currentRoom?.archivedAt && (session.me?.role === 'Admin' || (row.item.message.authorKind === 'Person' && row.item.message.authorId === session.me?.personId))"
                :can-react="!chat.currentRoom?.archivedAt"
                :my-person-id="session.me?.personId ?? null"
                :tts-enabled="voiceStatus?.ttsEnabled ?? false"
                :mention-names="mentionNames"
                :reply-to-agent-name="replyToAgentName(row.item.message)"
                :author-presence="row.item.message.authorKind === 'Person' ? chat.presenceOf(row.item.message.authorId) : undefined"
                :checkpoint="checkpointByMessageId.get(row.item.message.messageId)"
                @share="(id) => (sharingMessageIds = [id])"
                @edit="onEditMessage"
                @delete="onDeleteMessage"
                @toggle-reaction="onToggleReaction"
              />
              <ApprovalCard
                v-else-if="row.item.kind === 'approval'"
                :approval="row.item.approval"
                :agent-name="chat.agentName(row.item.approval.agent)"
                :busy="chat.isPending(row.item.approval)"
                @approve="chat.approve(row.item.approval)"
                @approve-turn="chat.approve(row.item.approval, 'turn')"
                @approve-always="chat.approve(row.item.approval, 'always')"
                @deny="chat.deny(row.item.approval)"
                @send-away="sendAwayWithNotice(row.item.approval.agent)"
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
              <TypingBubble v-else-if="row.item.kind === 'typing'" :agent-name="row.item.agentName" :text="row.item.text" :narration="row.item.narration" :steering="row.item.steering" :tool="row.item.tool" :waiting="row.item.waiting" :listening="row.item.listening" :started-at="row.item.startedAt" :step="row.item.step" :neutral="row.item.neutral" :stopping="stopping.has(row.item.turnId)" @send-away="sendAwayWithNotice(row.item.agent)" @stop="stop(row.item.turnId)" @steer="steerTurn(row.item.agent)" />
              <FailedTurn v-else-if="row.item.kind === 'failed'" :message="row.item.message" :detail="row.item.detail" />
              <TurnFiles
                v-else-if="row.item.kind === 'files'"
                :thread-id="chat.currentThreadId ?? ''"
                :parts="row.item.parts"
                :preview-enabled="chat.previewConfig.enabled"
                @open-preview="(target, newTab) => emit('openPreview', target, newTab)"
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
              />
            </div>
          </section>
        </template>
        <slot name="end" />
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
        <ListeningChips class="mb-2" />
        <p v-if="chat.currentThread?.offRecord" role="status" data-off-record class="mb-2 rounded-xl border bg-muted/60 px-3 py-2 text-xs text-muted-foreground">
          Off the record: nothing said here is remembered.
        </p>
        <div
          v-if="chat.activeThreadYolos.length"
          role="status"
          data-yolo-status
          class="mb-2 flex items-center justify-between gap-2 rounded-xl border border-amber-500/40 bg-amber-500/10 px-3 py-2 text-xs text-amber-900 dark:text-amber-200"
        >
          <span class="flex min-w-0 items-center gap-1.5">
            <Zap class="size-3.5 shrink-0" />
            <span class="truncate">{{ yoloSummary }}</span>
          </span>
          <Button
            v-if="chat.myThreadYolo"
            type="button"
            variant="ghost"
            size="sm"
            data-yolo-off
            class="h-6 px-2 text-xs"
            :disabled="turningOffYolo"
            @click="turnOffYolo"
          >
            Turn off
          </Button>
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
          :disabled="chat.composerDisabled"
          :busy="chat.sending"
          :stt-enabled="voiceStatus?.sttEnabled ?? false"
          :stt-kind="voiceStatus?.sttKind ?? 'provider'"
          :voice-call-enabled="voiceCallEnabled"
          :voice-call-active="voiceCall.active.value"
          :gifs-enabled="chat.gifStatus.enabled"
          :placeholder="chat.currentRoom?.archivedAt ? 'This room is archived.' : chat.currentRoom ? `Message ${chat.currentRoom.name}` : undefined"
          @toggle-voice-call="voiceCall.toggle()"
          @send="(text, attachments) => attachments?.length ? emit('send', text, attachments) : emit('send', text)"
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
  from { opacity: 0; translate: 0 0.375rem; }
}

.jump-enter-active, .jump-leave-active { transition: opacity var(--motion-quick) ease, translate var(--motion-base) var(--ease-settle); }
.jump-enter-from, .jump-leave-to { opacity: 0; translate: 0 0.5rem; }
</style>
