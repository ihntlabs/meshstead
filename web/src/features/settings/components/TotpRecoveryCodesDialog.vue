<script setup lang="ts">
import { Check, Copy, Download } from '@lucide/vue'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { RECOVERY_CODES_WARNING } from '../useTotpSettings'

defineProps<{
  open: boolean
  codes: string[] | null
  copied: boolean
}>()

const emit = defineEmits<{
  'update:open': [value: boolean]
  copy: []
  download: []
}>()
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent
      data-totp-recovery-dialog
      class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-md"
    >
      <DialogHeader>
        <DialogTitle>Save your recovery codes</DialogTitle>
        <DialogDescription>{{ RECOVERY_CODES_WARNING }}</DialogDescription>
      </DialogHeader>

      <div v-if="codes?.length" class="flex flex-col gap-4">
        <ul
          class="grid grid-cols-2 gap-2 rounded-xl border border-border bg-muted/40 p-3.5"
          aria-label="Recovery codes"
        >
          <li
            v-for="item in codes"
            :key="item"
            data-recovery-code
            class="select-all rounded-lg bg-card px-2.5 py-1.5 text-center font-mono text-sm font-medium text-foreground tabular-nums"
          >
            {{ item }}
          </li>
        </ul>

        <div class="flex flex-wrap gap-2">
          <Button
            type="button"
            variant="outline"
            class="min-h-11 flex-1 sm:min-h-9"
            data-recovery-copy
            @click="emit('copy')"
          >
            <Check v-if="copied" data-icon="inline-start" aria-hidden="true" />
            <Copy v-else data-icon="inline-start" aria-hidden="true" />
            {{ copied ? 'Copied' : 'Copy codes' }}
          </Button>
          <Button
            type="button"
            variant="outline"
            class="min-h-11 flex-1 sm:min-h-9"
            data-recovery-download
            @click="emit('download')"
          >
            <Download data-icon="inline-start" aria-hidden="true" />
            Download .txt
          </Button>
        </div>
      </div>

      <DialogFooter>
        <Button
          type="button"
          class="min-h-11 sm:min-h-9"
          data-recovery-done
          @click="emit('update:open', false)"
        >
          Done
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
