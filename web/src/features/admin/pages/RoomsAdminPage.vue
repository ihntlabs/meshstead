<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import type { Room } from '@/features/chat/types'
import { createRoom as createSharedRoom } from '@/features/chat/api'
import RoomMenu from '@/features/chat/components/RoomMenu.vue'
import { useChat } from '@/features/chat/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardAction, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Field, FieldGroup, FieldLabel, FieldLegend, FieldSet } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { listAgents, listSharedRooms, listPeople } from '../api'
import AdminPage from '../components/AdminPage.vue'
import RoomChats from '../components/RoomChats.vue'
import { listGroups } from '../groupsApi'

const queryClient = useQueryClient()

// The server's answer. When a refetch fails, the stale list stays and the error line above it says why.
const roomsQuery = useQuery({ queryKey: keys.rooms.all(), queryFn: listSharedRooms })
const peopleQuery = useQuery({ queryKey: keys.people.all(), queryFn: listPeople })
const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const groupsQuery = useQuery({ queryKey: keys.groups.all(), queryFn: listGroups })
const rooms = computed(() => (roomsQuery.data.value ?? []).filter((r) => r.kind !== 'Direct'))
const people = computed(() => peopleQuery.data.value ?? [])
const agents = computed(() => agentsQuery.data.value ?? [])
const groups = computed(() => groupsQuery.data.value ?? [])
const NO_GROUP = '__none__'
const draft = ref({ name: '', openToOrg: false, groupId: '', openToGroup: false, people: [] as string[], agents: [] as string[] })
const selectedGroupValue = computed({
  get: () => draft.value.groupId || NO_GROUP,
  set: (value: string) => {
    draft.value.groupId = value === NO_GROUP ? '' : value
    if (!draft.value.groupId) draft.value.openToGroup = false
  },
})
const chat = useChat()

const groupName = (id: string) => groups.value.find((g) => g.id === id)?.name ?? id
const agentName = (id: string) => agents.value.find((a) => a.id === id)?.displayName ?? id

/** Who looks after a room, in words: only someone in the room can, so an owner who has left it is no one. */
function ownerName(room: Room) {
  if (!room.owner || !room.people.includes(room.owner)) return 'None'
  return people.value.find((p) => p.id === room.owner)?.displayName ?? 'Unknown'
}

function toggle(list: string[], id: string, on: boolean | 'indeterminate') {
  const i = list.indexOf(id)
  if (on === true && i < 0) list.push(id)
  if (on !== true && i >= 0) list.splice(i, 1)
}

// A new room changes what the room list and the chat's directory of rooms show, so both are refetched.
const createRoom = useMutation({
  mutationFn: () => {
    const selectedGroupId = !draft.value.openToOrg && draft.value.groupId ? draft.value.groupId : null
    const autoGroup = selectedGroupId !== null && draft.value.openToGroup
    return createSharedRoom(
      draft.value.name.trim(),
      draft.value.openToOrg || autoGroup ? [] : draft.value.people,
      draft.value.agents,
      draft.value.openToOrg,
      selectedGroupId,
      autoGroup,
    )
  },
  onSuccess: () => {
    const name = draft.value.name.trim()
    void queryClient.invalidateQueries({ queryKey: keys.rooms.root() })
    void chat.loadDirectory()
    toast.success(`${name} created.`)
    draft.value = { name: '', openToOrg: false, groupId: '', openToGroup: false, people: [], agents: [] }
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not create room.'),
})

function create() {
  createRoom.mutate()
}

const error = computed(() => {
  if (createRoom.error.value) return createRoom.error.value instanceof ApiError ? createRoom.error.value.message : 'Could not create room.'
  const failed = [roomsQuery, peopleQuery, agentsQuery].find((q) => q.error.value)
  return failed ? (failed.error.value instanceof ApiError ? failed.error.value.message : 'Could not load rooms.') : null
})
</script>

<template>
  <AdminPage title="Rooms" description="Shared rooms for members and agents.">
    <!-- Outside the chain below, so a message can never hide the form or the rooms next to it. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>
    <Card>
      <CardHeader>
        <CardTitle>New room</CardTitle>
        <CardDescription>Members and assigned agents can read all threads in this room.</CardDescription>
      </CardHeader>
      <CardContent>
        <form @submit.prevent="create">
          <FieldGroup>
            <Field>
              <FieldLabel for="room-name">Name</FieldLabel>
              <Input id="room-name" v-model="draft.name" placeholder="Engineering" maxlength="100" required />
            </Field>
            <label class="flex min-h-12 cursor-pointer items-center gap-3 rounded-xl border bg-card px-3.5 py-2.5 font-semibold transition-colors hover:bg-muted/60 has-[[data-state=checked]]:border-primary/40 has-[[data-state=checked]]:bg-primary/[0.06]">
              <Checkbox :model-value="draft.openToOrg" @update:model-value="(v) => { draft.openToOrg = v === true; if (draft.openToOrg) { draft.groupId = ''; draft.openToGroup = false } }" />
              <span class="min-w-0 flex-1">
                <span class="block">Everyone in organization</span>
                <span class="block text-xs font-normal text-muted-foreground">Automatically includes current and future members</span>
              </span>
            </label>
            <div v-if="!draft.openToOrg && groups.length > 0" class="grid gap-2">
              <Field>
                <FieldLabel for="room-group-select">Group (optional)</FieldLabel>
                <Select v-model="selectedGroupValue">
                  <SelectTrigger id="room-group-select" data-room-group-select class="w-full">
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem :value="NO_GROUP">None (select members manually)</SelectItem>
                    <SelectItem v-for="g in groups" :key="g.id" :value="g.id">{{ g.name }}</SelectItem>
                  </SelectContent>
                </Select>
              </Field>
              <label v-if="draft.groupId" class="flex min-h-12 cursor-pointer items-center gap-3 rounded-xl border bg-card px-3.5 py-2.5 font-semibold transition-colors hover:bg-muted/60 has-[[data-state=checked]]:border-primary/40 has-[[data-state=checked]]:bg-primary/[0.06]">
                <Checkbox :model-value="draft.openToGroup" @update:model-value="(v) => (draft.openToGroup = v === true)" />
                <span class="min-w-0 flex-1">
                  <span class="block">Open to everyone in this group</span>
                  <span class="block text-xs font-normal text-muted-foreground">Automatically keeps room membership synced with the group</span>
                </span>
              </label>
            </div>
            <FieldSet v-if="!draft.openToOrg && !(draft.groupId && draft.openToGroup)">
              <FieldLegend variant="label">Members</FieldLegend>
              <div class="grid gap-2 sm:grid-cols-2">
                <label v-for="p in people" :key="p.id" class="flex min-h-12 cursor-pointer items-center gap-3 rounded-xl border bg-card px-3.5 py-2.5 font-semibold transition-colors hover:bg-muted/60 has-[[data-state=checked]]:border-primary/40 has-[[data-state=checked]]:bg-primary/[0.06]">
                  <Checkbox :model-value="draft.people.includes(p.id)" @update:model-value="(v) => toggle(draft.people, p.id, v)" />
                  {{ p.displayName }}
                </label>
              </div>
            </FieldSet>
            <FieldSet>
              <FieldLegend variant="label">Agents</FieldLegend>
              <div class="grid gap-2 sm:grid-cols-2">
                <label v-for="a in agents" :key="a.id" class="flex min-h-12 cursor-pointer items-center gap-3 rounded-xl border bg-card px-3.5 py-2.5 font-semibold transition-colors hover:bg-muted/60 has-[[data-state=checked]]:border-primary/40 has-[[data-state=checked]]:bg-primary/[0.06]">
                  <Checkbox :model-value="draft.agents.includes(a.id)" @update:model-value="(v) => toggle(draft.agents, a.id, v)" />
                  {{ a.displayName }}
                </label>
              </div>
            </FieldSet>
            <Button type="submit" size="lg" class="self-start" :disabled="!draft.name.trim()">Create room</Button>
          </FieldGroup>
        </form>
      </CardContent>
    </Card>

    <section v-if="rooms.length" class="flex flex-col gap-4">
      <h2 class="font-serif text-xl font-semibold tracking-[-0.01em]">Rooms</h2>
      <Card v-for="room in rooms" :key="room.id" :data-room="room.id">
        <CardHeader>
          <CardTitle class="flex flex-wrap items-center gap-2">
            <span class="min-w-0 break-words">{{ room.name }}</span>
            <Badge v-if="room.openToOrg" data-open-to-org variant="outline">Everyone in organization</Badge>
            <Badge v-if="room.allowMemberYolo === false" data-yolo-disabled variant="outline">Auto-approve off</Badge>
            <Badge v-if="room.groupId" data-room-group variant="outline">
              {{ groupName(room.groupId) }}{{ room.openToGroup ? ' (all members)' : '' }}
            </Badge>
            <Badge v-if="room.archivedAt" data-archived variant="secondary">Archived</Badge>
          </CardTitle>
          <CardDescription data-owner>Owner: {{ ownerName(room) }}</CardDescription>
          <!-- Every action works without opening the room; the page reads its own list again after each one. -->
          <CardAction><RoomMenu :room="room" /></CardAction>
        </CardHeader>
        <CardContent class="flex flex-col gap-4">
          <div v-if="room.agents.length" class="flex flex-wrap gap-1.5" data-room-agents>
            <Badge v-for="agentId in room.agents" :key="agentId" variant="secondary">{{ agentName(agentId) }}</Badge>
          </div>
          <RoomChats :room="room" />
        </CardContent>
      </Card>
    </section>
  </AdminPage>
</template>
