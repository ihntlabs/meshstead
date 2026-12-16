<script setup lang="ts">
import { computed, shallowRef, useId, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import type { AssigneeOption, BoardRoomOption, BoardSummary, UpdateBoardSettingsInput } from '../types'

interface Props {
  open: boolean
  board: BoardSummary | null
  assignees: AssigneeOption[]
  sharedRooms?: BoardRoomOption[]
  busy: boolean
}

interface Emits {
  'update:open': [value: boolean]
  submit: [payload: UpdateBoardSettingsInput]
}

const props = defineProps<Props>()
const emit = defineEmits<Emits>()

const NONE_SENTINEL = '__none__'
const uid = useId()

const autoDispatch = shallowRef(true)
const reviewerAgentId = shallowRef('')
const coordinatorAgentId = shallowRef('')
const workflowRoomId = shallowRef('')
const maxConcurrentDispatches = shallowRef(2)
const maxHandoffsPerCard = shallowRef(6)
const denyAndCarryOn = shallowRef(false)
const allowCodeShip = shallowRef(false)

const reviewerSelectValue = computed({
  get: () => reviewerAgentId.value || NONE_SENTINEL,
  set: (v: string) => {
    reviewerAgentId.value = v === NONE_SENTINEL ? '' : v
  },
})

const coordinatorSelectValue = computed({
  get: () => coordinatorAgentId.value || NONE_SENTINEL,
  set: (v: string) => {
    coordinatorAgentId.value = v === NONE_SENTINEL ? '' : v
  },
})

const workflowRoomSelectValue = computed({
  get: () => workflowRoomId.value || NONE_SENTINEL,
  set: (v: string) => {
    workflowRoomId.value = v === NONE_SENTINEL ? '' : v
  },
})

const agentOptions = computed(() => props.assignees.filter((a) => a.kind === 'Agent'))

watch(
  () => [props.open, props.board] as const,
  ([isOpen, board]) => {
    if (!isOpen || !board) return
    autoDispatch.value = board.settings.autoDispatch
    reviewerAgentId.value = board.settings.reviewerAgentId ?? ''
    coordinatorAgentId.value = board.settings.coordinatorAgentId ?? ''
    workflowRoomId.value = board.settings.workflowRoomId ?? ''
    maxConcurrentDispatches.value = board.settings.maxConcurrentDispatches
    maxHandoffsPerCard.value = board.settings.maxHandoffsPerCard
    denyAndCarryOn.value = board.settings.denyAndCarryOn
    allowCodeShip.value = Boolean(board.settings.allowCodeShip)
  },
  { immediate: true },
)

function onSubmit() {
  emit('submit', {
    autoDispatch: autoDispatch.value,
    reviewerAgentId: reviewerAgentId.value || null,
    coordinatorAgentId: coordinatorAgentId.value || null,
    workflowRoomId: workflowRoomId.value || null,
    maxConcurrentDispatches: Math.min(10, Math.max(1, Number(maxConcurrentDispatches.value) || 2)),
    maxHandoffsPerCard: Math.min(20, Math.max(1, Number(maxHandoffsPerCard.value) || 6)),
    denyAndCarryOn: denyAndCarryOn.value,
    allowCodeShip: allowCodeShip.value,
  })
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-lg">
      <DialogHeader>
        <DialogTitle>Board workflow settings</DialogTitle>
        <DialogDescription>
          Configure autonomous card dispatch, optional QA handoffs, and safety limits for {{ board?.name }}.
        </DialogDescription>
      </DialogHeader>

      <form class="flex flex-col gap-4" @submit.prevent="onSubmit">
        <label :for="`${uid}-auto-dispatch`" class="flex cursor-pointer items-start gap-3 rounded-xl border bg-muted/25 p-3 text-sm">
          <Checkbox
            :id="`${uid}-auto-dispatch`"
            :model-value="autoDispatch"
            data-auto-dispatch-toggle
            class="mt-0.5 size-4"
            @update:model-value="(v) => { autoDispatch = v === true }"
          />
          <span>
            <span class="block font-medium">Auto-dispatch Ready cards</span>
            <span class="text-xs text-muted-foreground">
              Automatically start an agent turn when an agent-assigned card enters Ready.
            </span>
          </span>
        </label>

        <div class="grid grid-cols-1 gap-3 sm:grid-cols-2">
          <div class="flex flex-col gap-1.5">
            <Label for="settings-reviewer">QA reviewer agent (In Review)</Label>
            <Select v-model="reviewerSelectValue">
              <SelectTrigger id="settings-reviewer" data-reviewer-select class="h-9 w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem :value="NONE_SENTINEL">None (human review)</SelectItem>
                <SelectItem v-for="a in agentOptions" :key="a.id" :value="a.id">{{ a.displayName }}</SelectItem>
              </SelectContent>
            </Select>
          </div>

          <div class="flex flex-col gap-1.5">
            <Label for="settings-coordinator">Coordinator agent (optional)</Label>
            <Select v-model="coordinatorSelectValue">
              <SelectTrigger id="settings-coordinator" data-coordinator-select class="h-9 w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem :value="NONE_SENTINEL">None</SelectItem>
                <SelectItem v-for="a in agentOptions" :key="a.id" :value="a.id">{{ a.displayName }}</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <p class="text-xs text-muted-foreground sm:col-span-2">
            QA reviewer runs automatically on In Review cards inside the builder's pinned workspace. Coordinator triages unassigned Ready cards.
          </p>
        </div>

        <div v-if="!board?.roomId && (sharedRooms?.length ?? 0) > 0" class="flex flex-col gap-1.5">
          <Label for="settings-workflow-room">Workflow room (shared card threads)</Label>
          <Select v-model="workflowRoomSelectValue">
            <SelectTrigger id="settings-workflow-room" data-workflow-room-select class="h-9 w-full">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem :value="NONE_SENTINEL">Auto (assignee DM / board room)</SelectItem>
              <SelectItem v-for="room in sharedRooms" :key="room.id" :value="room.id">Room: {{ room.name }}</SelectItem>
            </SelectContent>
          </Select>
          <p class="text-xs text-muted-foreground">
            Route all card dispatches and multi-agent handoffs into one shared room thread so history stays together.
          </p>
        </div>

        <div class="grid grid-cols-1 gap-3 sm:grid-cols-2">
          <div class="flex flex-col gap-1.5">
            <Label for="settings-concurrency">Max concurrent dispatches (1–10)</Label>
            <Input
              id="settings-concurrency"
              v-model.number="maxConcurrentDispatches"
              type="number"
              min="1"
              max="10"
              data-max-concurrent
            />
          </div>

          <div class="flex flex-col gap-1.5">
            <Label for="settings-handoffs">Max handoffs per card (1–20)</Label>
            <Input
              id="settings-handoffs"
              v-model.number="maxHandoffsPerCard"
              type="number"
              min="1"
              max="20"
              data-max-handoffs
            />
          </div>
        </div>

        <label :for="`${uid}-deny-carry-on`" class="flex cursor-pointer items-start gap-3 rounded-xl border bg-muted/25 p-3 text-sm">
          <Checkbox
            :id="`${uid}-deny-carry-on`"
            :model-value="denyAndCarryOn"
            data-deny-carry-on
            class="mt-0.5 size-4"
            @update:model-value="(v) => { denyAndCarryOn = v === true }"
          />
          <span>
            <span class="block font-medium">Deny and continue for high-risk approvals</span>
            <span class="text-xs text-muted-foreground">
              Automatically deny risky tool calls during autonomous board runs and let the agent continue safely.
            </span>
          </span>
        </label>

        <label :for="`${uid}-allow-code-ship`" class="flex cursor-pointer items-start gap-3 rounded-xl border bg-muted/25 p-3 text-sm">
          <Checkbox
            :id="`${uid}-allow-code-ship`"
            :model-value="allowCodeShip"
            data-allow-code-ship
            class="mt-0.5 size-4"
            @update:model-value="(v) => { allowCodeShip = v === true }"
          />
          <span>
            <span class="block font-medium">Allow unattended code-ship</span>
            <span class="text-xs text-muted-foreground">
              Permit autonomous board runs to push protected/default branches, merge PRs, create releases, or make repo-write API calls.
            </span>
          </span>
        </label>

        <DialogFooter>
          <Button type="button" variant="outline" @click="emit('update:open', false)">Cancel</Button>
          <Button type="submit" data-save-board-settings :disabled="busy">Save settings</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
