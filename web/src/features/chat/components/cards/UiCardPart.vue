<script setup lang="ts">
import { computed } from 'vue'
import { cn } from '@/shared/lib/utils'
import type { UiCardPartData } from './types'
import UiCardActions from './UiCardActions.vue'
import UiCardBlock from './UiCardBlock.vue'

const props = defineProps<{
  data: UiCardPartData
}>()

const emit = defineEmits<{
  actionPrompt: [text: string, autoSend: boolean]
}>()

const accentBorderClass = computed(() => {
  switch (props.data.tone) {
    case 'info':
      return 'border-l-4 border-l-status-info'
    case 'success':
      return 'border-l-4 border-l-status-success'
    case 'warning':
      return 'border-l-4 border-l-status-warning'
    case 'danger':
      return 'border-l-4 border-l-destructive'
    default:
      return ''
  }
})

const badgeClass = computed(() => {
  switch (props.data.tone) {
    case 'info':
      return 'border-status-info/30 bg-status-info/10 text-status-info'
    case 'success':
      return 'border-status-success/30 bg-status-success/10 text-status-success'
    case 'warning':
      return 'border-status-warning/30 bg-status-warning/10 text-status-warning'
    case 'danger':
      return 'border-destructive/30 bg-destructive/10 text-destructive'
    default:
      return 'border-border bg-muted text-muted-foreground'
  }
})
</script>

<template>
  <section
    data-ui-card
    :data-tone="data.tone ?? 'default'"
    :class="cn('flex flex-col gap-3 rounded-xl border border-border bg-card p-3.5 text-card-foreground shadow-xs', accentBorderClass)"
  >
    <header class="flex flex-wrap items-start justify-between gap-2">
      <div class="min-w-0 flex-1">
        <h3 class="text-sm font-semibold leading-snug text-card-foreground break-words">{{ data.title }}</h3>
        <p v-if="data.subtitle" class="mt-0.5 text-xs text-muted-foreground break-words">{{ data.subtitle }}</p>
      </div>
      <div v-if="data.badge || data.untrusted" class="flex shrink-0 flex-wrap items-center gap-1.5">
        <span
          v-if="data.badge"
          data-ui-card-badge
          :class="cn('inline-flex items-center rounded-pill border px-2 py-0.5 text-xs font-medium', badgeClass)"
        >
          {{ data.badge }}
        </span>
        <span
          v-if="data.untrusted"
          data-ui-card-untrusted
          class="inline-flex items-center rounded-pill border border-status-warning/35 bg-status-warning/10 px-2 py-0.5 text-xs font-medium text-status-warning"
        >
          External
        </span>
      </div>
    </header>

    <div v-if="data.blocks.length" class="flex flex-col gap-2.5">
      <UiCardBlock v-for="(block, idx) in data.blocks" :key="idx" :block="block" />
    </div>

    <UiCardActions
      v-if="data.actions?.length"
      :actions="data.actions"
      :untrusted="data.untrusted"
      @action-prompt="(text, autoSend) => emit('actionPrompt', text, autoSend)"
    />

    <footer v-if="data.footer" data-ui-card-footer class="border-t border-border/60 pt-2 text-xs text-muted-foreground break-words">
      {{ data.footer }}
    </footer>
  </section>
</template>
