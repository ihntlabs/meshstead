<script setup lang="ts">
import { computed, useTemplateRef } from 'vue'
import { cn } from '@/shared/lib/utils'

export type PageTab = {
  id: string
  label: string
  badge?: number | string
}

const props = defineProps<{
  tabs: PageTab[]
  label?: string
}>()

const modelValue = defineModel<string>({ required: true })

const tabButtons = useTemplateRef<HTMLButtonElement[]>('tabButtons')
const hasActiveTab = computed(() => props.tabs.some((tab) => tab.id === modelValue.value))

function onKeydown(event: KeyboardEvent, index: number) {
  const count = props.tabs.length
  if (count === 0) return

  let nextIndex: number
  switch (event.key) {
    case 'ArrowRight':
      nextIndex = (index + 1) % count
      break
    case 'ArrowLeft':
      nextIndex = (index - 1 + count) % count
      break
    case 'Home':
      nextIndex = 0
      break
    case 'End':
      nextIndex = count - 1
      break
    default:
      return
  }

  const nextTab = props.tabs[nextIndex]
  if (!nextTab) return

  event.preventDefault()
  modelValue.value = nextTab.id
  tabButtons.value?.find((el) => el.dataset.tab === nextTab.id)?.focus()
}
</script>

<template>
  <div
    role="tablist"
    :aria-label="label ?? 'Sections'"
    class="flex flex-nowrap gap-1.5 overflow-x-auto rounded-2xl border bg-muted/40 p-1.5 sm:flex-wrap sm:overflow-x-visible"
  >
    <button
      v-for="(tab, index) in tabs"
      :key="tab.id"
      ref="tabButtons"
      type="button"
      role="tab"
      :data-tab="tab.id"
      :aria-selected="modelValue === tab.id"
      :tabindex="modelValue === tab.id || (!hasActiveTab && index === 0) ? 0 : -1"
      :class="cn(
        'inline-flex min-h-9 shrink-0 items-center gap-1.5 rounded-xl px-3.5 py-1.5 text-sm font-medium whitespace-nowrap transition-colors outline-none focus-visible:ring-3 focus-visible:ring-ring/50 pointer-coarse:min-h-11',
        modelValue === tab.id
          ? 'bg-background text-foreground shadow-soft'
          : 'text-muted-foreground hover:text-foreground',
      )"
      @click="modelValue = tab.id"
      @keydown="onKeydown($event, index)"
    >
      {{ tab.label }}
      <span
        v-if="tab.badge"
        data-tab-badge
        :class="cn(
          'inline-flex min-w-5 items-center justify-center rounded-full px-1.5 py-0.5 text-xs font-semibold leading-none',
          modelValue === tab.id
            ? 'bg-primary/15 text-primary'
            : 'bg-secondary text-secondary-foreground',
        )"
      >
        {{ tab.badge }}
      </span>
    </button>
  </div>
</template>
