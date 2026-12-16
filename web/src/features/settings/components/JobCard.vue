<script setup lang="ts">
import {
  Bell,
  BellOff,
  ExternalLink,
  FileText,
  GitBranch,
  KeyRound,
  Mail,
  MessageSquare,
  MoreHorizontal,
  ShieldOff,
  Trash2,
  Users,
  Webhook,
  Zap,
} from '@lucide/vue'
import { computed, useTemplateRef } from 'vue'
import { RouterLink } from 'vue-router'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/shared/ui/dropdown-menu'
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

const canConfigureSecrets = computed(() => !props.job.targetRoomId && (props.hasSavedSecrets || (props.job.secrets?.length ?? 0) > 0))
const canConfigureArrival = computed(
  () =>
    (!props.job.targetRoomId && (props.hasMailCalAccounts || Boolean(props.job.arrival)))
    || props.job.arrival?.source === 'Webhook'
    || Boolean(props.hasWebhooks),
)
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

      <div class="flex flex-wrap items-center gap-2">
        <Button v-if="job.canPause" type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" :disabled="busy" :aria-label="`Pause ${job.name}`" @click="emit('pause')">Pause</Button>
        <Button v-if="job.canResume" type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" :disabled="busy" :aria-label="`Resume ${job.name}`" @click="emit('resume')">Resume</Button>
        <Button v-if="job.canRunNow" type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" :disabled="busy" :aria-label="`Run now ${job.name}`" @click="emit('run')">Run now</Button>
        <Button type="button" data-job-edit variant="outline" size="sm" class="pointer-coarse:min-h-11" :disabled="busy" :aria-label="`Edit ${job.name}`" @click="emit('editJob')">Edit</Button>

        <DropdownMenu>
          <DropdownMenuTrigger as-child>
            <Button
              type="button"
              variant="outline"
              size="sm"
              data-job-actions-menu
              class="pointer-coarse:min-h-11 pointer-coarse:min-w-11"
              :disabled="busy"
              :aria-label="`More actions for ${job.name}`"
            >
              <MoreHorizontal class="size-4" aria-hidden="true" />
              <span class="sr-only">More actions</span>
            </Button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="end" class="w-64">
            <DropdownMenuItem data-job-details :disabled="busy" @select="emit('inspect')">
              <FileText class="size-4" aria-hidden="true" />
              <span>Details &amp; history</span>
            </DropdownMenuItem>
            <DropdownMenuItem data-job-edit-in-chat :disabled="busy" @select="emit('edit')">
              <MessageSquare class="size-4" aria-hidden="true" />
              <span>Edit in chat</span>
            </DropdownMenuItem>
            <DropdownMenuSeparator />
            <DropdownMenuItem data-notify :disabled="busy" @select="emit('toggleNotify')">
              <Bell v-if="job.notify" class="size-4" aria-hidden="true" />
              <BellOff v-else class="size-4" aria-hidden="true" />
              <span>{{ job.notify ? 'Notify: On' : 'Notify: Off' }}</span>
            </DropdownMenuItem>
            <DropdownMenuItem
              v-if="job.arrival?.source !== 'Webhook'"
              data-yolo
              :disabled="busy || (!job.yolo && job.state === 'done')"
              @select="emit('toggleYolo')"
            >
              <Zap class="size-4" aria-hidden="true" />
              <span>{{ job.yolo ? 'Auto-approve: On' : 'Auto-approve: Off' }}</span>
            </DropdownMenuItem>
            <DropdownMenuItem
              data-deny-carry-on
              :disabled="busy || (!job.denyAndCarryOn && job.state === 'done')"
              @select="emit('toggleDenyAndCarryOn')"
            >
              <ShieldOff class="size-4" aria-hidden="true" />
              <span>{{ job.denyAndCarryOn ? 'On approval needed: Deny & continue' : 'On approval needed: Wait' }}</span>
            </DropdownMenuItem>
            <DropdownMenuItem
              v-if="job.arrival?.source !== 'Webhook'"
              data-code-ship
              :disabled="busy || (!job.allowCodeShip && job.state === 'done')"
              @select="emit('toggleCodeShip')"
            >
              <GitBranch class="size-4" aria-hidden="true" />
              <span>{{ job.allowCodeShip ? 'Code-ship: Allowed' : 'Code-ship: Guarded' }}</span>
            </DropdownMenuItem>
            <DropdownMenuItem
              v-if="canConfigureSecrets"
              data-job-secrets
              :disabled="busy || ((job.secrets?.length ?? 0) === 0 && job.state === 'done')"
              @select="emit('configureSecrets')"
            >
              <KeyRound class="size-4" aria-hidden="true" />
              <span>{{ (job.secrets?.length ?? 0) > 0 ? `Secrets (${job.secrets!.length})` : 'Secrets' }}</span>
            </DropdownMenuItem>
            <DropdownMenuItem
              v-if="canConfigureArrival"
              data-job-arrival
              :disabled="busy || job.state === 'done'"
              @select="emit('configureArrival')"
            >
              <Mail class="size-4" aria-hidden="true" />
              <span>{{ job.arrival ? 'Arrival trigger: On' : 'Arrival trigger' }}</span>
            </DropdownMenuItem>
            <DropdownMenuSeparator />
            <DropdownMenuItem data-job-delete :disabled="busy" class="text-destructive focus:text-destructive" @select="emit('delete')">
              <Trash2 class="size-4" aria-hidden="true" />
              <span>Delete</span>
            </DropdownMenuItem>
          </DropdownMenuContent>
        </DropdownMenu>
      </div>
    </CardContent>
  </Card>
</template>
