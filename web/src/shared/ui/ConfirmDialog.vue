<script setup lang="ts">
import { computed } from 'vue'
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
  title: string
  description: string
  confirmLabel?: string
  confirmingLabel?: string
  cancelLabel?: string
  variant?: 'destructive' | 'default'
  busy?: boolean
  confirmDisabled?: boolean
  confirmTestId?: string
}

const props = withDefaults(defineProps<Props>(), {
  confirmLabel: 'Confirm',
  confirmingLabel: 'Working…',
  cancelLabel: 'Cancel',
  variant: 'destructive',
  busy: false,
  confirmDisabled: false,
})

const emit = defineEmits<{
  confirm: []
}>()

const open = defineModel<boolean>('open', { default: false })

const dialogOpen = computed({
  get: () => open.value,
  set: (value: boolean) => {
    if (!value && props.busy) return
    open.value = value
  },
})

function onConfirm() {
  if (!props.busy && !props.confirmDisabled) emit('confirm')
}
</script>

<template>
  <AlertDialog v-model:open="dialogOpen">
    <AlertDialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-md">
      <AlertDialogHeader>
        <AlertDialogTitle>{{ title }}</AlertDialogTitle>
        <AlertDialogDescription>{{ description }}</AlertDialogDescription>
      </AlertDialogHeader>
      <form class="flex flex-col gap-4" @submit.prevent="onConfirm">
        <slot />
        <AlertDialogFooter>
          <Button
            type="button"
            variant="outline"
            class="min-h-11 sm:min-h-9"
            :disabled="busy"
            data-confirm-cancel
            @click="dialogOpen = false"
          >
            {{ cancelLabel }}
          </Button>
          <Button
            type="submit"
            :variant="variant"
            class="min-h-11 sm:min-h-9"
            :disabled="busy || confirmDisabled"
            :data-testid="confirmTestId"
            data-confirm-action
          >
            {{ busy ? confirmingLabel : confirmLabel }}
          </Button>
        </AlertDialogFooter>
      </form>
    </AlertDialogContent>
  </AlertDialog>
</template>
