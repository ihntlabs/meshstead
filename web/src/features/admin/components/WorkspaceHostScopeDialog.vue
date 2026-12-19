<script setup lang="ts">
import { useQuery } from '@tanstack/vue-query'
import { computed, shallowRef, useId, watch } from 'vue'
import type {
  WorkspaceHostRoomScopeMode,
  WorkspaceHostScopeInput,
  WorkspaceHostScopeView,
} from '@/features/admin/workspaceHostsApi'
import { listBoards } from '@/features/boards/api'
import { listRooms } from '@/features/chat/api'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/shared/ui/dialog'
import { Label } from '@/shared/ui/label'
import { RadioGroup, RadioGroupItem } from '@/shared/ui/radio-group'

const props = defineProps<{
  host: { id: string; name: string; scope: WorkspaceHostScopeView } | null
  saving: boolean
  description?: string
}>()

const emit = defineEmits<{
  save: [deviceId: string, scope: WorkspaceHostScopeInput]
}>()

const open = defineModel<boolean>('open', { default: false })

const selectedRoomsId = useId()
const allRoomsId = useId()
const scheduledJobsId = useId()
const subagentsId = useId()

const roomScope = shallowRef<WorkspaceHostRoomScopeMode>('SelectedRooms')
const allowedRoomIds = shallowRef<string[]>([])
const allowedBoardIds = shallowRef<string[]>([])
const allowScheduledJobs = shallowRef(false)
const allowSubagents = shallowRef(true)

const roomsQuery = useQuery({
  queryKey: keys.rooms.all(),
  queryFn: listRooms,
  enabled: computed(() => open.value),
})

const boardsQuery = useQuery({
  queryKey: keys.boards.list(),
  queryFn: listBoards,
  enabled: computed(() => open.value),
})

const sharedRooms = computed(() =>
  (roomsQuery.data.value ?? []).filter((r) => !r.archivedAt && r.kind === 'Shared'),
)

const orgBoards = computed(() => boardsQuery.data.value?.boards ?? [])

watch(
  () => [open.value, props.host] as const,
  ([isOpen, host]) => {
    if (!isOpen || !host) return
    roomScope.value = host.scope.roomScope
    allowedRoomIds.value = [...host.scope.allowedRoomIds]
    allowedBoardIds.value = [...host.scope.allowedBoardIds]
    allowScheduledJobs.value = host.scope.allowScheduledJobs
    allowSubagents.value = host.scope.allowSubagents
  },
  { immediate: true },
)

function toggleId(list: string[], id: string, checked: boolean | 'indeterminate'): string[] {
  const on = checked === true
  if (on) return list.includes(id) ? list : [...list, id]
  return list.filter((item) => item !== id)
}

function submit() {
  if (!props.host || props.saving) return
  emit('save', props.host.id, {
    roomScope: roomScope.value,
    allowedRoomIds: roomScope.value === 'SelectedRooms' ? allowedRoomIds.value : [],
    allowedBoardIds: allowedBoardIds.value,
    allowScheduledJobs: allowScheduledJobs.value,
    allowSubagents: allowSubagents.value,
  })
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-lg">
      <DialogHeader>
        <DialogTitle>Scope — {{ host?.name }}</DialogTitle>
        <DialogDescription>
          {{ description ?? 'Control which shared rooms, boards, scheduled jobs, and subagents may run on this host.' }}
        </DialogDescription>
      </DialogHeader>

      <div class="space-y-4 py-1">
        <div class="space-y-2">
          <Label>Room access</Label>
          <RadioGroup
            :model-value="roomScope"
            class="gap-2"
            aria-label="Workspace host room access"
            @update:model-value="(v) => { roomScope = v as WorkspaceHostRoomScopeMode }"
          >
            <label :for="selectedRoomsId" class="flex cursor-pointer items-start gap-2.5 rounded-lg border border-border px-3 py-2.5 pointer-coarse:min-h-11">
              <RadioGroupItem :id="selectedRoomsId" value="SelectedRooms" data-scope-selected-rooms class="mt-0.5" />
              <div class="min-w-0">
                <p class="text-sm font-medium text-foreground">Selected rooms</p>
                <p class="text-xs text-muted-foreground">Safest default. Only explicitly checked shared rooms can bind this host.</p>
              </div>
            </label>
            <label :for="allRoomsId" class="flex cursor-pointer items-start gap-2.5 rounded-lg border border-border px-3 py-2.5 pointer-coarse:min-h-11">
              <RadioGroupItem :id="allRoomsId" value="AllOrgRooms" data-scope-all-rooms class="mt-0.5" />
              <div class="min-w-0">
                <p class="text-sm font-medium text-foreground">All organization rooms</p>
                <p class="text-xs text-muted-foreground">Any shared room in this organization may use this host.</p>
              </div>
            </label>
          </RadioGroup>

          <div
            v-if="roomScope === 'SelectedRooms'"
            data-scope-rooms-list
            class="mt-2 max-h-40 space-y-1 overflow-y-auto rounded-lg border border-border p-2"
          >
            <p v-if="roomsQuery.isPending.value" class="px-2 py-1 text-xs text-muted-foreground">Loading rooms…</p>
            <p v-else-if="sharedRooms.length === 0" class="px-2 py-1 text-xs text-muted-foreground">No shared rooms found.</p>
            <label
              v-for="room in sharedRooms"
              :key="room.id"
              class="flex cursor-pointer items-center gap-2 rounded-md px-2 py-1.5 text-sm hover:bg-muted pointer-coarse:min-h-11"
            >
              <Checkbox
                :data-scope-room-checkbox="room.id"
                :model-value="allowedRoomIds.includes(room.id)"
                @update:model-value="(v) => { allowedRoomIds = toggleId(allowedRoomIds, room.id, v) }"
              />
              <span class="min-w-0 truncate">{{ room.name }}</span>
            </label>
          </div>
        </div>

        <div v-if="orgBoards.length > 0" class="space-y-2 border-t border-border pt-3">
          <Label>Allowed boards</Label>
          <div class="max-h-32 space-y-1 overflow-y-auto rounded-lg border border-border p-2">
            <label
              v-for="board in orgBoards"
              :key="board.id"
              class="flex cursor-pointer items-center gap-2 rounded-md px-2 py-1.5 text-sm hover:bg-muted pointer-coarse:min-h-11"
            >
              <Checkbox
                :data-scope-board-checkbox="board.id"
                :model-value="allowedBoardIds.includes(board.id)"
                @update:model-value="(v) => { allowedBoardIds = toggleId(allowedBoardIds, board.id, v) }"
              />
              <span class="min-w-0 truncate">{{ board.name }}</span>
            </label>
          </div>
        </div>

        <div class="space-y-2 border-t border-border pt-3">
          <div class="flex items-center justify-between gap-3">
            <Label :for="scheduledJobsId" class="text-sm font-normal text-foreground">Allow scheduled jobs</Label>
            <Button
              :id="scheduledJobsId"
              type="button"
              role="switch"
              :aria-checked="allowScheduledJobs"
              data-scope-scheduled-jobs
              size="sm"
              :variant="allowScheduledJobs ? 'secondary' : 'outline'"
              class="min-h-9 shrink-0 pointer-coarse:min-h-11"
              @click="allowScheduledJobs = !allowScheduledJobs"
            >
              {{ allowScheduledJobs ? 'On' : 'Off' }}
            </Button>
          </div>
          <div class="flex items-center justify-between gap-3">
            <Label :for="subagentsId" class="text-sm font-normal text-foreground">Allow subagents</Label>
            <Button
              :id="subagentsId"
              type="button"
              role="switch"
              :aria-checked="allowSubagents"
              data-scope-subagents
              size="sm"
              :variant="allowSubagents ? 'secondary' : 'outline'"
              class="min-h-9 shrink-0 pointer-coarse:min-h-11"
              @click="allowSubagents = !allowSubagents"
            >
              {{ allowSubagents ? 'On' : 'Off' }}
            </Button>
          </div>
        </div>
      </div>

      <DialogFooter>
        <Button type="button" variant="outline" class="pointer-coarse:min-h-11" @click="open = false">Cancel</Button>
        <Button type="button" data-save-workspace-host-scope class="pointer-coarse:min-h-11" :disabled="saving" @click="submit">
          {{ saving ? 'Saving…' : 'Save scope' }}
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
