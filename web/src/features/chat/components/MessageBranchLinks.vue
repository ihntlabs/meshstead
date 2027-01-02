<script setup lang="ts">
import { GitBranch } from '@lucide/vue'
import { computed } from 'vue'
import { plainTitle } from '@/shared/lib/plainTitle'
import type { Thread, ThreadBranchLink } from '../types'

const props = defineProps<{
  branches: ThreadBranchLink[]
  threads?: Thread[]
}>()

const emit = defineEmits<{
  selectThread: [threadId: string]
}>()

const resolved = computed(() =>
  props.branches.map((branch) => {
    const live = props.threads?.find((t) => t.id === branch.threadId)
    return {
      threadId: branch.threadId,
      title: plainTitle(live?.title ?? branch.title),
    }
  }),
)
</script>

<template>
  <div v-if="resolved.length" data-message-branches class="flex flex-wrap items-center gap-1.5 px-1 pt-0.5">
    <button
      v-for="branch in resolved"
      :key="branch.threadId"
      type="button"
      data-message-branch-link
      class="inline-flex min-h-6 max-w-full items-center gap-1 rounded-pill border border-border/70 bg-muted/50 px-2.5 py-0.5 text-xs text-muted-foreground transition-colors hover:bg-accent hover:text-foreground pointer-coarse:min-h-11"
      @click="emit('selectThread', branch.threadId)"
    >
      <GitBranch class="size-3 shrink-0" aria-hidden="true" />
      <span class="truncate">{{ branch.title }}</span>
    </button>
  </div>
</template>
