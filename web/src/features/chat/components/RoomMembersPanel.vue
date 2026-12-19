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
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from '@/shared/ui/sheet'
import { setRoomAgents, setRoomPeople, transferRoom } from '../api'
import { sendAwayWithNotice } from '../lib/sendAway'
import { useChat } from '../store'
import type { Room } from '../types'
import RoomAgentsDialog from './RoomAgentsDialog.vue'
import type { MemberRowAction } from './RoomMemberRow.vue'
import RoomMembersPanelBody, { type AgentEntry, type PersonEntry } from './RoomMembersPanelBody.vue'
import RoomPeopleDialog from './RoomPeopleDialog.vue'

const props = defineProps<{ room: Room; wide: boolean }>()
const emit = defineEmits<{ mention: [token: string]; openRoom: [roomId: string] }>()
const open = defineModel<boolean>('open', { required: true })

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
  const summary = chat.agents.find((x) => x.id === agent.id)
  const isSharedWorkspaceHostAgent = summary?.runtime === 'ExternalAcp' && !summary.isPersonalExternal
  const actions: MemberRowAction[] = isSharedWorkspaceHostAgent ? [] : [{ id: 'message', label: 'Private chat' }]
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
      <Button variant="ghost" size="icon" class="rounded-pill pointer-coarse:min-h-11 pointer-coarse:min-w-11" aria-label="Close members" data-close @click="open = false">
        <X />
      </Button>
    </div>

    <RoomMembersPanelBody
      v-model:filter="filter"
      :room="room"
      :archived="archived"
      :total-count="totalCount"
      :me="me"
      :query="query"
      :online-people="onlinePeople"
      :offline-people="offlinePeople"
      :filtered-agents="filteredAgents"
      :show-people-manage-in-online="showPeopleManageInOnline"
      :show-people-manage-in-offline="showPeopleManageInOffline"
      :show-people-empty-fallback="showPeopleEmptyFallback"
      :person-actions="personActions"
      :agent-actions="agentActions"
      @manage-people="managingPeople = true"
      @manage-agents="managingAgents = true"
      @person-action="onPersonAction"
      @agent-action="onAgentAction"
    />
  </aside>

  <Sheet v-else v-model:open="open">
    <SheetContent side="right" class="flex w-80 max-w-[90vw] flex-col p-0" data-room-members-panel>
      <SheetHeader class="border-b px-4 py-3">
        <SheetTitle class="font-serif text-base font-semibold">
          Members <span class="text-sm font-normal text-muted-foreground tabular-nums">({{ totalCount }})</span>
        </SheetTitle>
        <SheetDescription class="sr-only">People and agents in {{ room.name }}.</SheetDescription>
      </SheetHeader>

      <RoomMembersPanelBody
        v-model:filter="filter"
        :room="room"
        :archived="archived"
        :total-count="totalCount"
        :me="me"
        :query="query"
        :online-people="onlinePeople"
        :offline-people="offlinePeople"
        :filtered-agents="filteredAgents"
        :show-people-manage-in-online="showPeopleManageInOnline"
        :show-people-manage-in-offline="showPeopleManageInOffline"
        :show-people-empty-fallback="showPeopleEmptyFallback"
        :person-actions="personActions"
        :agent-actions="agentActions"
        @manage-people="managingPeople = true"
        @manage-agents="managingAgents = true"
        @person-action="onPersonAction"
        @agent-action="onAgentAction"
      />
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
