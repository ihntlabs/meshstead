<script setup lang="ts">
import { Activity, AlertTriangle, CalendarClock, DollarSign, Layers } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { listJobs, setJobsPaused } from '@/features/settings/jobsApi'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import { Badge } from '@/shared/ui/badge'
import { lastRunLine, nextRunLine, statePill } from '@/features/settings/jobWords'
import {
  type AdminJob,
  getAdminCostSummary,
  listAdminJobs,
  listAgents,
  listUsage,
  pauseAdminJob,
  type SpendCapAlertRow,
  type UsageRow,
} from '../api'
import AdminPage from '../components/AdminPage.vue'
import CostGovernanceCard from '../components/CostGovernanceCard.vue'

// The server's answer. When a refetch fails, the stale table stays and the error line above it says why.
const usage = useQuery({ queryKey: keys.usage.all(), queryFn: () => listUsage() })
const data = computed(() => usage.data.value)

const costSummary = useQuery({
  queryKey: keys.usage.costSummary(30),
  queryFn: () => getAdminCostSummary(30),
})
const costs = computed(() => costSummary.data.value)

// The org's switch for scheduled jobs. Its state is read from the same list the Jobs page reads, and saved as soon as it is changed;
// the box shows the server's answer, so a failed save puts it back.
const queryClient = useQueryClient()
const jobsQuery = useQuery({ queryKey: keys.jobs.mine(), queryFn: listJobs })
const jobsPaused = computed(() => jobsQuery.data.value?.jobsPaused ?? false)
const saveJobsPaused = useMutation({
  mutationFn: (paused: boolean) => setJobsPaused(paused),
  onSuccess: () => {
    void queryClient.invalidateQueries({ queryKey: keys.jobs.root() })
    toast.success('Saved.')
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The setting was not saved.'),
})

// Every job in the org: its operating facts, never what it is. Under `keys.jobs.root()`, so the switch above refreshes it too.
const jobs = useQuery({ queryKey: keys.jobs.admin(), queryFn: listAdminJobs })
const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const agentName = (id: string) => agentsQuery.data.value?.find((a) => a.id === id)?.displayName ?? id
/** What the next-run column says, in the owner's Jobs page's own words (`jobWords.ts`); a dash for a job that is paused or done. */
const nextRun = (j: AdminJob) => (j.state === 'on' ? nextRunLine(j, jobsPaused.value, Date.now(), false) : null) ?? '—'

const pause = useMutation({
  mutationFn: (j: AdminJob) => pauseAdminJob(j.id),
  onSuccess: () => toast.success('Paused.'),
  onError: (e) => {
    if (e instanceof ApiError && e.status === 409) toast.error('Could not pause job: it may have just started or is already paused.')
    else if (e instanceof ApiError && e.status === 404) toast.error('Job no longer exists.')
    else toast.error(e instanceof ApiError ? e.message : 'Could not pause job.')
  },
  onSettled: () => queryClient.invalidateQueries({ queryKey: keys.jobs.root() }),
})

const error = computed(() => (usage.error.value ? (usage.error.value instanceof ApiError ? usage.error.value.message : 'Could not load usage data.') : null))

const fmt = (n: number) => n.toLocaleString('en-US')
const fmtUsd = (n: number) =>
  n > 0 && n < 0.01
    ? `$${n.toFixed(4)}`
    : n.toLocaleString('en-US', { style: 'currency', currency: 'USD', minimumFractionDigits: 2, maximumFractionDigits: 2 })

const total = (pick: (row: UsageRow) => number) => (data.value ?? []).reduce((sum, row) => sum + pick(row), 0)

const cacheHitPct = (cached: number, input: number): string => {
  if (input <= 0) return '—'
  const pct = Math.min(100, Math.max(0, (cached / input) * 100))
  return `${pct.toFixed(0)}%`
}

const cacheTotals = computed(() => {
  const rows = costs.value?.byModel ?? []
  return rows.reduce(
    (acc, row) => {
      acc.input += row.inputTokens
      acc.cached += row.cachedInputTokens
      return acc
    },
    { input: 0, cached: 0 },
  )
})

function alertLabel(alert: SpendCapAlertRow): string {
  const scopeText =
    alert.scope === 'org_daily'
      ? 'Daily organization spend'
      : alert.scope === 'org_monthly'
        ? 'Monthly organization spend'
        : `Monthly spend for ${alert.ownerName ?? 'member'}`
  const statusText = alert.tier === 'exceeded' ? 'exceeded cap' : `reached ${alert.percentUsed.toFixed(0)}% of cap`
  return `${scopeText} ${statusText}: ${fmtUsd(alert.currentUsd)} / ${fmtUsd(alert.capUsd)}`
}
</script>

<template>
  <AdminPage title="Usage" description="Estimated LLM spend, governance caps, and token usage in the last 30 days.">
    <!-- Outside the chain below, so a message can never hide the table or the empty state next to it. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>

    <div v-if="costs?.activeAlerts.length" data-spend-alerts class="flex flex-col gap-2">
      <div
        v-for="(alert, i) in costs.activeAlerts"
        :key="`${alert.scope}-${alert.personId ?? 'org'}-${i}`"
        role="alert"
        :class="
          alert.tier === 'exceeded'
            ? 'flex items-center gap-2.5 rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive'
            : 'flex items-center gap-2.5 rounded-2xl border border-status-warning/40 bg-status-warning/10 px-4 py-3 text-sm font-semibold text-status-warning'
        "
      >
        <AlertTriangle class="size-4 shrink-0" />
        <span>{{ alertLabel(alert) }}</span>
      </div>
    </div>

    <div v-if="costs" data-cost-summary class="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
      <Card>
        <CardHeader class="pb-2">
          <CardDescription class="flex items-center gap-1.5 text-xs font-medium">
            <DollarSign class="size-3.5 text-muted-foreground" />
            Estimated today (UTC)
          </CardDescription>
          <CardTitle data-cost-today class="text-2xl tabular-nums">{{ fmtUsd(costs.todayUsd) }}</CardTitle>
        </CardHeader>
      </Card>
      <Card>
        <CardHeader class="pb-2">
          <CardDescription class="flex items-center gap-1.5 text-xs font-medium">
            <DollarSign class="size-3.5 text-muted-foreground" />
            Month-to-date (UTC)
          </CardDescription>
          <CardTitle data-cost-mtd class="text-2xl tabular-nums">{{ fmtUsd(costs.monthToDateUsd) }}</CardTitle>
        </CardHeader>
      </Card>
      <Card>
        <CardHeader class="pb-2">
          <CardDescription class="flex items-center gap-1.5 text-xs font-medium">
            <DollarSign class="size-3.5 text-muted-foreground" />
            Last {{ costs.days }} days
          </CardDescription>
          <CardTitle data-cost-window class="text-2xl tabular-nums">{{ fmtUsd(costs.windowUsd) }}</CardTitle>
        </CardHeader>
      </Card>
      <Card>
        <CardHeader class="pb-2">
          <CardDescription class="flex items-center gap-1.5 text-xs font-medium">
            <Layers class="size-3.5 text-muted-foreground" />
            Prompt cache hit rate
          </CardDescription>
          <CardTitle data-cost-cache-rate class="text-2xl tabular-nums">{{ cacheHitPct(cacheTotals.cached, cacheTotals.input) }}</CardTitle>
          <CardDescription v-if="cacheTotals.input > 0" class="text-xs tabular-nums">
            {{ fmt(cacheTotals.cached) }} / {{ fmt(cacheTotals.input) }} input tokens
          </CardDescription>
        </CardHeader>
      </Card>
    </div>

    <CostGovernanceCard />

    <Card v-if="costs?.byModel.length" data-cost-by-model>
      <CardHeader>
        <CardTitle>Estimated cost by model</CardTitle>
        <CardDescription>Token counts and estimated USD spend per provider and model over the last {{ costs.days }} days.</CardDescription>
      </CardHeader>
      <CardContent>
        <div class="overflow-x-auto rounded-2xl border bg-card shadow-soft" tabindex="0" role="region" aria-label="Estimated cost by model">
          <table class="w-full min-w-[46rem] border-collapse text-sm tabular-nums">
            <thead>
              <tr class="border-b bg-muted/60 text-left text-muted-foreground">
                <th scope="col" class="px-4 py-2.5 font-semibold">Provider / Model</th>
                <th scope="col" class="px-4 py-2.5 font-semibold">Pricing</th>
                <th scope="col" class="px-4 py-2.5 text-right font-semibold">Calls</th>
                <th scope="col" class="px-4 py-2.5 text-right font-semibold">Input</th>
                <th scope="col" class="px-4 py-2.5 text-right font-semibold">Cached</th>
                <th scope="col" class="px-4 py-2.5 text-right font-semibold">Hit %</th>
                <th scope="col" class="px-4 py-2.5 text-right font-semibold">Output</th>
                <th scope="col" class="px-4 py-2.5 text-right font-semibold">Est. USD</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="row in costs.byModel" :key="`${row.provider}/${row.model}`" data-model-cost-row class="border-b transition-colors hover:bg-muted/40">
                <td class="px-4 py-2.5 font-semibold">{{ row.provider }} / {{ row.model }}</td>
                <td class="px-4 py-2.5">
                  <Badge :variant="row.rateSource === 'unpriced' ? 'outline' : 'secondary'">
                    {{ row.rateSource }}
                  </Badge>
                </td>
                <td class="px-4 py-2.5 text-right">{{ fmt(row.calls) }}</td>
                <td class="px-4 py-2.5 text-right">{{ fmt(row.inputTokens) }}</td>
                <td class="px-4 py-2.5 text-right">{{ fmt(row.cachedInputTokens) }}</td>
                <td class="px-4 py-2.5 text-right">{{ cacheHitPct(row.cachedInputTokens, row.inputTokens) }}</td>
                <td class="px-4 py-2.5 text-right">{{ fmt(row.outputTokens) }}</td>
                <td class="px-4 py-2.5 text-right font-semibold">{{ fmtUsd(row.estimatedUsd) }}</td>
              </tr>
            </tbody>
          </table>
        </div>
      </CardContent>
    </Card>

    <Card v-if="costs?.byPerson.length" data-cost-by-person>
      <CardHeader>
        <CardTitle>Estimated cost by member</CardTitle>
        <CardDescription>Per-member attribution over the last {{ costs.days }} days (background tasks appear under System / background).</CardDescription>
      </CardHeader>
      <CardContent>
        <div class="overflow-x-auto rounded-2xl border bg-card shadow-soft" tabindex="0" role="region" aria-label="Estimated cost by member">
          <table class="w-full min-w-[34rem] border-collapse text-sm tabular-nums">
            <thead>
              <tr class="border-b bg-muted/60 text-left text-muted-foreground">
                <th scope="col" class="px-4 py-2.5 font-semibold">Member</th>
                <th scope="col" class="px-4 py-2.5 text-right font-semibold">Calls</th>
                <th scope="col" class="px-4 py-2.5 text-right font-semibold">Input</th>
                <th scope="col" class="px-4 py-2.5 text-right font-semibold">Output</th>
                <th scope="col" class="px-4 py-2.5 text-right font-semibold">Est. USD</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="row in costs.byPerson" :key="row.personId ?? 'system'" data-person-cost-row class="border-b transition-colors hover:bg-muted/40">
                <td class="px-4 py-2.5 font-semibold">{{ row.ownerName }}</td>
                <td class="px-4 py-2.5 text-right">{{ fmt(row.calls) }}</td>
                <td class="px-4 py-2.5 text-right">{{ fmt(row.inputTokens) }}</td>
                <td class="px-4 py-2.5 text-right">{{ fmt(row.outputTokens) }}</td>
                <td class="px-4 py-2.5 text-right font-semibold">{{ fmtUsd(row.estimatedUsd) }}</td>
              </tr>
            </tbody>
          </table>
        </div>
      </CardContent>
    </Card>

    <!-- The switch never just goes missing: when it cannot be read, its place says so and offers another try. -->
    <p v-if="jobsQuery.error.value && !jobsQuery.data.value" data-jobs-switch-error role="alert" class="flex flex-wrap items-center gap-3 rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      The setting for scheduled jobs could not be loaded.
      <Button type="button" variant="outline" size="sm" @click="jobsQuery.refetch()">Try again</Button>
    </p>
    <Card v-if="jobsQuery.data.value" data-jobs-switch>
      <CardHeader>
        <CardTitle>Scheduled jobs</CardTitle>
        <CardDescription>
          When enabled, no scheduled jobs run across the organization. Active runs stop at their next step; due jobs run once when resumed.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <label class="flex min-h-12 cursor-pointer items-center gap-3 rounded-xl border bg-card px-3.5 py-2.5 font-semibold transition-colors hover:bg-muted/60 has-[[data-state=checked]]:border-primary/40 has-[[data-state=checked]]:bg-primary/[0.06]">
          <Checkbox :model-value="jobsPaused" :disabled="saveJobsPaused.isPending.value" @update:model-value="(v) => saveJobsPaused.mutate(v === true)" />
          Pause all scheduled jobs
        </label>
      </CardContent>
    </Card>
    <Card data-jobs-table>
      <CardHeader>
        <CardTitle>Jobs</CardTitle>
        <CardDescription>
          All scheduled jobs in the organization, their status, and today's token usage. Pausing a job notifies its owner.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <!-- Outside the chain below, so a failed read shows whether or not an older list is still on screen. -->
        <p v-if="jobs.isError.value" data-jobs-error role="alert" class="mb-3 flex flex-wrap items-center gap-3 rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
          The jobs could not be loaded.
          <Button type="button" variant="outline" size="sm" @click="jobs.refetch()">Try again</Button>
        </p>
        <div v-if="jobs.isPending.value" class="flex flex-col gap-3" aria-busy="true" aria-label="Loading jobs">
          <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
        </div>
        <Empty v-else-if="jobs.data.value && !jobs.data.value.length" data-jobs-empty class="rounded-2xl border border-solid bg-card py-10">
          <EmptyHeader>
            <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><CalendarClock class="size-5" /></EmptyMedia>
            <EmptyTitle class="font-serif text-lg font-semibold text-foreground">No jobs yet</EmptyTitle>
            <EmptyDescription class="text-muted-foreground">Scheduled jobs created by members appear here.</EmptyDescription>
          </EmptyHeader>
        </Empty>
        <!-- Wide rows scroll sideways inside the card on a phone, rather than squeezing. -->
        <div v-else-if="jobs.data.value" class="overflow-x-auto rounded-2xl border bg-card shadow-soft" tabindex="0" role="region" aria-label="Jobs of the organization">
          <table class="w-full min-w-[38rem] border-collapse text-sm tabular-nums">
            <thead>
              <tr class="border-b bg-muted/60 text-left text-muted-foreground">
                <th scope="col" class="px-2 py-2.5 font-semibold">Owner</th>
                <th scope="col" class="px-2 py-2.5 font-semibold">Agent</th>
                <th scope="col" class="px-2 py-2.5 font-semibold">State</th>
                <th scope="col" class="px-2 py-2.5 font-semibold">Schedule</th>
                <th scope="col" class="px-2 py-2.5 font-semibold">Next run</th>
                <th scope="col" class="px-2 py-2.5 font-semibold">Last run</th>
                <th scope="col" class="px-2 py-2.5 text-right font-semibold">Tokens today</th>
                <th scope="col" class="px-2 py-2.5 text-right font-semibold">Pause</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="j in jobs.data.value" :key="j.id" :data-job-row="j.id" class="border-b transition-colors hover:bg-muted/40">
                <!-- A long name is cut short (all of it in the title), so the columns after it still fit at 1280 px. -->
                <td class="px-2 py-2.5 font-semibold"><span data-owner class="block max-w-[5.5rem] truncate" :title="j.ownerName">{{ j.ownerName }}</span></td>
                <td class="px-2 py-2.5">{{ agentName(j.agent) }}</td>
                <td class="px-2 py-2.5"><Badge data-pill :variant="statePill(j.state, j.running).variant">{{ statePill(j.state, j.running).label }}</Badge></td>
                <td class="px-2 py-2.5">{{ j.schedule }}</td>
                <td data-next class="px-2 py-2.5">{{ nextRun(j) }}</td>
                <td data-last class="px-2 py-2.5 text-muted-foreground">{{ j.last ? lastRunLine(j.last, j.timeZone) : 'Never' }}</td>
                <td class="px-2 py-2.5 text-right">{{ fmt(j.tokensToday) }}</td>
                <td class="px-2 py-2 text-right">
                  <Button
                    v-if="j.canPause"
                    data-pause
                    type="button"
                    variant="outline"
                    size="sm"
                    class="min-h-9 pointer-coarse:min-h-11"
                    :disabled="pause.isPending.value"
                    :aria-label="`Pause ${j.ownerName}'s job`"
                    @click="pause.mutate(j)"
                  >Pause</Button>
                </td>
              </tr>
            </tbody>
          </table>
        </div>
      </CardContent>
    </Card>
    <div v-if="usage.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading usage">
      <Skeleton v-for="n in 5" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>
    <Empty v-else-if="data && !data.length" class="rounded-2xl border border-solid bg-card py-12 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><Activity class="size-5" /></EmptyMedia>
        <EmptyTitle class="font-serif text-lg font-semibold text-foreground">No model calls in the last 30 days</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">Token usage from agent responses is recorded here.</EmptyDescription>
      </EmptyHeader>
    </Empty>
    <!-- Wide numbers scroll sideways inside the card on a phone, rather than squeezing. -->
    <div v-else-if="data" class="overflow-x-auto rounded-2xl border bg-card shadow-soft" tabindex="0" role="region" aria-label="Usage by day and model">
      <table class="w-full min-w-[42rem] border-collapse text-sm tabular-nums">
        <thead>
          <tr class="border-b bg-muted/60 text-left text-muted-foreground">
            <th scope="col" class="px-4 py-2.5 font-semibold">Day</th>
            <th scope="col" class="px-4 py-2.5 font-semibold">Agent</th>
            <th scope="col" class="px-4 py-2.5 font-semibold">Model</th>
            <th scope="col" class="px-4 py-2.5 text-right font-semibold">Calls</th>
            <th scope="col" class="px-4 py-2.5 text-right font-semibold">Input</th>
            <th scope="col" class="px-4 py-2.5 text-right font-semibold">Output</th>
            <th scope="col" class="px-4 py-2.5 text-right font-semibold">Cached</th>
            <th scope="col" class="px-4 py-2.5 text-right font-semibold">Hit %</th>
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
            <td class="px-4 py-2.5 text-right">{{ cacheHitPct(row.cachedInputTokens, row.inputTokens) }}</td>
          </tr>
          <tr data-total class="bg-muted/60 font-semibold">
            <td colspan="3" class="px-4 py-3">Total</td>
            <td class="px-4 py-3 text-right">{{ fmt(total((row) => row.calls)) }}</td>
            <td class="px-4 py-3 text-right">{{ fmt(total((row) => row.inputTokens)) }}</td>
            <td class="px-4 py-3 text-right">{{ fmt(total((row) => row.outputTokens)) }}</td>
            <td class="px-4 py-3 text-right">{{ fmt(total((row) => row.cachedInputTokens)) }}</td>
            <td class="px-4 py-3 text-right">{{ cacheHitPct(total((row) => row.cachedInputTokens), total((row) => row.inputTokens)) }}</td>
          </tr>
        </tbody>
      </table>
    </div>
  </AdminPage>
</template>
