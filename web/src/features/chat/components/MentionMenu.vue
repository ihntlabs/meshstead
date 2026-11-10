<script setup lang="ts">
import { cn } from '@/shared/lib/utils'

/** Suggestions for an @mention. The textarea keeps focus; the parent owns the keyboard. */
defineProps<{ items: { id: string; displayName: string }[]; active: number }>()
const emit = defineEmits<{ pick: [index: number] }>()
</script>

<template>
  <ul role="listbox" aria-label="Mention an agent" class="absolute bottom-full left-0 mb-2 min-w-48 overflow-hidden rounded-lg border bg-popover p-1 text-popover-foreground shadow-md">
    <li
      v-for="(item, i) in items"
      :key="item.id"
      role="option"
      :aria-selected="i === active"
      :class="cn('flex cursor-pointer items-baseline gap-2 rounded-md px-3 py-2 text-sm', i === active && 'bg-accent text-accent-foreground')"
      @mousedown.prevent="emit('pick', i)"
    >
      <span class="font-medium">{{ item.displayName }}</span>
      <span class="text-xs text-muted-foreground">@{{ item.id }}</span>
    </li>
  </ul>
</template>
