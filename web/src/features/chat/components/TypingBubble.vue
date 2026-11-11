<script setup lang="ts">
defineProps<{ agentName: string; text: string; tool?: string }>()
</script>

<template>
  <article class="flex flex-col gap-1.5" aria-live="polite" :aria-label="`${agentName} is answering`">
    <header class="text-sm font-semibold text-foreground">{{ agentName }}</header>
    <div class="message-prose rounded-2xl bg-accent px-4 py-3 whitespace-pre-wrap text-accent-foreground">
      <span v-if="text">{{ text }}</span>
      <span v-else-if="tool" class="font-sans text-sm text-accent-foreground/75">Using {{ tool }}…</span>
      <span v-else class="font-sans text-sm text-accent-foreground/75">{{ agentName }} is thinking</span>
      <span class="caret" aria-hidden="true" />
    </div>
  </article>
</template>

<style scoped>
.caret {
  display: inline-block;
  width: 0.5em;
  height: 1.05em;
  margin-left: 0.15em;
  vertical-align: -0.15em;
  border-radius: 1px;
  background: var(--primary);
  animation: blink 1.1s steps(2, start) infinite;
}
@keyframes blink { to { visibility: hidden; } }
</style>
