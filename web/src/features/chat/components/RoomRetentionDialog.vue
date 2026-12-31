<script setup lang="ts">
import { useMutation, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, shallowRef, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Field, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { setRoomRetention } from '../api'
import { useChat } from '../store'
import type { Room } from '../types'

const props = defineProps<{ room: Room }>()
const open = defineModel<boolean>('open', { required: true })

const PRESET_OPTIONS = [
  { value: '0', label: 'Keep indefinitely (default)' },
  { value: '7', label: '7 days' },
  { value: '30', label: '30 days' },
  { value: '90', label: '90 days' },
  { value: '365', label: '1 year (365 days)' },
  { value: 'custom', label: 'Custom (1 to 3,650 days)...' },
] as const
const PRESETS = new Set([0, 7, 30, 90, 365])
const MAX_DAYS = 3650

const chat = useChat()
const queryClient = useQueryClient()
const selectId = useId()
const customInputId = useId()
const errorId = useId()

const preset = ref('0')
const customDays = ref('30')
const confirmOpen = ref(false)
const confirmCopy = shallowRef({ title: '', description: '', label: 'Confirm' })

const selectedPresetLabel = computed(() =>
  PRESET_OPTIONS.find((opt) => opt.value === preset.value)?.label ?? 'Keep indefinitely (default)',
)

const savedDays = computed(() => props.room.chatRetentionDays ?? 0)

function syncFromRoom() {
  const saved = savedDays.value
  if (PRESETS.has(saved)) {
    preset.value = String(saved)
    customDays.value = saved > 0 ? String(saved) : '30'
  } else {
    preset.value = 'custom'
    customDays.value = String(saved)
  }
  confirmOpen.value = false
}

watch(
  open,
  (isOpen) => {
    if (isOpen) syncFromRoom()
    else confirmOpen.value = false
  },
  { immediate: true },
)

const formatDays = (days: number) => (days === 1 ? '1 day' : `${days.toLocaleString('en-US')} days`)

const parsedDays = computed<number | null>(() => {
  if (preset.value !== 'custom') {
    const n = Number(preset.value)
    return Number.isInteger(n) && n >= 0 && n <= MAX_DAYS ? n : null
  }
  const raw = String(customDays.value ?? '').trim()
  if (!/^\d+$/.test(raw)) return null
  const n = Number(raw)
  return Number.isInteger(n) && n >= 1 && n <= MAX_DAYS ? n : null
})

const customError = computed(() =>
  preset.value === 'custom' && parsedDays.value === null ? 'Enter a whole number of days from 1 to 3,650.' : null,
)

const dialogDescription = computed(() =>
  props.room.kind === 'Direct'
    ? 'Set how long messages and uploaded files are kept in this direct chat before the daily sweep (03:52 UTC) deletes them.'
    : 'Set how long messages, uploaded files, and inactive threads are kept before the daily sweep (03:52 UTC) deletes them. Workspace files in /workspace are kept.',
)

const confirmTitle = computed(() => (savedDays.value === 0 ? 'Turn on automatic chat deletion?' : 'Shorten chat retention?'))
const confirmLabel = computed(() => (savedDays.value === 0 ? 'Turn on auto-delete' : 'Shorten retention'))

const confirmDescription = computed(() => {
  const next = parsedDays.value
  if (next === null || next <= 0) return ''
  const label = formatDays(next)
  const prevLabel = formatDays(savedDays.value)
  const enabling = savedDays.value === 0
  if (props.room.kind === 'Direct') {
    return enabling
      ? `Messages and uploaded files in your direct chat with ${props.room.name} older than ${label} will be permanently deleted for both of you during the next daily sweep (03:52 UTC).`
      : `Shortening retention from ${prevLabel} to ${label} will permanently delete messages and uploaded files in your direct chat with ${props.room.name} older than ${label} for both of you during the next daily sweep (03:52 UTC).`
  }
  if (props.room.kind === 'Private') {
    return enabling
      ? `Messages, uploaded files, and inactive threads with ${props.room.name} older than ${label} will be permanently deleted during the next daily sweep (03:52 UTC). Workspace files in /workspace are kept.`
      : `Shortening retention from ${prevLabel} to ${label} will permanently delete messages, uploaded files, and inactive threads with ${props.room.name} older than ${label} during the next daily sweep (03:52 UTC). Workspace files in /workspace are kept.`
  }
  return enabling
    ? `Messages, uploaded files, and inactive threads in "${props.room.name}" older than ${label} will be permanently deleted for everyone during the next daily sweep (03:52 UTC). Workspace files in /workspace are kept.`
    : `Shortening retention from ${prevLabel} to ${label} will permanently delete messages, uploaded files, and inactive threads in "${props.room.name}" older than ${label} for everyone during the next daily sweep (03:52 UTC). Workspace files in /workspace are kept.`
})

const mutation = useMutation({
  mutationFn: (days: number) => setRoomRetention(props.room.id, days),
  onSuccess: (_data, nextDays) => {
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.root() })
    void queryClient.invalidateQueries({ queryKey: keys.rooms.all() })
    void chat.loadDirectory().catch(() => {})
    confirmOpen.value = false
    open.value = false
    toast.success(nextDays === 0 ? 'Chat retention turned off.' : `Chat retention set to ${formatDays(nextDays)}.`)
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not update chat retention.'),
})

const canSave = computed(() => parsedDays.value !== null && parsedDays.value !== savedDays.value && !mutation.isPending.value)

function needsConfirm(nextDays: number): boolean {
  return (savedDays.value === 0 && nextDays > 0) || (savedDays.value > 0 && nextDays > 0 && nextDays < savedDays.value)
}

function onSubmit() {
  if (!canSave.value || parsedDays.value === null) return
  if (needsConfirm(parsedDays.value)) {
    confirmCopy.value = {
      title: confirmTitle.value,
      description: confirmDescription.value,
      label: confirmLabel.value,
    }
    confirmOpen.value = true
    return
  }
  mutation.mutate(parsedDays.value)
}

function onConfirm() {
  if (parsedDays.value === null || mutation.isPending.value) return
  mutation.mutate(parsedDays.value)
}

function onDialogOpenChange(next: boolean) {
  if (!next && !confirmOpen.value && !mutation.isPending.value) {
    open.value = false
  }
}
</script>

<template>
  <Dialog :open="open && !confirmOpen" @update:open="onDialogOpenChange">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-md" data-room-retention-dialog>
      <DialogHeader>
        <DialogTitle>Chat retention</DialogTitle>
        <DialogDescription>{{ dialogDescription }}</DialogDescription>
      </DialogHeader>
      <form class="grid gap-4" @submit.prevent="onSubmit">
        <Field>
          <FieldLabel :for="selectId">Keep messages for</FieldLabel>
          <Select v-model="preset" :disabled="mutation.isPending.value">
            <SelectTrigger :id="selectId" data-retention-preset class="w-full pointer-coarse:min-h-11">
              <SelectValue>{{ selectedPresetLabel }}</SelectValue>
            </SelectTrigger>
            <SelectContent>
              <SelectItem v-for="opt in PRESET_OPTIONS" :key="opt.value" :value="opt.value">{{ opt.label }}</SelectItem>
            </SelectContent>
          </Select>
        </Field>

        <Field v-if="preset === 'custom'">
          <FieldLabel :for="customInputId">Custom retention (days)</FieldLabel>
          <Input
            :id="customInputId"
            v-model="customDays"
            data-retention-custom-input
            type="number"
            min="1"
            max="3650"
            step="1"
            inputmode="numeric"
            :aria-invalid="customError ? 'true' : undefined"
            :aria-describedby="customError ? errorId : undefined"
            :disabled="mutation.isPending.value"
            class="pointer-coarse:min-h-11"
          />
          <p v-if="customError" :id="errorId" role="alert" data-retention-error class="text-xs font-medium text-destructive">
            {{ customError }}
          </p>
        </Field>

        <DialogFooter>
          <Button type="button" variant="outline" class="min-h-11 sm:min-h-9" :disabled="mutation.isPending.value" @click="open = false">
            Cancel
          </Button>
          <Button type="submit" data-retention-save class="min-h-11 sm:min-h-9" :disabled="!canSave">
            {{ mutation.isPending.value ? 'Saving...' : 'Save' }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>

  <ConfirmDialog
    v-model:open="confirmOpen"
    variant="destructive"
    :title="confirmCopy.title"
    :description="confirmCopy.description"
    :confirm-label="confirmCopy.label"
    confirming-label="Saving..."
    :busy="mutation.isPending.value"
    confirm-test-id="confirm-room-retention"
    @confirm="onConfirm"
  />
</template>
