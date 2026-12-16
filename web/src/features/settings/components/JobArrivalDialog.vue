<script setup lang="ts">
import { computed, shallowRef, useId, watch } from 'vue'
import { RouterLink } from 'vue-router'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Textarea } from '@/shared/ui/textarea'
import type { AvailableWebhookView } from '@/features/admin/webhooksApi'
import type { Job } from '../jobsApi'
import type {
  CreateArrivalJobInput,
  JobArrivalInput,
  JobArrivalMode,
  JobArrivalSource,
  MailCalAccountView,
} from '../mailCalTypes'

const props = defineProps<{
  open: boolean
  mode: 'create' | 'edit'
  job: Job | null
  agents: { id: string; displayName: string }[]
  accounts: MailCalAccountView[]
  webhooks?: AvailableWebhookView[]
  busy: boolean
  error: string | null
}>()

const emit = defineEmits<{
  'update:open': [open: boolean]
  create: [input: CreateArrivalJobInput]
  update: [payload: { jobId: string; arrival: JobArrivalInput }]
}>()

const NO_WEBHOOK = '__none__'
const ANY_ACCOUNT = '__any__'
const unreadOnlyId = useId()

const name = shallowRef('')
const agent = shallowRef('')
const cron = shallowRef('')
const instruction = shallowRef('')
const source = shallowRef<JobArrivalSource>('Mail')
const arrivalMode = shallowRef<JobArrivalMode>('OnArrival')
const accountId = shallowRef('')
const selectedAccountId = computed({
  get: () => accountId.value || ANY_ACCOUNT,
  set: (v: string) => {
    accountId.value = v === ANY_ACCOUNT ? '' : v
  },
})
const folder = shallowRef('')
const fromFilter = shallowRef('')
const subjectFilter = shallowRef('')
const unreadOnly = shallowRef(true)
const lookaheadHours = shallowRef<number | string>(24)
const pollIntervalMinutes = shallowRef<number | string>(5)
const webhookId = shallowRef('')
const selectedWebhookId = computed({
  get: () => webhookId.value || NO_WEBHOOK,
  set: (v: string) => {
    webhookId.value = v === NO_WEBHOOK ? '' : v
  },
})
const eventFilter = shallowRef('')
const validationError = shallowRef<string | null>(null)

function syncFromProps() {
  validationError.value = null
  if (props.mode === 'edit' && props.job) {
    const a = props.job.arrival
    source.value = a?.source ?? 'Mail'
    arrivalMode.value = a?.mode ?? 'OnArrival'
    accountId.value = a?.accountId ?? ''
    folder.value = a?.folder ?? ''
    fromFilter.value = a?.fromFilter ?? ''
    subjectFilter.value = a?.subjectFilter ?? ''
    unreadOnly.value = a?.unreadOnly ?? true
    lookaheadHours.value = a?.lookaheadHours ?? 24
    pollIntervalMinutes.value = a?.pollIntervalMinutes ?? 5
    webhookId.value = a?.webhookId ?? props.webhooks?.[0]?.id ?? ''
    eventFilter.value = a?.eventFilter ?? ''
    return
  }

  name.value = ''
  agent.value = props.agents[0]?.id ?? ''
  cron.value = ''
  instruction.value = ''
  source.value = 'Mail'
  arrivalMode.value = 'OnArrival'
  accountId.value = props.accounts[0]?.id ?? ''
  folder.value = ''
  fromFilter.value = ''
  subjectFilter.value = ''
  unreadOnly.value = true
  lookaheadHours.value = 24
  pollIntervalMinutes.value = 5
  webhookId.value = props.webhooks?.[0]?.id ?? ''
  eventFilter.value = ''
}

watch(
  () => [props.open, props.mode, props.job?.id] as const,
  ([isOpen]) => {
    if (isOpen) syncFromProps()
  },
  { immediate: true },
)

watch(
  () => props.agents,
  (list) => {
    if (props.mode === 'create' && !agent.value && list.length > 0) {
      agent.value = list[0]!.id
    }
  },
)

const displayError = computed(() => validationError.value ?? props.error)
const isWebhook = computed(() => source.value === 'Webhook')
const showsMail = computed(() => source.value === 'Mail' || source.value === 'MailAndCalendar')
const showsCalendar = computed(() => source.value === 'Calendar' || source.value === 'MailAndCalendar')
const availableWebhooks = computed(() => props.webhooks ?? [])
const isSharedRoomEdit = computed(() => props.mode === 'edit' && Boolean(props.job?.targetRoomId))
const activeAgent = computed(() => (props.mode === 'edit' ? props.job?.agent ?? '' : agent.value))
const eligibleAccounts = computed(() =>
  props.accounts.filter((a) => {
    if (isSharedRoomEdit.value && a.scope === 'personal') return false
    if (a.scope === 'agent') return a.agentId === activeAgent.value
    return true
  }),
)

function clampInt(raw: number | string, min: number, max: number, fallback: number): number {
  const str = String(raw).trim()
  if (!str) return fallback
  const n = Number(str)
  if (!Number.isFinite(n)) return fallback
  return Math.min(max, Math.max(min, Math.round(n)))
}

function buildArrivalInput(): JobArrivalInput {
  if (isWebhook.value) {
    return {
      source: 'Webhook',
      mode: 'OnArrival',
      webhookId: webhookId.value || null,
      eventFilter: eventFilter.value.trim() || null,
    }
  }
  return {
    source: source.value,
    mode: arrivalMode.value,
    accountId: accountId.value || null,
    folder: showsMail.value ? folder.value.trim() || null : null,
    fromFilter: showsMail.value ? fromFilter.value.trim() || null : null,
    subjectFilter: subjectFilter.value.trim() || null,
    unreadOnly: showsMail.value ? unreadOnly.value : true,
    lookaheadHours: showsCalendar.value ? clampInt(lookaheadHours.value, 1, 168, 24) : 24,
    pollIntervalMinutes: clampInt(pollIntervalMinutes.value, 5, 1440, 5),
  }
}

function onSubmit() {
  if (props.busy) return
  validationError.value = null

  if (isWebhook.value && !webhookId.value) {
    validationError.value = 'Select an inbound webhook.'
    return
  }

  if (props.mode === 'edit') {
    if (!props.job) return
    if (!isWebhook.value && isSharedRoomEdit.value && !accountId.value) {
      validationError.value = 'Shared-room arrival jobs must select an organization or agent mail/calendar account.'
      return
    }
    emit('update', { jobId: props.job.id, arrival: buildArrivalInput() })
    return
  }

  const trimmedName = name.value.trim()
  if (!trimmedName || trimmedName.length > 80) {
    validationError.value = 'A job name between 1 and 80 characters is required.'
    return
  }
  if (!agent.value.trim()) {
    validationError.value = 'Select an agent for this job.'
    return
  }

  emit('create', {
    name: trimmedName,
    agent: agent.value.trim(),
    cron: isWebhook.value ? null : cron.value.trim() || null,
    instruction: instruction.value.trim() || null,
    arrival: buildArrivalInput(),
  })
}
</script>

<template>
  <Dialog :open="open" @update:open="(val) => emit('update:open', val)">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-lg" :show-close-button="false">
      <DialogHeader>
        <DialogTitle class="break-words">
          {{ mode === 'edit' ? `Arrival trigger for '${job?.name}'` : 'New arrival-triggered job' }}
        </DialogTitle>
        <DialogDescription>
          Wake an agent automatically when matching personal mail or calendar events arrive, or gather fresh context on a schedule.
        </DialogDescription>
      </DialogHeader>

      <form class="flex flex-col gap-3 py-1" @submit.prevent="onSubmit">
        <p
          v-if="displayError"
          data-arrival-error
          role="alert"
          class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-semibold text-destructive"
        >
          {{ displayError }}
        </p>

        <p
          v-if="!isWebhook && eligibleAccounts.length === 0"
          data-arrival-no-accounts
          class="rounded-xl border bg-muted/40 px-3 py-2 text-xs text-muted-foreground"
        >
          No eligible mail or calendar accounts connected yet. Connect one in
          <RouterLink to="/settings/integrations?tab=mail-cal" class="font-medium text-foreground underline underline-offset-2">
            Integrations &amp; Credentials → Mail &amp; Calendar
          </RouterLink>.
        </p>

        <p
          v-if="isWebhook && availableWebhooks.length === 0"
          data-arrival-no-webhooks
          class="rounded-xl border bg-muted/40 px-3 py-2 text-xs text-muted-foreground"
        >
          No inbound webhooks configured yet. An admin can create one in
          <RouterLink to="/settings/integrations?tab=webhooks" class="font-medium text-foreground underline underline-offset-2">
            Integrations &amp; Credentials → Webhooks
          </RouterLink>.
        </p>

        <template v-if="mode === 'create'">
          <div class="grid gap-3 sm:grid-cols-2">
            <div class="flex flex-col gap-1.5">
              <Label for="arrival-job-name">Job name</Label>
              <Input
                id="arrival-job-name"
                v-model="name"
                data-arrival-job-name
                maxlength="80"
                placeholder="Invoice watcher"
                :disabled="busy"
              />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label for="arrival-job-agent">Agent</Label>
              <Select v-model="agent" :disabled="busy || agents.length === 0">
                <SelectTrigger id="arrival-job-agent" data-arrival-job-agent class="w-full">
                  <SelectValue placeholder="No agents available" />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem v-for="a in agents" :key="a.id" :value="a.id">{{ a.displayName }}</SelectItem>
                </SelectContent>
              </Select>
            </div>
          </div>

          <div v-if="!isWebhook" class="flex flex-col gap-1.5">
            <Label for="arrival-job-cron">Cron schedule (optional)</Label>
            <Input
              id="arrival-job-cron"
              v-model="cron"
              data-arrival-job-cron
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              placeholder="Leave blank for arrival-only, or e.g. 0 8 * * *"
              class="font-mono text-sm"
              :disabled="busy"
            />
          </div>

          <div class="flex flex-col gap-1.5">
            <Label for="arrival-job-instruction">Instruction (optional)</Label>
            <Textarea
              id="arrival-job-instruction"
              v-model="instruction"
              data-arrival-job-instruction
              rows="3"
              placeholder="Summarize urgent invoices or upcoming meeting changes."
              :disabled="busy"
            />
          </div>
        </template>

        <div class="grid gap-3 sm:grid-cols-2">
          <div class="flex flex-col gap-1.5">
            <Label for="arrival-source">Source</Label>
            <Select v-model="source" :disabled="busy">
              <SelectTrigger id="arrival-source" data-arrival-source class="w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="Mail">Mail</SelectItem>
                <SelectItem value="Calendar">Calendar</SelectItem>
                <SelectItem value="MailAndCalendar">Mail &amp; Calendar</SelectItem>
                <SelectItem value="Webhook">Inbound Webhook</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div v-if="!isWebhook" class="flex flex-col gap-1.5">
            <Label for="arrival-mode">Trigger mode</Label>
            <Select v-model="arrivalMode" :disabled="busy">
              <SelectTrigger id="arrival-mode" data-arrival-mode class="w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="OnArrival">On new items only</SelectItem>
                <SelectItem value="Always">Always include fresh context</SelectItem>
              </SelectContent>
            </Select>
          </div>
        </div>

        <div v-if="isWebhook" class="flex flex-col gap-3">
          <div class="flex flex-col gap-1.5">
            <Label for="arrival-webhook">Webhook</Label>
            <Select v-model="selectedWebhookId" :disabled="busy">
              <SelectTrigger id="arrival-webhook" data-arrival-webhook class="w-full">
                <SelectValue placeholder="Select an inbound webhook…" />
              </SelectTrigger>
              <SelectContent>
                <SelectItem :value="NO_WEBHOOK">Select an inbound webhook…</SelectItem>
                <SelectItem v-for="wh in availableWebhooks" :key="wh.id" :value="wh.id">
                  {{ wh.name }} ({{ wh.provider }})
                </SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div class="flex flex-col gap-1.5">
            <Label for="arrival-event-filter">Event filter (optional, comma-separated)</Label>
            <Input
              id="arrival-event-filter"
              v-model="eventFilter"
              data-arrival-event-filter
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              placeholder="push, pull_request, issue.*"
              :disabled="busy"
            />
          </div>
        </div>

        <template v-else>
        <div class="flex flex-col gap-1.5">
          <Label for="arrival-account">Account</Label>
          <Select v-model="selectedAccountId" :disabled="busy">
            <SelectTrigger id="arrival-account" data-arrival-account class="w-full">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem :value="ANY_ACCOUNT">
                {{ isSharedRoomEdit ? 'Select an organization or agent account…' : 'Any connected personal account' }}
              </SelectItem>
              <SelectItem v-for="acc in eligibleAccounts" :key="acc.id" :value="acc.id">
                {{ acc.label }} ({{ acc.scope }}{{ acc.agentId ? `:${acc.agentId}` : '' }} · {{ acc.accountAddress }})
              </SelectItem>
            </SelectContent>
          </Select>
        </div>

        <div v-if="showsMail" class="grid gap-3 sm:grid-cols-2">
          <div class="flex flex-col gap-1.5">
            <Label for="arrival-folder">Folder (optional)</Label>
            <Input
              id="arrival-folder"
              v-model="folder"
              data-arrival-folder
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              placeholder="INBOX"
              :disabled="busy"
            />
          </div>
          <div class="flex flex-col gap-1.5">
            <Label for="arrival-from">From filter (optional)</Label>
            <Input
              id="arrival-from"
              v-model="fromFilter"
              data-arrival-from
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              placeholder="billing@vendor.com"
              :disabled="busy"
            />
          </div>
        </div>

        <div class="flex flex-col gap-1.5">
          <Label for="arrival-subject">Subject / event filter (optional)</Label>
          <Input
            id="arrival-subject"
            v-model="subjectFilter"
            data-arrival-subject
            placeholder="Invoice"
            :disabled="busy"
          />
        </div>

        <div v-if="showsMail" class="flex items-center gap-2 text-sm">
          <Checkbox
            :id="unreadOnlyId"
            :model-value="unreadOnly"
            data-arrival-unread-only
            :disabled="busy"
            @update:model-value="(v) => { unreadOnly = v === true }"
          />
          <Label :for="unreadOnlyId" class="cursor-pointer font-normal">Unread mail only</Label>
        </div>

        <div class="grid gap-3 sm:grid-cols-2">
          <div v-if="showsCalendar" class="flex flex-col gap-1.5">
            <Label for="arrival-lookahead">Calendar lookahead (hours)</Label>
            <Input
              id="arrival-lookahead"
              v-model="lookaheadHours"
              type="number"
              min="1"
              max="168"
              data-arrival-lookahead
              :disabled="busy"
            />
          </div>
          <div class="flex flex-col gap-1.5">
            <Label for="arrival-poll-minutes">Poll interval (minutes)</Label>
            <Input
              id="arrival-poll-minutes"
              v-model="pollIntervalMinutes"
              type="number"
              min="5"
              max="1440"
              data-arrival-poll-minutes
              :disabled="busy"
            />
          </div>
        </div>
        </template>

        <DialogFooter class="pt-2">
          <Button type="button" variant="outline" :disabled="busy" @click="emit('update:open', false)">Cancel</Button>
          <Button type="submit" data-arrival-save :disabled="busy">
            {{ mode === 'edit' ? 'Save arrival trigger' : 'Create arrival job' }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
