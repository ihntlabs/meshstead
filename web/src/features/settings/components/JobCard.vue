<script setup lang="ts">
import { computed, useTemplateRef } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import type { Job } from '../jobsApi'

/**
 * One job: what it is, when it next runs, what its last run did, and what can be done to it. The server decides what may be done
 * (`canPause`, `canResume`, `canRunNow`), so an action shows only when it would work; the sentence for a paused one-shot that cannot
 * be resumed is the server's own, shown as it is.
 */
const props = defineProps<{ job: Job; agentName: string; jobsPaused: boolean; dailyTokens: number; busy: boolean }>()
const emit = defineEmits<{ pause: []; resume: []; run: []; edit: []; delete: [] }>()

/** After an action the page puts focus back on the card, since the button that was pressed may be gone. */
const card = useTemplateRef<{ $el: HTMLElement }>('card')
defineExpose({ focus: () => card.value?.$el.focus() })

const fmt = (n: number) => n.toLocaleString('en-US')
/** A time in the zone the job's schedule is in, with the zone's name, so "8:00 AM EST" sits beside "Mondays at 8:00 · America/New_York". */
function when(iso: string) {
  const options: Intl.DateTimeFormatOptions = { weekday: 'short', month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit', timeZoneName: 'short' }
  try {
    return new Date(iso).toLocaleString('en-US', { ...options, timeZone: props.job.timeZone })
  } catch {
    // A zone this browser does not know: the viewer's own, named, rather than no time at all.
    return new Date(iso).toLocaleString('en-US', options)
  }
}

/** A tick is a minute, so a run within two minutes of its time was on time. */
const LATE_AFTER = 120

function span(seconds: number) {
  const minutes = Math.round(seconds / 60)
  if (minutes < 60) return `${minutes} minute${minutes === 1 ? '' : 's'}`
  const hours = Math.round(seconds / 3600)
  return `${hours} hour${hours === 1 ? '' : 's'}`
}

const pill = computed(() => {
  if (props.job.state === 'done') return { label: 'Done', variant: 'secondary' as const }
  if (props.job.state === 'paused') return { label: 'Paused', variant: 'outline' as const }
  return props.job.running ? { label: 'Running', variant: 'default' as const } : { label: 'On', variant: 'default' as const }
})

const OUTCOMES = {
  posted: 'Posted',
  'nothing-new': 'Nothing new, so nothing was posted',
  failed: 'Failed',
  'over-budget': 'Skipped',
} as const

/** What the stored last run says, in words; null when it has never run. */
const last = computed(() => {
  const l = props.job.last
  if (!l) return null
  const late = l.lateSeconds >= LATE_AFTER ? ` · ${span(l.lateSeconds)} late` : ''
  return { line: `${OUTCOMES[l.outcome]} · ${when(l.ranAt)}${late}`, reason: l.reason }
})

/** When it next runs, or what it is waiting for. Null for a job that is done: it has no next run. */
const next = computed(() => {
  const j = props.job
  if (j.state === 'done') return null
  if (j.state === 'paused') return j.canResume ? "It won't run until it is resumed." : j.resumeRefusal
  if (j.running) return 'Running now.'
  if (!j.nextRunAt) return null
  if (new Date(j.nextRunAt).getTime() > Date.now()) return `Next run: ${when(j.nextRunAt)}`
  return props.jobsPaused ? `Was due ${when(j.nextRunAt)}. Runs once jobs are turned back on.` : 'Due now.'
})
</script>

<template>
  <Card ref="card" :data-job="job.id" tabindex="-1" class="outline-none">
    <CardHeader>
      <CardTitle class="flex flex-wrap items-center gap-2">
        <span class="min-w-0 break-words">{{ job.name }}</span>
        <Badge data-pill :variant="pill.variant">{{ pill.label }}</Badge>
      </CardTitle>
      <CardDescription class="break-words">{{ agentName }} · {{ job.schedule }}</CardDescription>
    </CardHeader>
    <CardContent class="flex flex-col gap-3">
      <div class="flex flex-col gap-1 text-sm">
        <p v-if="job.state === 'paused' && job.pausedWhy" data-paused-why class="break-words">{{ job.pausedWhy }}</p>
        <p v-if="next" data-next class="break-words">{{ next }}</p>
        <p data-last class="text-muted-foreground">
          <template v-if="last">
            {{ last.line }}<template v-if="last.reason"> <span data-reason class="block break-words">{{ last.reason }}</span></template>
          </template>
          <template v-else>It hasn't run yet.</template>
        </p>
        <p data-tokens class="text-muted-foreground tabular-nums">{{ fmt(job.tokensToday) }} of {{ fmt(dailyTokens) }} tokens used today</p>
      </div>
      <div class="flex flex-wrap gap-2">
        <Button v-if="job.canPause" variant="outline" size="sm" :disabled="busy" :aria-label="`Pause ${job.name}`" @click="emit('pause')">Pause</Button>
        <Button v-if="job.canResume" variant="outline" size="sm" :disabled="busy" :aria-label="`Resume ${job.name}`" @click="emit('resume')">Resume</Button>
        <Button v-if="job.canRunNow" variant="outline" size="sm" :disabled="busy" :aria-label="`Run now ${job.name}`" @click="emit('run')">Run now</Button>
        <Button variant="outline" size="sm" :disabled="busy" :aria-label="`Edit in chat ${job.name}`" @click="emit('edit')">Edit in chat</Button>
        <Button variant="destructive" size="sm" :disabled="busy" :aria-label="`Delete ${job.name}`" @click="emit('delete')">Delete</Button>
      </div>
    </CardContent>
  </Card>
</template>
