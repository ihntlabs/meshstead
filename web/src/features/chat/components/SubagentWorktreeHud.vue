<script setup lang="ts">
import { AlertCircle, Ban, Check, CheckCircle2, Copy, ExternalLink, GitBranch, PauseCircle } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef } from 'vue'
import { Spinner } from '@/shared/ui/spinner'
import type { SubagentRunActivity } from '../types'

const props = defineProps<{
  runs: SubagentRunActivity[]
}>()

const emit = defineEmits<{
  focusRun: [runId: string]
}>()

const { copy, copied } = useClipboard({ legacy: true })
const copiedRunId = shallowRef<string | null>(null)

const worktreeRuns = computed(() => props.runs.filter((r) => Boolean(r.git)))

function isActive(status: SubagentRunActivity['status']): boolean {
  return status === 'Queued' || status === 'Running' || status === 'WaitingOnChild'
}

function safePrUrl(url?: string | null): string | null {
  if (!url) return null
  return url.startsWith('https://') ? url : null
}

async function copyBranch(runId: string, branch: string) {
  await copy(branch)
  copiedRunId.value = runId
}
</script>

<template>
  <div
    v-if="worktreeRuns.length"
    data-worktree-hud
    role="region"
    aria-label="Active subagent Git worktrees"
    class="sticky top-0 z-10 border-b border-border/70 bg-background/95 backdrop-blur-sm"
  >
    <div class="mx-auto flex w-full max-w-[46rem] flex-wrap items-center gap-1.5 px-3 py-1.5 sm:px-8">
      <div
        v-for="run in worktreeRuns"
        :key="run.id"
        data-worktree-hud-item
        :data-run-id="run.id"
        class="inline-flex max-w-full flex-wrap items-center gap-1 rounded-xl border border-border bg-card px-2 py-1 text-xs text-card-foreground shadow-soft"
      >
        <button
          type="button"
          data-worktree-focus
          class="inline-flex min-w-0 items-center gap-1.5 rounded-lg px-1 py-0.5 text-left transition-colors hover:bg-muted/60 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/50 pointer-coarse:min-h-8"
          :title="`Jump to ${run.targetAgentName} subagent card`"
          @click="emit('focusRun', run.id)"
        >
          <span class="shrink-0" aria-hidden="true">
            <Spinner v-if="isActive(run.status)" class="size-3.5 text-primary" />
            <PauseCircle v-else-if="run.status === 'Paused'" class="size-3.5 text-status-warning" />
            <CheckCircle2 v-else-if="run.status === 'Completed'" class="size-3.5 text-status-success" />
            <AlertCircle v-else-if="run.status === 'Failed'" class="size-3.5 text-destructive" />
            <Ban v-else class="size-3.5 text-muted-foreground" />
          </span>
          <GitBranch class="size-3 shrink-0 text-muted-foreground" aria-hidden="true" />
          <code class="max-w-[12rem] truncate font-mono text-[0.7rem] font-medium text-foreground sm:max-w-[16rem]">
            {{ run.git!.branch }}
          </code>
        </button>

        <button
          type="button"
          data-worktree-copy
          class="inline-flex size-6 shrink-0 items-center justify-center rounded-md text-muted-foreground transition-colors hover:bg-muted hover:text-foreground focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/50 pointer-coarse:min-h-8 pointer-coarse:min-w-8"
          :aria-label="`Copy branch ${run.git!.branch}`"
          :title="copied && copiedRunId === run.id ? 'Copied' : 'Copy branch name'"
          @click="copyBranch(run.id, run.git!.branch)"
        >
          <Check v-if="copied && copiedRunId === run.id" class="size-3 text-status-success" aria-hidden="true" />
          <Copy v-else class="size-3" aria-hidden="true" />
        </button>

        <span
          v-if="run.git!.commitsAhead > 0"
          data-worktree-ahead
          class="inline-flex items-center rounded-md border border-primary/30 bg-primary/10 px-1.5 py-0.5 font-mono text-[0.6875rem] font-medium text-primary tabular-nums"
          :title="`${run.git!.commitsAhead} commit(s) ahead of ${run.git!.baseBranch || 'base'}`"
        >
          +{{ run.git!.commitsAhead }}
        </span>

        <span
          v-if="run.git!.dirtyFiles > 0"
          data-worktree-dirty
          class="inline-flex items-center rounded-md border border-status-warning/30 bg-status-warning/10 px-1.5 py-0.5 text-[0.6875rem] font-medium text-status-warning tabular-nums"
          :title="`${run.git!.dirtyFiles} uncommitted change(s)`"
        >
          {{ run.git!.dirtyFiles }} dirty
        </span>

        <a
          v-if="safePrUrl(run.git!.prUrl)"
          :href="safePrUrl(run.git!.prUrl)!"
          target="_blank"
          rel="noopener noreferrer"
          data-worktree-pr
          class="inline-flex items-center gap-1 rounded-md border border-status-success/30 bg-status-success/10 px-1.5 py-0.5 text-[0.6875rem] font-medium text-status-success transition-colors hover:bg-status-success/20 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/50 pointer-coarse:min-h-8"
        >
          <span>{{ run.git!.prNumber ? `PR #${run.git!.prNumber}` : 'PR' }}</span>
          <ExternalLink class="size-2.5 shrink-0" aria-hidden="true" />
        </a>
      </div>
    </div>
  </div>
</template>
