import type { QueryClient } from '@tanstack/vue-query'
import { defineStore } from 'pinia'
import { shallowRef } from 'vue'
import { createHub } from '@/shared/realtime/hub'

type HubHandlers = Parameters<typeof createHub>[0]

/** SignalR chat hub connection lifecycle. */
export const useChatHub = defineStore('chatHub', () => {
  const hub = shallowRef<ReturnType<typeof createHub> | null>(null)

  function connect(handlers: HubHandlers, onReconnect: () => void, options?: { queryClient?: QueryClient }) {
    hub.value ??= createHub(handlers, onReconnect, options)
  }

  async function start() {
    await hub.value?.start()
  }

  async function join(threadId: string) {
    await hub.value?.join(threadId)
  }

  async function leave(threadId: string) {
    await hub.value?.leave(threadId)
  }

  function stop() {
    const old = hub.value
    hub.value = null
    void old?.stop().catch(() => {})
  }

  return {
    hub,
    connect,
    start,
    join,
    leave,
    stop,
  }
})
