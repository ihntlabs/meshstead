<script setup lang="ts">
import { MessageCircle, Users } from '@lucide/vue'
import { computed } from 'vue'
import { cn } from '@/shared/lib/utils'
import { useChat } from '../store'

const emit = defineEmits<{ openRoom: [roomId: string]; openAgent: [agentId: string] }>()
const chat = useChat()

const privateRooms = computed(() => chat.rooms.filter((r) => r.kind === 'Private'))
const groupRooms = computed(() => chat.rooms.filter((r) => r.kind === 'Group'))
/** Agents you haven't talked with privately yet: one tap opens that room. */
const newAgents = computed(() => chat.agents.filter((a) => !privateRooms.value.some((r) => r.agents.includes(a.id))))

const itemClass = (active: boolean) =>
  cn(
    'flex w-full items-center gap-3 rounded-lg px-3 py-2.5 text-left text-[0.95rem] transition-colors',
    active ? 'bg-sidebar-accent font-semibold text-sidebar-accent-foreground' : 'text-sidebar-foreground hover:bg-sidebar-accent/60',
  )
</script>

<template>
  <nav class="flex flex-col gap-6" aria-label="Rooms">
    <section class="flex flex-col gap-1">
      <h2 class="px-3 pb-1 text-sm font-semibold text-muted-foreground">Just you and</h2>
      <button v-for="room in privateRooms" :key="room.id" :class="itemClass(room.id === chat.currentRoomId)" @click="emit('openRoom', room.id)">
        <MessageCircle class="size-4 shrink-0 text-muted-foreground" />
        <span class="truncate">{{ room.name }}</span>
      </button>
      <button v-for="agent in newAgents" :key="agent.id" :class="itemClass(false)" @click="emit('openAgent', agent.id)">
        <MessageCircle class="size-4 shrink-0 text-muted-foreground" />
        <span class="truncate">{{ agent.displayName }}</span>
      </button>
      <p v-if="!privateRooms.length && !newAgents.length" class="px-3 text-sm text-muted-foreground">No agents yet.</p>
    </section>

    <section v-if="groupRooms.length" class="flex flex-col gap-1">
      <h2 class="px-3 pb-1 text-sm font-semibold text-muted-foreground">Together</h2>
      <button v-for="room in groupRooms" :key="room.id" :class="itemClass(room.id === chat.currentRoomId)" @click="emit('openRoom', room.id)">
        <Users class="size-4 shrink-0 text-muted-foreground" />
        <span class="truncate">{{ room.name }}</span>
      </button>
    </section>
  </nav>
</template>
