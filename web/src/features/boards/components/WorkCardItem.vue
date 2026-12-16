<script setup lang="ts">
import { AlertTriangle, ArrowUpDown, Bot, CheckSquare, MessageSquare, User } from '@lucide/vue'
import { computed } from 'vue'
import { cn } from '@/shared/lib/utils'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import type { CardPriority, WorkCard } from '../types'

interface Props {
  card: WorkCard
  busy?: boolean
}

interface Emits {
  select: [card: WorkCard]
  openMove: [card: WorkCard]
}

const props = withDefaults(defineProps<Props>(), {
  busy: false,
})
const emit = defineEmits<Emits>()

const priorityClasses: Record<CardPriority, string> = {
  Low: 'border-border bg-secondary/60 text-secondary-foreground',
  Medium: 'border-border bg-background text-foreground',
  High: 'border-status-warning/40 bg-status-warning/10 text-status-warning',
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
      return { label: 'Queued', cls: 'border-status-warning/40 bg-status-warning/10 text-status-warning' }
    case 'Running':
      return { label: 'Running', cls: 'border-primary/40 bg-primary/10 text-primary' }
    case 'WaitingApproval':
      return { label: 'Approval', cls: 'border-status-warning/40 bg-status-warning/10 text-status-warning' }
    case 'WaitingSubagents':
      return { label: 'Subagents', cls: 'border-status-info/40 bg-status-info/10 text-status-info' }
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
  <article
    draggable="true"
    :data-card-number="card.number"
    class="group flex w-full min-w-0 flex-col gap-2 overflow-hidden rounded-xl border bg-card p-3 text-left shadow-soft transition-colors hover:border-primary/40 hover:bg-accent/30 focus-within:border-primary/50"
    @dragstart="onDragStart"
  >
    <button
      type="button"
      :data-card-id="card.id"
      class="flex w-full min-w-0 cursor-pointer flex-col gap-2 rounded-lg text-left focus-visible:outline-2 focus-visible:outline-ring"
      @click="emit('select', card)"
    >
      <div class="flex w-full items-center justify-between gap-2">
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
    </button>

    <div class="flex items-center justify-between gap-2 pt-0.5 text-xs text-muted-foreground">
      <span v-if="card.assignee" class="inline-flex min-w-0 items-center gap-1 truncate font-medium text-foreground">
        <Bot v-if="card.assignee.kind === 'Agent'" class="size-3.5 shrink-0 text-primary" />
        <User v-else class="size-3.5 shrink-0" />
        <span class="truncate">{{ card.assignee.displayName }}</span>
      </span>
      <span v-else class="text-muted-foreground/75">Unassigned</span>

      <div class="flex shrink-0 items-center gap-1.5 tabular-nums">
        <span v-if="criteriaProgress" class="inline-flex items-center gap-1">
          <CheckSquare class="size-3" />
          {{ criteriaProgress }}
        </span>
        <span v-if="card.comments.length" class="inline-flex items-center gap-1">
          <MessageSquare class="size-3" />
          {{ card.comments.length }}
        </span>
        <Button
          type="button"
          variant="ghost"
          size="sm"
          :data-card-move-trigger="card.id"
          :aria-label="`Move card #${card.number}`"
          :disabled="busy"
          class="h-7 min-h-8 gap-1 rounded-lg px-2 text-xs text-muted-foreground hover:text-foreground pointer-coarse:min-h-11 pointer-coarse:px-2.5"
          @click="emit('openMove', card)"
        >
          <ArrowUpDown class="size-3.5" />
          <span>Move</span>
        </Button>
      </div>
    </div>
  </article>
</template>
