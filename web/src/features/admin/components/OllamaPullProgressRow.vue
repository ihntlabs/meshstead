<script setup lang="ts">
import { computed } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { formatModelBytes, isOllamaPullActive, type OllamaModelPull } from '../ollamaApi'

const props = defineProps<{
  pull: OllamaModelPull
  cancelling: boolean
  retrying: boolean
}>()

const emit = defineEmits<{
  cancel: [pullId: string]
  retry: [model: string]
}>()

const isActive = computed(() => isOllamaPullActive(props.pull.status))
const isDeterminate = computed(() => props.pull.totalBytes > 0 && props.pull.percent !== null)
const canRetry = computed(() => props.pull.status === 'Failed' || props.pull.status === 'Cancelled')

const statusVariant = computed<'default' | 'secondary' | 'destructive' | 'outline'>(() => {
  if (props.pull.status === 'Failed') return 'destructive'
  if (props.pull.status === 'Succeeded') return 'secondary'
  if (props.pull.status === 'Cancelled') return 'outline'
  return 'default'
})

const progressWidth = computed(() => {
  if (!isDeterminate.value) return undefined
  const clamped = Math.min(100, Math.max(0, props.pull.percent!))
  return `${clamped}%`
})

const byteSummary = computed(() => {
  if (props.pull.totalBytes <= 0) return null
  const downloaded = formatModelBytes(props.pull.completedBytes)
  const total = formatModelBytes(props.pull.totalBytes)
  if (props.pull.percent !== null) {
    return `${downloaded} / ${total} · ${props.pull.percent}%`
  }
  return `${downloaded} / ${total}`
})
</script>

<template>
  <div
    :data-ollama-pull-row="pull.id"
    class="flex min-w-0 flex-col gap-2 rounded-xl border border-border bg-card px-3.5 py-3 text-sm"
  >
    <div class="flex flex-wrap items-start justify-between gap-2">
      <div class="min-w-0 flex-1 space-y-0.5">
        <div class="flex flex-wrap items-center gap-2">
          <span class="font-mono text-xs font-semibold break-all text-foreground">{{ pull.model }}</span>
          <Badge :variant="statusVariant">{{ pull.status }}</Badge>
        </div>
        <p class="text-xs break-all text-muted-foreground">
          {{ pull.phase }}
          <template v-if="pull.currentDigest">
            · <span class="font-mono">{{ pull.currentDigest.slice(0, 19) }}</span>
          </template>
        </p>
      </div>
      <div class="flex shrink-0 items-center gap-2">
        <Button
          v-if="isActive"
          type="button"
          variant="outline"
          size="sm"
          :data-cancel-pull="pull.id"
          class="pointer-coarse:min-h-11 pointer-coarse:min-w-11"
          :disabled="cancelling"
          @click="emit('cancel', pull.id)"
        >
          {{ cancelling ? 'Cancelling…' : 'Cancel' }}
        </Button>
        <Button
          v-else-if="canRetry"
          type="button"
          variant="outline"
          size="sm"
          :data-retry-pull="pull.id"
          class="pointer-coarse:min-h-11 pointer-coarse:min-w-11"
          :disabled="retrying"
          @click="emit('retry', pull.model)"
        >
          Retry
        </Button>
      </div>
    </div>

    <div
      v-if="isActive"
      role="progressbar"
      :aria-label="`Pull progress for ${pull.model}`"
      :aria-valuemin="isDeterminate ? 0 : undefined"
      :aria-valuemax="isDeterminate ? 100 : undefined"
      :aria-valuenow="isDeterminate ? pull.percent! : undefined"
      class="h-2 w-full overflow-hidden rounded-full bg-muted"
    >
      <div
        class="h-full rounded-full bg-primary transition-all duration-300"
        :class="isDeterminate ? '' : 'w-1/3 animate-pulse'"
        :style="progressWidth ? { width: progressWidth } : undefined"
      />
    </div>

    <p v-if="byteSummary" class="text-xs text-muted-foreground tabular-nums">
      {{ byteSummary }}
    </p>

    <p
      v-if="pull.error && pull.status === 'Failed'"
      role="alert"
      class="text-xs font-medium break-all text-destructive"
    >
      {{ pull.error }}
    </p>
  </div>
</template>
