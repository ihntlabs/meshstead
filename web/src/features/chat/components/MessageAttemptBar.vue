<script setup lang="ts">
import { ChevronLeft, ChevronRight } from '@lucide/vue'
import { computed } from 'vue'
import { Button } from '@/shared/ui/button'
import type { MessageAttempt } from '../types'

const props = defineProps<{
  attempts: MessageAttempt[]
  activeMessageId: string
  superseded?: boolean
}>()

const emit = defineEmits<{
  select: [messageId: string]
}>()

const activeIndex = computed(() => {
  const idx = props.attempts.findIndex((a) => a.messageId === props.activeMessageId)
  return idx >= 0 ? idx : Math.max(0, props.attempts.length - 1)
})

const canPrev = computed(() => props.attempts.length > 1 && activeIndex.value > 0)
const canNext = computed(() => props.attempts.length > 1 && activeIndex.value < props.attempts.length - 1)

function goPrev() {
  if (!canPrev.value) return
  const target = props.attempts[activeIndex.value - 1]
  if (target) emit('select', target.messageId)
}

function goNext() {
  if (!canNext.value) return
  const target = props.attempts[activeIndex.value + 1]
  if (target) emit('select', target.messageId)
}
</script>

<template>
  <div
    v-if="attempts.length > 1 || superseded"
    data-attempt-bar
    class="flex flex-wrap items-center gap-1 px-1 text-xs text-muted-foreground"
  >
    <template v-if="attempts.length > 1">
      <Button
        type="button"
        variant="ghost"
        size="sm"
        data-attempt-prev
        class="h-6 w-6 px-0 text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:min-w-11"
        aria-label="Previous attempt"
        :disabled="!canPrev"
        @click="goPrev"
      >
        <ChevronLeft class="size-3.5" />
      </Button>
      <span data-attempt-counter class="px-0.5 tabular-nums">
        {{ activeIndex + 1 }} / {{ attempts.length }}
      </span>
      <Button
        type="button"
        variant="ghost"
        size="sm"
        data-attempt-next
        class="h-6 w-6 px-0 text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:min-w-11"
        aria-label="Next attempt"
        :disabled="!canNext"
        @click="goNext"
      >
        <ChevronRight class="size-3.5" />
      </Button>
    </template>
    <span
      v-if="superseded"
      data-attempt-superseded
      class="rounded-pill border border-border/70 bg-muted/50 px-2 py-0.5 text-[11px] text-muted-foreground"
    >
      {{ attempts.length > 1 ? 'Earlier attempt' : 'Previous reply' }}
    </span>
  </div>
</template>
