<script setup lang="ts">
import { Brain, Check, ChevronDown } from '@lucide/vue'
import { onClickOutside, useEventListener } from '@vueuse/core'
import { computed, ref, useId, useTemplateRef } from 'vue'
import type { ReasoningEffortChoice } from '../types'

interface EffortOption {
  value: ReasoningEffortChoice
  label: string
  description: string
}

const props = withDefaults(
  defineProps<{
    disabled?: boolean
  }>(),
  {
    disabled: false,
  },
)

const effort = defineModel<ReasoningEffortChoice>({ default: 'Auto' })

const OPTIONS: EffortOption[] = [
  { value: 'Auto', label: 'Auto', description: 'Use agent / model default' },
  { value: 'Low', label: 'Low', description: 'Faster, lighter reasoning' },
  { value: 'Medium', label: 'Medium', description: 'Balanced reasoning depth' },
  { value: 'High', label: 'High', description: 'Deep thinking for hard tasks' },
]
const open = ref(false)
const containerEl = useTemplateRef<HTMLElement>('containerEl')
const listboxId = useId()

const isOverride = computed(() => effort.value !== 'Auto')

onClickOutside(containerEl, () => {
  open.value = false
})

useEventListener(document, 'keydown', (e: KeyboardEvent) => {
  if (e.key === 'Escape' && open.value) {
    open.value = false
  }
})

function toggle() {
  if (props.disabled) return
  open.value = !open.value
}

function select(value: ReasoningEffortChoice) {
  effort.value = value
  open.value = false
}
</script>

<template>
  <div ref="containerEl" class="relative" data-reasoning-effort-picker>
    <button
      type="button"
      data-reasoning-effort-trigger
      :disabled="disabled"
      :aria-expanded="open"
      aria-haspopup="listbox"
      :aria-controls="listboxId"
      :aria-label="`Reasoning effort: ${effort}`"
      :title="`Reasoning effort: ${effort}`"
      class="inline-flex h-8 shrink-0 items-center gap-1 rounded-pill border px-2.5 text-xs font-medium transition-colors focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring disabled:pointer-events-none disabled:opacity-50 pointer-coarse:min-h-11"
      :class="
        isOverride
          ? 'border-primary/40 bg-primary/10 text-primary hover:bg-primary/15'
          : 'border-border/70 bg-muted/40 text-muted-foreground hover:bg-muted/70 hover:text-foreground'
      "
      @click="toggle"
    >
      <Brain class="size-3.5 shrink-0" aria-hidden="true" />
      <span>{{ effort }}</span>
      <ChevronDown class="size-3 shrink-0 opacity-70" aria-hidden="true" />
    </button>

    <div
      v-if="open"
      class="fixed inset-0 z-40 bg-foreground/20 sm:hidden"
      aria-hidden="true"
      @click="open = false"
    />

    <div
      v-if="open"
      :id="listboxId"
      role="listbox"
      aria-label="Reasoning effort"
      data-reasoning-effort-menu
      class="fixed inset-x-0 bottom-0 z-50 flex flex-col gap-0.5 rounded-t-2xl border-t border-border bg-popover p-2.5 pb-[max(1rem,env(safe-area-inset-bottom))] text-popover-foreground shadow-lift sm:absolute sm:inset-auto sm:right-0 sm:bottom-full sm:mb-2 sm:w-56 sm:max-w-[calc(100vw-2rem)] sm:rounded-2xl sm:border sm:p-1.5"
    >
      <p class="px-2.5 py-1 text-[11px] font-semibold tracking-wide text-muted-foreground uppercase">
        Reasoning effort
      </p>
      <button
        v-for="opt in OPTIONS"
        :key="opt.value"
        type="button"
        role="option"
        :aria-selected="effort === opt.value"
        :data-reasoning-effort-option="opt.value"
        class="flex w-full items-start justify-between gap-2 rounded-xl px-2.5 py-2 text-left text-xs transition-colors hover:bg-accent hover:text-accent-foreground focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring pointer-coarse:min-h-11"
        :class="effort === opt.value && 'bg-accent/70 text-accent-foreground'"
        @click="select(opt.value)"
      >
        <span class="flex min-w-0 flex-col">
          <span class="font-medium text-foreground">{{ opt.label }}</span>
          <span class="text-[11px] text-muted-foreground">{{ opt.description }}</span>
        </span>
        <Check v-if="effort === opt.value" class="mt-0.5 size-3.5 shrink-0 text-primary" aria-hidden="true" />
      </button>
    </div>
  </div>
</template>
