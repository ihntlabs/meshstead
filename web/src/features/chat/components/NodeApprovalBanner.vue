<script setup lang="ts">
import { Laptop, X } from '@lucide/vue'
import type { NodeApprovalBanner } from '@/features/settings/devicesApi'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'

defineProps<{
  approvals: NodeApprovalBanner[]
  isCancelling: (callKey: string) => boolean
}>()

const emit = defineEmits<{
  cancel: [banner: NodeApprovalBanner]
}>()
</script>

<template>
  <div v-if="approvals.length" class="mb-2 flex flex-col gap-1.5" data-node-approval-banners>
    <div
      v-for="item in approvals"
      :key="item.callKey"
      role="status"
      aria-live="polite"
      data-node-approval-banner
      :data-call-key="item.callKey"
      class="flex items-center justify-between gap-2 rounded-xl border border-status-warning/40 bg-status-warning/10 px-3 py-2 text-xs text-foreground"
    >
      <div class="flex min-w-0 items-center gap-2">
        <Spinner class="size-3.5 shrink-0 text-status-warning" aria-hidden="true" />
        <Laptop class="hidden size-3.5 shrink-0 text-status-warning sm:inline-block" aria-hidden="true" />
        <div class="min-w-0">
          <p class="truncate font-medium text-status-warning">
            Waiting for local approval on {{ item.deviceName }}…
          </p>
          <p v-if="item.summary" class="truncate text-[0.72rem] text-muted-foreground">
            {{ item.summary }}
          </p>
        </div>
      </div>
      <Button
        type="button"
        variant="outline"
        size="sm"
        data-node-approval-cancel
        class="h-8 shrink-0 gap-1 px-2.5 text-xs pointer-coarse:min-h-11"
        :disabled="isCancelling(item.callKey)"
        @click="emit('cancel', item)"
      >
        <X class="size-3.5" aria-hidden="true" />
        {{ isCancelling(item.callKey) ? 'Cancelling…' : 'Cancel' }}
      </Button>
    </div>
  </div>
</template>
