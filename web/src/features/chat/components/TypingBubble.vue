<script setup lang="ts">
import { Wrench } from '@lucide/vue'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'

defineProps<{ agentName: string; text: string; tool?: string }>()
</script>

<template>
  <article class="flex gap-2.5" aria-live="polite" :aria-label="`${agentName} is answering`">
    <SpeakerAvatar :name="agentName" agent class="mt-0.5 max-sm:hidden" />
    <div class="flex min-w-0 flex-1 flex-col items-start gap-1">
      <header class="flex items-center gap-2 px-1 text-sm font-semibold text-foreground">
        <SpeakerAvatar :name="agentName" agent size="sm" class="sm:hidden" />
        {{ agentName }}
      </header>
      <div class="message-prose w-fit max-w-full rounded-2xl rounded-tl-md bg-bubble-agent px-4 py-2.5 whitespace-pre-wrap text-bubble-agent-foreground">
        <template v-if="text">
          <span>{{ text }}</span>
          <span class="caret" aria-hidden="true" />
        </template>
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
.dots i {
  width: 5px;
  height: 5px;
  border-radius: 50%;
  background: currentColor;
  opacity: 0.35;
  animation: hop 1.2s ease-in-out infinite;
}
.dots i:nth-child(2) { animation-delay: 0.15s; }
.dots i:nth-child(3) { animation-delay: 0.3s; }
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
