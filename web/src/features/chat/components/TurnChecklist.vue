<script setup lang="ts">
import { CheckCircle2, ChevronDown, Circle, ListChecks } from '@lucide/vue'
import { computed, useId } from 'vue'
import { Spinner } from '@/shared/ui/spinner'
import type { ChecklistItem } from '../types'

const props = defineProps<{
  tasks: ChecklistItem[]
  agentName?: string
}>()

const collapsed = defineModel<boolean>('collapsed', { default: false })
const listId = useId()

const total = computed(() => props.tasks.length)
const doneCount = computed(() => props.tasks.filter((t) => t.status === 'done').length)
const inProgressTask = computed(() => props.tasks.find((t) => t.status === 'in_progress') ?? null)
const allDone = computed(() => total.value > 0 && doneCount.value === total.value)
const progressPercent = computed(() => (total.value === 0 ? 0 : Math.round((doneCount.value / total.value) * 100)))

const headerLabel = computed(() => {
  if (collapsed.value && inProgressTask.value) {
    return inProgressTask.value.title
  }
  if (allDone.value) {
    return props.agentName ? `${props.agentName} finished all tasks` : 'All tasks completed'
  }
  return props.agentName ? `${props.agentName}'s checklist` : 'Task checklist'
})

function statusLabel(status: ChecklistItem['status']): string {
  switch (status) {
    case 'done':
      return 'Done'
    case 'in_progress':
      return 'In progress'
    default:
      return 'Pending'
  }
}
</script>

<template>
  <section
    v-if="total > 0"
    data-turn-checklist
    aria-label="Active task checklist"
    class="overflow-hidden rounded-xl border border-border bg-card text-card-foreground shadow-soft"
  >
    <button
      type="button"
      data-checklist-toggle
      class="flex w-full min-h-10 items-center justify-between gap-2.5 px-3 py-2 text-left transition-colors hover:bg-muted/50 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/50 pointer-coarse:min-h-11"
      :aria-expanded="!collapsed"
      :aria-controls="listId"
      @click="collapsed = !collapsed"
    >
      <span class="flex min-w-0 items-center gap-2">
        <CheckCircle2 v-if="allDone" class="size-4 shrink-0 text-status-success" aria-hidden="true" />
        <Spinner v-else-if="collapsed && inProgressTask" class="size-4 shrink-0 text-hearth" aria-hidden="true" />
        <ListChecks v-else class="size-4 shrink-0 text-primary" aria-hidden="true" />
        <span data-checklist-header class="truncate text-xs font-semibold text-foreground">
          {{ headerLabel }}
        </span>
      </span>

      <span class="flex shrink-0 items-center gap-1.5">
        <span
          data-checklist-count
          class="inline-flex items-center rounded-pill px-2 py-0.5 text-[0.7rem] font-semibold tabular-nums"
          :class="allDone ? 'bg-status-success/15 text-status-success' : 'bg-muted text-muted-foreground'"
        >
          {{ doneCount }}/{{ total }}
        </span>
        <ChevronDown
          class="size-4 shrink-0 text-muted-foreground transition-transform duration-200"
          :class="{ '-rotate-90': collapsed }"
          aria-hidden="true"
        />
      </span>
    </button>

    <div
      role="progressbar"
      aria-label="Checklist progress"
      :aria-valuenow="doneCount"
      :aria-valuemin="0"
      :aria-valuemax="total"
      class="h-1 w-full overflow-hidden bg-muted"
    >
      <div
        data-checklist-progress-bar
        class="h-full transition-[width] duration-300 ease-out"
        :class="allDone ? 'bg-status-success' : 'bg-primary'"
        :style="{ width: `${progressPercent}%` }"
      />
    </div>

    <ol
      v-if="!collapsed"
      :id="listId"
      data-checklist-items
      class="flex max-h-48 flex-col gap-0.5 overflow-y-auto px-2 py-1.5"
    >
      <li
        v-for="task in tasks"
        :key="task.id"
        data-checklist-item
        :data-task-id="task.id"
        :data-task-status="task.status"
        class="flex items-start gap-2 rounded-lg px-2 py-1.5 text-xs leading-snug"
        :class="task.status === 'in_progress' ? 'bg-accent/45 text-foreground' : 'text-card-foreground'"
      >
        <span class="mt-0.5 shrink-0" aria-hidden="true">
          <CheckCircle2 v-if="task.status === 'done'" class="size-3.5 text-status-success" />
          <Spinner v-else-if="task.status === 'in_progress'" class="size-3.5 text-hearth" />
          <Circle v-else class="size-3.5 text-muted-foreground/70" />
        </span>
        <span class="sr-only">{{ statusLabel(task.status) }}:</span>
        <span
          class="min-w-0 flex-1 break-words"
          :class="{
            'text-muted-foreground line-through': task.status === 'done',
            'font-semibold text-foreground': task.status === 'in_progress',
          }"
        >
          {{ task.title }}
        </span>
      </li>
    </ol>
  </section>
</template>
