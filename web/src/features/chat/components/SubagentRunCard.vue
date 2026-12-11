<script setup lang="ts">
import { AlertCircle, Ban, Bot, CheckCircle2, ChevronRight, Clock, ExternalLink, GitBranch, PauseCircle, Play } from '@lucide/vue'
import { useIntervalFn, useTimestamp } from '@vueuse/core'
import { computed, shallowRef, watch } from 'vue'
import { clockTime } from '@/shared/lib/time'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { resumeSubagent } from '../api'
import type { SubagentRunActivity } from '../types'

const props = defineProps<{
  run: SubagentRunActivity
  threadId?: string
}>()

const emit = defineEmits<{
  resumed: [runId: string]
}>()

const expanded = shallowRef(false)
const resuming = shallowRef(false)
const resumeError = shallowRef<string | null>(null)
const { timestamp: now, pause, resume } = useTimestamp({
  controls: true,
  scheduler: (cb) => useIntervalFn(cb, 1000),
})

const isActive = computed(
  () => props.run.status === 'Queued' || props.run.status === 'Running' || props.run.status === 'WaitingOnChild',
)

watch(
  () => isActive.value && Boolean(props.run.nextRetryAt),
  (active) => (active ? resume() : pause()),
  { immediate: true },
)

const isRetrying = computed(() => {
  if (!isActive.value || !props.run.nextRetryAt) return false
  const ts = Date.parse(props.run.nextRetryAt)
  return Number.isFinite(ts) && ts > now.value
})

const canResume = computed(() => props.run.canResume ?? (props.run.status === 'Paused' || props.run.status === 'Failed'))

const statusLabel = computed(() => {
  switch (props.run.status) {
    case 'Queued':
      return 'Queued'
    case 'Running':
      return 'Running'
    case 'WaitingOnChild':
      return 'Waiting on child'
    case 'Completed':
      return 'Completed'
    case 'Failed':
      return 'Failed'
    case 'Cancelled':
      return 'Cancelled'
    case 'Paused':
      return 'Paused'
    default:
      return props.run.status
  }
})

const badgeClass = computed(() => {
  if (isActive.value) return 'border-primary/30 bg-primary/10 text-primary'
  if (props.run.status === 'Paused') return 'border-status-warning/30 bg-status-warning/10 text-status-warning'
  if (props.run.status === 'Completed') return 'border-status-success/30 bg-status-success/10 text-status-success'
  if (props.run.status === 'Failed') return 'border-destructive/40 bg-destructive/10 text-destructive'
  return 'border-border bg-muted text-muted-foreground'
})

async function onResume() {
  if (!props.threadId || resuming.value) return
  resuming.value = true
  resumeError.value = null
  try {
    await resumeSubagent(props.threadId, props.run.id)
    emit('resumed', props.run.id)
  } catch (err) {
    resumeError.value = err instanceof Error ? err.message : 'Could not resume subagent.'
  } finally {
    resuming.value = false
  }
}

const totalTokens = computed(() => props.run.inputTokens + props.run.outputTokens)
const summaryText = computed(() => props.run.failureReason || props.run.resultSummary || null)
</script>

<template>
  <article
    data-subagent-card
    :data-subagent-run-id="run.id"
    :data-subagent-status="run.status"
    class="rounded-2xl border border-border bg-card text-card-foreground shadow-soft"
  >
    <button
      type="button"
      data-subagent-toggle
      :aria-expanded="expanded"
      class="flex w-full items-start gap-2.5 px-3.5 py-2.5 text-left outline-none transition-colors hover:bg-muted/40 focus-visible:ring-3 focus-visible:ring-ring/50 rounded-2xl"
      @click="expanded = !expanded"
    >
      <span class="mt-0.5 shrink-0" aria-hidden="true">
        <Spinner v-if="isActive" class="size-4 text-primary" />
        <PauseCircle v-else-if="run.status === 'Paused'" class="size-4 text-status-warning" />
        <CheckCircle2 v-else-if="run.status === 'Completed'" class="size-4 text-status-success" />
        <AlertCircle v-else-if="run.status === 'Failed'" class="size-4 text-destructive" />
        <Ban v-else class="size-4 text-muted-foreground" />
      </span>

      <div class="flex min-w-0 flex-1 flex-col gap-1">
        <div class="flex flex-wrap items-center gap-1.5">
          <span class="inline-flex items-center gap-1 text-sm font-semibold">
            <Bot class="size-3.5 text-muted-foreground" aria-hidden="true" />
            {{ run.targetAgentName }}
          </span>
          <Badge variant="outline" :class="['h-5 px-2 text-[0.6875rem] font-medium', badgeClass]">
            {{ statusLabel }}
          </Badge>
          <Badge
            v-if="isRetrying"
            variant="outline"
            data-subagent-retrying
            :title="run.retryReason ?? undefined"
            class="h-5 border-status-warning/30 bg-status-warning/10 px-2 text-[0.6875rem] font-medium text-status-warning"
          >
            Retrying
          </Badge>
          <span class="text-xs text-muted-foreground tabular-nums">
            step {{ run.step }}/{{ run.maxSteps }}
          </span>
          <span v-if="run.depth > 1" class="text-xs text-muted-foreground tabular-nums">
            · depth {{ run.depth }}/{{ run.maxDepth }}
          </span>
          <span class="ml-auto inline-flex items-center gap-1 text-xs text-muted-foreground tabular-nums">
            <Clock class="size-3" aria-hidden="true" />
            {{ clockTime(run.completedAt ?? run.startedAt ?? run.createdAt) }}
          </span>
        </div>
        <p class="truncate text-xs text-muted-foreground">
          {{ run.taskSummary }}
        </p>
      </div>

      <ChevronRight
        :class="['mt-0.5 size-4 shrink-0 text-muted-foreground transition-transform', expanded && 'rotate-90']"
        aria-hidden="true"
      />
    </button>

    <div
      v-if="canResume && threadId"
      class="flex flex-wrap items-center justify-between gap-2 border-t border-border/70 px-3.5 py-2 text-xs"
    >
      <span v-if="resumeError" class="text-destructive">{{ resumeError }}</span>
      <span v-else class="text-muted-foreground">
        {{
          run.hasPendingCheckpoint
            ? 'Checkpoint saved — ready to resume.'
            : run.status === 'Failed'
              ? 'Failed — ready to resume.'
              : 'Paused — ready to resume.'
        }}
      </span>
      <Button
        type="button"
        variant="outline"
        size="sm"
        data-subagent-resume
        :disabled="resuming"
        class="min-h-8 gap-1.5 px-2.5 text-xs"
        @click="onResume"
      >
        <Play class="size-3.5" aria-hidden="true" />
        {{ resuming ? 'Resuming…' : 'Resume' }}
      </Button>
    </div>

    <div
      v-if="expanded"
      data-subagent-details
      class="flex flex-col gap-2.5 border-t border-border/70 px-3.5 py-3 text-xs"
    >
      <p class="whitespace-pre-wrap break-words text-foreground/90">{{ run.taskSummary }}</p>

      <div class="flex flex-wrap items-center gap-x-3 gap-y-1 text-muted-foreground">
        <span>Delegated by <strong class="font-medium text-foreground">{{ run.parentAgentName }}</strong></span>
        <span class="tabular-nums">Depth {{ run.depth }}/{{ run.maxDepth }}</span>
        <span v-if="totalTokens > 0" class="tabular-nums">{{ totalTokens.toLocaleString() }} tokens</span>
      </div>

      <div
        v-if="run.git"
        data-subagent-git
        class="flex flex-wrap items-center gap-2 rounded-xl border border-border/70 bg-muted/30 px-2.5 py-2"
      >
        <span class="inline-flex items-center gap-1 font-mono text-[0.7rem] font-medium text-foreground">
          <GitBranch class="size-3.5 text-muted-foreground" aria-hidden="true" />
          {{ run.git.branch }}
        </span>
        <span v-if="run.git.baseBranch" class="text-muted-foreground">
          from <code class="font-mono text-[0.7rem]">{{ run.git.baseBranch }}</code>
        </span>
        <span
          v-if="run.git.commitsAhead > 0"
          class="rounded bg-primary/10 px-1.5 py-0.5 font-mono text-[0.6875rem] text-primary tabular-nums"
        >
          +{{ run.git.commitsAhead }} ahead
        </span>
        <span
          v-if="run.git.dirtyFiles > 0"
          class="rounded bg-status-warning/10 px-1.5 py-0.5 text-[0.6875rem] text-status-warning tabular-nums"
        >
          {{ run.git.dirtyFiles }} dirty
        </span>
        <a
          v-if="run.git.prUrl && run.git.prUrl.startsWith('https://')"
          :href="run.git.prUrl"
          target="_blank"
          rel="noopener noreferrer"
          class="inline-flex items-center gap-1 rounded bg-status-success/10 px-1.5 py-0.5 text-[0.6875rem] font-medium text-status-success hover:bg-status-success/20"
        >
          <span>{{ run.git.prNumber ? `PR #${run.git.prNumber}` : 'PR' }}</span>
          <ExternalLink class="size-3" aria-hidden="true" />
        </a>
        <span class="w-full truncate font-mono text-[0.6875rem] text-muted-foreground" :title="run.git.worktreePath">
          {{ run.git.worktreePath }}
        </span>
      </div>

      <div v-if="run.allowedTools.length" class="flex flex-wrap items-center gap-1">
        <span class="mr-1 text-muted-foreground">Tools:</span>
        <code
          v-for="tool in run.allowedTools"
          :key="tool"
          class="rounded-md bg-muted px-1.5 py-0.5 font-mono text-[0.7rem] text-foreground"
        >
          {{ tool }}
        </code>
      </div>

      <div v-if="run.steps.length" class="flex flex-col gap-1.5">
        <p class="font-medium text-muted-foreground">Steps</p>
        <ul class="flex list-none flex-col gap-1 pl-0">
          <li
            v-for="s in run.steps"
            :key="s.step"
            class="flex flex-wrap items-center gap-1.5 rounded-lg bg-muted/40 px-2.5 py-1.5"
          >
            <span class="font-medium tabular-nums">Step {{ s.step }}</span>
            <template v-if="s.calls.length">
              <span
                v-for="c in s.calls"
                :key="c.callId"
                class="inline-flex items-center gap-1 rounded bg-background px-1.5 py-0.5 font-mono text-[0.7rem] border border-border/60"
              >
                <span>{{ c.tool }}</span>
                <span
                  :class="c.outcome === 'Succeeded' ? 'text-status-success' : 'text-destructive'"
                >
                  {{ c.outcome }}
                </span>
                <span v-if="c.withheld" class="text-muted-foreground">(withheld)</span>
              </span>
            </template>
            <span v-else class="text-muted-foreground">Final response</span>
          </li>
        </ul>
      </div>

      <div
        v-if="summaryText"
        :class="[
          'rounded-xl border px-3 py-2 whitespace-pre-wrap break-words',
          run.status === 'Failed'
            ? 'border-destructive/30 bg-destructive/5 text-destructive'
            : 'border-border/70 bg-muted/30 text-foreground/90',
        ]"
      >
        {{ summaryText }}
      </div>
    </div>
  </article>
</template>
