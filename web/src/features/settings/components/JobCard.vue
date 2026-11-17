<script setup lang="ts">
import { computed, useTemplateRef } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import type { Job } from '../jobsApi'
import { lastRunLine, statePill, when as whenIn } from '../jobWords'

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
/** A time in the job's own zone (the words are `jobWords.ts`'s, shared with the admin's table). */
const when = (iso: string) => whenIn(iso, props.job.timeZone)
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
