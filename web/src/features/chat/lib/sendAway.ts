import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { useChat } from '../store'

/** How long to wait before the one retry of a Send away that lost a concurrency conflict (409) to a turn writing. */
const RETRY_AFTER_CONFLICT_MS = 300

/** Sends an agent away from the open thread and says so, or says why not. The listening chip, the working bubble and the approval card all use it. */
export async function sendAwayWithNotice(agent: string) {
  const chat = useChat()
  const name = chat.agentName(agent)
  try {
    try {
      await chat.sendAway(agent)
    } catch (e) {
      // Send away is the stop button for a working agent and is idempotent: a press that lost a lock race is tried once more.
      if (!(e instanceof ApiError && e.status === 409)) throw e
      await new Promise((resolve) => setTimeout(resolve, RETRY_AFTER_CONFLICT_MS))
      await chat.sendAway(agent)
    }
    toast.success(`${name} stopped listening.`)
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : `${name} couldn't be sent away. Try again.`)
  }
}
