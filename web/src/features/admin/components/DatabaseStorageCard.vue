<script setup lang="ts">
import { Database, RefreshCw } from '@lucide/vue'
import { useQuery } from '@tanstack/vue-query'
import { computed, shallowRef } from 'vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Skeleton } from '@/shared/ui/skeleton'
import { getAdminStorage } from '../api'

const DEFAULT_VISIBLE = 5
const expanded = shallowRef(false)

const storageQuery = useQuery({
  queryKey: keys.adminStorage.root(),
  queryFn: getAdminStorage,
})

const storage = computed(() => storageQuery.data.value)
const error = computed(() =>
  storageQuery.error.value
    ? storageQuery.error.value instanceof ApiError
      ? storageQuery.error.value.message
      : 'Could not load database storage metrics.'
    : null,
)

const visibleTables = computed(() => {
  const rows = storage.value?.tables ?? []
  return expanded.value ? rows : rows.slice(0, DEFAULT_VISIBLE)
})

const canToggleExpand = computed(() => (storage.value?.tables.length ?? 0) > DEFAULT_VISIBLE)

function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B'
  const units = ['B', 'KB', 'MB', 'GB', 'TB']
  let value = bytes
  let unit = 0
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024
    unit++
  }
  const decimals = unit === 0 || value >= 100 ? 0 : value >= 10 ? 1 : 2
  return `${value.toFixed(decimals)} ${units[unit]}`
}

function formatCount(n: number): string {
  return Number.isFinite(n) ? n.toLocaleString() : '0'
}

function formatAutovacuum(iso: string | null): string {
  if (!iso) return 'Never'
  const parsed = new Date(iso)
  if (Number.isNaN(parsed.getTime())) return 'Unknown'
  return parsed.toLocaleString(undefined, { dateStyle: 'short', timeStyle: 'short' })
}
</script>

<template>
  <section
    class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft sm:p-5"
    aria-label="PostgreSQL storage"
    data-database-storage
  >
    <div class="flex flex-wrap items-start justify-between gap-3">
      <div class="flex min-w-0 items-start gap-3.5">
        <span class="grid size-11 shrink-0 place-items-center rounded-xl bg-secondary text-secondary-foreground" aria-hidden="true">
          <Database class="size-5" />
        </span>
        <div class="flex min-w-0 flex-col gap-0.5">
          <h2 class="text-sm font-semibold text-card-foreground">Database storage</h2>
          <p class="text-xs text-muted-foreground">PostgreSQL size, table footprint, dead tuples, and autovacuum history.</p>
        </div>
      </div>
      <Button
        type="button"
        variant="outline"
        size="sm"
        class="shrink-0"
        data-storage-refresh
        :disabled="storageQuery.isFetching.value"
        @click="storageQuery.refetch()"
      >
        <RefreshCw class="size-3.5" :class="storageQuery.isFetching.value ? 'animate-spin' : ''" aria-hidden="true" />
        <span>Refresh</span>
      </Button>
    </div>

    <p v-if="error" role="alert" data-storage-error class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm text-destructive">
      {{ error }}
    </p>

    <div v-else-if="storageQuery.isPending.value" class="flex flex-col gap-2" aria-busy="true" aria-label="Loading database storage">
      <div class="grid grid-cols-1 gap-2 sm:grid-cols-3">
        <Skeleton class="h-14 rounded-xl" />
        <Skeleton class="h-14 rounded-xl" />
        <Skeleton class="h-14 rounded-xl" />
      </div>
      <Skeleton class="h-24 rounded-xl" />
    </div>

    <template v-else-if="storage">
      <dl class="grid grid-cols-1 gap-2 sm:grid-cols-3">
        <div class="rounded-xl border bg-background/60 px-3.5 py-2.5">
          <dt class="text-xs text-muted-foreground">Database total</dt>
          <dd data-storage-db-total class="mt-0.5 font-mono text-sm font-semibold text-card-foreground">
            {{ formatBytes(storage.databaseTotalBytes) }}
          </dd>
        </div>
        <div class="rounded-xl border bg-background/60 px-3.5 py-2.5">
          <dt class="text-xs text-muted-foreground">Measured tables</dt>
          <dd data-storage-tables-total class="mt-0.5 font-mono text-sm font-semibold text-card-foreground">
            {{ formatBytes(storage.measuredTablesBytes) }}
          </dd>
        </div>
        <div class="rounded-xl border bg-background/60 px-3.5 py-2.5">
          <dt class="text-xs text-muted-foreground">User tables</dt>
          <dd data-storage-table-count class="mt-0.5 font-mono text-sm font-semibold text-card-foreground">
            {{ formatCount(storage.tableCount) }}
          </dd>
        </div>
      </dl>

      <div v-if="visibleTables.length" class="overflow-x-auto rounded-xl border">
        <table class="w-full min-w-[36rem] border-collapse text-left text-xs">
          <thead class="border-b bg-muted/40 text-muted-foreground">
            <tr>
              <th scope="col" class="px-3 py-2 font-medium">Table</th>
              <th scope="col" class="px-3 py-2 text-right font-medium">Total</th>
              <th scope="col" class="px-3 py-2 text-right font-medium">Data</th>
              <th scope="col" class="px-3 py-2 text-right font-medium">Indexes</th>
              <th scope="col" class="px-3 py-2 text-right font-medium">Live rows</th>
              <th scope="col" class="px-3 py-2 text-right font-medium">Dead rows</th>
              <th scope="col" class="px-3 py-2 font-medium">Last autovacuum</th>
            </tr>
          </thead>
          <tbody class="divide-y">
            <tr v-for="row in visibleTables" :key="row.tableName" data-storage-row class="text-card-foreground">
              <td class="px-3 py-2 font-mono font-medium">{{ row.tableName }}</td>
              <td class="px-3 py-2 text-right font-mono">{{ formatBytes(row.totalBytes) }}</td>
              <td class="px-3 py-2 text-right font-mono text-muted-foreground">{{ formatBytes(row.tableBytes) }}</td>
              <td class="px-3 py-2 text-right font-mono text-muted-foreground">{{ formatBytes(row.indexBytes) }}</td>
              <td class="px-3 py-2 text-right font-mono">{{ formatCount(row.liveRows) }}</td>
              <td class="px-3 py-2 text-right font-mono text-muted-foreground">{{ formatCount(row.deadRows) }}</td>
              <td class="px-3 py-2 whitespace-nowrap text-muted-foreground">{{ formatAutovacuum(row.lastAutovacuum) }}</td>
            </tr>
          </tbody>
        </table>
      </div>
      <p v-else class="text-xs text-muted-foreground">No user tables found in the current schema.</p>

      <div v-if="canToggleExpand" class="flex justify-start">
        <Button
          type="button"
          variant="outline"
          size="sm"
          data-storage-expand
          @click="expanded = !expanded"
        >
          {{ expanded ? 'Show top 5 tables' : `Show all ${storage.tables.length} tables` }}
        </Button>
      </div>
    </template>
  </section>
</template>
