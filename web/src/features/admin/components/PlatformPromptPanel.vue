<script setup lang="ts">
import { useQuery } from '@tanstack/vue-query'
import { computed } from 'vue'
import { keys } from '@/shared/query/keys'
import { getPlatformPrompt } from '../api'

const props = defineProps<{ agentId: string }>()

const prompt = useQuery({
  queryKey: computed(() => keys.agents.platformPrompt(props.agentId)),
  queryFn: () => getPlatformPrompt(props.agentId),
})
const data = computed(() => prompt.data.value ?? null)
</script>

<template>
  <!-- Only once the answer has arrived: a panel that says nothing yet would only be a placeholder for a question. -->
  <details v-if="data" class="rounded-xl border bg-muted/40">
    <summary class="cursor-pointer select-none px-3.5 py-3 font-semibold">What every agent is told</summary>
    <div class="flex flex-col gap-4 px-3.5 pb-3.5">
      <div>
        <p class="text-sm font-semibold">Who this agent is</p>
        <pre class="mt-1 whitespace-pre-wrap font-mono text-sm leading-relaxed">{{ data.nameLine }}</pre>
      </div>
      <div v-for="block in data.blocks" :key="block.key" data-block>
        <p class="text-sm font-semibold">{{ block.title }}</p>
        <pre data-block-text class="mt-1 whitespace-pre-wrap font-mono text-sm leading-relaxed">{{ block.text }}</pre>
      </div>
      <div>
        <p class="text-sm font-semibold">Each turn also adds:</p>
        <pre data-tail-example class="mt-1 whitespace-pre-wrap font-mono text-sm leading-relaxed">{{ data.tailExample }}</pre>
      </div>
      <div>
        <p class="text-sm font-semibold">On a turn it may pass, it is also told:</p>
        <pre data-listening-example class="mt-1 whitespace-pre-wrap font-mono text-sm leading-relaxed">{{ data.listeningExample }}</pre>
      </div>
    </div>
  </details>
</template>
