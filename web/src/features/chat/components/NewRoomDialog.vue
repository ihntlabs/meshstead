<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, useId } from 'vue'
import { toast } from 'vue-sonner'
import { listGroups } from '@/features/admin/groupsApi'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { createRoom } from '../api'
import { useChat } from '../store'

/**
 * Starting a shared room: a name, who is in it and which agents. The server adds the person starting it as the room's owner,
 * so they are not a choice here. It is shown while it is mounted; once the room exists the parent is told its id.
 */
const props = withDefaults(defineProps<{
  initialGroupId?: string
  initialOpenToGroup?: boolean
}>(), {
  initialGroupId: '',
  initialOpenToGroup: false,
})
const emit = defineEmits<{ created: [roomId: string]; cancel: [] }>()
const chat = useChat()
const session = useSession()
const queryClient = useQueryClient()

const NO_GROUP = '__none__'
const groupSelectId = useId()
const name = ref('')
const openToOrg = ref(false)
const groupId = ref<string>(props.initialGroupId)
const openToGroup = ref(props.initialGroupId ? props.initialOpenToGroup : false)
const groupSelectValue = computed({
  get: () => groupId.value || NO_GROUP,
  set: (v: string) => {
    groupId.value = v === NO_GROUP ? '' : v
    if (!groupId.value) openToGroup.value = false
  },
})
const picked = ref<string[]>([])
const pickedAgents = ref<string[]>([])
const others = computed(() => chat.people.filter((p) => p.id !== session.me?.personId && !p.disabledAt && !p.erasedAt))
const groupsQuery = useQuery({ queryKey: keys.groups.all(), queryFn: listGroups })
const groups = computed(() => groupsQuery.data.value ?? [])

function toggle(list: string[], id: string, on: boolean | 'indeterminate') {
  const i = list.indexOf(id)
  if (on === true && i < 0) list.push(id)
  if (on !== true && i >= 0) list.splice(i, 1)
}

const create = useMutation({
  mutationFn: () => {
    const selectedGroupId = !openToOrg.value && groupId.value ? groupId.value : null
    const autoGroup = selectedGroupId !== null && openToGroup.value
    return createRoom(
      name.value.trim(),
      openToOrg.value || autoGroup ? [] : picked.value,
      pickedAgents.value,
      openToOrg.value,
      selectedGroupId,
      autoGroup,
    )
  },
  onSuccess: async ({ roomId }) => {
    toast.success(`${name.value.trim()} created.`)
    void queryClient.invalidateQueries({ queryKey: keys.rooms.all() })
    // The directory is asked for first, since the new room opens from it. That is a request, not a guarantee: a read that a
    // newer one has superseded returns without applying, and a failed one is dropped; the room is then found by the next read.
    await chat.loadDirectory().catch(() => {})
    emit('created', roomId)
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The room was not created.'),
})

const optionClass =
  'flex min-h-12 cursor-pointer items-center gap-3 rounded-xl border bg-card px-3.5 py-2.5 font-semibold transition-colors hover:bg-muted/60 has-[[data-state=checked]]:border-primary/40 has-[[data-state=checked]]:bg-primary/[0.06]'
</script>

<template>
  <Dialog :open="true" @update:open="(open) => { if (!open) emit('cancel') }">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-md" :show-close-button="false">
      <form class="grid gap-4" @submit.prevent="name.trim() && !create.isPending.value && create.mutate()">
        <DialogHeader>
          <DialogTitle>New room</DialogTitle>
          <DialogDescription>Members and assigned agents can read all threads in this room.</DialogDescription>
        </DialogHeader>
        <label class="flex flex-col gap-1.5 text-sm font-semibold">
          Name
          <Input v-model="name" type="text" maxlength="100" autocomplete="off" placeholder="Engineering" />
        </label>
        <label :class="optionClass">
          <Checkbox :model-value="openToOrg" @update:model-value="(v) => { openToOrg = v === true; if (openToOrg) { groupId = ''; openToGroup = false } }" />
          <span class="min-w-0 flex-1">
            <span class="block">Everyone in organization</span>
            <span class="block text-xs font-normal text-muted-foreground">Automatically includes current and future members</span>
          </span>
        </label>
        <div v-if="!openToOrg && groups.length > 0" class="grid gap-2">
          <div class="flex flex-col gap-1.5">
            <Label :for="groupSelectId" class="text-sm font-semibold">Group (optional)</Label>
            <Select v-model="groupSelectValue">
              <SelectTrigger :id="groupSelectId" class="w-full rounded-xl">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem :value="NO_GROUP">None (select members manually)</SelectItem>
                <SelectItem v-for="g in groups" :key="g.id" :value="g.id">{{ g.name }}</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <label v-if="groupId" :class="optionClass">
            <Checkbox :model-value="openToGroup" @update:model-value="(v) => (openToGroup = v === true)" />
            <span class="min-w-0 flex-1">
              <span class="block">Open to everyone in this group</span>
              <span class="block text-xs font-normal text-muted-foreground">Automatically keeps room membership synced with the group</span>
            </span>
          </label>
        </div>
        <fieldset v-if="!openToOrg && !(groupId && openToGroup) && others.length" class="grid gap-2">
          <legend class="pb-1 text-sm font-semibold">People</legend>
          <div class="grid max-h-[24dvh] gap-2 overflow-y-auto">
            <label v-for="p in others" :key="p.id" :class="optionClass">
              <Checkbox :model-value="picked.includes(p.id)" @update:model-value="(v) => toggle(picked, p.id, v)" />
              <span class="min-w-0 break-words">{{ p.displayName }}</span>
            </label>
          </div>
        </fieldset>
        <fieldset v-if="chat.agents.length" class="grid gap-2">
          <legend class="pb-1 text-sm font-semibold">Agents</legend>
          <div class="grid max-h-[24dvh] gap-2 overflow-y-auto">
            <label v-for="a in chat.agents" :key="a.id" :class="optionClass">
              <Checkbox :model-value="pickedAgents.includes(a.id)" @update:model-value="(v) => toggle(pickedAgents, a.id, v)" />
              <span class="min-w-0 break-words">{{ a.displayName }}</span>
            </label>
          </div>
        </fieldset>
        <DialogFooter>
          <Button type="button" variant="outline" @click="emit('cancel')">Cancel</Button>
          <Button type="submit" :disabled="!name.trim() || create.isPending.value">Create room</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
