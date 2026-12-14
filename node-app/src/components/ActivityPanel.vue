<script setup lang="ts">
import { Check, Copy, RefreshCw, Unplug } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { shallowRef } from 'vue'
import type { NodeDaemonStatus } from '@/lib/bridgeTypes'

defineProps<{
  status: NodeDaemonStatus | null
  version: string
  tokenStorage: string | null
  recentLogs: string[]
  busyAction: string | null
  isPaired: boolean
}>()

const emit = defineEmits<{
  reconnect: []
  unpair: []
}>()

const confirmingUnpair = shallowRef(false)
const { copy, copied } = useClipboard({ copiedDuring: 2000, legacy: true })

function copyLogs(logs: string[]) {
  void copy(logs.join('\n'))
}
</script>

<template>
  <div data-activity-panel class="space-y-4">
    <section class="space-y-3 rounded-xl border bg-card p-3.5 text-xs">
      <h2 class="font-semibold uppercase tracking-wide text-muted-foreground">Device info</h2>

      <dl class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1.5">
        <dt class="text-muted-foreground">Version</dt>
        <dd class="font-mono text-foreground">{{ version }}</dd>

        <dt class="text-muted-foreground">Credentials</dt>
        <dd class="font-mono text-foreground">{{ tokenStorage || 'Not paired' }}</dd>

        <dt v-if="status?.deviceId" class="text-muted-foreground">Device ID</dt>
        <dd v-if="status?.deviceId" class="truncate font-mono text-foreground select-text">{{ status.deviceId }}</dd>

        <dt v-if="status?.lastError" class="text-muted-foreground">Last error</dt>
        <dd v-if="status?.lastError" class="text-destructive select-text">{{ status.lastError }}</dd>
      </dl>

      <div v-if="isPaired" class="flex flex-wrap items-center gap-2 border-t pt-3">
        <button
          type="button"
          :disabled="busyAction === 'reconnect'"
          class="inline-flex cursor-pointer items-center gap-1.5 rounded-lg border bg-background px-3 py-1.5 font-medium text-foreground transition-colors hover:bg-muted disabled:opacity-50"
          @click="emit('reconnect')"
        >
          <RefreshCw class="size-3.5" aria-hidden="true" />
          Reconnect
        </button>

        <button
          v-if="!confirmingUnpair"
          type="button"
          class="inline-flex cursor-pointer items-center gap-1.5 rounded-lg border border-destructive/40 bg-background px-3 py-1.5 font-medium text-destructive transition-colors hover:bg-destructive/10"
          @click="confirmingUnpair = true"
        >
          <Unplug class="size-3.5" aria-hidden="true" />
          Unpair device
        </button>

        <div v-else class="flex items-center gap-1.5">
          <button
            type="button"
            :disabled="busyAction === 'unpair'"
            class="cursor-pointer rounded-lg bg-destructive px-2.5 py-1.5 font-semibold text-destructive-foreground hover:opacity-90 disabled:opacity-50"
            @click="confirmingUnpair = false; emit('unpair')"
          >
            Confirm unpair
          </button>
          <button
            type="button"
            class="cursor-pointer rounded-lg border bg-background px-2.5 py-1.5 font-medium text-foreground hover:bg-muted"
            @click="confirmingUnpair = false"
          >
            Cancel
          </button>
        </div>
      </div>
    </section>

    <section class="space-y-2 rounded-xl border bg-card p-3.5">
      <div class="flex items-center justify-between gap-2">
        <h2 class="text-xs font-semibold uppercase tracking-wide text-muted-foreground">Activity log</h2>
        <button
          v-if="recentLogs.length > 0"
          type="button"
          class="inline-flex cursor-pointer items-center gap-1 rounded border bg-background px-2 py-1 text-xs font-medium text-foreground hover:bg-muted"
          @click="copyLogs(recentLogs)"
        >
          <Check v-if="copied" class="size-3" aria-hidden="true" />
          <Copy v-else class="size-3" aria-hidden="true" />
          {{ copied ? 'Copied' : 'Copy' }}
        </button>
      </div>

      <div
        v-if="recentLogs.length === 0"
        class="rounded-lg bg-muted/60 px-3 py-3 text-xs text-muted-foreground"
      >
        No activity yet.
      </div>

      <pre
        v-else
        class="max-h-56 overflow-auto rounded-lg border bg-background p-2.5 font-mono text-[11px] leading-relaxed text-foreground select-text"
      ><code>{{ recentLogs.join('\n') }}</code></pre>
    </section>
  </div>
</template>
