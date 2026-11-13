<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import type { Room } from '@/features/chat/types'
import { createRoom as createSharedRoom, setRoomPeople } from '@/features/chat/api'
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
import { nouns } from '@/shared/nouns'
import { getRoomSettings, listAgents, listSharedRooms, listPeople, saveRoomSettings } from '../api'
import AdminPage from '../components/AdminPage.vue'
import RoomChats from '../components/RoomChats.vue'

const queryClient = useQueryClient()

// The server's answer. When a refetch fails, the stale list stays and the error line above it says why.
const roomsQuery = useQuery({ queryKey: keys.rooms.all(), queryFn: listSharedRooms })
const peopleQuery = useQuery({ queryKey: keys.people.all(), queryFn: listPeople })
const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const settingsQuery = useQuery({ queryKey: keys.rooms.settings(), queryFn: getRoomSettings })
const rooms = computed(() => roomsQuery.data.value ?? [])
const people = computed(() => peopleQuery.data.value ?? [])
const agents = computed(() => agentsQuery.data.value ?? [])
const draft = ref({ name: '', people: [] as string[], agents: [] as string[] })
// What the admin has checked for each room, until it is saved. Rebuilt from the server's answer each time it arrives.
const members = ref<Record<string, string[]>>({})
watch(
  () => roomsQuery.data.value,
  (list) => {
    if (list) members.value = Object.fromEntries(list.map((r) => [r.id, [...r.people]]))
  },
  { immediate: true },
)
const chat = useChat()

/** Who looks after a room, in words: only someone in the room can, so an owner who has left it is no one. */
function ownerName(room: Room) {
  if (!room.owner || !room.people.includes(room.owner)) return 'No one in the room'
  return people.value.find((p) => p.id === room.owner)?.displayName ?? 'Someone'
}

function toggle(list: string[], id: string, on: boolean | 'indeterminate') {
  const i = list.indexOf(id)
  if (on === true && i < 0) list.push(id)
  if (on !== true && i >= 0) list.splice(i, 1)
}

// Both mutations change what the room list and the chat's directory of rooms show, so both are refetched.
const createRoom = useMutation({
  mutationFn: () => createSharedRoom(draft.value.name.trim(), draft.value.people, draft.value.agents),
  onSuccess: () => {
    const name = draft.value.name.trim()
    void queryClient.invalidateQueries({ queryKey: keys.rooms.root() })
    void chat.loadDirectory()
    toast.success(`${name} created.`)
    draft.value = { name: '', people: [], agents: [] }
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The room was not created.'),
})

function create() {
  createRoom.mutate()
}
const saveMembers = useMutation({
  mutationFn: (room: Room) => setRoomPeople(room.id, members.value[room.id] ?? []),
  onSuccess: (_result, room) => {
    void queryClient.invalidateQueries({ queryKey: keys.rooms.root() })
    void chat.loadDirectory()
    toast.success(`${room.name} updated. Anyone removed can no longer see it.`)
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The room was not updated.'),
})

// Saved as soon as it is changed; the box shows the server's answer, so a failed save puts it back.
const saveSettings = useMutation({
  mutationFn: (guestsSeeEarlierFiles: boolean) => saveRoomSettings({ guestsSeeEarlierFiles }),
  onSuccess: () => {
    void queryClient.invalidateQueries({ queryKey: keys.rooms.settings() })
    toast.success('Saved.')
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The setting was not saved.'),
})
const guestsSeeEarlierFiles = computed(() => settingsQuery.data.value?.guestsSeeEarlierFiles ?? false)
const guestFilesSentence = `Guests who join a ${nouns.sharedRoom} later can see files shared there before they joined.`

const error = computed(() => {
  if (createRoom.error.value) return createRoom.error.value instanceof ApiError ? createRoom.error.value.message : 'The room was not created.'
  if (saveMembers.error.value) return saveMembers.error.value instanceof ApiError ? saveMembers.error.value.message : 'The room was not updated.'
  if (saveSettings.error.value) return saveSettings.error.value instanceof ApiError ? saveSettings.error.value.message : 'The setting was not saved.'
  const failed = [roomsQuery, peopleQuery, agentsQuery, settingsQuery].find((q) => q.error.value)
  return failed ? (failed.error.value instanceof ApiError ? failed.error.value.message : 'It could not be loaded.') : null
})
</script>

<template>
  <AdminPage title="Shared rooms" description="Rooms where several people talk with an agent together.">
    <!-- Outside the chain below, so a message can never hide the form or the rooms next to it. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>
    <Card>
      <CardHeader>
        <CardTitle>New shared room</CardTitle>
        <CardDescription>Everyone in it can see its conversations, and so can its agent.</CardDescription>
      </CardHeader>
      <CardContent>
        <form @submit.prevent="create">
          <FieldGroup>
            <Field>
              <FieldLabel for="room-name">Name</FieldLabel>
              <Input id="room-name" v-model="draft.name" placeholder="Family" maxlength="100" required />
            </Field>
            <FieldSet>
              <FieldLegend variant="label">People</FieldLegend>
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

    <Card v-if="settingsQuery.data.value" data-room-settings>
      <CardHeader>
        <CardTitle>Guests and earlier files</CardTitle>
      </CardHeader>
      <CardContent>
        <label class="flex min-h-12 cursor-pointer items-center gap-3 rounded-xl border bg-card px-3.5 py-2.5 font-semibold transition-colors hover:bg-muted/60 has-[[data-state=checked]]:border-primary/40 has-[[data-state=checked]]:bg-primary/[0.06]">
          <Checkbox
            :model-value="guestsSeeEarlierFiles"
            :disabled="saveSettings.isPending.value"
            @update:model-value="(v) => saveSettings.mutate(v === true)"
          />
          {{ guestFilesSentence }}
        </label>
      </CardContent>
    </Card>

    <section v-if="rooms.length" class="flex flex-col gap-4">
      <h2 class="font-serif text-xl font-semibold tracking-[-0.01em]">Rooms</h2>
      <Card v-for="room in rooms" :key="room.id" :data-room="room.id">
        <CardHeader>
          <CardTitle class="flex flex-wrap items-center gap-2">
            <span class="min-w-0 break-words">{{ room.name }}</span>
            <Badge v-if="room.archivedAt" data-archived variant="secondary">Archived</Badge>
          </CardTitle>
          <CardDescription>
            <span data-owner>Owner: {{ ownerName(room) }}</span>
            <span class="block">Removing someone takes away their access to this room's history right away.</span>
          </CardDescription>
          <!-- Every action works without opening the room; the page reads its own list again after each one. -->
          <CardAction><RoomMenu :room="room" /></CardAction>
        </CardHeader>
        <CardContent class="flex flex-col gap-4">
          <div class="grid gap-2 sm:grid-cols-2">
            <label v-for="p in people" :key="p.id" class="flex min-h-12 cursor-pointer items-center gap-3 rounded-xl border bg-card px-3.5 py-2.5 font-semibold transition-colors hover:bg-muted/60 has-[[data-state=checked]]:border-primary/40 has-[[data-state=checked]]:bg-primary/[0.06]">
              <Checkbox
                :model-value="members[room.id]?.includes(p.id)"
                @update:model-value="(v) => toggle(members[room.id]!, p.id, v)"
              />
              {{ p.displayName }}
            </label>
          </div>
          <Button variant="outline" size="lg" class="self-start" @click="saveMembers.mutate(room)">Save people</Button>
          <RoomChats :room="room" :people="people" />
        </CardContent>
      </Card>
    </section>
  </AdminPage>
</template>
