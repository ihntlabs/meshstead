<script setup lang="ts">
import { Activity } from '@lucide/vue'
import { useQuery } from '@tanstack/vue-query'
import { computed } from 'vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import { listUsage, type UsageRow } from '../api'
import AdminPage from '../components/AdminPage.vue'

// The server's answer. When a refetch fails, the stale table stays and the error line above it says why.
const usage = useQuery({ queryKey: keys.usage.all(), queryFn: () => listUsage() })
const data = computed(() => usage.data.value)

const error = computed(() => (usage.error.value ? (usage.error.value instanceof ApiError ? usage.error.value.message : 'It could not be loaded.') : null))

const fmt = (n: number) => n.toLocaleString('en-US')

const total = (pick: (row: UsageRow) => number) => (data.value ?? []).reduce((sum, row) => sum + pick(row), 0)
</script>

<template>
  <AdminPage title="Usage" description="Tokens your agents used in the last 30 days, by day and model.">
    <!-- Outside the chain below, so a message can never hide the table or the empty state next to it. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>
    <div v-if="usage.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading usage">
      <Skeleton v-for="n in 5" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>
    <Empty v-else-if="data && !data.length" class="rounded-2xl border border-solid bg-card py-12 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><Activity class="size-5" /></EmptyMedia>
        <EmptyTitle class="font-serif text-lg font-semibold text-foreground">No model calls in the last 30 days.</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">Each time an agent answers, its tokens are counted here.</EmptyDescription>
      </EmptyHeader>
    </Empty>
    <!-- Wide numbers scroll sideways inside the card on a phone, rather than squeezing. -->
    <div v-else-if="data" class="overflow-x-auto rounded-2xl border bg-card shadow-soft" tabindex="0" role="region" aria-label="Usage by day and model">
      <table class="w-full min-w-[38rem] border-collapse text-sm tabular-nums">
        <thead>
          <tr class="border-b bg-muted/60 text-left text-muted-foreground">
            <th scope="col" class="px-4 py-2.5 font-semibold">Day</th>
            <th scope="col" class="px-4 py-2.5 font-semibold">Agent</th>
            <th scope="col" class="px-4 py-2.5 font-semibold">Model</th>
            <th scope="col" class="px-4 py-2.5 text-right font-semibold">Calls</th>
            <th scope="col" class="px-4 py-2.5 text-right font-semibold">Input</th>
            <th scope="col" class="px-4 py-2.5 text-right font-semibold">Output</th>
            <th scope="col" class="px-4 py-2.5 text-right font-semibold">Cached</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="(row, i) in data" :key="i" data-row class="border-b transition-colors hover:bg-muted/40">
            <td class="px-4 py-2.5 whitespace-nowrap">{{ row.day }}</td>
            <td class="px-4 py-2.5 font-semibold">{{ row.agent }}</td>
            <td class="px-4 py-2.5 text-muted-foreground">{{ `${row.provider} / ${row.model}` }}</td>
            <td class="px-4 py-2.5 text-right">{{ fmt(row.calls) }}</td>
            <td class="px-4 py-2.5 text-right">{{ fmt(row.inputTokens) }}</td>
            <td class="px-4 py-2.5 text-right">{{ fmt(row.outputTokens) }}</td>
            <td class="px-4 py-2.5 text-right">{{ fmt(row.cachedInputTokens) }}</td>
          </tr>
          <tr data-total class="bg-muted/60 font-semibold">
            <td colspan="3" class="px-4 py-3">Total</td>
            <td class="px-4 py-3 text-right">{{ fmt(total((row) => row.calls)) }}</td>
            <td class="px-4 py-3 text-right">{{ fmt(total((row) => row.inputTokens)) }}</td>
            <td class="px-4 py-3 text-right">{{ fmt(total((row) => row.outputTokens)) }}</td>
            <td class="px-4 py-3 text-right">{{ fmt(total((row) => row.cachedInputTokens)) }}</td>
          </tr>
        </tbody>
      </table>
    </div>
  </AdminPage>
</template>
