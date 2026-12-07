<script setup lang="ts">
import { cn } from '@/shared/lib/utils'

export type SlashCommand = { command: string; description: string; needsArgument?: boolean }

/** Suggestions for a /slash command. The textarea keeps focus; the parent owns the keyboard. */
defineProps<{ items: SlashCommand[]; active: number }>()
const emit = defineEmits<{ pick: [index: number] }>()
</script>

<template>
  <ul role="listbox" aria-label="Slash commands" class="absolute bottom-full left-0 mb-2 min-w-64 overflow-hidden rounded-2xl border bg-popover p-1.5 text-popover-foreground shadow-lift">
    <li
      v-for="(item, i) in items"
      :key="item.command"
      role="option"
      :aria-selected="i === active"
      :class="cn('flex min-h-11 cursor-pointer items-center justify-between gap-4 rounded-xl px-3 text-sm', i === active && 'bg-accent text-accent-foreground')"
      @mousedown.prevent="emit('pick', i)"
    >
      <span class="font-medium">{{ item.command }}</span>
      <span class="text-xs text-muted-foreground">{{ item.description }}</span>
    </li>
  </ul>
</template>
