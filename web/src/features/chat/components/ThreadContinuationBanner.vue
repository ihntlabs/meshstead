<script setup lang="ts">
import { useLocalStorage } from '@vueuse/core'
import { ArrowRight, CornerUpLeft, GitBranch, Sparkles, X } from '@lucide/vue'
import { computed } from 'vue'
import { plainTitle } from '@/shared/lib/plainTitle'
import { Button } from '@/shared/ui/button'
import type { Thread } from '../types'

const props = defineProps<{
  thread: Thread
  roomArchived: boolean
  threads: Thread[]
  continuing?: boolean
}>()

const emit = defineEmits<{
  selectThread: [threadId: string, focusMessageId?: string | null]
  continueThread: []
}>()

const dismissedThreadIds = useLocalStorage<string[]>('meshstead.chat.continue-dismissed', [])

const parentThread = computed(() =>
  props.thread.continuedFromThreadId
    ? props.threads.find((t) => t.id === props.thread.continuedFromThreadId) ?? null
    : null,
)

const childThread = computed(() =>
  props.thread.continuedToThreadId
    ? props.threads.find((t) => t.id === props.thread.continuedToThreadId) ?? null
    : null,
)

const branchedParent = computed(() =>
  props.thread.branchedFromThreadId
    ? props.threads.find((t) => t.id === props.thread.branchedFromThreadId) ?? null
    : null,
)

const showSuggestion = computed(
  () =>
    (props.thread.compactionCount ?? 0) >= 2
    && !props.thread.isMain
    && !props.thread.continuedToThreadId
    && !props.roomArchived
    && !dismissedThreadIds.value.includes(props.thread.id),
)

const hasAny = computed(() =>
  Boolean(
    props.thread.branchedFromThreadId
    || props.thread.continuedFromThreadId
    || props.thread.continuedToThreadId
    || showSuggestion.value,
  ),
)

function dismissSuggestion() {
  if (!dismissedThreadIds.value.includes(props.thread.id)) {
    dismissedThreadIds.value = [...dismissedThreadIds.value, props.thread.id]
  }
}
</script>

<template>
  <div v-if="hasAny" class="mb-4 flex flex-col gap-2">
    <div
      v-if="thread.branchedFromThreadId"
      data-branched-from-banner
      class="flex flex-wrap items-center gap-1.5 rounded-xl border border-border/70 bg-muted/50 px-3 py-2 text-xs text-muted-foreground"
    >
      <GitBranch class="size-3.5 shrink-0" aria-hidden="true" />
      <span>Branched from</span>
      <button
        v-if="branchedParent"
        type="button"
        class="inline-flex min-w-0 max-w-full items-center text-left font-medium break-words text-primary underline-offset-4 hover:underline pointer-coarse:min-h-11"
        @click="emit('selectThread', branchedParent.id, thread.branchedFromMessageId ?? null)"
      >
        {{ plainTitle(branchedParent.title) }}
      </button>
      <span v-else class="min-w-0 max-w-full font-medium break-words text-muted-foreground">
        {{ plainTitle(thread.branchedFromTitle ?? 'previous thread') }}
      </span>
    </div>

    <div
      v-if="thread.continuedFromThreadId"
      data-continued-from-banner
      class="flex flex-wrap items-center gap-1.5 rounded-xl border border-border/70 bg-muted/50 px-3 py-2 text-xs text-muted-foreground"
    >
      <CornerUpLeft class="size-3.5 shrink-0" aria-hidden="true" />
      <span>Continued from</span>
      <button
        v-if="parentThread"
        type="button"
        class="inline-flex min-w-0 max-w-full items-center text-left font-medium break-words text-primary underline-offset-4 hover:underline pointer-coarse:min-h-11"
        @click="emit('selectThread', parentThread.id)"
      >
        {{ plainTitle(parentThread.title) }}
      </button>
      <span v-else class="min-w-0 max-w-full font-medium break-words text-muted-foreground">
        {{ plainTitle(thread.continuedFromTitle ?? 'previous thread') }}
      </span>
    </div>

    <div
      v-if="thread.continuedToThreadId"
      data-continued-to-banner
      class="flex flex-wrap items-center gap-1.5 rounded-xl border border-border/70 bg-muted/50 px-3 py-2 text-xs text-muted-foreground"
    >
      <ArrowRight class="size-3.5 shrink-0" aria-hidden="true" />
      <span>Continued in</span>
      <button
        v-if="childThread"
        type="button"
        class="inline-flex min-w-0 max-w-full items-center text-left font-medium break-words text-primary underline-offset-4 hover:underline pointer-coarse:min-h-11"
        @click="emit('selectThread', childThread.id)"
      >
        {{ plainTitle(childThread.title) }}
      </button>
      <span v-else class="min-w-0 max-w-full font-medium break-words text-muted-foreground">
        {{ plainTitle(thread.continuedToTitle ?? 'continuation thread') }}
      </span>
    </div>

    <div
      v-if="showSuggestion"
      data-continue-suggestion-banner
      class="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-border/80 bg-card px-3 py-2 text-xs text-foreground shadow-xs"
    >
      <div class="flex min-w-0 flex-1 items-center gap-2 text-muted-foreground">
        <Sparkles class="size-3.5 shrink-0 text-primary" aria-hidden="true" />
        <span>Long thread — start a fresh linked thread to keep history fast.</span>
      </div>
      <div class="flex shrink-0 items-center gap-1">
        <Button
          type="button"
          size="sm"
          variant="outline"
          data-continue-thread-banner
          class="pointer-coarse:min-h-11"
          :disabled="continuing"
          @click="emit('continueThread')"
        >
          {{ continuing ? 'Continuing…' : 'Continue in new thread' }}
        </Button>
        <Button
          type="button"
          size="icon-sm"
          variant="ghost"
          data-dismiss-continue-suggestion
          aria-label="Dismiss suggestion"
          class="pointer-coarse:min-h-11 pointer-coarse:min-w-11"
          @click="dismissSuggestion"
        >
          <X class="size-3.5" />
        </Button>
      </div>
    </div>
  </div>
</template>
