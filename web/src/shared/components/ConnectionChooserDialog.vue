<script setup lang="ts">
import { ChevronRight } from '@lucide/vue'
import type { Component } from 'vue'
import { Badge } from '@/shared/ui/badge'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from '@/shared/ui/dialog'

export type ConnectionChoice = {
  id: string
  title: string
  subtitle: string
  badge?: string
  icon: Component
  disabled?: boolean
  disabledReason?: string
  testId?: string
}

defineProps<{
  title: string
  description: string
  options: ConnectionChoice[]
}>()

const emit = defineEmits<{
  select: [id: string]
}>()

const open = defineModel<boolean>('open', { default: false })

function choose(opt: ConnectionChoice) {
  if (opt.disabled) return
  open.value = false
  emit('select', opt.id)
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-lg">
      <DialogHeader>
        <DialogTitle>{{ title }}</DialogTitle>
        <DialogDescription>{{ description }}</DialogDescription>
      </DialogHeader>

      <div class="space-y-2.5 pt-1">
        <button
          v-for="opt in options"
          :key="opt.id"
          type="button"
          :disabled="opt.disabled"
          :data-testid="opt.testId"
          :data-choice-id="opt.id"
          class="flex w-full items-center gap-3.5 rounded-xl border border-border bg-card p-3.5 text-left transition-colors hover:border-primary/40 hover:bg-muted/40 focus-visible:outline-2 focus-visible:outline-ring disabled:cursor-not-allowed disabled:opacity-60 pointer-coarse:min-h-14"
          @click="choose(opt)"
        >
          <span class="grid size-10 shrink-0 place-items-center rounded-xl bg-primary/10 text-primary" aria-hidden="true">
            <component :is="opt.icon" class="size-5" />
          </span>
          <div class="min-w-0 flex-1 space-y-0.5">
            <div class="flex flex-wrap items-center gap-2">
              <span class="text-sm font-semibold text-foreground">{{ opt.title }}</span>
              <Badge v-if="opt.badge" variant="secondary" class="text-[0.6875rem]">{{ opt.badge }}</Badge>
            </div>
            <p class="text-xs leading-relaxed text-muted-foreground">
              {{ opt.disabled && opt.disabledReason ? opt.disabledReason : opt.subtitle }}
            </p>
          </div>
          <ChevronRight class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
        </button>
      </div>
    </DialogContent>
  </Dialog>
</template>
