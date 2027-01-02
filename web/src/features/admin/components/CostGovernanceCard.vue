<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, shallowRef, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
import { Switch } from '@/shared/ui/switch'
import { getCostGovernance, type ModelPriceOverride, saveCostGovernance } from '../api'
import CostPriceOverridesSection, { type OverrideDraft } from './CostPriceOverridesSection.vue'

const queryClient = useQueryClient()
const governance = useQuery({
  queryKey: keys.usage.costGovernance(),
  queryFn: getCostGovernance,
})

const dailyId = useId()
const monthlyId = useId()
const perPersonId = useId()
const thresholdId = useId()
const enforceId = useId()

const dailyCap = shallowRef<string | number>('')
const monthlyCap = shallowRef<string | number>('')
const perPersonCap = shallowRef<string | number>('')
const alertThreshold = shallowRef<string | number>('80')
const enforceHardCaps = shallowRef(false)
const overrides = shallowRef<OverrideDraft[]>([])
const validationError = shallowRef<string | null>(null)

const isHardCapActive = computed(() => {
  const saved = governance.data.value
  if (!saved?.enforceHardCaps) return false
  return Boolean(
    (saved.dailyOrgCapUsd && saved.dailyOrgCapUsd > 0) ||
    (saved.monthlyOrgCapUsd && saved.monthlyOrgCapUsd > 0) ||
    (saved.monthlyPerPersonCapUsd && saved.monthlyPerPersonCapUsd > 0),
  )
})

watch(
  () => governance.data.value,
  (cfg) => {
    if (!cfg) return
    dailyCap.value = cfg.dailyOrgCapUsd != null ? String(cfg.dailyOrgCapUsd) : ''
    monthlyCap.value = cfg.monthlyOrgCapUsd != null ? String(cfg.monthlyOrgCapUsd) : ''
    perPersonCap.value = cfg.monthlyPerPersonCapUsd != null ? String(cfg.monthlyPerPersonCapUsd) : ''
    alertThreshold.value = String(cfg.alertThresholdPercent ?? 80)
    enforceHardCaps.value = cfg.enforceHardCaps ?? false
    overrides.value = cfg.overrides.map((o) => ({
      provider: o.provider,
      model: o.model,
      inputPerMillionUsd: String(o.inputPerMillionUsd),
      cachedInputPerMillionUsd: String(o.cachedInputPerMillionUsd),
      outputPerMillionUsd: String(o.outputPerMillionUsd),
    }))
  },
  { immediate: true },
)

function parseOptionalCap(raw: string | number | null | undefined): { value: number | null; error?: string } {
  const trimmed = String(raw ?? '').trim()
  if (!trimmed) return { value: null }
  const num = Number(trimmed)
  if (!Number.isFinite(num) || num <= 0) return { value: null, error: 'Caps must be positive USD amounts.' }
  return { value: num }
}

const save = useMutation({
  mutationFn: saveCostGovernance,
  onSuccess: () => {
    void queryClient.invalidateQueries({ queryKey: keys.usage.root() })
    toast.success('Cost governance saved.')
  },
  onError: (e) => {
    toast.error(e instanceof ApiError ? e.message : 'Could not save cost governance settings.')
  },
})

function handleSubmit() {
  validationError.value = null
  const daily = parseOptionalCap(dailyCap.value)
  const monthly = parseOptionalCap(monthlyCap.value)
  const perPerson = parseOptionalCap(perPersonCap.value)
  const capErr = daily.error ?? monthly.error ?? perPerson.error
  if (capErr) {
    validationError.value = capErr
    return
  }

  if (enforceHardCaps.value && daily.value === null && monthly.value === null && perPerson.value === null) {
    validationError.value = 'Set at least one daily or monthly USD cap before turning on hard cap enforcement.'
    return
  }

  const threshold = Number.parseInt(String(alertThreshold.value ?? '').trim(), 10)
  if (!Number.isFinite(threshold) || threshold < 10 || threshold > 100) {
    validationError.value = 'Alert threshold must be a whole number between 10 and 100.'
    return
  }

  const parsedOverrides: ModelPriceOverride[] = []
  for (const row of overrides.value) {
    const provider = row.provider.trim()
    const model = row.model.trim()
    if (!provider || !model) {
      validationError.value = 'Each custom price override requires both provider and model.'
      return
    }
    const inputRate = Number(row.inputPerMillionUsd)
    const cachedRate = Number(row.cachedInputPerMillionUsd)
    const outputRate = Number(row.outputPerMillionUsd)
    if (!Number.isFinite(inputRate) || inputRate < 0 || !Number.isFinite(cachedRate) || cachedRate < 0 || !Number.isFinite(outputRate) || outputRate < 0) {
      validationError.value = 'Custom model rates must be non-negative numbers.'
      return
    }
    parsedOverrides.push({
      provider,
      model,
      inputPerMillionUsd: inputRate,
      cachedInputPerMillionUsd: cachedRate,
      outputPerMillionUsd: outputRate,
    })
  }

  save.mutate({
    dailyOrgCapUsd: daily.value,
    monthlyOrgCapUsd: monthly.value,
    monthlyPerPersonCapUsd: perPerson.value,
    alertThresholdPercent: threshold,
    overrides: parsedOverrides,
    enforceHardCaps: enforceHardCaps.value,
  })
}
</script>

<template>
  <Card data-cost-governance-card>
    <CardHeader>
      <div class="flex flex-wrap items-center justify-between gap-2">
        <CardTitle>Cost governance & spend alerts</CardTitle>
        <Badge
          v-if="governance.data.value"
          :variant="isHardCapActive ? 'default' : 'secondary'"
          data-cap-mode-badge
        >
          {{ isHardCapActive ? 'Hard cap active' : 'Alert only' }}
        </Badge>
      </div>
      <CardDescription>
        Set optional USD spend caps, alert thresholds, hard cap enforcement, and custom model token rates.
      </CardDescription>
    </CardHeader>
    <CardContent>
      <div v-if="governance.isPending.value" class="flex flex-col gap-3" aria-busy="true" aria-label="Loading cost governance">
        <Skeleton class="h-10 w-full" />
        <Skeleton class="h-10 w-2/3" />
      </div>

      <p
        v-else-if="governance.isError.value && !governance.data.value"
        data-cost-governance-error
        role="alert"
        class="flex flex-wrap items-center gap-3 rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive"
      >
        Cost governance settings could not be loaded.
        <Button type="button" variant="outline" size="sm" @click="governance.refetch()">Try again</Button>
      </p>

      <form v-else class="flex flex-col gap-4" @submit.prevent="handleSubmit">
        <p v-if="validationError" data-cap-validation-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-semibold text-destructive">
          {{ validationError }}
        </p>

        <div class="grid items-end gap-3 sm:grid-cols-2 lg:grid-cols-4">
          <div class="flex flex-col gap-1.5">
            <Label :for="dailyId" class="text-sm font-medium text-foreground">Daily org cap (USD)</Label>
            <Input
              :id="dailyId"
              v-model="dailyCap"
              data-cap-daily
              type="number"
              min="0.01"
              step="0.01"
              inputmode="decimal"
              placeholder="No cap"
            />
          </div>
          <div class="flex flex-col gap-1.5">
            <Label :for="monthlyId" class="text-sm font-medium text-foreground">Monthly org cap (USD)</Label>
            <Input
              :id="monthlyId"
              v-model="monthlyCap"
              data-cap-monthly
              type="number"
              min="0.01"
              step="0.01"
              inputmode="decimal"
              placeholder="No cap"
            />
          </div>
          <div class="flex flex-col gap-1.5">
            <Label :for="perPersonId" class="text-sm font-medium text-foreground">Monthly per-member cap (USD)</Label>
            <Input
              :id="perPersonId"
              v-model="perPersonCap"
              data-cap-person
              type="number"
              min="0.01"
              step="0.01"
              inputmode="decimal"
              placeholder="No cap"
            />
          </div>
          <div class="flex flex-col gap-1.5">
            <Label :for="thresholdId" class="text-sm font-medium text-foreground">Alert threshold (%)</Label>
            <Input
              :id="thresholdId"
              v-model="alertThreshold"
              data-cap-threshold
              type="number"
              min="10"
              max="100"
              step="1"
              inputmode="numeric"
            />
          </div>
        </div>

        <div class="flex items-start gap-3 rounded-xl border bg-muted/30 px-3.5 py-3">
          <Switch :id="enforceId" v-model="enforceHardCaps" data-cap-enforce class="mt-0.5" />
          <div class="flex flex-col gap-1">
            <Label :for="enforceId" class="cursor-pointer text-sm font-semibold text-foreground">
              Pause paid models when a cap is reached
            </Label>
            <p class="text-xs text-muted-foreground">
              When off, caps only send alerts. When on, reaching an org cap pauses paid calls for everyone, and reaching a per-member cap pauses paid calls for that member until the next UTC day or month. Free local models (Ollama, LM Studio, localhost/LAN URLs), linked ChatGPT accounts, and $0 custom overrides still run.
            </p>
          </div>
        </div>

        <CostPriceOverridesSection v-model="overrides" />

        <div class="flex justify-end">
          <Button
            type="submit"
            data-save-cost-governance
            class="min-h-9 pointer-coarse:min-h-11"
            :disabled="save.isPending.value"
          >
            {{ save.isPending.value ? 'Saving…' : 'Save cost governance' }}
          </Button>
        </div>
      </form>
    </CardContent>
  </Card>
</template>
