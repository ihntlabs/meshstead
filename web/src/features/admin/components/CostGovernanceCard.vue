<script setup lang="ts">
import { Plus, Trash2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import { getCostGovernance, type ModelPriceOverride, saveCostGovernance } from '../api'

type OverrideDraft = {
  provider: string
  model: string
  inputPerMillionUsd: string
  cachedInputPerMillionUsd: string
  outputPerMillionUsd: string
}

const queryClient = useQueryClient()
const governance = useQuery({
  queryKey: keys.usage.costGovernance(),
  queryFn: getCostGovernance,
})

const dailyCap = shallowRef<string | number>('')
const monthlyCap = shallowRef<string | number>('')
const perPersonCap = shallowRef<string | number>('')
const alertThreshold = shallowRef<string | number>('80')
const overrides = shallowRef<OverrideDraft[]>([])
const validationError = shallowRef<string | null>(null)

watch(
  () => governance.data.value,
  (cfg) => {
    if (!cfg) return
    dailyCap.value = cfg.dailyOrgCapUsd != null ? String(cfg.dailyOrgCapUsd) : ''
    monthlyCap.value = cfg.monthlyOrgCapUsd != null ? String(cfg.monthlyOrgCapUsd) : ''
    perPersonCap.value = cfg.monthlyPerPersonCapUsd != null ? String(cfg.monthlyPerPersonCapUsd) : ''
    alertThreshold.value = String(cfg.alertThresholdPercent ?? 80)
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

function addOverride() {
  overrides.value = [
    ...overrides.value,
    { provider: '', model: '', inputPerMillionUsd: '0', cachedInputPerMillionUsd: '0', outputPerMillionUsd: '0' },
  ]
}

function updateOverride(index: number, patch: Partial<OverrideDraft>) {
  overrides.value = overrides.value.map((row, i) => (i === index ? { ...row, ...patch } : row))
}

function removeOverride(index: number) {
  overrides.value = overrides.value.filter((_, i) => i !== index)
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
  })
}
</script>

<template>
  <Card data-cost-governance-card>
    <CardHeader>
      <CardTitle>Cost governance & spend alerts</CardTitle>
      <CardDescription>
        Configure soft USD spend caps and alert thresholds. Alerts appear on this page and email admins when system email is enabled.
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
        <p v-if="validationError" role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-semibold text-destructive">
          {{ validationError }}
        </p>

        <div class="grid items-end gap-3 sm:grid-cols-2 lg:grid-cols-4">
          <label class="flex flex-col gap-1.5 text-sm">
            <span class="font-medium text-foreground">Daily org cap (USD)</span>
            <Input
              v-model="dailyCap"
              data-cap-daily
              type="number"
              min="0"
              step="0.01"
              inputmode="decimal"
              placeholder="No cap"
            />
          </label>
          <label class="flex flex-col gap-1.5 text-sm">
            <span class="font-medium text-foreground">Monthly org cap (USD)</span>
            <Input
              v-model="monthlyCap"
              data-cap-monthly
              type="number"
              min="0"
              step="0.01"
              inputmode="decimal"
              placeholder="No cap"
            />
          </label>
          <label class="flex flex-col gap-1.5 text-sm">
            <span class="font-medium text-foreground">Monthly per-member cap (USD)</span>
            <Input
              v-model="perPersonCap"
              data-cap-person
              type="number"
              min="0"
              step="0.01"
              inputmode="decimal"
              placeholder="No cap"
            />
          </label>
          <label class="flex flex-col gap-1.5 text-sm">
            <span class="font-medium text-foreground">Alert threshold (%)</span>
            <Input
              v-model="alertThreshold"
              data-cap-threshold
              type="number"
              min="10"
              max="100"
              step="1"
              inputmode="numeric"
            />
          </label>
        </div>

        <div class="flex flex-col gap-2.5 border-t pt-4">
          <div class="flex flex-wrap items-center justify-between gap-2">
            <div>
              <h3 class="text-sm font-semibold text-foreground">Custom model pricing overrides</h3>
              <p class="text-xs text-muted-foreground">Optional USD per 1M tokens rates overriding the built-in catalog (use * as wildcard).</p>
            </div>
            <Button
              type="button"
              variant="outline"
              size="sm"
              data-add-price-override
              class="min-h-9 pointer-coarse:min-h-11"
              @click="addOverride"
            >
              <Plus class="mr-1.5 size-4" />
              Add override
            </Button>
          </div>

          <div v-if="overrides.length" class="flex flex-col gap-2">
            <div
              v-for="(row, idx) in overrides"
              :key="idx"
              data-price-override-row
              class="grid gap-2 rounded-xl border bg-muted/30 p-3 sm:grid-cols-6 sm:items-end"
            >
              <label class="flex flex-col gap-1 text-xs">
                <span class="font-medium text-muted-foreground">Provider</span>
                <Input
                  :model-value="row.provider"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  placeholder="openai"
                  @update:model-value="(v) => updateOverride(idx, { provider: String(v) })"
                />
              </label>
              <label class="flex flex-col gap-1 text-xs">
                <span class="font-medium text-muted-foreground">Model</span>
                <Input
                  :model-value="row.model"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  placeholder="custom-model"
                  @update:model-value="(v) => updateOverride(idx, { model: String(v) })"
                />
              </label>
              <label class="flex flex-col gap-1 text-xs">
                <span class="font-medium text-muted-foreground">Input $/1M</span>
                <Input
                  :model-value="row.inputPerMillionUsd"
                  type="number"
                  min="0"
                  step="0.001"
                  @update:model-value="(v) => updateOverride(idx, { inputPerMillionUsd: String(v) })"
                />
              </label>
              <label class="flex flex-col gap-1 text-xs">
                <span class="font-medium text-muted-foreground">Cached $/1M</span>
                <Input
                  :model-value="row.cachedInputPerMillionUsd"
                  type="number"
                  min="0"
                  step="0.001"
                  @update:model-value="(v) => updateOverride(idx, { cachedInputPerMillionUsd: String(v) })"
                />
              </label>
              <label class="flex flex-col gap-1 text-xs">
                <span class="font-medium text-muted-foreground">Output $/1M</span>
                <Input
                  :model-value="row.outputPerMillionUsd"
                  type="number"
                  min="0"
                  step="0.001"
                  @update:model-value="(v) => updateOverride(idx, { outputPerMillionUsd: String(v) })"
                />
              </label>
              <div class="flex justify-end">
                <Button
                  type="button"
                  variant="ghost"
                  size="icon"
                  class="size-9 text-muted-foreground hover:text-destructive pointer-coarse:size-11"
                  :aria-label="`Remove override ${idx + 1}`"
                  @click="removeOverride(idx)"
                >
                  <Trash2 class="size-4" />
                </Button>
              </div>
            </div>
          </div>
        </div>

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
