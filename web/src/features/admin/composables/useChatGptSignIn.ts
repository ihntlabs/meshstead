import { computed, onBeforeUnmount, ref } from 'vue'
import { ApiError } from '@/shared/api/client'
import { cancelChatGptSignIn, pollChatGptSignIn, startChatGptSignIn } from '../api'

export type PendingChatGptSignIn = {
  name: string
  id: string
  userCode: string
  url: string
}

export type UseChatGptSignInOptions = {
  onCompleted: (providerName: string) => Promise<void> | void
}

export function useChatGptSignIn(options: UseChatGptSignInOptions) {
  const pending = ref<PendingChatGptSignIn | null>(null)
  const signInNote = ref<string | null>(null)
  const expired = ref(false)
  const starting = ref(false)
  let timer: ReturnType<typeof setInterval> | null = null

  const signingIn = computed(() => starting.value || pending.value !== null)

  function stopPolling() {
    if (timer !== null) clearInterval(timer)
    timer = null
  }
  onBeforeUnmount(stopPolling)

  async function check() {
    const p = pending.value
    if (!p) return
    try {
      const answer = await pollChatGptSignIn(p.name, p.id)
      if (pending.value !== p || answer.state === 'waiting') return
      stopPolling()
      pending.value = null
      if (answer.state === 'expired') expired.value = true
      else if (answer.state === 'refused') signInNote.value = answer.title ?? 'The sign-in was refused.'
      else await options.onCompleted(p.name)
    } catch (e) {
      if (pending.value !== p) return
      stopPolling()
      pending.value = null
      signInNote.value = e instanceof ApiError ? e.message : 'The sign-in stopped.'
    }
  }

  async function signIn(name: string, isNew: boolean, blocked = false) {
    if (blocked) return
    const trimmed = name.trim()
    signInNote.value = null
    expired.value = false
    starting.value = true
    try {
      const started = await startChatGptSignIn(trimmed, isNew)
      pending.value = {
        name: trimmed,
        id: started.signInId,
        userCode: started.userCode,
        url: started.verificationUrl,
      }
      stopPolling()
      timer = setInterval(check, 5000)
    } catch (e) {
      signInNote.value = e instanceof ApiError ? e.message : 'The sign-in could not be started.'
    } finally {
      starting.value = false
    }
  }

  async function cancelSignIn() {
    const p = pending.value
    stopPolling()
    pending.value = null
    if (p) await cancelChatGptSignIn(p.name, p.id).catch(() => undefined)
  }

  return {
    pending,
    signInNote,
    expired,
    starting,
    signingIn,
    signIn,
    cancelSignIn,
    stopPolling,
  }
}
