<script setup lang="ts">
import { useIntervalFn, useNow } from '@vueuse/core'
import { computed, onMounted, ref, type VNode } from 'vue'
import { elapsedLabel } from '../lib/elapsed'
import type { SteeringNote } from '../types'
import AgentTag from '@/shared/ui/AgentTag.vue'
import { Button } from '@/shared/ui/button'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'

/**
 * A turn in progress, drawn as a short timeline: what the agent has said between tool calls
 * (`narration`, oldest first; the latest shows, the rest fold), then what it is doing right now, with the step it is on and how long
 * the turn has run.
 */
/**
 * `waiting`: the turn is paused on an approval card below — `you` can decide it, or `someone` else must.
 * `startedAt` (milliseconds) is when the turn began; `step` is shown from 2.
 * `neutral`: a turn rebuilt after a reload that this viewer can say nothing of (no tool, no card): a still "is working" line, no dots, no clock.
 * `stopping`: Stop was pressed and the turn has not ended yet.
 */
const props = withDefaults(defineProps<{ agentName: string; text: string; tool?: string; narration?: string[]; steering?: SteeringNote[]; waiting?: 'you' | 'someone' | 'queued'; listening?: boolean; startedAt?: number; step?: number; neutral?: boolean; stopping?: boolean }>(), {
  narration: () => [],
  steering: () => [],
})
defineEmits<{ sendAway: []; stop: []; steer: [] }>()

const VISIBLE = 1
// The clock moves a quarter of a minute at a time: the label changes once a minute at most, so this is a cheap re-render, not a ticking line.
const now = useNow({ scheduler: (update) => useIntervalFn(update, 15_000) })
const elapsed = computed(() => (props.startedAt === undefined ? '' : elapsedLabel(now.value.getTime() - props.startedAt)))
const stepText = computed(() => (props.step !== undefined && props.step > 1 ? `step ${props.step}` : ''))
const expanded = ref(false)
const hidden = computed(() => (expanded.value ? 0 : Math.max(0, props.narration.length - VISIBLE)))
const shown = computed(() => props.narration.slice(hidden.value).map((line, i) => ({ line, index: hidden.value + i })))
const folded = computed(() => props.narration.length > VISIBLE)

/** A step that is added while the bubble is on the page rises into place; the ones it opened with don't. */
let onPage = false
onMounted(() => (onPage = true))
function arrive(vnode: VNode) {
  if (onPage && !expanded.value && vnode.el instanceof HTMLElement) vnode.el.dataset.arrive = ''
}
</script>

<template>
  <article class="flex gap-2.5" aria-live="polite" :aria-label="`${agentName} is answering`">
    <SpeakerAvatar :name="agentName" agent working class="mt-0.5 max-sm:hidden" />
    <div class="flex min-w-0 flex-1 flex-col items-start gap-1.5 sm:gap-1">
      <header class="flex items-center gap-2 px-1 text-sm">
        <SpeakerAvatar :name="agentName" agent working size="sm" class="sm:hidden" />
        <span class="font-semibold text-foreground">{{ agentName }}</span>
        <AgentTag />
        <!-- Anyone in the chat can stop a running turn. A listening turn (an untagged message to an engaged agent) can also be sent away. -->
        <Button v-if="!neutral" data-stop type="button" variant="ghost" size="sm" class="h-auto rounded-pill px-2 py-0.5 text-xs text-muted-foreground" :disabled="stopping" @click="$emit('stop')">{{ stopping ? 'Stopping…' : 'Stop' }}</Button>
        <Button v-if="!neutral" data-steer type="button" variant="ghost" size="sm" class="h-auto rounded-pill px-2 py-0.5 text-xs text-muted-foreground" @click="$emit('steer')">Steer</Button>
        <Button v-if="listening" data-send-away type="button" variant="ghost" size="sm" class="h-auto rounded-pill px-2 py-0.5 text-xs text-muted-foreground" @click="$emit('sendAway')">Dismiss</Button>
      </header>
      <div class="message-prose flex w-fit max-w-full flex-col gap-2.5 rounded-2xl rounded-tl-md bg-bubble-agent px-4 py-3 text-bubble-agent-foreground">
        <div v-if="narration.length || steering.length || !text" class="flex flex-col items-start gap-1">
          <button
            v-if="folded"
            type="button"
            data-narration-toggle
            class="-mx-1.5 flex min-h-7 items-center rounded-md px-1.5 text-xs font-semibold text-bubble-agent-foreground/75 transition-colors hover:bg-bubble-agent-foreground/8 pointer-coarse:min-h-11"
            :aria-expanded="expanded"
            @click="expanded = !expanded"
          >
            {{ expanded ? 'Show fewer' : `+${narration.length - VISIBLE} earlier` }}
          </button>
          <ol class="worklog">
            <li v-for="step in shown" :key="step.index" class="step" @vue:mounted="arrive">
              <span data-narration-line class="line-clamp-4 text-bubble-agent-foreground/75">{{ step.line }}</span>
            </li>
            <li v-for="(note, i) in steering" :key="`${note.at}:${note.by}:${i}`" class="step step-steer" @vue:mounted="arrive">
              <span data-steering-note class="text-bubble-agent-foreground/85">Steered by {{ note.byName }}: {{ note.text }}</span>
            </li>
            <li v-if="!text && waiting" class="step step-waiting">
              <span>{{ waiting === 'you' ? 'Waiting for your approval' : waiting === 'queued' ? 'Queued to continue' : 'Waiting for approval' }}</span>
              <span v-if="elapsed" class="clock" aria-hidden="true"> · {{ elapsed }}</span>
            </li>
            <li v-else-if="!text" class="step step-now">
              <span v-if="tool">Using <code class="font-mono text-[0.85em]">{{ tool }}</code>…</span>
              <span v-else-if="neutral">{{ agentName }} is working</span>
              <span v-else class="inline-flex items-center gap-2 align-middle">
                <span>{{ agentName }} is thinking</span>
                <span class="dots" aria-hidden="true"><i /><i /><i /></span>
              </span>
              <!-- The step is announced with the tool; the clock never is (it would speak every quarter minute). -->
              <span v-if="stepText" class="nowrap"><span aria-hidden="true"> ·</span> {{ stepText }}</span>
              <span v-if="elapsed && !neutral" class="clock" aria-hidden="true"> · {{ elapsed }}</span>
            </li>
          </ol>
        </div>
        <div v-if="text" class="whitespace-pre-wrap">
          <span>{{ text }}</span>
          <span class="caret" aria-hidden="true" />
        </div>
      </div>
    </div>
  </article>
</template>

<style scoped>
.caret {
  display: inline-block;
  width: 0.45em;
  height: 1em;
  margin-left: 0.15em;
  vertical-align: -0.12em;
  border-radius: var(--radius-xs);
  background: var(--hearth);
  animation: blink 1.1s steps(2, start) infinite;
}

/* The work log: a rail with a mark for each step. Finished steps are quiet; the live one is the ember. */
.worklog {
  display: flex;
  flex-direction: column;
  list-style: none;
  padding-left: 0;
  font-size: 0.875rem;
  line-height: 1.4;
}
.worklog .step {
  position: relative;
  margin-top: 0;
  padding: 0.2rem 0 0.2rem 1.25rem;
}
.step::before {
  content: '';
  position: absolute;
  left: 0.1875rem;
  top: 0.62rem;
  width: 0.4375rem;
  height: 0.4375rem;
  border-radius: 50%;
  background: color-mix(in oklab, currentColor 38%, var(--bubble-agent));
}
/* The rail joins each mark to the next one down. */
.step:not(:last-child)::after {
  content: '';
  position: absolute;
  left: calc(0.1875rem + 0.21875rem - 1px);
  top: 1.2rem;
  bottom: -0.5rem;
  width: 2px;
  border-radius: 1px;
  background: color-mix(in oklab, currentColor 18%, transparent);
}
.step-now { font-weight: 600; }
.step-steer::before { background: var(--hearth); }
.clock { font-weight: 400; font-variant-numeric: tabular-nums; white-space: nowrap; }
.nowrap { white-space: nowrap; }
.step-now::before {
  left: 0.0625rem;
  top: 0.5rem;
  width: 0.6875rem;
  height: 0.6875rem;
  background: var(--hearth);
  animation: ember-pulse 1.8s ease-out infinite;
}

/* Paused on a decision: a steady lavender mark, no ember, no motion. */
.step-waiting { font-weight: 600; color: var(--notice-strong); }
.step-waiting::before {
  left: 0.0625rem;
  top: 0.5rem;
  width: 0.6875rem;
  height: 0.6875rem;
  background: transparent;
  border: 2px solid var(--notice-strong);
}

.step[data-arrive] { animation: rise-in var(--motion-base) var(--ease-settle) both; }

.dots { display: inline-flex; gap: 3px; }
.dots i {
  width: 0.3rem;
  height: 0.3rem;
  border-radius: 50%;
  background: currentColor;
  animation: hop 1.2s ease-in-out infinite;
}
.dots i:nth-child(2) { animation-delay: 0.15s; }
.dots i:nth-child(3) { animation-delay: 0.3s; }

@keyframes blink { to { visibility: hidden; } }
@keyframes hop {
  0%, 60%, 100% { opacity: 0.35; translate: 0 0; }
  30% { opacity: 0.9; translate: 0 -3px; }
}
</style>
