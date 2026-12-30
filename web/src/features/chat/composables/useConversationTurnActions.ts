import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { continueThread } from '../api'
import { attemptSlotKey, useChat } from '../store'
import type { ChatMessage, ThreadBranchLink } from '../types'

export type MessageActionState = {
  canRegenerate: boolean
  regenerateBranches: boolean
  regenerating: boolean
  canBranch: boolean
  branching: boolean
  canEscalate: boolean
  escalationLabel: string | null
  escalating: boolean
  branchCount: number
}

function sameActionState(a: MessageActionState | undefined, b: MessageActionState): boolean {
  if (!a) return false
  return (
    a.canRegenerate === b.canRegenerate
    && a.regenerateBranches === b.regenerateBranches
    && a.regenerating === b.regenerating
    && a.canBranch === b.canBranch
    && a.branching === b.branching
    && a.canEscalate === b.canEscalate
    && a.escalationLabel === b.escalationLabel
    && a.escalating === b.escalating
    && a.branchCount === b.branchCount
  )
}

/**
 * Per-message action eligibility and mutation handlers extracted from Conversation.vue.
 * Reuses stable MessageActionState references so v-memo only patches changed rows.
 */
export function useConversationTurnActions() {
  const chat = useChat()
  const session = useSession()

  const previousActionStates = new Map<string, MessageActionState>()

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

  const branchesByMessageId = computed(() => {
    const map = new Map<string, ThreadBranchLink[]>()
    const branches = chat.currentThread?.branches
    if (!branches?.length) return map
    for (const b of branches) {
      const list = map.get(b.sourceMessageId)
      if (list) list.push(b)
      else map.set(b.sourceMessageId, [b])
    }
    return map
  })

  const messageIndexById = computed(() => {
    const map = new Map<string, number>()
    for (let i = 0; i < chat.messages.length; i++) {
      map.set(chat.messages[i]!.messageId, i)
    }
    return map
  })

  function isTailUserMessage(messageId: string): boolean {
    const list = chat.messages
    const idx = messageIndexById.value.get(messageId)
    if (idx === undefined) return false
    for (let i = idx + 1; i < list.length; i++) {
      const later = list[i]!
      if (!(later.authorKind === 'Agent' && later.inReplyTo === messageId)) {
        return false
      }
    }
    return true
  }

  const actionsByMessageId = computed<ReadonlyMap<string, MessageActionState>>(() => {
    const next = new Map<string, MessageActionState>()
    const archived = Boolean(chat.currentRoom?.archivedAt)
    const meId = session.me?.personId
    const isPrivate = chat.currentRoom?.kind === 'Private'
    const roomAgents = chat.currentRoom?.agents ? new Set(chat.currentRoom.agents) : null
    const list = chat.messages
    const byId = new Map<string, ChatMessage>()
    const indexById = messageIndexById.value
    for (const m of list) byId.set(m.messageId, m)
    const agentById = new Map(chat.agents.map((a) => [a.id, a]))
    const branchesMap = branchesByMessageId.value

    for (let i = 0; i < list.length; i++) {
      const m = list[i]!
      const attempts = m.attempts
      const selectedId = attempts && attempts.length > 1 ? chat.selectedAttemptBySlot[attemptSlotKey(m)] : null
      const activeAttempt = attempts && attempts.length > 1
        ? (selectedId ? attempts.find((a) => a.messageId === selectedId) : undefined) ?? attempts[attempts.length - 1]
        : null
      const activeMessageId = activeAttempt?.messageId ?? m.messageId
      const activeTurnId = activeAttempt ? activeAttempt.turnId : m.turnId
      const activeFallback = activeAttempt ? activeAttempt.fallback : m.fallback

      const parent = m.inReplyTo ? byId.get(m.inReplyTo) : undefined
      const isOriginalSpeaker = Boolean(meId) && (
        parent
          ? parent.authorKind === 'Person' && parent.authorId === meId
          : isPrivate
      )

      const agent = m.authorKind === 'Agent' ? agentById.get(m.authorId) : undefined
      const agentInRoom = roomAgents ? roomAgents.has(m.authorId) : Boolean(agent)
      const isRegularAgentReply = m.authorKind === 'Agent' && Boolean(activeTurnId) && !m.job && (m.agentHop ?? 0) === 0

      let canEscalate = false
      let escalationLabel: string | null = null
      if (
        !archived
        && isOriginalSpeaker
        && isRegularAgentReply
        && !activeFallback?.startsWith('Escalated to ')
        && agent
        && agent.runtime !== 'ExternalAcp'
        && agent.runtime !== 'ExternalA2a'
        && (agent.hasEscalationModel || agent.escalationModel?.model)
      ) {
        canEscalate = true
        escalationLabel = agent.escalationModelLabel || agent.escalationModel?.model || null
      }

      const canRegenerate = !archived && isOriginalSpeaker && isRegularAgentReply && agentInRoom
      let regenerateBranches = false
      if (canRegenerate) {
        const trigIdx = parent ? indexById.get(parent.messageId) : undefined
        if (trigIdx !== undefined && parent) {
          for (let j = trigIdx + 1; j < list.length; j++) {
            const later = list[j]!
            if (!(later.authorKind === 'Agent' && later.inReplyTo === parent.messageId)) {
              regenerateBranches = true
              break
            }
          }
        } else {
          regenerateBranches = i < list.length - 1
        }
      }

      const canBranch = !archived && Boolean(activeMessageId)
      const branchCount = branchesMap.get(activeMessageId)?.length ?? 0
      const state: MessageActionState = {
        canRegenerate,
        regenerateBranches,
        regenerating: Boolean(activeTurnId && chat.regeneratingTurnIds.has(activeTurnId)),
        canBranch,
        branching: chat.branchingMessageIds.has(activeMessageId),
        canEscalate,
        escalationLabel,
        escalating: Boolean(activeTurnId && chat.escalatingTurnIds.has(activeTurnId)),
        branchCount,
      }

      const prev = previousActionStates.get(m.messageId)
      const stable = sameActionState(prev, state) ? prev! : state
      previousActionStates.set(m.messageId, stable)
      next.set(m.messageId, stable)
    }

    for (const id of previousActionStates.keys()) {
      if (!next.has(id)) previousActionStates.delete(id)
    }

    return next
  })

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

  async function onEditMessage(messageId: string, text: string) {
    if (!chat.currentThreadId) return
    try {
      await chat.editMessage(chat.currentThreadId, messageId, text)
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Could not edit message.')
    }
  }

  async function onEditAndResend(messageId: string, text: string) {
    if (!chat.currentThreadId) return
    try {
      await chat.editAndResendMessage(messageId, text)
    } catch (err) {
      toast.error(err instanceof ApiError ? err.message : 'Could not resend edited message.')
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

  async function onRegenerateTurn(turnId: string) {
    await chat.regenerateTurn(turnId)
  }

  async function onBranchMessage(messageId: string) {
    await chat.branchThread(messageId)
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

  return {
    replyToAgentMap,
    branchesByMessageId,
    actionsByMessageId,
    isTailUserMessage,
    stopping,
    stop,
    onEditMessage,
    onEditAndResend,
    onDeleteMessage,
    onToggleReaction,
    onEscalateTurn,
    onRegenerateTurn,
    onBranchMessage,
    stoppingProcessId,
    onStopProcess,
    continuingThread,
    onContinueThread,
  }
}
