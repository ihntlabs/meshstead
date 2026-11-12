<script setup lang="ts">
import { Wrench } from '@lucide/vue'
import { computed, ref } from 'vue'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'

/** `narration`: what the agent said between tool calls this turn, oldest first. The last few show; the rest fold. */
const props = withDefaults(defineProps<{ agentName: string; text: string; tool?: string; narration?: string[] }>(), {
  narration: () => [],
})

const VISIBLE = 4
const expanded = ref(false)
const hidden = computed(() => (expanded.value ? 0 : Math.max(0, props.narration.length - VISIBLE)))
const shown = computed(() => props.narration.slice(hidden.value))
const folded = computed(() => props.narration.length > VISIBLE)
</script>

<template>
  <article class="flex gap-2.5" aria-live="polite" :aria-label="`${agentName} is answering`">
    <SpeakerAvatar :name="agentName" agent class="mt-0.5 max-sm:hidden" />
    <div class="flex min-w-0 flex-1 flex-col items-start gap-1">
      <header class="flex items-center gap-2 px-1 text-sm font-semibold text-foreground">
        <SpeakerAvatar :name="agentName" agent size="sm" class="sm:hidden" />
        {{ agentName }}
      </header>
      <div class="message-prose flex w-fit max-w-full flex-col gap-2 rounded-2xl rounded-tl-md bg-bubble-agent px-4 py-2.5 whitespace-pre-wrap text-bubble-agent-foreground">
        <div v-if="narration.length" class="flex flex-col items-start gap-1">
          <button
            v-if="folded"
            type="button"
            data-narration-toggle
            class="-mx-1.5 flex min-h-7 items-center rounded-md px-1.5 text-xs whitespace-normal font-semibold text-bubble-agent-foreground/75 hover:bg-bubble-agent-foreground/8 pointer-coarse:min-h-11"
            :aria-expanded="expanded"
            @click="expanded = !expanded"
          >
            {{ expanded ? 'Show fewer' : `+${narration.length - VISIBLE} earlier` }}
          </button>
          <ol class="worklog flex flex-col">
            <li v-for="(line, i) in shown" :key="hidden + i" data-narration-line class="line-clamp-4 text-sm leading-snug text-bubble-agent-foreground/75">{{ line }}</li>
          </ol>
        </div>
        <div v-if="text">
          <span>{{ text }}</span>
          <span class="caret" aria-hidden="true" />
        </div>
        <span v-else-if="tool" class="flex items-center gap-2 text-sm">
          <span class="grid size-6 place-items-center rounded-lg bg-avatar-agent text-avatar-agent-foreground" aria-hidden="true">
            <Wrench class="size-3.5 tool-turn" />
          </span>
          <span>Using <code class="font-mono text-[0.85em]">{{ tool }}</code>…</span>
        </span>
        <span v-else class="flex items-center gap-2 text-sm">
          <span>{{ agentName }} is thinking</span>
          <span class="dots" aria-hidden="true"><i /><i /><i /></span>
        </span>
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
.dots { display: inline-flex; gap: 3px; }
/* The work log: a thin rail down the left of the earlier lines, newest at the bottom. */
.worklog li {
  border-left: 2px solid color-mix(in oklab, currentColor 22%, transparent);
  padding: 0.15rem 0 0.15rem 0.75rem;
}
.tool-turn { animation: wiggle 1.6s ease-in-out infinite; }
@keyframes blink { to { visibility: hidden; } }
@keyframes hop {
  0%, 60%, 100% { opacity: 0.35; translate: 0 0; }
  30% { opacity: 0.9; translate: 0 -3px; }
}
@keyframes wiggle {
  0%, 100% { rotate: 0deg; }
  50% { rotate: -20deg; }
}
</style>
