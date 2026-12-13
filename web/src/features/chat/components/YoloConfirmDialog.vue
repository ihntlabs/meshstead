<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import YoloCoveragePopover from './YoloCoveragePopover.vue'

const props = withDefaults(
  defineProps<{
    open: boolean
    busy?: boolean
    shared?: boolean
    initialDurationMinutes?: number
  }>(),
  {
    busy: false,
    shared: false,
    initialDurationMinutes: 480,
  },
)

const emit = defineEmits<{ confirm: [durationMinutes: number]; cancel: [] }>()

const durationMinutes = ref(props.initialDurationMinutes)

watch(
  () => [props.open, props.initialDurationMinutes] as const,
  ([isOpen, initial]) => {
    if (isOpen) durationMinutes.value = initial
  },
)

const durationLabel = computed(() => (durationMinutes.value === 60 ? '1 hour' : '8 hours'))
</script>

<template>
  <Dialog :open="open" @update:open="(v) => { if (!v) emit('cancel') }">
    <DialogContent class="max-w-[calc(100vw-2rem)] sm:max-w-md" :show-close-button="false">
      <DialogHeader>
        <DialogTitle>Enable auto-approve for {{ durationLabel }}?</DialogTitle>
        <DialogDescription>
          {{
            shared
              ? 'Your own @mention turns in this shared room will automatically approve eligible workspace, trusted MCP, list, knowledge, and draft actions.'
              : 'Your turns in this thread will automatically approve eligible workspace, trusted MCP, list, knowledge, calendar/mail draft, and plain schedule actions.'
          }}
          High-risk hardlines, untrusted MCP servers, sending emails, irreversible deletes, and org admin changes still require approval.
        </DialogDescription>
      </DialogHeader>
      <div class="flex flex-col gap-3">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <div class="flex items-center gap-1.5" role="group" aria-label="Auto-approve duration">
            <Button
              type="button"
              size="sm"
              data-yolo-preset="60"
              :variant="durationMinutes === 60 ? 'default' : 'outline'"
              class="min-h-9 px-3 text-xs"
              :disabled="busy"
              @click="durationMinutes = 60"
            >
              1h
            </Button>
            <Button
              type="button"
              size="sm"
              data-yolo-preset="480"
              :variant="durationMinutes === 480 ? 'default' : 'outline'"
              class="min-h-9 px-3 text-xs"
              :disabled="busy"
              @click="durationMinutes = 480"
            >
              8h
            </Button>
          </div>
          <YoloCoveragePopover :shared="shared" />
        </div>
      </div>
      <DialogFooter>
        <Button type="button" variant="outline" :disabled="busy" @click="emit('cancel')">Cancel</Button>
        <Button type="button" :disabled="busy" @click="emit('confirm', durationMinutes)">Enable auto-approve</Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
