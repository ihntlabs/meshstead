<script setup lang="ts">
import { useQuery } from '@tanstack/vue-query'
import { ExternalLink } from '@lucide/vue'
import { computed } from 'vue'
import { RouterLink } from 'vue-router'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Skeleton } from '@/shared/ui/skeleton'
import { getJob } from '../jobsApi'
import { OUTCOMES, when } from '../jobWords'

const props = defineProps<{
  jobId: string | null
  agentName: string
}>()

const open = defineModel<boolean>('open', { default: false })

const detailQuery = useQuery({
  queryKey: computed(() => keys.jobs.detail(props.jobId ?? '')),
  queryFn: () => getJob(props.jobId!),
  enabled: computed(() => open.value && !!props.jobId),
})

const detail = computed(() => detailQuery.data.value)

function outputLink(roomId: string | null, threadId: string | null, messageId: string | null) {
  if (!roomId || !threadId) return null
  return messageId ? `/rooms/${roomId}/threads/${threadId}?messageId=${encodeURIComponent(messageId)}` : `/rooms/${roomId}/threads/${threadId}`
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90vh] overflow-y-auto sm:max-w-2xl">
      <DialogHeader>
        <DialogTitle>{{ detail?.summary.name ?? 'Job details' }}</DialogTitle>
        <DialogDescription v-if="detail">
          {{ agentName }} · {{ detail.summary.schedule }}
          <span v-if="detail.cron" class="ml-1 font-mono text-xs">({{ detail.cron }})</span>
          <span v-if="detail.summary.arrival?.source === 'Webhook' && detail.summary.arrival.webhookName" class="ml-1 text-xs">
            · {{ detail.summary.arrival.webhookName }}
          </span>
        </DialogDescription>
      </DialogHeader>

      <Skeleton v-if="detailQuery.isPending.value" class="h-48 rounded-xl" />

      <div v-else-if="detail" class="flex flex-col gap-4">
        <section class="flex flex-col gap-1.5">
          <h3 class="text-xs font-semibold tracking-wide text-muted-foreground uppercase">Prompt</h3>
          <pre
            v-if="detail.instruction"
            class="max-h-48 overflow-auto rounded-xl border border-border bg-muted/40 p-3 font-mono text-xs leading-relaxed whitespace-pre-wrap break-words"
          >{{ detail.instruction }}</pre>
          <p v-else class="text-sm text-muted-foreground">No prompt — posts check or arrival output directly.</p>
        </section>

        <section v-if="detail.nextRuns.length" class="flex flex-col gap-1">
          <h3 class="text-xs font-semibold tracking-wide text-muted-foreground uppercase">Upcoming runs</h3>
          <ul class="flex flex-wrap gap-2 text-xs text-muted-foreground">
            <li v-for="iso in detail.nextRuns" :key="iso" class="rounded-lg border border-border bg-card px-2.5 py-1">
              {{ when(iso, detail.summary.timeZone) }}
            </li>
          </ul>
        </section>

        <section class="flex flex-col gap-2">
          <h3 class="text-xs font-semibold tracking-wide text-muted-foreground uppercase">Recent runs</h3>
          <p v-if="detail.recentRuns.length === 0" class="text-sm text-muted-foreground">No runs recorded yet.</p>
          <ul v-else class="flex flex-col divide-y divide-border rounded-xl border border-border bg-card">
            <li v-for="run in detail.recentRuns" :key="run.runId" class="flex flex-wrap items-center justify-between gap-2 px-3 py-2.5 text-sm">
              <div class="min-w-0 flex-1">
                <div class="flex flex-wrap items-center gap-2">
                  <Badge variant="outline">{{ OUTCOMES[run.outcome] ?? run.outcome }}</Badge>
                  <span class="text-xs text-muted-foreground">{{ when(run.startedAt, detail.summary.timeZone) }}</span>
                  <span v-if="run.tokensUsed > 0" class="text-xs text-muted-foreground tabular-nums">
                    {{ run.tokensUsed.toLocaleString('en-US') }} tokens
                  </span>
                </div>
                <p v-if="run.error" class="mt-1 text-xs text-muted-foreground break-words">{{ run.error }}</p>
              </div>
              <RouterLink
                v-if="outputLink(run.roomId, run.threadId, run.messageId)"
                :to="outputLink(run.roomId, run.threadId, run.messageId)!"
                class="inline-flex items-center gap-1 text-xs font-medium text-primary underline underline-offset-2"
                @click="open = false"
              >
                <span>View output</span>
                <ExternalLink class="size-3" />
              </RouterLink>
            </li>
          </ul>
        </section>
      </div>

      <DialogFooter>
        <Button type="button" variant="outline" @click="open = false">Close</Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
