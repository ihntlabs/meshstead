<script setup lang="ts">
import { computed, shallowRef, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Textarea } from '@/shared/ui/textarea'
import { CARD_COLUMNS, CARD_PRIORITIES, type AssigneeOption, type CardColumn, type CardPriority, type CreateCardInput } from '../types'

interface Props {
  open: boolean
  initialColumn: CardColumn
  assignees: AssigneeOption[]
  busy: boolean
}

interface Emits {
  'update:open': [value: boolean]
  submit: [payload: CreateCardInput]
}

const props = defineProps<Props>()
const emit = defineEmits<Emits>()

const title = shallowRef('')
const description = shallowRef('')
const column = shallowRef<CardColumn>('Backlog')
const priority = shallowRef<CardPriority>('Medium')
const labelsText = shallowRef('')
const criteriaText = shallowRef('')
const UNASSIGNED = '__unassigned__'
const selectedAssignee = shallowRef('')
const assigneeSelectValue = computed({
  get: () => selectedAssignee.value || UNASSIGNED,
  set: (v: string) => {
    selectedAssignee.value = v === UNASSIGNED ? '' : v
  },
})

watch(
  () => props.open,
  (isOpen) => {
    if (isOpen) {
      title.value = ''
      description.value = ''
      column.value = props.initialColumn
      priority.value = 'Medium'
      labelsText.value = ''
      criteriaText.value = ''
      selectedAssignee.value = ''
    }
  },
)

function onSubmit() {
  if (!title.value.trim()) return
  const labels = labelsText.value
    .split(',')
    .map((s) => s.trim())
    .filter(Boolean)
  const acceptanceCriteria = criteriaText.value
    .split('\n')
    .map((s) => s.trim())
    .filter(Boolean)

  let assigneeId: string | null = null
  let assigneeKind: 'Agent' | 'Person' | null = null
  if (selectedAssignee.value) {
    const [kind, ...rest] = selectedAssignee.value.split(':')
    assigneeKind = kind === 'Person' ? 'Person' : 'Agent'
    assigneeId = rest.join(':')
  }

  emit('submit', {
    title: title.value.trim(),
    description: description.value.trim() || undefined,
    column: column.value,
    priority: priority.value,
    labels,
    acceptanceCriteria,
    assigneeId,
    assigneeKind,
  })
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-lg">
      <DialogHeader>
        <DialogTitle>New card</DialogTitle>
        <DialogDescription>Add a task card for an agent or member.</DialogDescription>
      </DialogHeader>
      <form class="flex min-w-0 flex-col gap-3.5" @submit.prevent="onSubmit">
        <div class="flex min-w-0 flex-col gap-1.5">
          <Label for="card-title">Title</Label>
          <Input id="card-title" v-model="title" data-card-title-input maxlength="200" placeholder="Implement feature X" required />
        </div>
        <div class="flex min-w-0 flex-col gap-1.5">
          <Label for="card-description">Description</Label>
          <Textarea id="card-description" v-model="description" rows="3" class="max-h-48 resize-y" placeholder="Details, context, links..." />
        </div>
        <div class="grid grid-cols-1 gap-3 sm:grid-cols-3">
          <div class="flex flex-col gap-1.5">
            <Label for="card-column">Column</Label>
            <Select v-model="column">
              <SelectTrigger id="card-column" class="w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem v-for="col in CARD_COLUMNS" :key="col.id" :value="col.id">{{ col.label }}</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div class="flex flex-col gap-1.5">
            <Label for="card-priority">Priority</Label>
            <Select v-model="priority">
              <SelectTrigger id="card-priority" class="w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem v-for="p in CARD_PRIORITIES" :key="p" :value="p">{{ p }}</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div class="flex flex-col gap-1.5">
            <Label for="card-assignee">Assignee</Label>
            <Select v-model="assigneeSelectValue">
              <SelectTrigger id="card-assignee" class="w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem :value="UNASSIGNED">Unassigned</SelectItem>
                <SelectItem v-for="a in assignees" :key="`${a.kind}:${a.id}`" :value="`${a.kind}:${a.id}`">
                  {{ a.displayName }} ({{ a.kind }})
                </SelectItem>
              </SelectContent>
            </Select>
          </div>
        </div>
        <div class="flex flex-col gap-1.5">
          <Label for="card-labels">Labels (comma-separated)</Label>
          <Input id="card-labels" v-model="labelsText" placeholder="backend, qa, api" />
        </div>
        <div class="flex min-w-0 flex-col gap-1.5">
          <Label for="card-criteria">Acceptance criteria (one per line)</Label>
          <Textarea id="card-criteria" v-model="criteriaText" rows="3" class="max-h-40 resize-y" placeholder="Unit tests pass&#10;Reviewed by QA" />
        </div>
        <DialogFooter>
          <Button type="button" variant="outline" @click="emit('update:open', false)">Cancel</Button>
          <Button type="submit" data-create-card-submit :disabled="busy || !title.trim()">Create card</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
