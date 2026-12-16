<script setup lang="ts">
import { computed, shallowRef, useId, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Label } from '@/shared/ui/label'
import { RadioGroup, RadioGroupItem } from '@/shared/ui/radio-group'
import type { OAuthScopeOptionView } from '../connectionsApi'

const props = defineProps<{
  kind: string
  displayName: string
  connected: boolean
  scopeOptions: OAuthScopeOptionView[]
  busy?: boolean
}>()

const emit = defineEmits<{
  connect: [scopePreset: string | null]
}>()

const idPrefix = useId()
const selectedScope = shallowRef<string | null>(props.scopeOptions[0]?.id ?? null)

const selectedScopeModel = computed({
  get: () => selectedScope.value ?? '',
  set: (val: string) => {
    selectedScope.value = val || null
  },
})

watch(
  () => props.scopeOptions,
  (opts) => {
    if (!opts.length) {
      selectedScope.value = null
      return
    }
    if (!opts.some((o) => o.id === selectedScope.value))
      selectedScope.value = opts[0]!.id
  },
  { immediate: true },
)
</script>

<template>
  <div class="flex flex-col gap-2 rounded-xl border border-border bg-muted/30 p-3.5">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <div class="flex flex-col gap-0.5">
        <span class="text-sm font-medium">One-click {{ displayName }} OAuth</span>
        <span class="text-xs text-muted-foreground">
          Authorize Meshstead to access your {{ displayName }} account without creating a manual token.
        </span>
      </div>
      <Button
        type="button"
        :data-oauth-connect="kind"
        :disabled="busy"
        @click="emit('connect', selectedScope)"
      >
        {{ connected ? `Reconnect with ${displayName}` : `Connect with ${displayName}` }}
      </Button>
    </div>

    <RadioGroup
      v-if="scopeOptions.length > 0"
      v-model="selectedScopeModel"
      :aria-label="`${displayName} permission scope`"
      class="flex flex-wrap gap-4 text-xs"
    >
      <div v-for="opt in scopeOptions" :key="opt.id" class="flex items-center gap-1.5">
        <RadioGroupItem :id="`${idPrefix}-${opt.id}`" :value="opt.id" :disabled="busy" />
        <Label :for="`${idPrefix}-${opt.id}`" class="cursor-pointer text-xs font-normal">{{ opt.label }}</Label>
      </div>
    </RadioGroup>
  </div>
</template>
