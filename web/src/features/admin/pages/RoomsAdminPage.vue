<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { toast } from 'vue-sonner'
import type { AgentSummary, PersonSummary, Room } from '@/features/chat/types'
import { useChat } from '@/features/chat/store'
import { ApiError } from '@/shared/api/client'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Field, FieldGroup, FieldLabel, FieldLegend, FieldSet } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { createSharedRoom, listAgents, listSharedRooms, listPeople, setRoomPeople } from '../api'
import AdminPage from '../components/AdminPage.vue'

const rooms = ref<Room[]>([])
const people = ref<PersonSummary[]>([])
const agents = ref<AgentSummary[]>([])
const draft = ref({ name: '', people: [] as string[], agents: [] as string[] })
const members = ref<Record<string, string[]>>({})
const chat = useChat()

async function reload() {
  ;[rooms.value, people.value, agents.value] = await Promise.all([listSharedRooms(), listPeople(), listAgents()])
  members.value = Object.fromEntries(rooms.value.map((r) => [r.id, [...r.people]]))
}
onMounted(reload)

function toggle(list: string[], id: string, on: boolean | 'indeterminate') {
  const i = list.indexOf(id)
  if (on === true && i < 0) list.push(id)
  if (on !== true && i >= 0) list.splice(i, 1)
}

async function create() {
  try {
    const d = draft.value
    await createSharedRoom(d.name.trim(), d.people, d.agents)
    toast.success(`${d.name.trim()} created.`)
    draft.value = { name: '', people: [], agents: [] }
    await reload()
    void chat.loadDirectory()
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'The room was not created.')
  }
}

async function saveMembers(room: Room) {
  try {
    await setRoomPeople(room.id, members.value[room.id] ?? [])
    toast.success(`${room.name} updated. Anyone removed can no longer see it.`)
    await reload()
    void chat.loadDirectory()
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'The room was not updated.')
  }
}
</script>

<template>
  <AdminPage title="Shared rooms" description="Rooms where several people talk with an agent together.">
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

    <section v-if="rooms.length" class="flex flex-col gap-4">
      <h2 class="font-serif text-xl font-semibold tracking-[-0.01em]">Rooms</h2>
      <Card v-for="room in rooms" :key="room.id">
        <CardHeader>
          <CardTitle>{{ room.name }}</CardTitle>
          <CardDescription>Removing someone takes away their access to this room's history right away.</CardDescription>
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
          <Button variant="outline" size="lg" class="self-start" @click="saveMembers(room)">Save people</Button>
        </CardContent>
      </Card>
    </section>
  </AdminPage>
</template>
