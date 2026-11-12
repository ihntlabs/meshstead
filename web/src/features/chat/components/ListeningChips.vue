<script setup lang="ts">
import { computed } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { useChat } from '../store'

const chat = useChat()

/** In a shared room's thread nobody is listening in: how to call an agent in. */
const hint = computed(() => {
  const room = chat.currentRoom
  if (!room || room.kind !== 'Shared' || chat.listening.length || !room.agents.length) return null
  return `Mention ${room.agents.map(chat.agentName).join(' or ')} to ask.`
})

async function sendAway(agent: string) {
  const name = chat.agentName(agent)
  try {
    await chat.sendAway(agent)
    toast.success(`${name} stopped listening.`)
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : `${name} couldn't be sent away. Try again.`)
  }
}
</script>

<template>
  <div v-if="chat.listening.length" class="flex flex-wrap items-center gap-2" aria-live="polite">
    <div v-for="l in chat.listening" :key="l.agent" class="flex items-center gap-1 rounded-pill bg-secondary py-0.5 pr-0.5 pl-3">
      <Badge variant="secondary" class="h-auto gap-2 px-0 text-[0.8125rem]">
        <span class="listening-dot" aria-hidden="true" />
        {{ chat.agentName(l.agent) }} is listening
      </Badge>
      <Button variant="ghost" size="sm" class="rounded-pill text-muted-foreground hover:bg-card" @click="sendAway(l.agent)">Send away</Button>
    </div>
  </div>
  <p v-else-if="hint" class="px-1 text-[0.8125rem] text-muted-foreground">{{ hint }}</p>
</template>

<style scoped>
.listening-dot {
  width: 0.5rem;
  height: 0.5rem;
  border-radius: 50%;
  background: var(--primary);
  box-shadow: 0 0 0 0 color-mix(in oklab, var(--primary) 50%, transparent);
  animation: ping 2s ease-out infinite;
}
@keyframes ping {
  0% { box-shadow: 0 0 0 0 color-mix(in oklab, var(--primary) 45%, transparent); }
  70%, 100% { box-shadow: 0 0 0 6px transparent; }
}
</style>
