<script setup lang="ts">
import { Button } from '@/shared/ui/button'
import { Input } from '@/shared/ui/input'
import type { PresenceStatus, Room } from '../types'
import RoomMemberRow, { type MemberRowAction } from './RoomMemberRow.vue'

export type PersonEntry = {
  id: string
  displayName: string
  role: 'Admin' | 'Member'
  presence: PresenceStatus
  badge: string | null
  roleLabel: string | null
}

export type AgentEntry = {
  id: string
  displayName: string
  working: boolean
  listening: boolean
  roleLabel: string | null
}

defineProps<{
  room: Room
  archived: boolean
  totalCount: number
  me: string | null
  query: string
  onlinePeople: PersonEntry[]
  offlinePeople: PersonEntry[]
  filteredAgents: AgentEntry[]
  showPeopleManageInOnline: boolean
  showPeopleManageInOffline: boolean
  showPeopleEmptyFallback: boolean
  personActions: (person: PersonEntry) => MemberRowAction[]
  agentActions: (agent: AgentEntry) => MemberRowAction[]
}>()

const emit = defineEmits<{
  managePeople: []
  manageAgents: []
  personAction: [person: PersonEntry, actionId: MemberRowAction['id']]
  agentAction: [agent: AgentEntry, actionId: MemberRowAction['id']]
}>()

const filter = defineModel<string>('filter', { required: true })
</script>

<template>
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
          class="h-5 px-1.5 text-[0.6875rem] text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:px-2.5"
          data-manage-people
          @click="emit('managePeople')"
        >
          Manage
        </Button>
        <span v-else-if="showPeopleManageInOnline && room.openToOrg" data-open-to-org-badge class="text-[0.6875rem] text-muted-foreground">
          Open to org
        </span>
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
        @action="(id) => emit('personAction', p, id)"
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
          class="h-5 px-1.5 text-[0.6875rem] text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:px-2.5"
          data-manage-people
          @click="emit('managePeople')"
        >
          Manage
        </Button>
        <span v-else-if="room.openToOrg" data-open-to-org-badge class="text-[0.6875rem] text-muted-foreground">Open to org</span>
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
          class="h-5 px-1.5 text-[0.6875rem] text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:px-2.5"
          data-manage-agents
          @click="emit('manageAgents')"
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
        @action="(id) => emit('agentAction', a, id)"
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
          class="h-5 px-1.5 text-[0.6875rem] text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:px-2.5"
          data-manage-people
          @click="emit('managePeople')"
        >
          Manage
        </Button>
        <span v-else-if="showPeopleManageInOffline && room.openToOrg" data-open-to-org-badge class="text-[0.6875rem] text-muted-foreground">
          Open to org
        </span>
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
        @action="(id) => emit('personAction', p, id)"
      />
    </section>

    <p v-if="query && !onlinePeople.length && !offlinePeople.length && !filteredAgents.length" class="px-2 py-4 text-center text-sm text-muted-foreground">
      No matching members.
    </p>
  </div>
</template>
