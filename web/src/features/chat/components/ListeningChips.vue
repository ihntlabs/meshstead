<script setup lang="ts">
import { computed } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { useChat } from '../store'

const chat = useChat()

/** In a group thread nobody is listening in: how to call an agent in. */
const hint = computed(() => {
  const room = chat.currentRoom
  if (!room || room.kind !== 'Group' || chat.listening.length || !room.agents.length) return null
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
    <div v-for="l in chat.listening" :key="l.agent" class="flex items-center gap-1">
      <Badge variant="secondary">{{ chat.agentName(l.agent) }} is listening</Badge>
      <Button variant="ghost" size="sm" @click="sendAway(l.agent)">Send away</Button>
    </div>
  </div>
  <p v-else-if="hint" class="text-xs text-muted-foreground">{{ hint }}</p>
</template>
