<script setup lang="ts">
import { Plus } from '@lucide/vue'
import { computed } from 'vue'
import { cn } from '@/shared/lib/utils'
import type { MessageReactionGroup } from '../types'

const props = defineProps<{
  reactions?: MessageReactionGroup[] | null
  myPersonId?: string | null
  canReact?: boolean
  mine?: boolean
}>()

const emit = defineEmits<{
  toggle: [emoji: string]
  openPicker: []
}>()

const groups = computed(() =>
  (props.reactions ?? [])
    .filter((g) => g.reactors.length > 0)
    .map((g) => {
      const reactedByMe = Boolean(
        props.myPersonId && g.reactors.some((r) => r.kind === 'Person' && r.id === props.myPersonId),
      )
      const names = g.reactors.map((r) => r.name).join(', ')
      return {
        emoji: g.emoji,
        count: g.reactors.length,
        reactedByMe,
        tooltip: names ? `${names} reacted with ${g.emoji}` : g.emoji,
      }
    }),
)
</script>

<template>
  <div v-if="groups.length" data-message-reactions :class="cn('flex flex-wrap items-center gap-1 px-1', mine && 'justify-end')">
    <button
      v-for="group in groups"
      :key="group.emoji"
      type="button"
      data-reaction-pill
      :aria-pressed="group.reactedByMe"
      :title="group.tooltip"
      :disabled="!canReact"
      :class="cn(
        'inline-flex h-6 pointer-coarse:min-h-11 items-center gap-1 rounded-pill border px-2 pointer-coarse:px-3 text-xs transition-colors',
        group.reactedByMe
          ? 'border-primary/50 bg-primary/10 font-medium text-foreground'
          : 'border-border bg-muted/40 text-muted-foreground hover:bg-muted hover:text-foreground',
        !canReact && 'cursor-default opacity-80',
      )"
      @click="canReact && emit('toggle', group.emoji)"
    >
      <span class="text-sm leading-none">{{ group.emoji }}</span>
      <span class="tabular-nums">{{ group.count }}</span>
    </button>
    <button
      v-if="canReact"
      type="button"
      data-reaction-add
      aria-label="Add reaction"
      title="Add reaction"
      class="inline-flex size-6 pointer-coarse:size-11 items-center justify-center rounded-pill border border-border bg-muted/40 text-muted-foreground transition-colors hover:bg-muted hover:text-foreground"
      @click="emit('openPicker')"
    >
      <Plus class="size-3.5" />
    </button>
  </div>
</template>
