<script setup lang="ts">
import { Activity, DollarSign, Layers } from '@lucide/vue'
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import { USAGE_WINDOW_OPTIONS, useMyUsage } from '../composables/useMyUsage'
import PersonalCapCard from './PersonalCapCard.vue'

const {
  days,
  setDays,
  query,
  summary,
  errorMessage,
  cacheHitPct,
  fmtInt,
  fmtUsd,
  fmtResetDate,
} = useMyUsage()
</script>

<template>
  <section class="flex flex-col gap-4" aria-label="Personal model usage">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <p class="max-w-2xl text-sm text-muted-foreground">
        Shows token usage and estimated USD spend from your chats, subagents, advisors, scheduled jobs, and API keys.
      </p>
      <div class="flex flex-wrap items-center gap-1.5" role="group" aria-label="Usage window">
        <Button
          v-for="option in USAGE_WINDOW_OPTIONS"
          :key="option"
          type="button"
          size="sm"
          :variant="days === option ? 'default' : 'outline'"
          :data-usage-days="option"
          :aria-pressed="days === option"
          class="min-h-9 pointer-coarse:min-h-11"
          @click="setDays(option)"
        >
          {{ option }} days
        </Button>
      </div>
    </div>

    <div
      v-if="query.isPending.value"
      data-my-usage-loading
      aria-busy="true"
      aria-label="Loading personal usage"
      class="flex flex-col gap-3"
    >
      <Skeleton class="h-28 w-full rounded-2xl" />
      <div class="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-4">
        <Skeleton v-for="n in 4" :key="n" class="h-24 w-full rounded-2xl" />
      </div>
      <Skeleton class="h-44 w-full rounded-2xl" />
    </div>

    <Alert
      v-else-if="query.error.value && !summary"
      variant="destructive"
      data-my-usage-error
      class="flex flex-wrap items-center justify-between gap-3"
    >
      <AlertDescription class="text-destructive">
        {{ errorMessage }}
      </AlertDescription>
      <Button type="button" variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" @click="query.refetch()">
        Try again
      </Button>
    </Alert>

    <template v-else-if="summary">
      <Alert
        v-if="query.error.value"
        variant="destructive"
        data-my-usage-error
        class="flex flex-wrap items-center justify-between gap-3"
      >
        <AlertDescription class="text-destructive">
          {{ errorMessage }}
        </AlertDescription>
        <Button type="button" variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" @click="query.refetch()">
          Try again
        </Button>
      </Alert>

      <PersonalCapCard
        :personal-cap="summary.personalCap"
        :org-cap-blocked="summary.orgCapBlocked"
        :org-cap-message="summary.orgCapMessage"
        :fmt-usd="fmtUsd"
        :fmt-reset-date="fmtResetDate"
      />

      <div class="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-4">
        <Card>
          <CardHeader class="pb-2">
            <CardDescription class="flex items-center gap-1.5 text-xs font-medium">
              <DollarSign class="size-3.5 text-muted-foreground" />
              Today (UTC)
            </CardDescription>
            <CardTitle data-my-cost-today class="text-2xl tabular-nums">
              {{ fmtUsd(summary.todayUsd) }}
            </CardTitle>
          </CardHeader>
        </Card>

        <Card>
          <CardHeader class="pb-2">
            <CardDescription class="flex items-center gap-1.5 text-xs font-medium">
              <DollarSign class="size-3.5 text-muted-foreground" />
              This month (UTC)
            </CardDescription>
            <CardTitle data-my-cost-mtd class="text-2xl tabular-nums">
              {{ fmtUsd(summary.monthToDateUsd) }}
            </CardTitle>
          </CardHeader>
        </Card>

        <Card>
          <CardHeader class="pb-2">
            <CardDescription class="flex items-center gap-1.5 text-xs font-medium">
              <DollarSign class="size-3.5 text-muted-foreground" />
              Last {{ summary.days }} days
            </CardDescription>
            <CardTitle data-my-cost-window class="text-2xl tabular-nums">
              {{ fmtUsd(summary.windowUsd) }}
            </CardTitle>
            <CardDescription class="text-xs tabular-nums">
              {{ fmtInt(summary.totalCalls) }} calls
            </CardDescription>
          </CardHeader>
        </Card>

        <Card>
          <CardHeader class="pb-2">
            <CardDescription class="flex items-center gap-1.5 text-xs font-medium">
              <Layers class="size-3.5 text-muted-foreground" />
              Prompt cache hit rate
            </CardDescription>
            <CardTitle data-my-cache-rate class="text-2xl tabular-nums">
              {{ cacheHitPct(summary.cachedInputTokens, summary.inputTokens) }}
            </CardTitle>
            <CardDescription v-if="summary.inputTokens > 0" class="text-xs tabular-nums">
              {{ fmtInt(summary.cachedInputTokens) }} / {{ fmtInt(summary.inputTokens) }} input tokens
            </CardDescription>
          </CardHeader>
        </Card>
      </div>

      <Empty
        v-if="summary.totalCalls === 0"
        data-my-usage-empty
        class="rounded-2xl border border-solid bg-card py-12 shadow-soft"
      >
        <EmptyHeader>
          <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground">
            <Activity class="size-5" />
          </EmptyMedia>
          <EmptyTitle class="font-serif text-lg font-semibold text-foreground">
            No model usage in the last {{ summary.days }} days
          </EmptyTitle>
          <EmptyDescription class="text-muted-foreground">
            Token usage and estimated spend from your chats, scheduled jobs, and API keys appear here.
          </EmptyDescription>
        </EmptyHeader>
      </Empty>

      <template v-else>
        <Card data-my-usage-by-model>
          <CardHeader>
            <CardTitle>By model</CardTitle>
            <CardDescription>
              Token counts and estimated USD spend per provider and model over the last {{ summary.days }} days.
            </CardDescription>
          </CardHeader>
          <CardContent>
            <div class="max-w-full overflow-x-auto rounded-2xl border bg-card shadow-soft" tabindex="0" role="region" aria-label="Personal usage by model">
              <table class="w-full min-w-[32rem] border-collapse text-sm tabular-nums">
                <thead>
                  <tr class="border-b bg-muted/60 text-left text-muted-foreground">
                    <th scope="col" class="px-4 py-2.5 font-semibold">Provider / Model</th>
                    <th scope="col" class="px-4 py-2.5 text-right font-semibold">Calls</th>
                    <th scope="col" class="px-4 py-2.5 text-right font-semibold">Input</th>
                    <th scope="col" class="px-4 py-2.5 text-right font-semibold">Cached</th>
                    <th scope="col" class="px-4 py-2.5 text-right font-semibold">Output</th>
                    <th scope="col" class="px-4 py-2.5 text-right font-semibold">Est. USD</th>
                  </tr>
                </thead>
                <tbody>
                  <tr
                    v-for="row in summary.byModel"
                    :key="`${row.provider}/${row.model}`"
                    class="border-b transition-colors hover:bg-muted/40"
                  >
                    <td class="px-4 py-2.5 font-semibold">{{ row.provider }} / {{ row.model }}</td>
                    <td class="px-4 py-2.5 text-right">{{ fmtInt(row.calls) }}</td>
                    <td class="px-4 py-2.5 text-right">{{ fmtInt(row.inputTokens) }}</td>
                    <td class="px-4 py-2.5 text-right">{{ fmtInt(row.cachedInputTokens) }}</td>
                    <td class="px-4 py-2.5 text-right">{{ fmtInt(row.outputTokens) }}</td>
                    <td class="px-4 py-2.5 text-right font-semibold">{{ fmtUsd(row.estimatedUsd) }}</td>
                  </tr>
                </tbody>
              </table>
            </div>
          </CardContent>
        </Card>

        <Card data-my-usage-by-day>
          <CardHeader>
            <CardTitle>Daily usage</CardTitle>
            <CardDescription>
              Daily token counts and estimated USD spend in UTC over the last {{ summary.days }} days.
            </CardDescription>
          </CardHeader>
          <CardContent>
            <div class="max-w-full overflow-x-auto rounded-2xl border bg-card shadow-soft" tabindex="0" role="region" aria-label="Daily personal usage">
              <table class="w-full min-w-[30rem] border-collapse text-sm tabular-nums">
                <thead>
                  <tr class="border-b bg-muted/60 text-left text-muted-foreground">
                    <th scope="col" class="px-4 py-2.5 font-semibold">Day (UTC)</th>
                    <th scope="col" class="px-4 py-2.5 text-right font-semibold">Calls</th>
                    <th scope="col" class="px-4 py-2.5 text-right font-semibold">Input</th>
                    <th scope="col" class="px-4 py-2.5 text-right font-semibold">Output</th>
                    <th scope="col" class="px-4 py-2.5 text-right font-semibold">Cached</th>
                    <th scope="col" class="px-4 py-2.5 text-right font-semibold">Est. USD</th>
                  </tr>
                </thead>
                <tbody>
                  <tr
                    v-for="row in summary.byDay"
                    :key="row.day"
                    class="border-b transition-colors hover:bg-muted/40"
                  >
                    <td class="px-4 py-2.5 whitespace-nowrap font-semibold">{{ row.day }}</td>
                    <td class="px-4 py-2.5 text-right">{{ fmtInt(row.calls) }}</td>
                    <td class="px-4 py-2.5 text-right">{{ fmtInt(row.inputTokens) }}</td>
                    <td class="px-4 py-2.5 text-right">{{ fmtInt(row.outputTokens) }}</td>
                    <td class="px-4 py-2.5 text-right">{{ fmtInt(row.cachedInputTokens) }}</td>
                    <td class="px-4 py-2.5 text-right font-semibold">{{ fmtUsd(row.estimatedUsd) }}</td>
                  </tr>
                </tbody>
              </table>
            </div>
          </CardContent>
        </Card>
      </template>
    </template>
  </section>
</template>
