<script setup lang="ts">
import { cn } from '@/shared/lib/utils'

/** Suggestions for an @mention. The textarea keeps focus; the parent owns the keyboard. */
defineProps<{ items: { id: string; displayName: string; kind?: 'agent' | 'person' }[]; active: number }>()
const emit = defineEmits<{ pick: [index: number] }>()
</script>

<template>
  <ul role="listbox" aria-label="Mention someone" class="absolute bottom-full left-0 mb-2 min-w-56 overflow-hidden rounded-2xl border bg-popover p-1.5 text-popover-foreground shadow-lift">
    <li
      v-for="(item, i) in items"
      :key="`${item.kind ?? 'agent'}:${item.id}`"
      role="option"
      :aria-selected="i === active"
      :class="cn('flex min-h-11 cursor-pointer items-center gap-2 rounded-xl px-3 text-sm', i === active && 'bg-accent text-accent-foreground')"
      @mousedown.prevent="emit('pick', i)"
    >
      <span class="font-medium">{{ item.displayName }}</span>
      <span class="text-xs text-muted-foreground">{{ item.kind === 'person' ? 'Person' : `@${item.id}` }}</span>
    </li>
  </ul>
</template>
