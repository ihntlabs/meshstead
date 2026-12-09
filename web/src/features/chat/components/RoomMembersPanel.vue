<script setup lang="ts">
import { useMutation, useQueryClient } from '@tanstack/vue-query'
import { X } from '@lucide/vue'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from '@/shared/ui/sheet'
import { setRoomAgents, setRoomPeople, transferRoom } from '../api'
import { sendAwayWithNotice } from '../lib/sendAway'
import { useChat } from '../store'
import type { PresenceStatus, Room } from '../types'
import RoomAgentsDialog from './RoomAgentsDialog.vue'
import RoomMemberRow, { type MemberRowAction } from './RoomMemberRow.vue'
import RoomPeopleDialog from './RoomPeopleDialog.vue'

const props = defineProps<{ room: Room; wide: boolean }>()
const open = defineModel<boolean>('open', { required: true })
const emit = defineEmits<{ mention: [token: string]; openRoom: [roomId: string] }>()

const chat = useChat()
const session = useSession()
const queryClient = useQueryClient()

const filter = ref('')
watch(
  () => props.room.id,
  () => {
    filter.value = ''
  },
)

const me = computed(() => session.me?.personId ?? null)
const archived = computed(() => props.room.archivedAt !== null)
const isMember = computed(() => me.value !== null && props.room.people.includes(me.value))
const totalCount = computed(() => props.room.people.length + props.room.agents.length)

type PersonEntry = {
  id: string
  displayName: string
  role: 'Admin' | 'Member'
  presence: PresenceStatus
  badge: string | null
  roleLabel: string | null
}

type AgentEntry = {
  id: string
  displayName: string
  working: boolean
  listening: boolean
  roleLabel: string | null
}

const workingAgentIds = computed(() => {
  const ids = new Set<string>()
  for (const item of chat.timeline) {
    if (item.kind === 'typing') ids.add(item.agent)
  }
  return ids
})

const listeningAgentIds = computed(() => new Set(chat.listening.map((l) => l.agent)))

const personEntries = computed<PersonEntry[]>(() => {
  const byId = new Map(chat.people.map((p) => [p.id, p]))
  return props.room.people.map((id) => {
    const p = byId.get(id)
    const displayName = p?.displayName ?? chat.personName(id)
    const role = p?.role ?? 'Member'
    const presence = chat.presenceOf(id)
    const badge = props.room.owner === id ? 'Owner' : role === 'Admin' ? 'Admin' : null
    const roleLabel = presence === 'away' ? 'Away' : null
    return { id, displayName, role, presence, badge, roleLabel }
  })
})

const agentEntries = computed<AgentEntry[]>(() => {
  const byId = new Map(chat.agents.map((a) => [a.id, a]))
  return props.room.agents.map((id) => {
    const a = byId.get(id)
    const displayName = a?.displayName ?? chat.agentName(id)
    const working = workingAgentIds.value.has(id)
    const listening = listeningAgentIds.value.has(id)
    const roleLabel = working ? 'Responding' : listening ? 'Active in thread' : (a?.role ?? null)
    return { id, displayName, working, listening, roleLabel }
  })
})

const query = computed(() => filter.value.trim().toLowerCase())

const onlinePeople = computed(() =>
  personEntries.value
    .filter((p) => p.presence !== 'offline')
    .filter((p) => !query.value || p.displayName.toLowerCase().includes(query.value))
    .sort((a, b) => {
      if (a.presence !== b.presence) return a.presence === 'online' ? -1 : 1
      return a.displayName.localeCompare(b.displayName)
    }),
)

const offlinePeople = computed(() =>
  personEntries.value
    .filter((p) => p.presence === 'offline')
    .filter((p) => !query.value || p.displayName.toLowerCase().includes(query.value))
    .sort((a, b) => a.displayName.localeCompare(b.displayName)),
)

const filteredAgents = computed(() =>
  agentEntries.value
    .filter((a) => !query.value || a.displayName.toLowerCase().includes(query.value) || a.id.toLowerCase().includes(query.value))
    .sort((a, b) => {
      const aActive = a.working || a.listening ? 0 : 1
      const bActive = b.working || b.listening ? 0 : 1
      if (aActive !== bActive) return aActive - bActive
      return a.displayName.localeCompare(b.displayName)
    }),
)

const showPeopleManageInOnline = computed(() => onlinePeople.value.length > 0)
const showPeopleManageInOffline = computed(() => onlinePeople.value.length === 0 && offlinePeople.value.length > 0)
const showPeopleEmptyFallback = computed(() => onlinePeople.value.length === 0 && offlinePeople.value.length === 0 && !query.value)

function personActions(person: PersonEntry): MemberRowAction[] {
  if (person.id === me.value) return []
  const actions: MemberRowAction[] = [{ id: 'message', label: 'Message' }]
  if (!archived.value) actions.push({ id: 'mention', label: 'Mention' })
  if (props.room.canManage && !archived.value) {
    if (person.id !== props.room.owner) {
      actions.push({ id: 'transfer', label: 'Transfer ownership' })
      if (!props.room.openToOrg) {
        actions.push({ id: 'remove', label: 'Remove from room', variant: 'destructive' })
      }
    }
  }
  return actions
}

function agentActions(agent: AgentEntry): MemberRowAction[] {
  const actions: MemberRowAction[] = [{ id: 'message', label: 'Private chat' }]
  if (!archived.value) {
    actions.push({ id: 'mention', label: 'Mention' })
    if (agent.listening) actions.push({ id: 'dismiss', label: 'Dismiss from thread' })
    if (props.room.canManage) actions.push({ id: 'remove', label: 'Remove from room', variant: 'destructive' })
  }
  return actions
}

function refresh() {
  void queryClient.invalidateQueries({ queryKey: keys.lifecycle.root() })
  void queryClient.invalidateQueries({ queryKey: keys.rooms.all() })
  void chat.loadDirectory().catch(() => {})
}

const errorMessage = (e: unknown, fallback: string) => (e instanceof ApiError ? e.message : fallback)

const managingPeople = ref(false)
const managingAgents = ref(false)
const transferTarget = ref<PersonEntry | null>(null)

const peopleToPick = computed(() => (isMember.value ? chat.people.filter((p) => p.id !== me.value) : chat.people))
const withMe = (picked: string[]) => (isMember.value && me.value && !picked.includes(me.value) ? [...picked, me.value] : picked)

const savePeople = useMutation(
  {
    mutationFn: (people: string[]) => setRoomPeople(props.room.id, withMe(people)),
    onSuccess: () => {
      refresh()
      managingPeople.value = false
      toast.success('People updated. Anyone removed can no longer see this room.')
    },
    onError: (e) => toast.error(errorMessage(e, 'The people were not updated.')),
  },
  queryClient,
)

const saveAgents = useMutation(
  {
    mutationFn: (agents: string[]) => setRoomAgents(props.room.id, agents),
    onSuccess: () => {
      refresh()
      managingAgents.value = false
      toast.success('Agents updated.')
    },
    onError: (e) => toast.error(errorMessage(e, 'The agents were not updated.')),
  },
  queryClient,
)

const handOver = useMutation(
  {
    mutationFn: (personId: string) => transferRoom(props.room.id, personId),
    onSuccess: () => {
      refresh()
      transferTarget.value = null
      toast.success('Room ownership transferred.')
    },
    onError: (e) => toast.error(errorMessage(e, 'Could not transfer ownership.')),
  },
  queryClient,
)

async function onPersonAction(person: PersonEntry, actionId: MemberRowAction['id']) {
  if (actionId === 'message') {
    try {
      const roomId = await chat.openDirectRoom(person.id)
      emit('openRoom', roomId)
    } catch (e) {
      toast.error(errorMessage(e, `Could not message ${person.displayName}.`))
    }
    return
  }
  if (actionId === 'mention') {
    emit('mention', person.displayName)
    return
  }
  if (actionId === 'transfer') {
    transferTarget.value = person
    return
  }
  if (actionId === 'remove') {
    const next = props.room.people.filter((id) => id !== person.id)
    savePeople.mutate(next)
  }
}

async function onAgentAction(agent: AgentEntry, actionId: MemberRowAction['id']) {
  if (actionId === 'message') {
    try {
      const roomId = await chat.openPrivateRoom(agent.id)
      emit('openRoom', roomId)
    } catch (e) {
      toast.error(errorMessage(e, `Could not open private chat with ${agent.displayName}.`))
    }
    return
  }
  if (actionId === 'mention') {
    emit('mention', agent.id)
    return
  }
  if (actionId === 'dismiss') {
    await sendAwayWithNotice(agent.id)
    return
  }
  if (actionId === 'remove') {
    const next = props.room.agents.filter((id) => id !== agent.id)
    saveAgents.mutate(next)
  }
}
</script>

<template>
  <aside
    v-if="wide"
    v-show="open"
    class="flex w-72 shrink-0 flex-col border-l bg-background"
    aria-label="Room members"
    data-room-members-panel
  >
    <div class="flex items-center gap-2 border-b px-4 py-3">
      <h2 class="min-w-0 flex-1 font-serif text-base font-semibold tracking-[-0.01em]">
        Members <span class="text-sm font-normal text-muted-foreground tabular-nums">({{ totalCount }})</span>
      </h2>
      <Button variant="ghost" size="icon" class="rounded-pill" aria-label="Close members" data-close @click="open = false">
        <X />
      </Button>
    </div>

    <div v-if="totalCount >= 8" class="border-b px-3 py-2">
      <Input v-model="filter" type="search" placeholder="Filter members…" autocomplete="off" class="h-8 text-sm" data-member-filter />
    </div>

    <div class="flex min-h-0 flex-1 flex-col gap-4 overflow-y-auto p-3">
      <section v-if="onlinePeople.length" class="flex flex-col gap-0.5" aria-label="Online members">
        <div class="flex items-center justify-between px-2 pb-1">
          <h3 class="text-[0.6875rem] font-semibold tracking-wider text-muted-foreground uppercase">Online — {{ onlinePeople.length }}</h3>
          <Button
            v-if="showPeopleManageInOnline && room.canManage && !archived && !room.openToOrg"
            type="button"
            variant="ghost"
            size="xs"
            class="h-5 px-1.5 text-[0.6875rem] text-muted-foreground"
            data-manage-people
            @click="managingPeople = true"
          >
            Manage
          </Button>
          <span v-else-if="showPeopleManageInOnline && room.openToOrg" class="text-[0.6875rem] text-muted-foreground">Open to org</span>
        </div>
        <RoomMemberRow
          v-for="p in onlinePeople"
          :key="p.id"
          kind="person"
          :member-id="p.id"
          :display-name="p.displayName"
          :presence="p.presence"
          :badge="p.badge"
          :role-label="p.roleLabel"
          :is-self="p.id === me"
          :actions="personActions(p)"
          @action="(id) => onPersonAction(p, id)"
        />
      </section>

      <section v-if="showPeopleEmptyFallback" class="flex flex-col gap-0.5" aria-label="People">
        <div class="flex items-center justify-between px-2 pb-1">
          <h3 class="text-[0.6875rem] font-semibold tracking-wider text-muted-foreground uppercase">People — 0</h3>
          <Button
            v-if="room.canManage && !archived && !room.openToOrg"
            type="button"
            variant="ghost"
            size="xs"
            class="h-5 px-1.5 text-[0.6875rem] text-muted-foreground"
            data-manage-people
            @click="managingPeople = true"
          >
            Manage
          </Button>
        </div>
      </section>

      <section v-if="filteredAgents.length || (room.canManage && !archived && !query)" class="flex flex-col gap-0.5" aria-label="Agents">
        <div class="flex items-center justify-between px-2 pb-1">
          <h3 class="text-[0.6875rem] font-semibold tracking-wider text-muted-foreground uppercase">Agents — {{ filteredAgents.length }}</h3>
          <Button
            v-if="room.canManage && !archived"
            type="button"
            variant="ghost"
            size="xs"
            class="h-5 px-1.5 text-[0.6875rem] text-muted-foreground"
            data-manage-agents
            @click="managingAgents = true"
          >
            Manage
          </Button>
        </div>
        <RoomMemberRow
          v-for="a in filteredAgents"
          :key="a.id"
          kind="agent"
          :member-id="a.id"
          :display-name="a.displayName"
          :working="a.working"
          :listening="a.listening"
          :role-label="a.roleLabel"
          :actions="agentActions(a)"
          @action="(id) => onAgentAction(a, id)"
        />
        <p v-if="!filteredAgents.length" class="px-2 py-1 text-xs text-muted-foreground">No agents in this room.</p>
      </section>

      <section v-if="offlinePeople.length" class="flex flex-col gap-0.5" aria-label="Offline members">
        <div class="flex items-center justify-between px-2 pb-1">
          <h3 class="text-[0.6875rem] font-semibold tracking-wider text-muted-foreground uppercase">Offline — {{ offlinePeople.length }}</h3>
          <Button
            v-if="showPeopleManageInOffline && room.canManage && !archived && !room.openToOrg"
            type="button"
            variant="ghost"
            size="xs"
            class="h-5 px-1.5 text-[0.6875rem] text-muted-foreground"
            data-manage-people
            @click="managingPeople = true"
          >
            Manage
          </Button>
          <span v-else-if="showPeopleManageInOffline && room.openToOrg" class="text-[0.6875rem] text-muted-foreground">Open to org</span>
        </div>
        <RoomMemberRow
          v-for="p in offlinePeople"
          :key="p.id"
          kind="person"
          :member-id="p.id"
          :display-name="p.displayName"
          :presence="p.presence"
          :badge="p.badge"
          :role-label="p.roleLabel"
          :is-self="p.id === me"
          muted
          :actions="personActions(p)"
          @action="(id) => onPersonAction(p, id)"
        />
      </section>

      <p v-if="query && !onlinePeople.length && !offlinePeople.length && !filteredAgents.length" class="px-2 py-4 text-center text-sm text-muted-foreground">
        No matching members.
      </p>
    </div>
  </aside>

  <Sheet v-else v-model:open="open">
    <SheetContent side="right" class="flex w-80 max-w-[90vw] flex-col p-0" data-room-members-panel>
      <SheetHeader class="border-b px-4 py-3">
        <SheetTitle class="font-serif text-base font-semibold">
          Members <span class="text-sm font-normal text-muted-foreground tabular-nums">({{ totalCount }})</span>
        </SheetTitle>
        <SheetDescription class="sr-only">People and agents in {{ room.name }}.</SheetDescription>
      </SheetHeader>

      <div v-if="totalCount >= 8" class="border-b px-3 py-2">
        <Input v-model="filter" type="search" placeholder="Filter members…" autocomplete="off" class="h-8 text-sm" data-member-filter />
      </div>

      <div class="flex min-h-0 flex-1 flex-col gap-4 overflow-y-auto p-3">
        <section v-if="onlinePeople.length" class="flex flex-col gap-0.5" aria-label="Online members">
          <div class="flex items-center justify-between px-2 pb-1">
            <h3 class="text-[0.6875rem] font-semibold tracking-wider text-muted-foreground uppercase">Online — {{ onlinePeople.length }}</h3>
            <Button
              v-if="showPeopleManageInOnline && room.canManage && !archived && !room.openToOrg"
              type="button"
              variant="ghost"
              size="xs"
              class="h-5 px-1.5 text-[0.6875rem] text-muted-foreground"
              data-manage-people
              @click="managingPeople = true"
            >
              Manage
            </Button>
          </div>
          <RoomMemberRow
            v-for="p in onlinePeople"
            :key="p.id"
            kind="person"
            :member-id="p.id"
            :display-name="p.displayName"
            :presence="p.presence"
            :badge="p.badge"
            :role-label="p.roleLabel"
            :is-self="p.id === me"
            :actions="personActions(p)"
            @action="(id) => onPersonAction(p, id)"
          />
        </section>

        <section v-if="filteredAgents.length || (room.canManage && !archived && !query)" class="flex flex-col gap-0.5" aria-label="Agents">
          <div class="flex items-center justify-between px-2 pb-1">
            <h3 class="text-[0.6875rem] font-semibold tracking-wider text-muted-foreground uppercase">Agents — {{ filteredAgents.length }}</h3>
            <Button
              v-if="room.canManage && !archived"
              type="button"
              variant="ghost"
              size="xs"
              class="h-5 px-1.5 text-[0.6875rem] text-muted-foreground"
              data-manage-agents
              @click="managingAgents = true"
            >
              Manage
            </Button>
          </div>
          <RoomMemberRow
            v-for="a in filteredAgents"
            :key="a.id"
            kind="agent"
            :member-id="a.id"
            :display-name="a.displayName"
            :working="a.working"
            :listening="a.listening"
            :role-label="a.roleLabel"
            :actions="agentActions(a)"
            @action="(id) => onAgentAction(a, id)"
          />
          <p v-if="!filteredAgents.length" class="px-2 py-1 text-xs text-muted-foreground">No agents in this room.</p>
        </section>

        <section v-if="offlinePeople.length" class="flex flex-col gap-0.5" aria-label="Offline members">
          <div class="flex items-center justify-between px-2 pb-1">
            <h3 class="text-[0.6875rem] font-semibold tracking-wider text-muted-foreground uppercase">Offline — {{ offlinePeople.length }}</h3>
            <Button
              v-if="showPeopleManageInOffline && room.canManage && !archived && !room.openToOrg"
              type="button"
              variant="ghost"
              size="xs"
              class="h-5 px-1.5 text-[0.6875rem] text-muted-foreground"
              data-manage-people
              @click="managingPeople = true"
            >
              Manage
            </Button>
          </div>
          <RoomMemberRow
            v-for="p in offlinePeople"
            :key="p.id"
            kind="person"
            :member-id="p.id"
            :display-name="p.displayName"
            :presence="p.presence"
            :badge="p.badge"
            :role-label="p.roleLabel"
            :is-self="p.id === me"
            muted
            :actions="personActions(p)"
            @action="(id) => onPersonAction(p, id)"
          />
        </section>

        <p v-if="query && !onlinePeople.length && !offlinePeople.length && !filteredAgents.length" class="px-2 py-4 text-center text-sm text-muted-foreground">
          No matching members.
        </p>
      </div>
    </SheetContent>
  </Sheet>

  <RoomPeopleDialog
    v-if="managingPeople"
    :room="room"
    :people="peopleToPick"
    :presence="chat.presence"
    :busy="savePeople.isPending.value"
    @save="(people) => savePeople.mutate(people)"
    @cancel="managingPeople = false"
  />

  <RoomAgentsDialog
    v-if="managingAgents"
    :room="room"
    :agents="chat.agents"
    :busy="saveAgents.isPending.value"
    @save="(agents) => saveAgents.mutate(agents)"
    @cancel="managingAgents = false"
  />

  <Dialog v-if="transferTarget" :open="true" @update:open="(v) => { if (!v) transferTarget = null }">
    <DialogContent class="sm:max-w-md" :show-close-button="false">
      <DialogHeader>
        <DialogTitle>Transfer ownership to {{ transferTarget.displayName }}?</DialogTitle>
        <DialogDescription>They will be able to rename {{ room.name }}, manage members, archive it, or delete it.</DialogDescription>
      </DialogHeader>
      <DialogFooter>
        <Button type="button" variant="outline" @click="transferTarget = null">Cancel</Button>
        <Button type="button" :disabled="handOver.isPending.value" @click="transferTarget && handOver.mutate(transferTarget.id)">Transfer ownership</Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
