<script setup lang="ts">
import { ChevronRight } from '@lucide/vue'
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

type SchedulePreset = 'daily' | 'weekdays' | 'weekly' | 'hourly' | 'interval' | 'once' | 'custom'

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
const DEFAULT_INTERVALS = ['5', '10', '15', '20', '30'] as const

const idPrefix = useId()
const name = shallowRef('')
const agent = shallowRef('')
const targetRoomId = shallowRef('')
const selectedRoomId = computed({
  get: () => targetRoomId.value || PRIVATE_ROOM,
  set: (v: string) => { targetRoomId.value = v === PRIVATE_ROOM ? '' : v },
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

const intervalOptions = computed(() =>
  DEFAULT_INTERVALS.includes(intervalMinutes.value as (typeof DEFAULT_INTERVALS)[number])
    ? [...DEFAULT_INTERVALS]
    : [...DEFAULT_INTERVALS, intervalMinutes.value].toSorted((a, b) => Number(a) - Number(b)),
)

const editingJobId = computed(() => (open.value && props.mode === 'edit' ? props.job?.id ?? null : null))
const detailQuery = useQuery({
  queryKey: computed(() => keys.jobs.detail(editingJobId.value ?? '')),
  queryFn: () => getJob(editingJobId.value!),
  enabled: computed(() => !!editingJobId.value),
})

const browserZone = () => {
  try { return Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC' } catch { return 'UTC' }
}

/** Reverse-parse common 5-field cron expressions back into friendly preset controls. */
function applyCronToPreset(cron: string) {
  const trimmed = cron.trim()
  const parts = trimmed.split(/\s+/)
  if (parts.length !== 5) {
    preset.value = 'custom'
    customCron.value = trimmed
    return
  }
  const [minPart, hourPart, dom, mon, dow] = parts as [string, string, string, string, string]
  if (dom === '*' && mon === '*' && dow === '*') {
    if (minPart === '0' && hourPart === '*') {
      preset.value = 'hourly'
      return
    }
    const intervalMatch = /^\*\/(\d+)$/.exec(minPart)
    if (intervalMatch && hourPart === '*') {
      const n = Number.parseInt(intervalMatch[1]!, 10)
      if (Number.isFinite(n) && n >= 1 && n <= 59) {
        preset.value = 'interval'
        intervalMinutes.value = String(n)
        return
      }
    }
  }
  if (/^\d{1,2}$/.test(minPart) && /^\d{1,2}$/.test(hourPart) && dom === '*' && mon === '*') {
    const m = Number.parseInt(minPart, 10)
    const h = Number.parseInt(hourPart, 10)
    if (m >= 0 && m <= 59 && h >= 0 && h <= 23) {
      const formatted = `${String(h).padStart(2, '0')}:${String(m).padStart(2, '0')}`
      if (dow === '*') { preset.value = 'daily'; timeOfDay.value = formatted; return }
      if (dow === '1-5') { preset.value = 'weekdays'; timeOfDay.value = formatted; return }
      if (/^[0-7]$/.test(dow)) { preset.value = 'weekly'; weekday.value = dow === '7' ? '0' : dow; timeOfDay.value = formatted; return }
    }
  }
  preset.value = 'custom'
  customCron.value = trimmed
}

watch([open, () => props.mode, () => props.job], ([isOpen, mode, j]) => {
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
    if (j.arrival) preset.value = 'arrival-only'
  }
})

watch([() => detailQuery.data.value, open], ([detail, isOpen]) => {
  if (!detail || props.mode !== 'edit' || !isOpen) return
  instruction.value = detail.instruction ?? ''
  if (detail.once) { preset.value = 'once'; onceLocal.value = detail.once.slice(0, 16) }
  else if (detail.cron) applyCronToPreset(detail.cron)
  else if (props.job?.arrival) preset.value = 'arrival-only'
}, { immediate: true })

const computedCron = computed<string | null>(() => {
  if (preset.value === 'once' || preset.value === 'arrival-only') return null
  if (preset.value === 'custom') return customCron.value.trim() || null
  if (preset.value === 'hourly') return '0 * * * *'
  if (preset.value === 'interval') return `*/${intervalMinutes.value} * * * *`
  const [hhRaw, mmRaw] = timeOfDay.value.split(':')
  const h = Math.max(0, Math.min(23, Number.parseInt(hhRaw ?? '8', 10) || 0))
  const m = Math.max(0, Math.min(59, Number.parseInt(mmRaw ?? '0', 10) || 0))
  if (preset.value === 'daily') return `${m} ${h} * * *`
  if (preset.value === 'weekdays') return `${m} ${h} * * 1-5`
  if (preset.value === 'weekly') return `${m} ${h} * * ${weekday.value}`
  return customCron.value.trim() || null
})

const computedOnce = computed<string | null>(() => (preset.value === 'once' ? onceLocal.value.trim() || null : null))
const debouncedPreview = refDebounced(computed(() => ({ cron: computedCron.value, once: computedOnce.value, timeZone: timeZone.value.trim() || 'UTC' })), 250)

const preview = shallowRef<SchedulePreview | null>(null)
watch([open, debouncedPreview], async ([isOpen, input], _prev, onCleanup) => {
  if (!isOpen) return
  if (!input.cron && !input.once) { preview.value = null; return }
  let cancelled = false
  onCleanup(() => { cancelled = true })
  try {
    const res = await previewJobSchedule(input)
    if (!cancelled) preview.value = res
  } catch {
    if (!cancelled) preview.value = null
  }
}, { immediate: true })

const eligibleRooms = computed(() => chat.activeRooms.filter((r) => r.kind === 'Shared' && !r.archivedAt && r.agents.includes(agent.value)))
watch(agent, () => { if (targetRoomId.value && !eligibleRooms.value.some((r) => r.id === targetRoomId.value)) targetRoomId.value = '' })

const instructionRequired = computed(() => (props.mode === 'create' ? true : !detailQuery.data.value?.check && !props.job?.arrival))
const behaviorWarning = computed(() => {
  if (props.mode !== 'edit' || !props.job || (!props.job.yolo && (props.job.secrets?.length ?? 0) === 0)) return false
  const d = detailQuery.data.value
  return Boolean(d && ((d.instruction ?? '') !== instruction.value.trim() || (props.job.targetRoomId ?? '') !== targetRoomId.value))
})
const canSubmit = computed(() => {
  if (props.busy || !name.value.trim()) return false
  if (props.mode === 'create' && !agent.value) return false
  if (instructionRequired.value && !instruction.value.trim()) return false
  if (!props.job?.arrival && !computedCron.value && !computedOnce.value) return false
  return !(preview.value && !preview.value.valid)
})

const scheduleOptions = computed(() => [
  ...(props.job?.arrival ? [{ id: 'arrival-only' as const, label: 'Arrival only' }] : []),
  { id: 'daily' as const, label: 'Daily' },
  { id: 'weekdays' as const, label: 'Weekdays' },
  { id: 'weekly' as const, label: 'Weekly' },
  { id: 'hourly' as const, label: 'Hourly' },
  { id: 'interval' as const, label: 'Every N min' },
  { id: 'once' as const, label: 'One-time' },
  { id: 'custom' as const, label: 'Custom cron' },
])

function submit() {
  if (!canSubmit.value) return
  const shared = {
    name: name.value.trim(),
    cron: computedCron.value,
    once: computedOnce.value,
    timeZone: timeZone.value.trim() || 'UTC',
    targetRoomId: targetRoomId.value || null,
    notify: notify.value,
    denyAndCarryOn: denyAndCarryOn.value,
  }
  if (props.mode === 'create') {
    emit('create', { ...shared, agent: agent.value, instruction: instruction.value.trim() })
  } else if (props.job) {
    emit('update', { jobId: props.job.id, input: { ...shared, instruction: instruction.value.trim() || null } })
  }
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-xl">
      <DialogHeader>
        <DialogTitle>{{ mode === 'create' ? 'New scheduled job' : `Edit ${job?.name ?? 'job'}` }}</DialogTitle>
        <DialogDescription>Configure when the agent runs and what instruction it executes.</DialogDescription>
      </DialogHeader>

      <Skeleton v-if="mode === 'edit' && detailQuery.isPending.value" class="h-48 rounded-xl" />

      <form v-else class="flex flex-col gap-4" @submit.prevent="submit">
        <div class="flex flex-col gap-1.5">
          <Label :for="`${idPrefix}-name`">Job name</Label>
          <Input :id="`${idPrefix}-name`" v-model="name" maxlength="80" placeholder="Morning summary, Weekly review…" required />
        </div>

        <div class="grid gap-3 sm:grid-cols-2">
          <div class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-agent`">Agent</Label>
            <Select v-model="agent" :disabled="mode === 'edit' || agents.length === 0">
              <SelectTrigger :id="`${idPrefix}-agent`" class="w-full"><SelectValue placeholder="Select an agent" /></SelectTrigger>
              <SelectContent>
                <SelectItem v-for="a in agents" :key="a.id" :value="a.id">{{ a.displayName }}</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-room`">Post output in</Label>
            <Select v-model="selectedRoomId">
              <SelectTrigger :id="`${idPrefix}-room`" class="w-full"><SelectValue placeholder="Private chat with agent" /></SelectTrigger>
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
                <Button v-for="opt in scheduleOptions" :key="opt.id" type="button" size="sm" :data-schedule-preset="opt.id" class="pointer-coarse:min-h-11" :variant="preset === opt.id ? 'default' : 'outline'" @click="preset = opt.id">
                  {{ opt.label }}
                </Button>
              </div>
            </div>

            <div v-if="preset === 'daily' || preset === 'weekdays' || preset === 'weekly'" class="flex flex-wrap items-center gap-3">
              <Select v-if="preset === 'weekly'" v-model="weekday">
                <SelectTrigger aria-label="Day of week" class="w-36"><SelectValue /></SelectTrigger>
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
              <Input v-model="timeOfDay" type="time" data-schedule-time class="w-36" aria-label="Time of day" />
            </div>

            <div v-else-if="preset === 'interval'" class="flex items-center gap-2">
              <span class="text-sm text-muted-foreground">Every</span>
              <Select v-model="intervalMinutes">
                <SelectTrigger aria-label="Interval minutes" class="w-36"><SelectValue /></SelectTrigger>
                <SelectContent>
                  <SelectItem v-for="m in intervalOptions" :key="m" :value="m">{{ m }} minutes</SelectItem>
                </SelectContent>
              </Select>
            </div>

            <div v-else-if="preset === 'once'">
              <Input v-model="onceLocal" type="datetime-local" aria-label="One-time run date and time" />
            </div>

            <div v-else-if="preset === 'custom'">
              <Input v-model="customCron" data-schedule-custom-cron autocorrect="off" autocapitalize="none" spellcheck="false" class="font-mono text-sm" placeholder="0 8 * * 1-5" aria-label="5-field cron expression" />
            </div>

            <p v-if="preview?.valid" class="text-xs text-muted-foreground">
              <span class="font-medium text-foreground">{{ preview.description }}</span>
              <template v-if="preview.nextRuns.length"> · Next: {{ when(preview.nextRuns[0], timeZone) }}</template>
            </p>
            <p v-else-if="preview && !preview.valid" class="text-xs text-destructive" role="alert">{{ preview.error }}</p>
          </template>
        </div>

        <div class="flex flex-col gap-1.5">
          <div class="flex items-center justify-between">
            <Label :for="`${idPrefix}-instruction`">Prompt / instruction</Label>
            <span class="text-xs text-muted-foreground tabular-nums">{{ instruction.length }} / 4,000</span>
          </div>
          <Textarea :id="`${idPrefix}-instruction`" v-model="instruction" rows="4" maxlength="4000" class="min-h-24" placeholder="Summarize unread emails from today and highlight any urgent action items." />
        </div>

        <div class="flex items-center gap-2 text-sm">
          <Checkbox :id="`${idPrefix}-notify`" :model-value="notify" @update:model-value="(v) => { notify = v === true }" />
          <Label :for="`${idPrefix}-notify`" class="cursor-pointer font-normal">Send notifications</Label>
        </div>

        <details data-job-editor-advanced class="group rounded-xl border border-border p-3">
          <summary class="flex cursor-pointer list-none items-center gap-1.5 text-xs font-medium text-muted-foreground select-none pointer-coarse:min-h-11 [&::-webkit-details-marker]:hidden">
            <ChevronRight class="size-3.5 shrink-0 transition-transform group-open:rotate-90" aria-hidden="true" />
            <span>Advanced options</span>
            <span class="ml-auto font-mono text-[0.7rem]">{{ timeZone }}</span>
          </summary>
          <div class="mt-3 flex flex-col gap-3">
            <div class="flex flex-col gap-1">
              <Label :for="`${idPrefix}-tz`" class="text-xs text-muted-foreground">Time zone (IANA)</Label>
              <Input :id="`${idPrefix}-tz`" v-model="timeZone" autocorrect="off" autocapitalize="none" spellcheck="false" class="h-8 text-xs" placeholder="America/New_York" />
            </div>
            <div class="flex items-center gap-2 text-sm">
              <Checkbox :id="`${idPrefix}-deny`" :model-value="denyAndCarryOn" @update:model-value="(v) => { denyAndCarryOn = v === true }" />
              <Label :for="`${idPrefix}-deny`" class="cursor-pointer font-normal">Deny unapproved tools &amp; continue</Label>
            </div>
          </div>
        </details>

        <p v-if="behaviorWarning" class="rounded-xl border border-status-warning/40 bg-status-warning/10 px-3 py-2 text-xs text-status-warning">
          Changing the prompt or target room will reset Auto-approve and any saved job secrets.
        </p>
        <p v-if="error" class="text-sm text-destructive" role="alert">{{ error }}</p>

        <DialogFooter class="gap-2">
          <Button type="button" variant="outline" class="pointer-coarse:min-h-11" :disabled="busy" @click="open = false">Cancel</Button>
          <Button type="submit" class="pointer-coarse:min-h-11" :disabled="!canSubmit">
            {{ busy ? 'Saving…' : mode === 'create' ? 'Create job' : 'Save changes' }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
