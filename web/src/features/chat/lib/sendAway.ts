import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { useChat } from '../store'

/** Sends an agent away from the open thread and says so, or says why not. The listening chip, the working bubble and the approval card all use it. */
export async function sendAwayWithNotice(agent: string) {
  const chat = useChat()
  const name = chat.agentName(agent)
  try {
    await chat.sendAway(agent)
    toast.success(`${name} stopped listening.`)
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : `${name} couldn't be sent away. Try again.`)
  }
}
