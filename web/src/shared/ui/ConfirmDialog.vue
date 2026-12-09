<script setup lang="ts">
import {
  AlertDialog,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from '@/shared/ui/alert-dialog'
import { Button } from '@/shared/ui/button'

interface Props {
  open: boolean
  title: string
  description: string
  confirmLabel?: string
  confirmingLabel?: string
  cancelLabel?: string
  variant?: 'destructive' | 'default'
  busy?: boolean
  confirmTestId?: string
}

const props = withDefaults(defineProps<Props>(), {
  confirmLabel: 'Confirm',
  confirmingLabel: 'Working…',
  cancelLabel: 'Cancel',
  variant: 'destructive',
  busy: false,
})

const emit = defineEmits<{
  'update:open': [value: boolean]
  confirm: []
}>()

function onUpdateOpen(value: boolean) {
  if (!value && props.busy) return
  emit('update:open', value)
}
</script>

<template>
  <AlertDialog :open="open" @update:open="onUpdateOpen">
    <AlertDialogContent class="sm:max-w-md">
      <AlertDialogHeader>
        <AlertDialogTitle>{{ title }}</AlertDialogTitle>
        <AlertDialogDescription>{{ description }}</AlertDialogDescription>
      </AlertDialogHeader>
      <AlertDialogFooter>
        <Button
          type="button"
          variant="outline"
          class="min-h-11 sm:min-h-9"
          :disabled="busy"
          data-confirm-cancel
          @click="emit('update:open', false)"
        >
          {{ cancelLabel }}
        </Button>
        <Button
          type="button"
          :variant="variant"
          class="min-h-11 sm:min-h-9"
          :disabled="busy"
          :data-testid="confirmTestId"
          data-confirm-action
          @click="emit('confirm')"
        >
          {{ busy ? confirmingLabel : confirmLabel }}
        </Button>
      </AlertDialogFooter>
    </AlertDialogContent>
  </AlertDialog>
</template>
