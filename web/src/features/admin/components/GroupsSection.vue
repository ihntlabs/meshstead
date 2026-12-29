<script setup lang="ts">
import { MessageSquarePlus, Pencil, Plus, Trash2, Users } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import NewRoomDialog from '@/features/chat/components/NewRoomDialog.vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Field, FieldDescription, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import { listPeople } from '../api'
import { createGroup, deleteGroup, listGroups, type OrgGroup, updateGroup } from '../groupsApi'

const queryClient = useQueryClient()

const groupsQuery = useQuery({ queryKey: keys.groups.all(), queryFn: listGroups })
const peopleQuery = useQuery({ queryKey: keys.people.all(), queryFn: listPeople })

const groups = computed(() => groupsQuery.data.value ?? [])
const people = computed(() => peopleQuery.data.value ?? [])
const peopleById = computed(() => new Map(people.value.map((p) => [p.id, p])))
const selectableMembers = computed(() =>
  people.value.filter((p) => (!p.disabledAt && !p.erasedAt) || formMembers.value.includes(p.id)),
)
const selectableManagers = computed(() =>
  people.value.filter((p) => (!p.disabledAt && !p.erasedAt) || formManagers.value.includes(p.id)),
)

const loading = computed(() => groupsQuery.isPending.value)
const loadError = computed(() => {
  const e = groupsQuery.error.value
  return e ? (e instanceof ApiError ? e.message : 'Could not load groups.') : null
})

// Form state (null = closed, 'new' = creating, or OrgGroup.id = editing)
const editingId = ref<string | 'new' | null>(null)
const formName = ref('')
const formDescription = ref('')
const formExternalClaim = ref('')
const formMembers = ref<string[]>([])
const formManagers = ref<string[]>([])
const confirmingDelete = ref<OrgGroup | null>(null)
const creatingRoomForGroup = ref<OrgGroup | null>(null)

function openCreate() {
  editingId.value = 'new'
  formName.value = ''
  formDescription.value = ''
  formExternalClaim.value = ''
  formMembers.value = []
  formManagers.value = []
  saveMutation.reset()
}

function openEdit(group: OrgGroup) {
  editingId.value = group.id
  formName.value = group.name
  formDescription.value = group.description
  formExternalClaim.value = group.externalClaim ?? ''
  formMembers.value = [...group.members]
  formManagers.value = [...group.managers]
  saveMutation.reset()
}

function closeForm() {
  editingId.value = null
  saveMutation.reset()
}

function toggleId(list: string[], id: string) {
  const idx = list.indexOf(id)
  if (idx >= 0) list.splice(idx, 1)
  else list.push(id)
}

const saveMutation = useMutation({
  mutationFn: async () => {
    const payload = {
      name: formName.value.trim(),
      description: formDescription.value.trim(),
      members: formMembers.value,
      managers: formManagers.value,
      externalClaim: formExternalClaim.value.trim() || null,
    }
    if (editingId.value === 'new') {
      return createGroup(payload)
    }
    return updateGroup(editingId.value!, payload)
  },
  onSuccess: async (saved) => {
    toast.success(editingId.value === 'new' ? `${saved.name} created.` : `${saved.name} updated.`)
    editingId.value = null
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: keys.groups.all() }),
      queryClient.invalidateQueries({ queryKey: keys.rooms.all() }),
      queryClient.invalidateQueries({ queryKey: keys.agents.all() }),
    ])
  },
  onError: (e) => {
    toast.error(e instanceof ApiError ? e.message : 'Could not save group.')
  },
})

const deleteMutation = useMutation({
  mutationFn: (groupId: string) => deleteGroup(groupId),
  onSuccess: async () => {
    const name = confirmingDelete.value?.name ?? 'Group'
    confirmingDelete.value = null
    toast.success(`${name} deleted.`)
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: keys.groups.all() }),
      queryClient.invalidateQueries({ queryKey: keys.agents.all() }),
      queryClient.invalidateQueries({ queryKey: keys.rooms.all() }),
    ])
  },
  onError: (e) => {
    toast.error(e instanceof ApiError ? e.message : 'Could not delete group.')
  },
})

const confirmDeleteOpen = computed({
  get: () => confirmingDelete.value !== null,
  set: (value: boolean) => {
    if (!value && !deleteMutation.isPending.value) confirmingDelete.value = null
  },
})

function memberNamesPreview(ids: string[]) {
  if (ids.length === 0) return 'No members'
  const names = ids.map((id) => peopleById.value.get(id)?.displayName ?? 'Unknown').slice(0, 4)
  return ids.length > 4 ? `${names.join(', ')} +${ids.length - 4} more` : names.join(', ')
}
</script>

<template>
  <div class="grid gap-4">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h2 class="text-lg font-semibold">Groups</h2>
        <p class="text-sm text-muted-foreground">Organize members into groups to scope rooms, agent access, knowledge collections, and OIDC group sync.</p>
      </div>
      <Button v-if="editingId === null" data-new-group @click="openCreate">
        <Plus data-icon="inline-start" />
        New group
      </Button>
    </div>

    <p v-if="loadError" role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ loadError }}
    </p>

    <Card v-if="editingId !== null" data-group-form>
      <CardHeader>
        <CardTitle>{{ editingId === 'new' ? 'Create group' : 'Edit group' }}</CardTitle>
        <CardDescription>Assign members, designate group managers, and optionally map an OIDC group claim.</CardDescription>
      </CardHeader>
      <CardContent>
        <form class="grid gap-4" @submit.prevent="formName.trim() && !saveMutation.isPending.value && saveMutation.mutate()">
          <div class="grid gap-4 sm:grid-cols-2">
            <Field>
              <FieldLabel for="group-name">Name</FieldLabel>
              <Input id="group-name" v-model="formName" maxlength="100" required placeholder="Engineering" />
            </Field>
            <Field>
              <FieldLabel for="group-claim">OIDC group claim (optional)</FieldLabel>
              <Input
                id="group-claim"
                v-model="formExternalClaim"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                maxlength="200"
                placeholder="eng-team"
              />
              <FieldDescription>Matches the OIDC <code class="text-xs">groups</code> claim (case-insensitive) on sign-in.</FieldDescription>
            </Field>
          </div>
          <Field>
            <FieldLabel for="group-description">Description</FieldLabel>
            <Input id="group-description" v-model="formDescription" maxlength="500" placeholder="Core product engineering team" />
          </Field>

          <div class="grid gap-4 sm:grid-cols-2">
            <fieldset class="grid gap-2">
              <legend class="text-sm font-semibold">Members ({{ formMembers.length }})</legend>
              <div class="grid max-h-48 gap-1.5 overflow-y-auto rounded-xl border p-2.5">
                <p v-if="selectableMembers.length === 0" class="text-xs text-muted-foreground">No people in organization yet.</p>
                <label
                  v-for="p in selectableMembers"
                  :key="p.id"
                  class="flex cursor-pointer items-center gap-2.5 rounded-lg px-2 py-1.5 text-sm hover:bg-muted/60"
                >
                  <Checkbox
                    :model-value="formMembers.includes(p.id)"
                    @update:model-value="() => toggleId(formMembers, p.id)"
                  />
                  <span class="min-w-0 flex-1 truncate">{{ p.displayName }}</span>
                </label>
              </div>
            </fieldset>

            <fieldset class="grid gap-2">
              <legend class="text-sm font-semibold">Group managers ({{ formManagers.length }})</legend>
              <div class="grid max-h-48 gap-1.5 overflow-y-auto rounded-xl border p-2.5">
                <p v-if="selectableManagers.length === 0" class="text-xs text-muted-foreground">No people in organization yet.</p>
                <label
                  v-for="p in selectableManagers"
                  :key="p.id"
                  class="flex cursor-pointer items-center gap-2.5 rounded-lg px-2 py-1.5 text-sm hover:bg-muted/60"
                >
                  <Checkbox
                    :model-value="formManagers.includes(p.id)"
                    @update:model-value="() => toggleId(formManagers, p.id)"
                  />
                  <span class="min-w-0 flex-1 truncate">{{ p.displayName }}</span>
                </label>
              </div>
              <p class="text-xs text-muted-foreground">Managers can update group name, description, and members.</p>
            </fieldset>
          </div>

          <div class="flex flex-wrap justify-end gap-2">
            <Button type="button" variant="outline" :disabled="saveMutation.isPending.value" @click="closeForm">Cancel</Button>
            <Button type="submit" data-save-group :disabled="!formName.trim() || saveMutation.isPending.value">
              {{ saveMutation.isPending.value ? 'Saving…' : editingId === 'new' ? 'Create group' : 'Save changes' }}
            </Button>
          </div>
        </form>
      </CardContent>
    </Card>

    <div v-if="loading" class="grid gap-3">
      <Skeleton v-for="n in 2" :key="n" class="h-24 rounded-2xl" />
    </div>

    <Card v-else-if="groups.length === 0 && editingId === null" data-groups-empty>
      <CardContent class="flex flex-col items-center gap-2 py-10 text-center">
        <Users class="size-8 text-muted-foreground/60" />
        <p class="font-semibold">No groups yet</p>
        <p class="max-w-sm text-sm text-muted-foreground">Create a group to scope shared rooms, agent access, and knowledge collections to specific teams.</p>
      </CardContent>
    </Card>

    <div v-else class="grid gap-3">
      <Card v-for="group in groups" :key="group.id" :data-group-card="group.slug">
        <CardContent class="flex flex-wrap items-start justify-between gap-4 pt-5">
          <div class="min-w-0 flex-1 space-y-1">
            <div class="flex flex-wrap items-center gap-2">
              <span class="font-semibold">{{ group.name }}</span>
              <span class="rounded-md bg-muted px-2 py-0.5 font-mono text-xs text-muted-foreground">{{ group.slug }}</span>
              <span v-if="group.externalClaim" class="rounded-md border px-2 py-0.5 text-xs text-muted-foreground">
                OIDC: {{ group.externalClaim }}
              </span>
            </div>
            <p v-if="group.description" class="text-sm text-muted-foreground">{{ group.description }}</p>
            <p class="text-xs text-muted-foreground">
              {{ group.members.length }} {{ group.members.length === 1 ? 'member' : 'members' }}
              <span v-if="group.members.length > 0">({{ memberNamesPreview(group.members) }})</span>
              · {{ group.managers.length }} {{ group.managers.length === 1 ? 'manager' : 'managers' }}
            </p>
          </div>
          <div class="flex items-center gap-1.5">
            <Button type="button" variant="outline" size="sm" :data-create-group-room="group.slug" @click="creatingRoomForGroup = group">
              <MessageSquarePlus data-icon="inline-start" />
              Create room
            </Button>
            <Button type="button" variant="outline" size="sm" :data-edit-group="group.slug" @click="openEdit(group)">
              <Pencil data-icon="inline-start" />
              Edit
            </Button>
            <Button type="button" variant="ghost" size="sm" class="text-destructive hover:bg-destructive/10 hover:text-destructive" :data-delete-group="group.slug" @click="confirmingDelete = group">
              <Trash2 data-icon="inline-start" />
              Delete
            </Button>
          </div>
        </CardContent>
      </Card>
    </div>

    <ConfirmDialog
      v-model:open="confirmDeleteOpen"
      :title="`Delete ${confirmingDelete?.name ?? 'group'}?`"
      description="This removes the group and unbinds it from any agents or rooms. People and rooms themselves are kept."
      confirm-label="Delete group"
      confirming-label="Deleting…"
      variant="destructive"
      :busy="deleteMutation.isPending.value"
      confirm-test-id="confirm-delete-group"
      @confirm="confirmingDelete && deleteMutation.mutate(confirmingDelete.id)"
    />

    <NewRoomDialog
      v-if="creatingRoomForGroup"
      :initial-group-id="creatingRoomForGroup.id"
      :initial-open-to-group="true"
      @created="creatingRoomForGroup = null"
      @cancel="creatingRoomForGroup = null"
    />
  </div>
</template>
