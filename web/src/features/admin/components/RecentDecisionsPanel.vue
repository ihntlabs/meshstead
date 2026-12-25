<script setup lang="ts">
import { ChevronDown, RefreshCw } from '@lucide/vue'
import { useQuery } from '@tanstack/vue-query'
import { useIntervalFn, useTimestamp } from '@vueuse/core'
import { computed, shallowRef } from 'vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Skeleton } from '@/shared/ui/skeleton'
import { listRecentDecisions, type DecisionLogRow } from '../api'

const open = shallowRef(false)
const now = useTimestamp({ scheduler: (cb) => useIntervalFn(cb, 30_000) })

const decisionsQuery = useQuery({
  queryKey: keys.decisionClassifier.recent(),
  queryFn: listRecentDecisions,
  enabled: open,
})

const rows = computed(() => decisionsQuery.data.value ?? [])
const loadError = computed(() => {
  const err = decisionsQuery.error.value
  if (!err) return null
  return err instanceof ApiError ? err.message : 'Could not load recent decisions.'
})

function onToggle(e: Event) {
  open.value = (e.target as HTMLDetailsElement).open
}

function relativeTime(iso: string): string {
  const ts = Date.parse(iso)
  if (!Number.isFinite(ts)) return iso
  const diffSec = Math.max(0, Math.floor((now.value - ts) / 1000))
  if (diffSec < 60) return `${diffSec}s ago`
  const diffMin = Math.floor(diffSec / 60)
  if (diffMin < 60) return `${diffMin}m ago`
  const diffHr = Math.floor(diffMin / 60)
  if (diffHr < 24) return `${diffHr}h ago`
  return `${Math.floor(diffHr / 24)}d ago`
}

function formatVerdict(row: DecisionLogRow): string {
  if (!row.succeeded) return row.fault || 'Fault'
  const parts: string[] = []
  if (row.verdict) parts.push(row.verdict)
  if (row.confidence != null) parts.push(`${Math.round(row.confidence * 100)}%`)
  return parts.length ? parts.join(' · ') : 'OK'
}
</script>

<template>
  <details
    data-recent-decisions
    class="group border-t border-border/60 pt-4"
    @toggle="onToggle"
  >
    <summary class="flex min-h-10 cursor-pointer list-none items-center justify-between py-1 text-sm font-medium text-muted-foreground transition-colors hover:text-foreground pointer-coarse:min-h-11 [&::-webkit-details-marker]:hidden">
      <span>Recent decisions</span>
      <ChevronDown class="size-4 shrink-0 transition-transform group-open:rotate-180" aria-hidden="true" />
    </summary>

    <div class="mt-3 space-y-3">
      <div class="flex items-center justify-between gap-2">
        <p class="text-xs text-muted-foreground">Latest classifier calls and outcomes (up to 50).</p>
        <Button
          type="button"
          variant="outline"
          size="sm"
          data-refresh-decisions
          class="pointer-coarse:min-h-11"
          :disabled="decisionsQuery.isFetching.value"
          @click="decisionsQuery.refetch()"
        >
          <RefreshCw class="size-3.5" :class="decisionsQuery.isFetching.value && 'animate-spin'" data-icon="inline-start" aria-hidden="true" />
          Refresh
        </Button>
      </div>

      <p v-if="loadError" data-recent-decisions-error role="alert" class="text-xs font-medium text-destructive">
        {{ loadError }}
      </p>

      <div v-else-if="decisionsQuery.isPending.value" data-recent-decisions-loading class="space-y-2" aria-busy="true">
        <Skeleton class="h-10 w-full rounded-lg" />
        <Skeleton class="h-10 w-full rounded-lg" />
      </div>

      <p v-else-if="!rows.length" data-recent-decisions-empty class="py-3 text-xs text-muted-foreground">
        No decisions recorded yet.
      </p>

      <ul v-else data-recent-decisions-list class="divide-y divide-border/60 border-y border-border/60">
        <li
          v-for="row in rows"
          :key="row.id"
          data-decision-row
          class="flex flex-wrap items-center justify-between gap-x-4 gap-y-1 py-2.5 text-xs"
        >
          <div class="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-0.5">
            <span
              class="font-medium"
              :class="row.succeeded ? 'text-status-success' : 'text-destructive'"
            >
              {{ row.succeeded ? 'Pass' : 'Fault' }}
            </span>
            <span class="font-medium text-foreground">{{ row.purpose }}</span>
            <span class="text-muted-foreground">{{ formatVerdict(row) }}</span>
          </div>
          <div class="flex shrink-0 items-center gap-3 text-muted-foreground tabular-nums">
            <span>{{ row.latencyMs }} ms</span>
            <time :datetime="row.at" :title="row.at">{{ relativeTime(row.at) }}</time>
          </div>
        </li>
      </ul>
    </div>
  </details>
</template>
