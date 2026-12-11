<script setup lang="ts">
import { Bell, BellOff, ExternalLink, GitBranch, KeyRound, Mail, ShieldOff, Users, Webhook, Zap } from '@lucide/vue'
import { computed, useTemplateRef } from 'vue'
import { RouterLink } from 'vue-router'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import type { Job } from '../jobsApi'
import { lastRunLine, nextRunLine, statePill, when } from '../jobWords'

/**
 * One job: what it is, when it next runs, what its last run did, and what can be done to it. The server decides what may be done
 * (`canPause`, `canResume`, `canRunNow`), so an action shows only when it would work; the sentence for a paused one-shot that cannot
 * be resumed is the server's own, shown as it is.
 */
const props = defineProps<{
  job: Job
  agentName: string
  jobsPaused: boolean
  dailyTokens: number
  busy: boolean
  hasSavedSecrets?: boolean
  hasMailCalAccounts?: boolean
  hasWebhooks?: boolean
}>()
const emit = defineEmits<{
  pause: []
  resume: []
  run: []
  toggleNotify: []
  toggleYolo: []
  toggleDenyAndCarryOn: []
  toggleCodeShip: []
  configureSecrets: []
  configureArrival: []
  inspect: []
  editJob: []
  edit: []
  delete: []
}>()

/** After an action the page puts focus back on the card, since the button that was pressed may be gone. */
const card = useTemplateRef<{ $el: HTMLElement }>('card')
defineExpose({ focus: () => card.value?.$el.focus() })

const fmt = (n: number) => n.toLocaleString('en-US')
const pill = computed(() => statePill(props.job.state, props.job.running))

/** What the stored last run says, in words; null when it has never run. */
const last = computed(() => {
  const l = props.job.last
  return l ? { line: lastRunLine(l, props.job.timeZone), reason: l.reason } : null
})

/** When it next runs, or what it is waiting for. Null for a job that is done: it has no next run. */
const next = computed(() => {
  const j = props.job
  if (j.state === 'done') return null
  if (j.state === 'paused') return j.canResume ? 'Paused until resumed.' : j.resumeRefusal
  return nextRunLine(j, props.jobsPaused, Date.now())
})

const arrivalPillLabel = computed(() => {
  const src = props.job.arrival?.source
  if (src === 'Webhook') return props.job.arrival?.webhookName ? `Webhook: ${props.job.arrival.webhookName}` : 'Inbound webhook'
  if (src === 'Calendar') return 'Calendar arrival'
  if (src === 'MailAndCalendar') return 'Mail & calendar arrival'
  return 'Mail arrival'
})
</script>

<template>
  <Card ref="card" :data-job="job.id" tabindex="-1" class="outline-none">
    <CardHeader>
      <CardTitle class="flex flex-wrap items-center gap-2">
        <span class="min-w-0 break-words">{{ job.name }}</span>
        <Badge data-pill :variant="pill.variant">{{ pill.label }}</Badge>
        <Badge v-if="job.yolo" data-yolo-pill variant="outline" class="border-status-warning/50 bg-status-warning/10 text-status-warning">Auto-approve</Badge>
        <Badge v-if="job.denyAndCarryOn" data-deny-carry-on-pill variant="outline">Deny &amp; continue</Badge>
        <Badge v-if="job.allowCodeShip" data-code-ship-pill variant="outline" class="border-status-warning/50 bg-status-warning/10 text-status-warning">Code-ship enabled</Badge>
        <Badge v-if="job.targetRoomName" data-target-room-pill variant="secondary" class="gap-1"><Users class="size-3" />{{ job.targetRoomName }}</Badge>
        <Badge v-if="job.arrival" data-job-arrival-pill variant="outline" class="gap-1">
          <Webhook v-if="job.arrival.source === 'Webhook'" class="size-3" />
          <Mail v-else class="size-3" />
          {{ arrivalPillLabel }}
        </Badge>
        <Badge v-for="secret in job.secrets ?? []" :key="secret" data-job-secret-pill variant="secondary" class="font-mono text-xs">{{ secret }}</Badge>
      </CardTitle>
      <CardDescription class="break-words">{{ agentName }} · {{ job.schedule }}</CardDescription>
    </CardHeader>
    <CardContent class="flex flex-col gap-3">
      <div class="flex flex-col gap-1 text-sm">
        <p
          v-if="job.waitingForApprovalSince"
          data-waiting-approval
          class="rounded-xl border border-status-warning/40 bg-status-warning/10 px-3 py-2 text-sm font-medium"
        >
          Waiting for you since {{ when(job.waitingForApprovalSince, job.timeZone) }}.
          <RouterLink
            v-if="job.waitingRoomId && job.waitingThreadId"
            :to="`/rooms/${job.waitingRoomId}/threads/${job.waitingThreadId}`"
            class="ml-1 underline underline-offset-2"
          >
            Open chat
          </RouterLink>
        </p>
        <p v-if="job.state === 'paused' && job.pausedWhy" data-paused-why class="break-words">{{ job.pausedWhy }}</p>
        <p v-if="next" data-next class="break-words">{{ next }}</p>
        <p data-last class="text-muted-foreground">
          <template v-if="last">
            {{ last.line }}
            <RouterLink
              v-if="job.last?.roomId && job.last?.threadId"
              data-view-output
              :to="job.last.messageId ? `/rooms/${job.last.roomId}/threads/${job.last.threadId}?messageId=${encodeURIComponent(job.last.messageId)}` : `/rooms/${job.last.roomId}/threads/${job.last.threadId}`"
              class="ml-1.5 inline-flex items-center gap-1 font-medium text-primary underline underline-offset-2"
            >
              <span>View output</span>
              <ExternalLink class="size-3" />
            </RouterLink>
            <template v-if="last.reason"> <span data-reason class="block break-words">{{ last.reason }}</span></template>
          </template>
          <template v-else>Never run.</template>
        </p>
        <p data-tokens class="text-muted-foreground tabular-nums">{{ fmt(job.tokensToday) }} of {{ fmt(dailyTokens) }} tokens used today</p>
      </div>
      <div class="flex flex-wrap gap-2">
        <Button v-if="job.canPause" variant="outline" size="sm" :disabled="busy" :aria-label="`Pause ${job.name}`" @click="emit('pause')">Pause</Button>
        <Button v-if="job.canResume" variant="outline" size="sm" :disabled="busy" :aria-label="`Resume ${job.name}`" @click="emit('resume')">Resume</Button>
        <Button v-if="job.canRunNow" variant="outline" size="sm" :disabled="busy" :aria-label="`Run now ${job.name}`" @click="emit('run')">Run now</Button>
        <Button
          data-notify
          variant="outline"
          size="sm"
          :disabled="busy"
          :aria-pressed="job.notify"
          :aria-label="`Notify ${job.name}`"
          @click="emit('toggleNotify')"
        >
          <Bell v-if="job.notify" class="size-3.5" />
          <BellOff v-else class="size-3.5" />
          <span>{{ job.notify ? 'Notify: On' : 'Notify: Off' }}</span>
        </Button>
        <Button
          v-if="job.arrival?.source !== 'Webhook'"
          data-yolo
          variant="outline"
          size="sm"
          :disabled="busy || (!job.yolo && job.state === 'done')"
          :aria-pressed="job.yolo"
          :aria-label="`Auto-approve ${job.name}`"
          @click="emit('toggleYolo')"
        >
          <Zap class="size-3.5" />
          <span>{{ job.yolo ? 'Auto-approve: On' : 'Auto-approve: Off' }}</span>
        </Button>
        <Button
          data-deny-carry-on
          variant="outline"
          size="sm"
          :disabled="busy || (!job.denyAndCarryOn && job.state === 'done')"
          :aria-pressed="Boolean(job.denyAndCarryOn)"
          :aria-label="`On approval needed ${job.name}`"
          @click="emit('toggleDenyAndCarryOn')"
        >
          <ShieldOff class="size-3.5" />
          <span>{{ job.denyAndCarryOn ? 'On approval needed: Deny & continue' : 'On approval needed: Wait' }}</span>
        </Button>
        <Button
          v-if="job.arrival?.source !== 'Webhook'"
          data-code-ship
          variant="outline"
          size="sm"
          :disabled="busy || (!job.allowCodeShip && job.state === 'done')"
          :aria-pressed="Boolean(job.allowCodeShip)"
          :aria-label="`Allow code ship ${job.name}`"
          @click="emit('toggleCodeShip')"
        >
          <GitBranch class="size-3.5" />
          <span>{{ job.allowCodeShip ? 'Code-ship: Allowed' : 'Code-ship: Guarded' }}</span>
        </Button>
        <Button
          v-if="!job.targetRoomId && (hasSavedSecrets || (job.secrets?.length ?? 0) > 0)"
          data-job-secrets
          variant="outline"
          size="sm"
          :disabled="busy || ((job.secrets?.length ?? 0) === 0 && job.state === 'done')"
          :aria-label="`Secrets ${job.name}`"
          @click="emit('configureSecrets')"
        >
          <KeyRound class="size-3.5" />
          <span>{{ (job.secrets?.length ?? 0) > 0 ? `Secrets (${job.secrets!.length})` : 'Secrets' }}</span>
        </Button>
        <Button
          v-if="(!job.targetRoomId && (hasMailCalAccounts || Boolean(job.arrival))) || job.arrival?.source === 'Webhook' || Boolean(hasWebhooks)"
          data-job-arrival
          variant="outline"
          size="sm"
          :disabled="busy || job.state === 'done'"
          :aria-label="`Arrival trigger ${job.name}`"
          @click="emit('configureArrival')"
        >
          <Mail class="size-3.5" />
          <span>{{ job.arrival ? 'Arrival trigger: On' : 'Arrival trigger' }}</span>
        </Button>
        <Button data-job-details variant="outline" size="sm" :disabled="busy" :aria-label="`Details ${job.name}`" @click="emit('inspect')">Details</Button>
        <Button data-job-edit variant="outline" size="sm" :disabled="busy" :aria-label="`Edit ${job.name}`" @click="emit('editJob')">Edit</Button>
        <Button variant="outline" size="sm" :disabled="busy" :aria-label="`Edit in chat ${job.name}`" @click="emit('edit')">Edit in chat</Button>
        <Button variant="destructive" size="sm" :disabled="busy" :aria-label="`Delete ${job.name}`" @click="emit('delete')">Delete</Button>
      </div>
    </CardContent>
  </Card>
</template>
