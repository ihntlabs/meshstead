<script setup lang="ts">
import { CheckCheck, ExternalLink, Inbox, MessageSquareReply } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import { RouterLink, useRouter } from 'vue-router'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/shared/ui/card'
import { continueJobRun, getJobsInbox, markJobsInboxRead, type JobInboxItem } from '../jobsApi'
import { OUTCOMES, when } from '../jobWords'

defineProps<{
  agentName: (id: string) => string
}>()

const queryClient = useQueryClient()
const router = useRouter()

const filter = ref<'unread' | 'all'>('unread')
const continuingRunId = ref<string | null>(null)
const actionError = ref<string | null>(null)

const inboxQuery = useQuery({
  queryKey: keys.jobs.inbox(),
  queryFn: getJobsInbox,
  refetchInterval: 30_000,
  retry: false,
})

const inbox = computed(() => inboxQuery.data.value ?? null)
const allItems = computed(() => inbox.value?.items ?? [])
const unreadCount = computed(() => inbox.value?.unreadCount ?? 0)
const visibleItems = computed(() =>
  filter.value === 'unread' ? allItems.value.filter((i) => i.unread) : allItems.value,
)

const markReadMutation = useMutation({
  mutationFn: (input: { runIds?: string[]; all?: boolean }) => markJobsInboxRead(input),
  onMutate: () => {
    actionError.value = null
  },
  onSuccess: async () => {
    await queryClient.invalidateQueries({ queryKey: keys.jobs.inbox() })
    await queryClient.invalidateQueries({ queryKey: keys.jobs.unread() })
  },
  onError: (e) => {
    actionError.value = e instanceof ApiError ? e.message : 'Could not update inbox read state.'
  },
})

const continueMutation = useMutation({
  mutationFn: (item: JobInboxItem) => continueJobRun(item.jobId, item.runId),
  onMutate: (item) => {
    actionError.value = null
    continuingRunId.value = item.runId
  },
  onSuccess: async (res) => {
    await queryClient.invalidateQueries({ queryKey: keys.jobs.inbox() })
    await queryClient.invalidateQueries({ queryKey: keys.jobs.unread() })
    await router.push(`/rooms/${res.roomId}/threads/${res.threadId}`)
  },
  onError: (e) => {
    actionError.value = e instanceof ApiError ? e.message : 'Could not start a follow-up thread.'
  },
  onSettled: () => {
    continuingRunId.value = null
  },
})

function briefsLink(item: JobInboxItem) {
  if (!item.roomId || !item.threadId) return null
  return item.messageId
    ? `/rooms/${item.roomId}/threads/${item.threadId}?messageId=${encodeURIComponent(item.messageId)}`
    : `/rooms/${item.roomId}/threads/${item.threadId}`
}

function outcomeBadgeClass(outcome: JobInboxItem['outcome']) {
  if (outcome === 'failed' || outcome === 'over-budget')
    return 'border-destructive/40 bg-destructive/10 text-destructive'
  return 'border-status-success/40 bg-status-success/10 text-status-success'
}

function onOpenBriefs(item: JobInboxItem) {
  if (item.unread && !markReadMutation.isPending.value)
    markReadMutation.mutate({ runIds: [item.runId] })
}
</script>

<template>
  <Card v-if="allItems.length > 0" data-jobs-inbox class="shadow-soft">
    <CardHeader class="flex flex-col gap-3 pb-3 sm:flex-row sm:items-center sm:justify-between">
      <div class="flex flex-wrap items-center gap-2">
        <Inbox class="size-4 text-primary" aria-hidden="true" />
        <CardTitle class="font-serif text-base">Jobs Inbox</CardTitle>
        <span
          v-if="unreadCount > 0"
          data-inbox-unread-count
          class="rounded-full bg-primary px-2 py-0.5 text-xs font-semibold text-primary-foreground tabular-nums"
        >
          {{ unreadCount }} unread
        </span>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <div class="inline-flex rounded-xl border border-border bg-muted/40 p-0.5" role="group" aria-label="Inbox filter">
          <button
            type="button"
            data-inbox-filter-unread
            :aria-pressed="filter === 'unread'"
            class="min-h-8 rounded-lg px-2.5 text-xs font-medium transition-colors pointer-coarse:min-h-10"
            :class="filter === 'unread' ? 'bg-card text-foreground shadow-soft' : 'text-muted-foreground hover:text-foreground'"
            @click="filter = 'unread'"
          >
            Unread ({{ unreadCount }})
          </button>
          <button
            type="button"
            data-inbox-filter-all
            :aria-pressed="filter === 'all'"
            class="min-h-8 rounded-lg px-2.5 text-xs font-medium transition-colors pointer-coarse:min-h-10"
            :class="filter === 'all' ? 'bg-card text-foreground shadow-soft' : 'text-muted-foreground hover:text-foreground'"
            @click="filter = 'all'"
          >
            All ({{ allItems.length }})
          </button>
        </div>
        <Button
          type="button"
          variant="outline"
          size="sm"
          data-inbox-mark-all-read
          class="min-h-9 pointer-coarse:min-h-11"
          :disabled="unreadCount === 0 || markReadMutation.isPending.value"
          @click="markReadMutation.mutate({ all: true })"
        >
          <CheckCheck class="size-3.5" aria-hidden="true" />
          <span>Mark all read</span>
        </Button>
      </div>
    </CardHeader>

    <CardContent class="flex flex-col gap-3 pt-0">
      <p
        v-if="actionError"
        data-inbox-error
        role="alert"
        class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs font-semibold text-destructive"
      >
        {{ actionError }}
      </p>

      <p v-if="visibleItems.length === 0" data-inbox-caught-up class="rounded-xl border border-border/70 bg-muted/30 px-3.5 py-3 text-sm text-muted-foreground">
        All caught up. Switch to <button type="button" class="font-medium text-primary underline underline-offset-2" @click="filter = 'all'">All</button> to review recent runs.
      </p>

      <ul v-else class="flex flex-col divide-y divide-border rounded-xl border border-border bg-card">
        <li
          v-for="item in visibleItems"
          :key="item.runId"
          :data-inbox-item="item.runId"
          :data-unread="item.unread ? 'true' : 'false'"
          class="flex flex-col gap-2.5 px-3.5 py-3"
          :class="item.unread ? 'bg-accent/25' : ''"
        >
          <div class="flex flex-wrap items-start justify-between gap-2">
            <div class="min-w-0 flex-1">
              <div class="flex flex-wrap items-center gap-2">
                <span
                  v-if="item.unread"
                  class="size-2 shrink-0 rounded-full bg-primary"
                  aria-label="Unread"
                />
                <span class="font-medium text-foreground break-words">{{ item.jobName }}</span>
                <span class="text-xs text-muted-foreground">{{ agentName(item.agent) }}</span>
                <Badge variant="outline" :class="outcomeBadgeClass(item.outcome)">
                  {{ OUTCOMES[item.outcome] ?? item.outcome }}
                </Badge>
              </div>
              <p class="mt-0.5 text-xs text-muted-foreground">
                {{ when(item.endedAt, item.timeZone) }}
                <span v-if="item.tokensUsed > 0" class="tabular-nums"> · {{ item.tokensUsed.toLocaleString('en-US') }} tokens</span>
              </p>
            </div>
          </div>

          <p v-if="item.excerpt" class="text-sm text-foreground/90 whitespace-pre-line break-words">
            {{ item.excerpt }}
          </p>
          <p v-else-if="item.error" class="text-sm text-destructive break-words">
            {{ item.error }}
          </p>

          <div class="flex flex-wrap items-center gap-2">
            <Button
              type="button"
              size="sm"
              data-inbox-reply
              class="min-h-9 pointer-coarse:min-h-11"
              :disabled="continueMutation.isPending.value"
              @click="continueMutation.mutate(item)"
            >
              <MessageSquareReply class="size-3.5" aria-hidden="true" />
              <span>{{ continuingRunId === item.runId ? 'Opening chat…' : 'Reply in chat' }}</span>
            </Button>
            <RouterLink
              v-if="briefsLink(item)"
              :to="briefsLink(item)!"
              data-inbox-view-briefs
              class="inline-flex min-h-9 items-center gap-1.5 rounded-xl border border-border bg-background px-3 text-xs font-medium text-foreground transition-colors hover:bg-muted pointer-coarse:min-h-11"
              @click="onOpenBriefs(item)"
            >
              <span>View in Briefs</span>
              <ExternalLink class="size-3.5" aria-hidden="true" />
            </RouterLink>
            <Button
              v-if="item.unread"
              type="button"
              variant="ghost"
              size="sm"
              data-inbox-mark-read
              class="min-h-9 text-xs text-muted-foreground pointer-coarse:min-h-11"
              :disabled="markReadMutation.isPending.value"
              @click="markReadMutation.mutate({ runIds: [item.runId] })"
            >
              Mark read
            </Button>
          </div>
        </li>
      </ul>
    </CardContent>
  </Card>
</template>
