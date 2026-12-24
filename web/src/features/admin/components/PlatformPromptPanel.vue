<script setup lang="ts">
import { useQuery } from '@tanstack/vue-query'
import { computed } from 'vue'
import { keys } from '@/shared/query/keys'
import { getPlatformPrompt, type PromptBlockBudget } from '../api'

const props = defineProps<{ agentId: string }>()

const prompt = useQuery({
  queryKey: computed(() => keys.agents.platformPrompt(props.agentId)),
  queryFn: () => getPlatformPrompt(props.agentId),
})
const data = computed(() => prompt.data.value ?? null)
const budget = computed(() => data.value?.budget ?? null)

const blockBudgetByKey = computed(() => {
  const map = new Map<string, PromptBlockBudget>()
  if (!budget.value?.blocks) return map
  for (const item of budget.value.blocks) {
    map.set(item.key, item)
  }
  return map
})

const totalToneClass = computed(() => {
  const total = budget.value?.totalBaselineTokens
  if (total === undefined) return 'text-foreground'
  if (total <= 4500) return 'text-status-success'
  if (total <= 6000) return 'text-status-warning'
  return 'text-destructive'
})

function formatTokens(tokens: number): string {
  return `~${tokens.toLocaleString()} tok`
}
</script>

<template>
  <!-- Only once the answer has arrived: a panel that says nothing yet would only be a placeholder for a question. -->
  <details v-if="data" class="rounded-xl border border-border bg-muted/40">
    <summary class="flex cursor-pointer select-none flex-wrap items-center justify-between gap-2 px-3.5 py-3 font-semibold">
      <span>Platform system prompt</span>
      <span
        v-if="budget"
        data-harness-budget-summary-pill
        :class="['rounded-pill border border-border bg-card px-2 py-0.5 font-mono text-xs font-medium tabular-nums', totalToneClass]"
      >
        {{ formatTokens(budget.totalBaselineTokens) }} baseline
      </span>
    </summary>
    <div class="flex flex-col gap-4 px-3.5 pb-3.5">
      <div
        v-if="budget"
        data-harness-budget
        class="grid grid-cols-2 gap-2 rounded-lg border border-border bg-card p-3 sm:grid-cols-4"
        aria-label="Harness token budget"
      >
        <div class="flex min-w-0 flex-col justify-between">
          <p class="text-[11px] font-medium uppercase tracking-wide text-muted-foreground">System prompt</p>
          <p data-budget-system class="mt-0.5 font-mono text-sm font-semibold text-foreground tabular-nums">
            {{ formatTokens(budget.systemPromptTokens) }}
          </p>
        </div>
        <div class="flex min-w-0 flex-col justify-between">
          <p class="text-[11px] font-medium uppercase tracking-wide text-muted-foreground">
            Tools ({{ budget.eagerToolCount }} / {{ budget.foldedToolCount }} folded)
          </p>
          <p data-budget-tools class="mt-0.5 font-mono text-sm font-semibold text-foreground tabular-nums">
            {{ formatTokens(budget.eagerToolSchemaTokens) }}
          </p>
        </div>
        <div class="flex min-w-0 flex-col justify-between">
          <p class="text-[11px] font-medium uppercase tracking-wide text-muted-foreground">Skills index</p>
          <p data-budget-skills class="mt-0.5 font-mono text-sm font-semibold text-foreground tabular-nums">
            {{ formatTokens(budget.skillsIndexTokens) }}
          </p>
        </div>
        <div class="flex min-w-0 flex-col justify-between">
          <p class="text-[11px] font-medium uppercase tracking-wide text-muted-foreground">Total baseline</p>
          <p data-budget-total :class="['mt-0.5 font-mono text-sm font-semibold tabular-nums', totalToneClass]">
            {{ formatTokens(budget.totalBaselineTokens) }}
          </p>
        </div>
      </div>
      <div>
        <p class="text-sm font-semibold">Identity</p>
        <pre class="mt-1 whitespace-pre-wrap font-mono text-sm leading-relaxed">{{ data.nameLine }}</pre>
      </div>
      <div v-for="block in data.blocks" :key="block.key" data-block>
        <div class="flex flex-wrap items-center justify-between gap-2">
          <p class="text-sm font-semibold">{{ block.title }}</p>
          <span
            v-if="blockBudgetByKey.get(block.key)"
            data-block-tokens
            class="rounded-pill border border-border bg-card px-2 py-0.5 font-mono text-[11px] font-medium text-muted-foreground tabular-nums"
          >
            {{ formatTokens(blockBudgetByKey.get(block.key)!.estimatedTokens) }}
          </span>
        </div>
        <pre data-block-text class="mt-1 whitespace-pre-wrap font-mono text-sm leading-relaxed">{{ block.text }}</pre>
      </div>
      <div>
        <p class="text-sm font-semibold">Per-turn context:</p>
        <pre data-tail-example class="mt-1 whitespace-pre-wrap font-mono text-sm leading-relaxed">{{ data.tailExample }}</pre>
      </div>
      <div>
        <p class="text-sm font-semibold">Passive thread listening prompt:</p>
        <pre data-listening-example class="mt-1 whitespace-pre-wrap font-mono text-sm leading-relaxed">{{ data.listeningExample }}</pre>
      </div>
    </div>
  </details>
</template>
