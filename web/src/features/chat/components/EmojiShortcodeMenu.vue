<script setup lang="ts">
import { cn } from '@/shared/lib/utils'

/** Suggestions for a `:shortcode` emoji query. The textarea keeps focus; the parent owns the keyboard. */
defineProps<{ items: { unicode: string; label: string; shortcode: string }[]; active: number }>()
const emit = defineEmits<{ pick: [index: number] }>()
</script>

<template>
  <ul
    role="listbox"
    aria-label="Emoji suggestions"
    class="absolute bottom-full left-0 mb-2 min-w-56 overflow-hidden rounded-2xl border bg-popover p-1.5 text-popover-foreground shadow-lift"
  >
    <li
      v-for="(item, i) in items"
      :key="`${item.unicode}:${item.shortcode}`"
      role="option"
      :aria-selected="i === active"
      :class="cn('flex min-h-10 cursor-pointer items-center gap-2.5 rounded-xl px-3 text-sm', i === active && 'bg-accent text-accent-foreground')"
      @mousedown.prevent="emit('pick', i)"
    >
      <span class="text-base leading-none">{{ item.unicode }}</span>
      <span class="font-medium">:{{ item.shortcode }}:</span>
      <span class="truncate text-xs text-muted-foreground">{{ item.label }}</span>
    </li>
  </ul>
</template>
