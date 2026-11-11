<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { listUsage, type UsageRow } from '../api'
import AdminPage from '../components/AdminPage.vue'

const rows = ref<UsageRow[]>([])

onMounted(async () => (rows.value = await listUsage()))

const fmt = (n: number) => n.toLocaleString('en-US')

const total = (pick: (row: UsageRow) => number) => rows.value.reduce((sum, row) => sum + pick(row), 0)
</script>

<template>
  <AdminPage title="Usage" description="Tokens your agents used in the last 30 days, by day and model.">
    <p v-if="!rows.length">No model calls in the last 30 days.</p>
    <table v-else class="w-full border-collapse text-sm">
      <thead>
        <tr class="border-b text-left text-muted-foreground">
          <th class="py-2 pr-4 font-medium">Day</th>
          <th class="py-2 pr-4 font-medium">Agent</th>
          <th class="py-2 pr-4 font-medium">Model</th>
          <th class="py-2 pr-4 text-right font-medium">Calls</th>
          <th class="py-2 pr-4 text-right font-medium">Input</th>
          <th class="py-2 pr-4 text-right font-medium">Output</th>
          <th class="py-2 text-right font-medium">Cached</th>
        </tr>
      </thead>
      <tbody>
        <tr v-for="(row, i) in rows" :key="i" data-row class="border-b">
          <td class="py-2 pr-4">{{ row.day }}</td>
          <td class="py-2 pr-4">{{ row.agent }}</td>
          <td class="py-2 pr-4">{{ `${row.provider} / ${row.model}` }}</td>
          <td class="py-2 pr-4 text-right">{{ fmt(row.calls) }}</td>
          <td class="py-2 pr-4 text-right">{{ fmt(row.inputTokens) }}</td>
          <td class="py-2 pr-4 text-right">{{ fmt(row.outputTokens) }}</td>
          <td class="py-2 text-right">{{ fmt(row.cachedInputTokens) }}</td>
        </tr>
        <tr data-total class="font-semibold">
          <td colspan="3" class="py-2 pr-4">Total</td>
          <td class="py-2 pr-4 text-right">{{ fmt(total((row) => row.calls)) }}</td>
          <td class="py-2 pr-4 text-right">{{ fmt(total((row) => row.inputTokens)) }}</td>
          <td class="py-2 pr-4 text-right">{{ fmt(total((row) => row.outputTokens)) }}</td>
          <td class="py-2 text-right">{{ fmt(total((row) => row.cachedInputTokens)) }}</td>
        </tr>
      </tbody>
    </table>
  </AdminPage>
</template>
