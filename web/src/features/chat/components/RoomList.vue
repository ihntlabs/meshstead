<script setup lang="ts">
import { BellOff, ChevronDown, Plus, Search, Users } from '@lucide/vue'
import { computed, ref, useId } from 'vue'
import { useSession } from '@/features/auth/store'
import { cn } from '@/shared/lib/utils'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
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

type SidebarSection = 'agents' | 'people' | 'shared'
const COLLAPSED_STORAGE_KEY = 'meshstead.sidebar.collapsed'

function readCollapsedState(): Record<SidebarSection, boolean> {
  try {
    const raw = localStorage.getItem(COLLAPSED_STORAGE_KEY)
    if (!raw) return { agents: false, people: false, shared: false }
    const parsed = JSON.parse(raw) as Partial<Record<SidebarSection, unknown>>
    return {
      agents: parsed.agents === true,
      people: parsed.people === true,
      shared: parsed.shared === true,
    }
  } catch {
    return { agents: false, people: false, shared: false }
  }
}

const collapsed = ref<Record<SidebarSection, boolean>>(readCollapsedState())
function toggleSection(section: SidebarSection) {
  collapsed.value[section] = !collapsed.value[section]
  try {
    localStorage.setItem(COLLAPSED_STORAGE_KEY, JSON.stringify(collapsed.value))
  } catch {
    // Ignore storage errors (e.g. private browsing)
  }
}

const agentsSectionId = useId()
const peopleSectionId = useId()
const sharedSectionId = useId()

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
const pickingPerson = ref(false)
const personQuery = ref('')
function openNewMessage() {
  personQuery.value = ''
  pickingPerson.value = true
}
function startDirectMessage(personId: string) {
  pickingPerson.value = false
  emit('openPerson', personId)
}

function openQuickJump() {
  window.dispatchEvent(new CustomEvent('meshstead:open-quick-jump'))
}

/** Agents you haven't talked with privately yet: one tap opens that room. */
const newAgents = computed(() => chat.agents.filter((a) => !privateRooms.value.some((r) => r.agents.includes(a.id))))
/** People in the org you don't have a direct room with yet: picked via the New message dialog. */
const newPeople = computed(() =>
  chat.people.filter((p) => p.id !== session.me?.personId && !directRooms.value.some((r) => r.people.includes(p.id))),
)
const filteredNewPeople = computed(() => {
  const q = personQuery.value.trim().toLowerCase()
  if (!q) return newPeople.value
  return newPeople.value.filter((p) => p.displayName.toLowerCase().includes(q))
})

const totalUnread = (rooms: Room[]) => rooms.reduce((sum, r) => sum + (r.unreadCount ?? 0), 0)
const agentsUnread = computed(() => totalUnread(privateRooms.value))
const peopleUnread = computed(() => totalUnread(directRooms.value))
const sharedUnread = computed(() => totalUnread(sharedRooms.value))

/** An agent is answering in the open conversation, which belongs to this room. */
const working = (room: Room) => chat.answering && room.id === chat.currentRoomId
/** The other person in a 1:1 direct room. */
const directPeerId = (room: Room) => room.people.find((id) => id !== session.me?.personId)
const directPresence = (room: Room) => chat.presenceOf(directPeerId(room))
const presenceLabel = (status: 'online' | 'away' | 'offline') => (status === 'online' ? 'Online' : status === 'away' ? 'Away' : '')
/** Compact member count for a shared room in the sidebar. */
function roomSummary(room: Room): string {
  const p = room.people.length
  const a = room.agents.length
  const parts: string[] = []
  if (room.openToOrg) parts.push(`Everyone (${p})`)
  else if (p > 0) parts.push(`${p} ${p === 1 ? 'person' : 'people'}`)
  if (a > 0) parts.push(`${a} ${a === 1 ? 'agent' : 'agents'}`)
  return parts.join(' · ')
}

const itemClass = (active: boolean) =>
  cn(
    'room-item flex min-h-12 w-full items-center gap-3 rounded-xl px-2.5 py-1.5 text-left text-[0.95rem] transition-[background-color,box-shadow]',
    active ? 'bg-sidebar-accent font-semibold text-sidebar-accent-foreground shadow-soft' : 'text-sidebar-foreground hover:bg-sidebar-accent/70',
  )

const sectionHeaderClass =
  'flex min-h-9 w-full items-center gap-1.5 rounded-xl px-2.5 text-left text-[0.8125rem] font-semibold text-muted-foreground transition-colors hover:bg-sidebar-accent/70 hover:text-sidebar-foreground'
</script>

<template>
  <div v-if="loading && !chat.rooms.length && !chat.agents.length" class="flex flex-col gap-3 px-2.5 pt-1" aria-busy="true" aria-label="Loading rooms">
    <Skeleton class="h-3 w-20" />
    <div v-for="n in 3" :key="n" class="flex items-center gap-3 py-1">
      <Skeleton class="size-9 rounded-agent" />
      <Skeleton class="h-4" :style="{ width: `${7 + n * 2}rem` }" />
    </div>
  </div>
  <nav v-else class="flex flex-col gap-5" aria-label="Rooms">
    <button
      type="button"
      data-quick-jump
      class="flex min-h-9 w-full items-center gap-2 rounded-xl border bg-background/60 px-3 text-sm text-muted-foreground transition-colors hover:bg-sidebar-accent/70 hover:text-sidebar-foreground"
      @click="openQuickJump"
    >
      <Search class="size-3.5 shrink-0" aria-hidden="true" />
      <span class="flex-1 text-left">Quick jump</span>
      <kbd class="rounded border bg-muted px-1.5 py-0.5 font-mono text-[0.6875rem] text-muted-foreground">⌘K</kbd>
    </button>

    <section class="flex flex-col gap-1" aria-label="Agents">
      <button
        type="button"
        data-section-toggle="agents"
        :class="sectionHeaderClass"
        :aria-expanded="!collapsed.agents"
        :aria-controls="agentsSectionId"
        @click="toggleSection('agents')"
      >
        <ChevronDown class="size-3.5 shrink-0 transition-transform" :class="collapsed.agents ? '-rotate-90' : ''" aria-hidden="true" />
        <span class="min-w-0 flex-1 truncate">Agents</span>
        <Badge v-if="collapsed.agents && agentsUnread > 0" variant="default" class="shrink-0 tabular-nums" data-section-unread>{{ agentsUnread }}</Badge>
      </button>
      <div v-if="!collapsed.agents" :id="agentsSectionId" class="flex flex-col gap-1">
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
            <span v-if="working(room)" class="text-xs font-normal text-muted-foreground" aria-hidden="true">responding</span>
            <BellOff v-if="chat.isMuted(room)" class="size-3.5 shrink-0 text-muted-foreground" aria-label="Muted" data-muted-indicator />
            <Badge v-if="(room.unreadCount ?? 0) > 0" :variant="chat.isMuted(room) ? 'secondary' : 'default'" class="shrink-0 tabular-nums" data-unread-badge>{{ room.unreadCount }}</Badge>
          </button>
          <span v-if="working(room)" :id="`room-status-${room.id}`" class="sr-only">Responding now</span>
        </div>
        <button v-for="agent in newAgents" :key="agent.id" :class="itemClass(false)" @click="emit('openAgent', agent.id)">
          <SpeakerAvatar :name="agent.displayName" agent />
          <span class="min-w-0 flex-1 truncate">{{ agent.displayName }}</span>
        </button>
        <p v-if="!privateRooms.length && !newAgents.length" class="px-3 text-sm text-muted-foreground">No agents yet.</p>
      </div>
    </section>

    <section v-if="directRooms.length || newPeople.length" class="flex flex-col gap-1" aria-label="Direct messages">
      <button
        type="button"
        data-section-toggle="people"
        :class="sectionHeaderClass"
        :aria-expanded="!collapsed.people"
        :aria-controls="peopleSectionId"
        @click="toggleSection('people')"
      >
        <ChevronDown class="size-3.5 shrink-0 transition-transform" :class="collapsed.people ? '-rotate-90' : ''" aria-hidden="true" />
        <span class="min-w-0 flex-1 truncate">Direct messages</span>
        <Badge v-if="collapsed.people && peopleUnread > 0" variant="default" class="shrink-0 tabular-nums" data-section-unread>{{ peopleUnread }}</Badge>
      </button>
      <div v-if="!collapsed.people" :id="peopleSectionId" class="flex flex-col gap-1">
        <div v-for="room in directRooms" :key="room.id" class="relative">
          <button
            :class="itemClass(room.id === chat.currentRoomId)"
            :aria-current="room.id === chat.currentRoomId ? 'page' : undefined"
            @click="emit('openRoom', room.id)"
          >
            <SpeakerAvatar :name="room.name" :presence="directPresence(room)" />
            <span class="min-w-0 flex-1 truncate">{{ room.name }}</span>
            <span v-if="directPresence(room) !== 'offline'" class="sr-only">{{ presenceLabel(directPresence(room)) }}</span>
            <BellOff v-if="chat.isMuted(room)" class="size-3.5 shrink-0 text-muted-foreground" aria-label="Muted" data-muted-indicator />
            <Badge v-if="(room.unreadCount ?? 0) > 0" :variant="chat.isMuted(room) ? 'secondary' : 'default'" class="shrink-0 tabular-nums" data-unread-badge>{{ room.unreadCount }}</Badge>
          </button>
        </div>
        <button v-if="newPeople.length" type="button" data-new-dm :class="itemClass(false)" @click="openNewMessage">
          <span class="grid size-9 shrink-0 place-items-center rounded-person border border-dashed text-muted-foreground" aria-hidden="true"><Plus class="size-[1.125rem]" /></span>
          <span class="min-w-0 flex-1 truncate">New message</span>
        </button>
      </div>
    </section>

    <Dialog :open="pickingPerson" @update:open="(open) => { if (!open) pickingPerson = false }">
      <DialogContent class="sm:max-w-md" :show-close-button="false">
        <DialogHeader>
          <DialogTitle>New message</DialogTitle>
          <DialogDescription>Start a direct message with a member of your organization.</DialogDescription>
        </DialogHeader>
        <Input v-if="newPeople.length > 5" v-model="personQuery" type="search" placeholder="Search members…" autocomplete="off" />
        <div class="grid max-h-[50dvh] gap-1.5 overflow-y-auto">
          <button
            v-for="person in filteredNewPeople"
            :key="person.id"
            type="button"
            class="flex min-h-12 w-full items-center gap-3 rounded-xl border bg-card px-3.5 py-2 text-left font-semibold transition-colors hover:bg-muted/60"
            @click="startDirectMessage(person.id)"
          >
            <SpeakerAvatar :name="person.displayName" :presence="chat.presenceOf(person.id)" />
            <span class="min-w-0 flex-1 truncate">{{ person.displayName }}</span>
            <span v-if="chat.presenceOf(person.id) !== 'offline'" class="text-xs font-normal text-muted-foreground">{{ presenceLabel(chat.presenceOf(person.id)) }}</span>
          </button>
          <p v-if="!filteredNewPeople.length" class="px-2 py-4 text-center text-sm text-muted-foreground">No matching members.</p>
        </div>
        <DialogFooter>
          <Button type="button" variant="outline" @click="pickingPerson = false">Cancel</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <section v-if="sharedRooms.length || canStartRoom" class="flex flex-col gap-1" aria-label="Rooms">
      <button
        type="button"
        data-section-toggle="shared"
        :class="sectionHeaderClass"
        :aria-expanded="!collapsed.shared"
        :aria-controls="sharedSectionId"
        @click="toggleSection('shared')"
      >
        <ChevronDown class="size-3.5 shrink-0 transition-transform" :class="collapsed.shared ? '-rotate-90' : ''" aria-hidden="true" />
        <span class="min-w-0 flex-1 truncate">Rooms</span>
        <Badge v-if="collapsed.shared && sharedUnread > 0" variant="default" class="shrink-0 tabular-nums" data-section-unread>{{ sharedUnread }}</Badge>
      </button>
      <div v-if="!collapsed.shared" :id="sharedSectionId" class="flex flex-col gap-1">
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
              <span class="truncate text-xs font-normal text-muted-foreground" aria-hidden="true">{{ working(room) ? 'An agent is responding' : roomSummary(room) }}</span>
            </span>
            <BellOff v-if="chat.isMuted(room)" class="size-3.5 shrink-0 text-muted-foreground" aria-label="Muted" data-muted-indicator />
            <Badge v-if="(room.unreadCount ?? 0) > 0" :variant="chat.isMuted(room) ? 'secondary' : 'default'" class="shrink-0 tabular-nums" data-unread-badge>{{ room.unreadCount }}</Badge>
          </button>
          <span :id="`room-status-${room.id}`" class="sr-only">{{ working(room) ? 'An agent is responding now. ' : '' }}{{ roomSummary(room) }}</span>
        </div>
        <button v-if="canStartRoom" type="button" :class="itemClass(false)" @click="starting = true">
          <span class="grid size-9 shrink-0 place-items-center rounded-person border border-dashed text-muted-foreground" aria-hidden="true"><Plus class="size-[1.125rem]" /></span>
          <span class="min-w-0 flex-1 truncate">New room</span>
        </button>
      </div>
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
