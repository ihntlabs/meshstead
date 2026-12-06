<script setup lang="ts">
import { BellOff, ChevronDown, Plus, Users } from '@lucide/vue'
import { computed, ref, useId } from 'vue'
import { useSession } from '@/features/auth/store'
import { cn } from '@/shared/lib/utils'
import { Badge } from '@/shared/ui/badge'
import { Skeleton } from '@/shared/ui/skeleton'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import { useChat } from '../store'
import type { Room } from '../types'
import NewRoomDialog from './NewRoomDialog.vue'

/** `loading`: the directory is being fetched for the first time, so the list shows its skeleton. */
defineProps<{ loading?: boolean }>()
const emit = defineEmits<{ openRoom: [roomId: string]; openAgent: [agentId: string]; openPerson: [personId: string] }>()
const chat = useChat()
const session = useSession()

const privateRooms = computed(() => chat.activeRooms.filter((r) => r.kind === 'Private'))
const directRooms = computed(() => chat.activeRooms.filter((r) => r.kind === 'Direct'))
const sharedRooms = computed(() => chat.activeRooms.filter((r) => r.kind === 'Shared'))
/** Archived rooms are quiet: they sit behind a toggle at the bottom instead of among the rooms in use. */
const archivedRooms = computed(() => chat.archivedRooms.filter((r) => r.kind === 'Shared'))
const showArchived = ref(false)
/** The archived list the toggle shows and hides. */
const archivedId = useId()
/** Anyone signed in may start a shared room. */
const canStartRoom = computed(() => session.me !== null)
const starting = ref(false)
function opened(roomId: string) {
  starting.value = false
  emit('openRoom', roomId)
}
/** Agents you haven't talked with privately yet: one tap opens that room. */
const newAgents = computed(() => chat.agents.filter((a) => !privateRooms.value.some((r) => r.agents.includes(a.id))))
/** People in the org you don't have a direct room with yet: one tap starts a 1:1 DM. */
const newPeople = computed(() =>
  chat.people.filter((p) => p.id !== session.me?.personId && !directRooms.value.some((r) => r.people.includes(p.id))),
)

/** An agent is answering in the open conversation, which belongs to this room. */
const working = (room: Room) => chat.answering && room.id === chat.currentRoomId
/** Who is in a shared room: people first, then its agents. */
const members = (room: Room) => [...room.people.map(chat.personName), ...room.agents.map(chat.agentName)].join(', ')

const itemClass = (active: boolean) =>
  cn(
    'room-item flex min-h-12 w-full items-center gap-3 rounded-xl px-2.5 py-1.5 text-left text-[0.95rem] transition-[background-color,box-shadow]',
    active ? 'bg-sidebar-accent font-semibold text-sidebar-accent-foreground shadow-soft' : 'text-sidebar-foreground hover:bg-sidebar-accent/70',
  )
</script>

<template>
  <div v-if="loading && !chat.rooms.length && !chat.agents.length" class="flex flex-col gap-3 px-2.5 pt-1" aria-busy="true" aria-label="Loading rooms">
    <Skeleton class="h-3 w-20" />
    <div v-for="n in 3" :key="n" class="flex items-center gap-3 py-1">
      <Skeleton class="size-9 rounded-agent" />
      <Skeleton class="h-4" :style="{ width: `${7 + n * 2}rem` }" />
    </div>
  </div>
  <nav v-else class="flex flex-col gap-6" aria-label="Rooms">
    <section class="flex flex-col gap-1">
      <h2 class="px-3 pb-1 text-[0.8125rem] font-semibold text-muted-foreground">Just you and</h2>
      <!-- Status sits beside each button, not in its name: the name stays the room's name. -->
      <div v-for="room in privateRooms" :key="room.id" class="relative">
        <button
          :class="itemClass(room.id === chat.currentRoomId)"
          :aria-current="room.id === chat.currentRoomId ? 'page' : undefined"
          :aria-describedby="working(room) ? `room-status-${room.id}` : undefined"
          @click="emit('openRoom', room.id)"
        >
          <SpeakerAvatar :name="room.name" agent :working="working(room)" />
          <span class="min-w-0 flex-1 truncate">{{ room.name }}</span>
          <span v-if="working(room)" class="text-xs font-normal text-muted-foreground" aria-hidden="true">answering</span>
          <BellOff v-if="chat.isMuted(room)" class="size-3.5 shrink-0 text-muted-foreground" aria-label="Muted" data-muted-indicator />
          <Badge v-if="(room.unreadCount ?? 0) > 0" :variant="chat.isMuted(room) ? 'secondary' : 'default'" class="shrink-0 tabular-nums" data-unread-badge>{{ room.unreadCount }}</Badge>
        </button>
        <span v-if="working(room)" :id="`room-status-${room.id}`" class="sr-only">Answering now</span>
      </div>
      <button v-for="agent in newAgents" :key="agent.id" :class="itemClass(false)" @click="emit('openAgent', agent.id)">
        <SpeakerAvatar :name="agent.displayName" agent />
        <span class="min-w-0 flex-1 truncate">{{ agent.displayName }}</span>
      </button>
      <p v-if="!privateRooms.length && !newAgents.length" class="px-3 text-sm text-muted-foreground">No agents yet.</p>
    </section>

    <section v-if="directRooms.length || newPeople.length" class="flex flex-col gap-1" aria-label="People">
      <h2 class="px-3 pb-1 text-[0.8125rem] font-semibold text-muted-foreground">People</h2>
      <div v-for="room in directRooms" :key="room.id" class="relative">
        <button
          :class="itemClass(room.id === chat.currentRoomId)"
          :aria-current="room.id === chat.currentRoomId ? 'page' : undefined"
          @click="emit('openRoom', room.id)"
        >
          <SpeakerAvatar :name="room.name" />
          <span class="min-w-0 flex-1 truncate">{{ room.name }}</span>
          <BellOff v-if="chat.isMuted(room)" class="size-3.5 shrink-0 text-muted-foreground" aria-label="Muted" data-muted-indicator />
          <Badge v-if="(room.unreadCount ?? 0) > 0" :variant="chat.isMuted(room) ? 'secondary' : 'default'" class="shrink-0 tabular-nums" data-unread-badge>{{ room.unreadCount }}</Badge>
        </button>
      </div>
      <button v-for="person in newPeople" :key="person.id" :class="itemClass(false)" @click="emit('openPerson', person.id)">
        <SpeakerAvatar :name="person.displayName" />
        <span class="min-w-0 flex-1 truncate">{{ person.displayName }}</span>
      </button>
    </section>

    <section v-if="sharedRooms.length || canStartRoom" class="flex flex-col gap-1" aria-label="Together">
      <h2 class="px-3 pb-1 text-[0.8125rem] font-semibold text-muted-foreground">Together</h2>
      <div v-for="room in sharedRooms" :key="room.id" class="relative">
        <button
          :class="itemClass(room.id === chat.currentRoomId)"
          :aria-current="room.id === chat.currentRoomId ? 'page' : undefined"
          :aria-describedby="`room-status-${room.id}`"
          @click="emit('openRoom', room.id)"
        >
          <span class="relative grid size-9 shrink-0 place-items-center rounded-person bg-secondary text-secondary-foreground" aria-hidden="true">
            <Users class="size-[1.125rem]" />
            <Transition name="ember"><span v-if="working(room)" class="ember" /></Transition>
          </span>
          <span class="flex min-w-0 flex-1 flex-col">
            <span class="truncate">{{ room.name }}</span>
            <span class="truncate text-xs font-normal text-muted-foreground" aria-hidden="true">{{ working(room) ? 'An agent is answering' : members(room) }}</span>
          </span>
          <BellOff v-if="chat.isMuted(room)" class="size-3.5 shrink-0 text-muted-foreground" aria-label="Muted" data-muted-indicator />
          <Badge v-if="(room.unreadCount ?? 0) > 0" :variant="chat.isMuted(room) ? 'secondary' : 'default'" class="shrink-0 tabular-nums" data-unread-badge>{{ room.unreadCount }}</Badge>
        </button>
        <span :id="`room-status-${room.id}`" class="sr-only">{{ working(room) ? 'An agent is answering now. ' : '' }}With {{ members(room) }}</span>
      </div>
      <button v-if="canStartRoom" type="button" :class="itemClass(false)" @click="starting = true">
        <span class="grid size-9 shrink-0 place-items-center rounded-person border border-dashed text-muted-foreground" aria-hidden="true"><Plus class="size-[1.125rem]" /></span>
        <span class="min-w-0 flex-1 truncate">New shared room</span>
      </button>
    </section>
    <NewRoomDialog v-if="starting" @created="opened" @cancel="starting = false" />

    <section v-if="archivedRooms.length" class="flex flex-col gap-1" :aria-label="showArchived ? 'Archived' : undefined">
      <button
        type="button"
        class="flex min-h-11 items-center gap-2 rounded-xl px-3 text-left text-[0.8125rem] font-semibold text-muted-foreground hover:bg-sidebar-accent/70"
        :aria-expanded="showArchived"
        :aria-controls="archivedId"
        @click="showArchived = !showArchived"
      >
        <ChevronDown class="size-4 transition-transform" :class="showArchived ? '' : '-rotate-90'" aria-hidden="true" />
        Archived
      </button>
      <div :id="archivedId" class="flex flex-col gap-1">
        <template v-if="showArchived">
          <button v-for="room in archivedRooms" :key="room.id" :class="itemClass(room.id === chat.currentRoomId)" :aria-current="room.id === chat.currentRoomId ? 'page' : undefined" @click="emit('openRoom', room.id)">
            <span class="grid size-9 shrink-0 place-items-center rounded-person bg-secondary text-secondary-foreground opacity-70" aria-hidden="true"><Users class="size-[1.125rem]" /></span>
            <span class="min-w-0 flex-1 truncate text-muted-foreground">{{ room.name }}</span>
          </button>
        </template>
      </div>
    </section>
  </nav>
</template>
