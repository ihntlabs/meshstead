<script setup lang="ts">
import { AlertTriangle, Bot, CheckSquare, MessageSquare, User } from '@lucide/vue'
import { computed } from 'vue'
import { cn } from '@/shared/lib/utils'
import { Badge } from '@/shared/ui/badge'
import type { CardPriority, WorkCard } from '../types'

interface Props {
  card: WorkCard
}

interface Emits {
  select: [card: WorkCard]
}

const props = defineProps<Props>()
const emit = defineEmits<Emits>()

const priorityClasses: Record<CardPriority, string> = {
  Low: 'border-border bg-secondary/60 text-secondary-foreground',
  Medium: 'border-border bg-background text-foreground',
  High: 'border-amber-500/40 bg-amber-500/10 text-amber-700 dark:text-amber-300',
  Urgent: 'border-destructive/40 bg-destructive/10 text-destructive',
}

const criteriaProgress = computed(() => {
  const total = props.card.acceptanceCriteria.length
  if (!total) return null
  const done = props.card.acceptanceCriteria.filter((c) => c.checked).length
  return `${done}/${total}`
})

const dispatchBadge = computed(() => {
  switch (props.card.dispatchStatus) {
    case 'Queued':
      return { label: 'Queued', cls: 'border-amber-500/40 bg-amber-500/10 text-amber-700 dark:text-amber-300' }
    case 'Running':
      return { label: 'Running', cls: 'border-primary/40 bg-primary/10 text-primary' }
    case 'WaitingApproval':
      return { label: 'Approval', cls: 'border-amber-500/40 bg-amber-500/10 text-amber-700 dark:text-amber-300' }
    case 'WaitingSubagents':
      return { label: 'Subagents', cls: 'border-sky-500/40 bg-sky-500/10 text-sky-700 dark:text-sky-300' }
    case 'Failed':
      return { label: 'Failed', cls: 'border-destructive/40 bg-destructive/10 text-destructive' }
    default:
      return null
  }
})

function onDragStart(event: DragEvent) {
  event.dataTransfer?.setData('text/plain', props.card.id)
  if (event.dataTransfer) {
    event.dataTransfer.effectAllowed = 'move'
  }
}
</script>

<template>
  <button
    type="button"
    draggable="true"
    :data-card-number="card.number"
    :data-card-id="card.id"
    class="group flex w-full min-w-0 flex-col gap-2 overflow-hidden rounded-xl border bg-card p-3 text-left shadow-soft transition-colors hover:border-primary/40 hover:bg-accent/30 focus-visible:outline-2 focus-visible:outline-ring"
    @click="emit('select', card)"
    @dragstart="onDragStart"
  >
    <div class="flex items-center justify-between gap-2">
      <span class="font-mono text-xs font-semibold text-muted-foreground">#{{ card.number }}</span>
      <div class="flex items-center gap-1.5">
        <span
          v-if="dispatchBadge"
          :title="card.lastDispatchSummary ?? undefined"
          :data-dispatch-status="card.dispatchStatus"
          :class="cn('rounded-pill border px-1.5 py-0.5 text-[0.625rem] font-semibold', dispatchBadge.cls)"
        >
          {{ dispatchBadge.label }}
        </span>
        <span :class="cn('rounded-pill border px-2 py-0.5 text-[0.6875rem] font-semibold', priorityClasses[card.priority])">
          {{ card.priority }}
        </span>
      </div>
    </div>

    <p class="line-clamp-2 break-words text-sm font-semibold leading-snug text-foreground">{{ card.title }}</p>

    <p v-if="card.column === 'Blocked' && card.blockedReason" class="flex min-w-0 items-start gap-1.5 rounded-lg bg-destructive/10 px-2 py-1 text-xs text-destructive">
      <AlertTriangle class="mt-0.5 size-3.5 shrink-0" />
      <span class="line-clamp-2 min-w-0 break-words">{{ card.blockedReason }}</span>
    </p>

    <div v-if="card.labels.length" class="flex min-w-0 flex-wrap gap-1">
      <Badge v-for="label in card.labels" :key="label" variant="secondary" class="max-w-full truncate px-1.5 py-0 text-[0.6875rem] font-medium">
        {{ label }}
      </Badge>
    </div>

    <div class="flex items-center justify-between gap-2 pt-0.5 text-xs text-muted-foreground">
      <span v-if="card.assignee" class="inline-flex min-w-0 items-center gap-1 truncate font-medium text-foreground">
        <Bot v-if="card.assignee.kind === 'Agent'" class="size-3.5 shrink-0 text-primary" />
        <User v-else class="size-3.5 shrink-0" />
        <span class="truncate">{{ card.assignee.displayName }}</span>
      </span>
      <span v-else class="text-muted-foreground/75">Unassigned</span>

      <span class="flex shrink-0 items-center gap-2 tabular-nums">
        <span v-if="criteriaProgress" class="inline-flex items-center gap-1">
          <CheckSquare class="size-3" />
          {{ criteriaProgress }}
        </span>
        <span v-if="card.comments.length" class="inline-flex items-center gap-1">
          <MessageSquare class="size-3" />
          {{ card.comments.length }}
        </span>
      </span>
    </div>
  </button>
</template>
