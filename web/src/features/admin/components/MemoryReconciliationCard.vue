<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { SparklesIcon } from '@lucide/vue'
import { computed } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Skeleton } from '@/shared/ui/skeleton'
import { getMemoryReconciliation, runMemoryReconciliation } from '../api'

const queryClient = useQueryClient()

const statusQuery = useQuery({
  queryKey: keys.externalMemory.reconciliation(),
  queryFn: getMemoryReconciliation,
})

const data = computed(() => statusQuery.data.value)
const lastRun = computed(() => data.value?.lastRun ?? null)

const triggerRun = useMutation({
  mutationFn: runMemoryReconciliation,
  onSuccess: async () => {
    toast.success('Memory maintenance queued.')
    await queryClient.refetchQueries({ queryKey: keys.externalMemory.reconciliation() })
  },
  onError: (err) => {
    const message = err instanceof ApiError ? err.message : 'Could not queue memory maintenance.'
    toast.error(message)
  },
})

function statusVariant(status: string): 'default' | 'secondary' | 'destructive' | 'outline' {
  if (status === 'Succeeded') return 'secondary'
  if (status === 'Failed') return 'destructive'
  return 'outline'
}

function formatDate(iso: string): string {
  const parsed = new Date(iso)
  return Number.isNaN(parsed.getTime()) ? iso : parsed.toLocaleString()
}
</script>

<template>
  <Card>
    <CardHeader class="flex flex-row items-start justify-between gap-4">
      <div class="space-y-1">
        <CardTitle class="flex items-center gap-2 text-base">
          <SparklesIcon class="size-4 text-muted-foreground" />
          Memory maintenance
        </CardTitle>
        <CardDescription>
          Deduplicates exact notes and learned memories, supersedes outdated facts per agent, and consolidates Hindsight banks.
        </CardDescription>
      </div>
      <Button
        size="sm"
        variant="outline"
        :disabled="triggerRun.isPending.value"
        @click="triggerRun.mutate()"
      >
        {{ triggerRun.isPending.value ? 'Queuing…' : 'Run now' }}
      </Button>
    </CardHeader>
    <CardContent class="space-y-3 text-sm">
      <div v-if="statusQuery.isLoading.value" class="space-y-2">
        <Skeleton class="h-4 w-48" />
        <Skeleton class="h-4 w-72" />
      </div>
      <template v-else-if="data">
        <div class="flex flex-wrap items-center gap-2 text-muted-foreground">
          <span>Schedule:</span>
          <code class="rounded bg-muted px-1.5 py-0.5 text-xs text-foreground">{{ data.cron }}</code>
          <span>(03:15 UTC daily)</span>
        </div>

        <div v-if="lastRun" class="space-y-2 rounded-md border p-3">
          <div class="flex flex-wrap items-center justify-between gap-2">
            <div class="flex items-center gap-2">
              <Badge :variant="statusVariant(lastRun.status)">{{ lastRun.status }}</Badge>
              <span class="text-xs text-muted-foreground">{{ lastRun.trigger }}</span>
            </div>
            <span class="text-xs text-muted-foreground">Last run: {{ formatDate(lastRun.lastRunAt) }}</span>
          </div>
          <div class="grid grid-cols-2 gap-2 text-xs sm:grid-cols-5">
            <div>
              <span class="text-muted-foreground">Notes deduped:</span>
              <span class="ml-1 font-medium">{{ lastRun.notesDeduplicated }}</span>
            </div>
            <div>
              <span class="text-muted-foreground">Learned deduped:</span>
              <span class="ml-1 font-medium">{{ lastRun.learnedDeduplicated }}</span>
            </div>
            <div>
              <span class="text-muted-foreground">Superseded:</span>
              <span class="ml-1 font-medium">{{ lastRun.learnedSuperseded }}</span>
            </div>
            <div>
              <span class="text-muted-foreground">Banks consolidated:</span>
              <span class="ml-1 font-medium">{{ lastRun.externalBanksConsolidated }}</span>
            </div>
            <div>
              <span class="text-muted-foreground">Agents:</span>
              <span class="ml-1 font-medium">{{ lastRun.agentsProcessed }}</span>
            </div>
          </div>
          <p v-if="lastRun.error" class="text-xs text-destructive">{{ lastRun.error }}</p>
        </div>
        <p v-else class="text-xs text-muted-foreground">No maintenance run recorded yet.</p>
      </template>
    </CardContent>
  </Card>
</template>
