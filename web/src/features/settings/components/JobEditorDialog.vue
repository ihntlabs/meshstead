<script setup lang="ts">
import { useQuery } from '@tanstack/vue-query'
import { refDebounced } from '@vueuse/core'
import { computed, shallowRef, useId, watch } from 'vue'
import { useChat } from '@/features/chat/store'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { Textarea } from '@/shared/ui/textarea'
import { type CreateJobInput, getJob, type Job, previewJobSchedule, type SchedulePreview, type UpdateJobInput } from '../jobsApi'
import { when } from '../jobWords'

type SchedulePreset = 'daily' | 'weekdays' | 'weekly' | 'interval' | 'once' | 'custom'

const props = defineProps<{
  mode: 'create' | 'edit'
  job: Job | null
  agents: { id: string; displayName: string }[]
  busy: boolean
  error: string | null
}>()

const emit = defineEmits<{
  create: [input: CreateJobInput]
  update: [payload: { jobId: string; input: UpdateJobInput }]
}>()

const open = defineModel<boolean>('open', { default: false })

const chat = useChat()

const PRIVATE_ROOM = '__private__'

const nameId = useId()
const agentIdField = useId()
const roomIdField = useId()
const tzId = useId()
const instructionId = useId()
const notifyId = useId()
const denyId = useId()

const name = shallowRef('')
const agent = shallowRef('')
const targetRoomId = shallowRef<string>('')
const selectedRoomId = computed({
  get: () => targetRoomId.value || PRIVATE_ROOM,
  set: (v: string) => {
    targetRoomId.value = v === PRIVATE_ROOM ? '' : v
  },
})
const timeZone = shallowRef('UTC')
const instruction = shallowRef('')
const notify = shallowRef(true)
const denyAndCarryOn = shallowRef(false)

const preset = shallowRef<SchedulePreset | 'arrival-only'>('daily')
const timeOfDay = shallowRef('08:00')
const weekday = shallowRef('1')
const intervalMinutes = shallowRef('15')
const customCron = shallowRef('0 8 * * *')
const onceLocal = shallowRef('')

const editingJobId = computed(() => (open.value && props.mode === 'edit' ? props.job?.id ?? null : null))
const detailQuery = useQuery({
  queryKey: computed(() => keys.jobs.detail(editingJobId.value ?? '')),
  queryFn: () => getJob(editingJobId.value!),
  enabled: computed(() => !!editingJobId.value),
})

const browserZone = () => {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC'
  } catch {
    return 'UTC'
  }
}

watch(
  [open, () => props.mode, () => props.job],
  ([isOpen, mode, j]) => {
    if (!isOpen) return
    if (mode === 'create') {
      name.value = ''
      agent.value = props.agents[0]?.id ?? ''
      targetRoomId.value = ''
      timeZone.value = browserZone()
      instruction.value = ''
      notify.value = true
      denyAndCarryOn.value = false
      preset.value = 'daily'
      timeOfDay.value = '08:00'
      weekday.value = '1'
      intervalMinutes.value = '15'
      customCron.value = '0 8 * * *'
      onceLocal.value = ''
    } else if (j) {
      name.value = j.name
      agent.value = j.agent
      targetRoomId.value = j.targetRoomId ?? ''
      timeZone.value = j.timeZone || 'UTC'
      notify.value = j.notify
      denyAndCarryOn.value = Boolean(j.denyAndCarryOn)
      if (j.arrival) {
        preset.value = 'arrival-only'
      }
    }
  },
)

watch(
  () => detailQuery.data.value,
  (detail) => {
    if (!detail || props.mode !== 'edit' || !open.value) return
    instruction.value = detail.instruction ?? ''
    if (detail.once) {
      preset.value = 'once'
      onceLocal.value = detail.once.slice(0, 16)
    } else if (detail.cron) {
      preset.value = 'custom'
      customCron.value = detail.cron
    } else if (props.job?.arrival) {
      preset.value = 'arrival-only'
    }
  },
)

const computedCron = computed<string | null>(() => {
  if (preset.value === 'once' || preset.value === 'arrival-only') return null
  if (preset.value === 'custom') return customCron.value.trim() || null
  if (preset.value === 'interval') return `*/${intervalMinutes.value} * * * *`

  const [hhRaw, mmRaw] = timeOfDay.value.split(':')
  const hh = Number.parseInt(hhRaw ?? '8', 10)
  const mm = Number.parseInt(mmRaw ?? '0', 10)
  const h = Number.isFinite(hh) ? Math.max(0, Math.min(23, hh)) : 8
  const m = Number.isFinite(mm) ? Math.max(0, Math.min(59, mm)) : 0

  if (preset.value === 'daily') return `${m} ${h} * * *`
  if (preset.value === 'weekdays') return `${m} ${h} * * 1-5`
  if (preset.value === 'weekly') return `${m} ${h} * * ${weekday.value}`
  return customCron.value.trim() || null
})

const computedOnce = computed<string | null>(() => {
  if (preset.value !== 'once') return null
  return onceLocal.value.trim() || null
})

const previewInput = computed(() => ({
  cron: computedCron.value,
  once: computedOnce.value,
  timeZone: timeZone.value.trim() || 'UTC',
}))
const debouncedPreview = refDebounced(previewInput, 250)

const preview = shallowRef<SchedulePreview | null>(null)
watch(
  [open, debouncedPreview],
  async ([isOpen, input], _prev, onCleanup) => {
    if (!isOpen) return
    if (!input.cron && !input.once) {
      preview.value = null
      return
    }
    let cancelled = false
    onCleanup(() => {
      cancelled = true
    })
    try {
      const res = await previewJobSchedule(input)
      if (!cancelled) preview.value = res
    } catch {
      if (!cancelled) preview.value = null
    }
  },
  { immediate: true },
)

const eligibleRooms = computed(() =>
  chat.activeRooms.filter((r) => r.kind === 'Shared' && !r.archivedAt && r.agents.includes(agent.value)),
)

watch(agent, () => {
  if (targetRoomId.value && !eligibleRooms.value.some((r) => r.id === targetRoomId.value)) {
    targetRoomId.value = ''
  }
})

const instructionRequired = computed(() => {
  if (props.mode === 'create') return true
  const d = detailQuery.data.value
  return !d?.check && !props.job?.arrival
})

const behaviorWarning = computed(() => {
  if (props.mode !== 'edit' || !props.job) return false
  if (!props.job.yolo && (props.job.secrets?.length ?? 0) === 0) return false
  const d = detailQuery.data.value
  if (!d) return false
  return (d.instruction ?? '') !== instruction.value.trim() || (props.job.targetRoomId ?? '') !== targetRoomId.value
})

const canSubmit = computed(() => {
  if (props.busy) return false
  if (!name.value.trim()) return false
  if (props.mode === 'create' && !agent.value) return false
  if (instructionRequired.value && !instruction.value.trim()) return false
  if (!props.job?.arrival && !computedCron.value && !computedOnce.value) return false
  if (preview.value && !preview.value.valid) return false
  return true
})

function submit() {
  if (!canSubmit.value) return
  if (props.mode === 'create') {
    emit('create', {
      name: name.value.trim(),
      agent: agent.value,
      cron: computedCron.value,
      once: computedOnce.value,
      timeZone: timeZone.value.trim() || 'UTC',
      instruction: instruction.value.trim(),
      targetRoomId: targetRoomId.value || null,
      notify: notify.value,
      denyAndCarryOn: denyAndCarryOn.value,
    })
  } else if (props.job) {
    emit('update', {
      jobId: props.job.id,
      input: {
        name: name.value.trim(),
        cron: computedCron.value,
        once: computedOnce.value,
        timeZone: timeZone.value.trim() || 'UTC',
        instruction: instruction.value.trim() || null,
        targetRoomId: targetRoomId.value || null,
        notify: notify.value,
        denyAndCarryOn: denyAndCarryOn.value,
      },
    })
  }
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-xl">
      <DialogHeader>
        <DialogTitle>{{ mode === 'create' ? 'New scheduled job' : `Edit ${job?.name ?? 'job'}` }}</DialogTitle>
        <DialogDescription>
          Configure when the agent runs and what instruction it executes.
        </DialogDescription>
      </DialogHeader>

      <Skeleton v-if="mode === 'edit' && detailQuery.isPending.value" class="h-48 rounded-xl" />

      <form v-else class="flex flex-col gap-4" @submit.prevent="submit">
        <div class="flex flex-col gap-1.5">
          <Label :for="nameId">Job name</Label>
          <Input :id="nameId" v-model="name" maxlength="80" placeholder="Morning summary, Weekly review…" required />
        </div>

        <div class="grid gap-3 sm:grid-cols-2">
          <div class="flex flex-col gap-1.5">
            <Label :for="agentIdField">Agent</Label>
            <Select v-model="agent" :disabled="mode === 'edit' || agents.length === 0">
              <SelectTrigger :id="agentIdField" class="w-full">
                <SelectValue placeholder="Select an agent" />
              </SelectTrigger>
              <SelectContent>
                <SelectItem v-for="a in agents" :key="a.id" :value="a.id">{{ a.displayName }}</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div class="flex flex-col gap-1.5">
            <Label :for="roomIdField">Post output in</Label>
            <Select v-model="selectedRoomId">
              <SelectTrigger :id="roomIdField" class="w-full">
                <SelectValue placeholder="Private chat with agent" />
              </SelectTrigger>
              <SelectContent>
                <SelectItem :value="PRIVATE_ROOM">Private chat with agent</SelectItem>
                <SelectItem v-for="r in eligibleRooms" :key="r.id" :value="r.id">{{ r.name }}</SelectItem>
              </SelectContent>
            </Select>
          </div>
        </div>

        <div class="flex flex-col gap-2 rounded-xl border border-border bg-muted/30 p-3">
          <template v-if="props.job?.arrival?.source === 'Webhook'">
            <Label class="text-sm font-medium">Schedule</Label>
            <p class="text-xs text-muted-foreground">Triggered by inbound webhook (no cron or one-time schedule).</p>
          </template>
          <template v-else>
          <div class="flex flex-wrap items-center justify-between gap-2">
            <Label class="text-sm font-medium">Schedule</Label>
            <div class="flex flex-wrap gap-1">
              <Button
                v-for="opt in [
                  ...(props.job?.arrival ? [{ id: 'arrival-only', label: 'Arrival only' }] as const : []),
                  { id: 'daily', label: 'Daily' },
                  { id: 'weekdays', label: 'Weekdays' },
                  { id: 'weekly', label: 'Weekly' },
                  { id: 'interval', label: 'Every N min' },
                  { id: 'once', label: 'One-time' },
                  { id: 'custom', label: 'Custom cron' },
                ]"
                :key="opt.id"
                type="button"
                size="sm"
                :variant="preset === opt.id ? 'default' : 'outline'"
                @click="preset = opt.id"
              >
                {{ opt.label }}
              </Button>
            </div>
          </div>

          <div v-if="preset === 'daily' || preset === 'weekdays' || preset === 'weekly'" class="flex flex-wrap items-center gap-3">
            <Select v-if="preset === 'weekly'" v-model="weekday">
              <SelectTrigger aria-label="Day of week" class="w-36">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="1">Monday</SelectItem>
                <SelectItem value="2">Tuesday</SelectItem>
                <SelectItem value="3">Wednesday</SelectItem>
                <SelectItem value="4">Thursday</SelectItem>
                <SelectItem value="5">Friday</SelectItem>
                <SelectItem value="6">Saturday</SelectItem>
                <SelectItem value="0">Sunday</SelectItem>
              </SelectContent>
            </Select>
            <Input v-model="timeOfDay" type="time" class="w-36" aria-label="Time of day" />
          </div>

          <div v-else-if="preset === 'interval'" class="flex items-center gap-2">
            <span class="text-sm text-muted-foreground">Every</span>
            <Select v-model="intervalMinutes">
              <SelectTrigger aria-label="Interval minutes" class="w-36">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="5">5 minutes</SelectItem>
                <SelectItem value="10">10 minutes</SelectItem>
                <SelectItem value="15">15 minutes</SelectItem>
                <SelectItem value="20">20 minutes</SelectItem>
                <SelectItem value="30">30 minutes</SelectItem>
              </SelectContent>
            </Select>
          </div>

          <div v-else-if="preset === 'once'">
            <Input v-model="onceLocal" type="datetime-local" aria-label="One-time run date and time" />
          </div>

          <div v-else-if="preset === 'custom'">
            <Input
              v-model="customCron"
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              class="font-mono text-sm"
              placeholder="0 8 * * 1-5"
              aria-label="5-field cron expression"
            />
          </div>

          <div class="flex flex-col gap-1">
            <Label :for="tzId" class="text-xs text-muted-foreground">Time zone (IANA)</Label>
            <Input
              :id="tzId"
              v-model="timeZone"
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              class="h-8 text-xs"
              placeholder="America/New_York"
            />
          </div>

          <p v-if="preview?.valid" class="text-xs text-muted-foreground">
            <span class="font-medium text-foreground">{{ preview.description }}</span>
            <template v-if="preview.nextRuns.length">
              · Next: {{ when(preview.nextRuns[0], timeZone) }}
            </template>
          </p>
          <p v-else-if="preview && !preview.valid" class="text-xs text-destructive" role="alert">
            {{ preview.error }}
          </p>
          </template>
        </div>

        <div class="flex flex-col gap-1.5">
          <div class="flex items-center justify-between">
            <Label :for="instructionId">Prompt / instruction</Label>
            <span class="text-xs text-muted-foreground tabular-nums">{{ instruction.length }} / 4,000</span>
          </div>
          <Textarea
            :id="instructionId"
            v-model="instruction"
            rows="4"
            maxlength="4000"
            class="min-h-24"
            placeholder="Summarize unread emails from today and highlight any urgent action items."
          />
        </div>

        <div class="flex flex-wrap gap-4 text-sm">
          <div class="flex items-center gap-2">
            <Checkbox
              :id="notifyId"
              :model-value="notify"
              @update:model-value="(v) => { notify = v === true }"
            />
            <Label :for="notifyId" class="cursor-pointer font-normal">Send notifications</Label>
          </div>
          <div class="flex items-center gap-2">
            <Checkbox
              :id="denyId"
              :model-value="denyAndCarryOn"
              @update:model-value="(v) => { denyAndCarryOn = v === true }"
            />
            <Label :for="denyId" class="cursor-pointer font-normal">Deny unapproved tools &amp; continue</Label>
          </div>
        </div>

        <p v-if="behaviorWarning" class="rounded-xl border border-status-warning/40 bg-status-warning/10 px-3 py-2 text-xs text-status-warning">
          Changing the prompt or target room will reset Auto-approve and any saved job secrets.
        </p>

        <p v-if="error" class="text-sm text-destructive" role="alert">{{ error }}</p>

        <DialogFooter class="gap-2">
          <Button type="button" variant="outline" :disabled="busy" @click="open = false">Cancel</Button>
          <Button type="submit" :disabled="!canSubmit">
            {{ busy ? 'Saving…' : mode === 'create' ? 'Create job' : 'Save changes' }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
