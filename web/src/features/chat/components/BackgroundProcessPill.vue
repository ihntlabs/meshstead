<script setup lang="ts">
import { Ban, CheckCircle2, ChevronRight, Square, Terminal } from '@lucide/vue'
import { computed, shallowRef } from 'vue'
import { clockTime } from '@/shared/lib/time'
import { Button } from '@/shared/ui/button'
import type { BackgroundProcessActivity } from '../types'

const props = defineProps<{ process: BackgroundProcessActivity; stopping?: boolean }>()
const emit = defineEmits<{ stop: [processId: string] }>()

const expanded = shallowRef(false)

const isWatching = computed(() => props.process.status === 'watching')
const label = computed(() => props.process.name?.trim() || props.process.processId)

const statusText = computed(() => {
  if (isWatching.value) return 'Running'
  if (props.process.status === 'cancelled') return 'Cancelled'
  if (props.process.exitCode !== null && props.process.exitCode !== undefined) {
    return `Exit ${props.process.exitCode}`
  }
  return 'Completed'
})

const failed = computed(
  () => props.process.status === 'completed' && props.process.exitCode !== null && props.process.exitCode !== 0,
)
</script>

<template>
  <div
    data-process-pill
    :data-process-status="process.status"
    class="inline-flex max-w-full flex-col items-start gap-1.5"
  >
    <button
      type="button"
      data-process-toggle
      :aria-expanded="expanded"
      :class="[
        'inline-flex max-w-full items-center gap-2 rounded-pill border px-3 py-1 text-xs font-medium transition-colors outline-none focus-visible:ring-3 focus-visible:ring-ring/50',
        isWatching
          ? 'border-primary/35 bg-primary/10 text-foreground hover:bg-primary/15'
          : failed
            ? 'border-destructive/35 bg-destructive/10 text-destructive hover:bg-destructive/15'
            : 'border-border bg-card text-card-foreground hover:bg-muted/60',
      ]"
      @click="expanded = !expanded"
    >
      <span v-if="isWatching" class="process-dot shrink-0" aria-hidden="true" />
      <Ban v-else-if="process.status === 'cancelled'" class="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
      <CheckCircle2
        v-else
        :class="['size-3.5 shrink-0', failed ? 'text-destructive' : 'text-emerald-600 dark:text-emerald-400']"
        aria-hidden="true"
      />
      <Terminal class="size-3 shrink-0 text-muted-foreground" aria-hidden="true" />
      <span class="truncate">{{ label }}</span>
      <span class="shrink-0 text-[0.7rem] text-muted-foreground tabular-nums">{{ statusText }}</span>
      <ChevronRight
        :class="['size-3.5 shrink-0 text-muted-foreground transition-transform', expanded && 'rotate-90']"
        aria-hidden="true"
      />
    </button>

    <div
      v-if="expanded"
      data-process-details
      class="w-full max-w-md rounded-xl border border-border bg-card px-3 py-2.5 text-xs text-card-foreground shadow-soft"
    >
      <div class="flex flex-wrap items-center justify-between gap-2 text-muted-foreground">
        <code class="font-mono text-[0.7rem] text-foreground">{{ process.processId }}</code>
        <span class="tabular-nums">
          {{ process.agentName }} · {{ clockTime(process.completedAt ?? process.startedAt) }}
        </span>
      </div>
      <p
        v-if="process.commandSummary"
        class="mt-1.5 rounded-lg bg-muted/60 px-2.5 py-1.5 font-mono text-[0.7rem] break-all text-foreground"
      >
        {{ process.commandSummary }}
      </p>
      <div class="mt-1.5 flex flex-wrap items-center justify-between gap-2 text-muted-foreground tabular-nums">
        <div class="flex flex-wrap gap-x-3 gap-y-1">
          <span>Status: {{ statusText }}</span>
          <span v-if="process.pollCount > 0">Polls: {{ process.pollCount }}</span>
        </div>
        <Button
          v-if="isWatching"
          type="button"
          variant="ghost"
          size="sm"
          data-stop-process
          class="h-6 px-2 text-xs text-muted-foreground hover:text-destructive"
          :disabled="stopping"
          @click="emit('stop', process.processId)"
        >
          <Square class="size-3 fill-current" />
          Stop
        </Button>
      </div>
    </div>
  </div>
</template>

<style scoped>
.process-dot {
  width: 0.45rem;
  height: 0.45rem;
  border-radius: 50%;
  background: var(--primary);
  box-shadow: 0 0 0 0 color-mix(in oklab, var(--primary) 50%, transparent);
  animation: process-pulse 2s ease-out infinite;
}
@keyframes process-pulse {
  0% { box-shadow: 0 0 0 0 color-mix(in oklab, var(--primary) 45%, transparent); }
  70%, 100% { box-shadow: 0 0 0 6px transparent; }
}
</style>
