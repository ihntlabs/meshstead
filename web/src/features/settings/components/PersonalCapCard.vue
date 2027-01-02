<script setup lang="ts">
import { AlertTriangle } from '@lucide/vue'
import { computed } from 'vue'
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { Badge } from '@/shared/ui/badge'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import type { PersonalSpendCap } from '../usageApi'

const props = defineProps<{
  personalCap: PersonalSpendCap
  orgCapBlocked: boolean
  orgCapMessage: string | null
  fmtUsd: (n: number) => string
  fmtResetDate: (iso: string) => string
}>()

const progressPercent = computed(() => {
  const raw = props.personalCap.percentUsed ?? 0
  return Math.min(100, Math.max(0, Math.round(raw)))
})

const progressBarClass = computed(() => {
  if (props.personalCap.tier === 'exceeded') return 'bg-destructive'
  if (props.personalCap.tier === 'threshold') return 'bg-status-warning'
  return 'bg-primary'
})
</script>

<template>
  <div class="flex flex-col gap-3">
    <Alert
      v-if="orgCapBlocked"
      data-org-cap-banner
      class="border-status-warning/40 bg-status-warning/10 text-foreground"
    >
      <AlertTriangle class="size-4 text-status-warning" />
      <AlertDescription class="text-foreground">
        {{ orgCapMessage || 'Paid models are paused because an organization spend cap has been reached. Free local models remain available.' }}
      </AlertDescription>
    </Alert>

    <Card data-personal-cap-card>
      <CardHeader class="gap-1.5 pb-3">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <CardTitle class="text-base">Monthly personal budget</CardTitle>
          <template v-if="personalCap.capUsd !== null">
            <Badge
              v-if="personalCap.tier === 'exceeded' && personalCap.enforced"
              variant="destructive"
              data-personal-cap-badge
            >
              Cap reached · Paid models paused
            </Badge>
            <Badge
              v-else-if="personalCap.tier === 'exceeded'"
              variant="outline"
              class="border-status-warning/40 text-status-warning"
              data-personal-cap-badge
            >
              Over soft cap · Alert only
            </Badge>
            <Badge
              v-else-if="personalCap.tier === 'threshold'"
              variant="secondary"
              data-personal-cap-badge
            >
              Approaching cap ({{ (personalCap.percentUsed ?? 0).toFixed(0) }}%)
            </Badge>
            <Badge
              v-else
              variant="secondary"
              data-personal-cap-badge
            >
              {{ personalCap.enforced ? 'Hard cap active' : 'Within budget' }}
            </Badge>
          </template>
        </div>
        <CardDescription v-if="personalCap.capUsd === null">
          No per-member monthly cap is set for your account.
        </CardDescription>
      </CardHeader>

      <CardContent v-if="personalCap.capUsd !== null" class="flex flex-col gap-2.5 pt-0">
        <div
          role="progressbar"
          aria-label="Monthly personal spend progress"
          :aria-valuenow="progressPercent"
          aria-valuemin="0"
          aria-valuemax="100"
          class="h-2.5 w-full overflow-hidden rounded-pill bg-muted"
        >
          <div
            class="h-full rounded-pill transition-[width] duration-300"
            :class="progressBarClass"
            :style="{ width: `${progressPercent}%` }"
          />
        </div>

        <p class="text-sm text-muted-foreground tabular-nums">
          {{ fmtUsd(personalCap.currentUsd) }} used of {{ fmtUsd(personalCap.capUsd) }} · {{ fmtUsd(personalCap.remainingUsd ?? 0) }} remaining · Resets {{ fmtResetDate(personalCap.resetsAtUtc) }}
        </p>

        <p
          v-if="personalCap.enforced && personalCap.tier === 'exceeded'"
          class="text-xs text-muted-foreground"
        >
          Free local models (Ollama, LM Studio, localhost/LAN URLs) and linked ChatGPT accounts remain available.
        </p>
      </CardContent>
    </Card>
  </div>
</template>
