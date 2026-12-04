<script setup lang="ts">
import { cn } from '@/shared/lib/utils'

export type PageTab = { id: string; label: string }

defineProps<{
  tabs: PageTab[]
  modelValue: string
  label?: string
}>()

const emit = defineEmits<{ 'update:modelValue': [id: string] }>()
</script>

<template>
  <div
    role="tablist"
    :aria-label="label ?? 'Sections'"
    class="flex flex-wrap gap-1.5 rounded-2xl border bg-muted/40 p-1.5"
  >
    <button
      v-for="tab in tabs"
      :key="tab.id"
      type="button"
      role="tab"
      :data-tab="tab.id"
      :aria-selected="modelValue === tab.id"
      :class="cn(
        'min-h-9 rounded-xl px-3.5 py-1.5 text-sm font-medium transition-colors',
        modelValue === tab.id
          ? 'bg-background text-foreground shadow-soft'
          : 'text-muted-foreground hover:text-foreground',
      )"
      @click="emit('update:modelValue', tab.id)"
    >
      {{ tab.label }}
    </button>
  </div>
</template>
