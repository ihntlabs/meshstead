<script setup lang="ts">
import { Plus, Trash2 } from '@lucide/vue'
import { useId } from 'vue'
import { Button } from '@/shared/ui/button'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'

export type OverrideDraft = {
  provider: string
  model: string
  inputPerMillionUsd: string
  cachedInputPerMillionUsd: string
  outputPerMillionUsd: string
}

const overrides = defineModel<OverrideDraft[]>({ required: true })
const baseId = useId()

function fieldId(index: number, field: string): string {
  return `${baseId}-${index}-${field}`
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
</script>

<template>
  <div class="flex flex-col gap-2.5 border-t pt-4">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <div>
        <h3 class="text-sm font-semibold text-foreground">Custom model pricing overrides</h3>
        <p class="text-xs text-muted-foreground">
          Optional USD per 1M tokens rates overriding the built-in catalog. Provider should be the provider slug (Model may be *). Use $0 / $0 / $0 to mark a custom container hostname (like http://vllm:8000) as free.
        </p>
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
        <div class="flex flex-col gap-1">
          <Label :for="fieldId(idx, 'provider')" class="text-xs font-medium text-muted-foreground">Provider</Label>
          <Input
            :id="fieldId(idx, 'provider')"
            :model-value="row.provider"
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            placeholder="openai"
            @update:model-value="(v) => updateOverride(idx, { provider: String(v) })"
          />
        </div>
        <div class="flex flex-col gap-1">
          <Label :for="fieldId(idx, 'model')" class="text-xs font-medium text-muted-foreground">Model</Label>
          <Input
            :id="fieldId(idx, 'model')"
            :model-value="row.model"
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            placeholder="custom-model"
            @update:model-value="(v) => updateOverride(idx, { model: String(v) })"
          />
        </div>
        <div class="flex flex-col gap-1">
          <Label :for="fieldId(idx, 'input')" class="text-xs font-medium text-muted-foreground">Input $/1M</Label>
          <Input
            :id="fieldId(idx, 'input')"
            :model-value="row.inputPerMillionUsd"
            type="number"
            min="0"
            step="0.001"
            @update:model-value="(v) => updateOverride(idx, { inputPerMillionUsd: String(v) })"
          />
        </div>
        <div class="flex flex-col gap-1">
          <Label :for="fieldId(idx, 'cached')" class="text-xs font-medium text-muted-foreground">Cached $/1M</Label>
          <Input
            :id="fieldId(idx, 'cached')"
            :model-value="row.cachedInputPerMillionUsd"
            type="number"
            min="0"
            step="0.001"
            @update:model-value="(v) => updateOverride(idx, { cachedInputPerMillionUsd: String(v) })"
          />
        </div>
        <div class="flex flex-col gap-1">
          <Label :for="fieldId(idx, 'output')" class="text-xs font-medium text-muted-foreground">Output $/1M</Label>
          <Input
            :id="fieldId(idx, 'output')"
            :model-value="row.outputPerMillionUsd"
            type="number"
            min="0"
            step="0.001"
            @update:model-value="(v) => updateOverride(idx, { outputPerMillionUsd: String(v) })"
          />
        </div>
        <div class="flex justify-end">
          <Button
            type="button"
            variant="ghost"
            size="icon"
            class="size-9 text-muted-foreground hover:bg-destructive/10 hover:text-destructive pointer-coarse:size-11"
            :aria-label="`Remove override ${idx + 1}`"
            @click="removeOverride(idx)"
          >
            <Trash2 class="size-4" />
          </Button>
        </div>
      </div>
    </div>
  </div>
</template>
