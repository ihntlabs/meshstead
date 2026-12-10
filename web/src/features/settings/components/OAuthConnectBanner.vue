<script setup lang="ts">
import { shallowRef, watch } from 'vue'
import { Button } from '@/shared/ui/button'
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

const selectedScope = shallowRef<string | null>(props.scopeOptions[0]?.id ?? null)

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

    <div v-if="scopeOptions.length > 0" class="flex flex-wrap gap-4 text-xs">
      <label v-for="opt in scopeOptions" :key="opt.id" class="flex items-center gap-1.5">
        <input v-model="selectedScope" type="radio" :value="opt.id" class="size-3.5 accent-primary" />
        <span>{{ opt.label }}</span>
      </label>
    </div>
  </div>
</template>
