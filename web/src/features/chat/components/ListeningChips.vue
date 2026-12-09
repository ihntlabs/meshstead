<script setup lang="ts">
import { computed } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { sendAwayWithNotice } from '../lib/sendAway'
import { useChat } from '../store'

const chat = useChat()

/** In a shared room's thread nobody is listening in: how to call an agent in. */
const hint = computed(() => {
  const room = chat.currentRoom
  if (!room || room.kind !== 'Shared' || chat.listening.length || !room.agents.length) return null
  if (room.agents.length > 3) return 'Mention an agent with @ to include them.'
  return `Mention ${room.agents.map(chat.agentName).join(' or ')} to include an agent.`
})
</script>

<template>
  <!-- One compact line on a phone (scrolls sideways) so the chips leave room for the message box. -->
  <div v-if="chat.listening.length" class="flex items-center gap-2 overflow-x-auto lg:flex-wrap lg:overflow-visible" aria-live="polite">
    <div v-for="l in chat.listening" :key="l.agent" class="flex shrink-0 items-center gap-1 whitespace-nowrap rounded-pill lg:shrink lg:whitespace-normal bg-secondary py-0.5 pr-0.5 pl-3">
      <Badge variant="secondary" class="h-auto gap-2 px-0 text-[0.8125rem]">
        <span class="listening-dot" aria-hidden="true" />
        {{ chat.agentName(l.agent) }} is active
      </Badge>
      <Button variant="ghost" size="sm" class="rounded-pill text-muted-foreground hover:bg-card" @click="sendAwayWithNotice(l.agent)">Dismiss</Button>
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
