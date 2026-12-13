import { ref, type Ref } from 'vue'
import { useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { setThreadYolo } from '../api'
import { useChat } from '../store'
import type { ComposerAttachment, ReasoningEffort } from '../types'

export interface UseChatSlashCommandsOptions {
  roomId: Ref<string | null>
  threadId: Ref<string | null>
  activeThreadId: Ref<string | null>
  composingNew: Ref<boolean>
  isDirectRoom: Ref<boolean>
  isSharedRoom: Ref<boolean>
}

export function useChatSlashCommands(options: UseChatSlashCommandsOptions) {
  const {
    roomId,
    threadId,
    activeThreadId,
    composingNew,
    isDirectRoom,
    isSharedRoom,
  } = options

  const router = useRouter()
  const chat = useChat()
  const session = useSession()

  const confirmingYolo = ref(false)
  const pendingYoloMinutes = ref(480)
  const yoloBusy = ref(false)

  async function applyComposerYolo(enabled: boolean, message: string, durationMinutes?: number) {
    const pid = session.me?.personId
    if (!pid) return
    yoloBusy.value = true
    try {
      let tid = activeThreadId.value
      if (!tid) {
        if (!enabled || !roomId.value) return
        if (!composingNew.value && (isSharedRoom.value || isDirectRoom.value)) {
          tid = await chat.ensureMainThread(roomId.value)
          await chat.openThread(tid)
        } else {
          tid = await chat.startThread('New thread')
          await router.replace(`/rooms/${roomId.value}/threads/${tid}`)
        }
      }
      const res = await setThreadYolo(tid, enabled, enabled ? durationMinutes : undefined)
      chat.setThreadYoloState(tid, pid, res.active, res.until)
      confirmingYolo.value = false
      toast.success(message)
    } catch (e) {
      toast.error(`Auto-approve could not be updated: ${e instanceof Error ? e.message : 'unknown error'}.`)
    } finally {
      yoloBusy.value = false
    }
  }

  async function handleYoloCommand(trimmed: string) {
    if (chat.currentRoom?.archivedAt) {
      toast.error('This room is archived.')
      return
    }
    if (trimmed === '/yolo off') {
      if (!activeThreadId.value || !chat.myThreadYolo) {
        toast.info('Auto-approve is already off.')
        return
      }
      await applyComposerYolo(false, 'Auto-approve disabled.')
      return
    }
    if (chat.currentRoom?.kind === 'Shared' && chat.currentRoom.allowMemberYolo === false) {
      toast.error('Auto-approve is disabled in this shared room.')
      return
    }
    const requestedMinutes = trimmed === '/yolo 1h' ? 60 : 480
    if (chat.myThreadYolo) {
      const label = requestedMinutes === 60 ? '1 hour' : '8 hours'
      await applyComposerYolo(true, `Auto-approve extended for ${label}.`, requestedMinutes)
      return
    }
    pendingYoloMinutes.value = requestedMinutes
    confirmingYolo.value = true
  }

  async function handleSteerCommand(restRaw: string) {
    const running = chat.timeline.flatMap((item) => (item.kind === 'typing' ? [item] : []))
    if (!running.length) {
      toast.info('No active response to steer.')
      return
    }
    const rest = restRaw.trim()
    if (!rest) {
      toast.info('Add an instruction after /steer, e.g. /steer use TypeScript')
      return
    }
    let target = running[running.length - 1]!
    let instruction = rest
    if (running.length > 1 && rest.startsWith('@')) {
      for (const turn of running) {
        for (const handle of [turn.agent, turn.agentName]) {
          if (!handle) continue
          const prefix = `@${handle}`
          if (rest.toLowerCase().startsWith(prefix.toLowerCase())) {
            const after = rest.slice(prefix.length)
            if (after === '' || /^\s/.test(after)) {
              target = turn
              instruction = after.trim()
              break
            }
          }
        }
        if (instruction !== rest) break
      }
      if (!instruction) {
        toast.info('Add an instruction after /steer, e.g. /steer use TypeScript')
        return
      }
    }
    try {
      await chat.steerTurn(target.turnId, instruction)
      toast.success(`Steered ${target.agentName}.`)
    } catch (e) {
      toast.error(e instanceof Error ? e.message : 'Could not steer response. Try again.')
    }
  }

  async function handleStopCommand() {
    const running = chat.timeline.flatMap((item) => (item.kind === 'typing' ? [item.turnId] : []))
    if (!running.length) {
      toast.info('No active response.')
      return
    }
    try {
      await Promise.all(running.map((id) => chat.stopTurn(id)))
      toast.success('Response stopped.')
    } catch (e) {
      toast.error(e instanceof Error ? e.message : 'Could not stop response. Try again.')
    }
  }

  async function send(text: string, attachments?: ComposerAttachment[], reasoningEffort?: ReasoningEffort): Promise<boolean> {
    const trimmed = text.trim().toLowerCase()
    if (trimmed === '/yolo' || trimmed === '/yolo on' || trimmed === '/yolo 1h' || trimmed === '/yolo 8h' || trimmed === '/yolo off') {
      await handleYoloCommand(trimmed)
      return true
    }

    if (trimmed === '/new') {
      if (roomId.value) await router.push(`/rooms/${roomId.value}/new`)
      return true
    }

    const rawTrimmed = text.trim()
    const steerMatch = /^\/steer(?:\s+([\s\S]*))?$/i.exec(rawTrimmed)
    if (steerMatch) {
      await handleSteerCommand(steerMatch[1] ?? '')
      return true
    }

    if (trimmed === '/stop') {
      await handleStopCommand()
      return true
    }

    try {
      const id = await chat.send(text, attachments, { asNewThread: composingNew.value, reasoningEffort })
      if (composingNew.value || (chat.currentRoom?.kind === 'Private' && id !== threadId.value)) {
        await router.replace(`/rooms/${roomId.value}/threads/${id}`)
      }
      return true
    } catch (e) {
      toast.error(`Your message wasn't sent: ${e instanceof Error ? e.message : 'unknown error'}.`)
      return false
    }
  }

  return {
    confirmingYolo,
    pendingYoloMinutes,
    yoloBusy,
    applyComposerYolo,
    send,
  }
}
