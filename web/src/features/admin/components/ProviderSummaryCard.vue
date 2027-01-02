<script setup lang="ts">
import { computed } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import type { ProviderSetting, TestProviderResult } from '../api'
import { providerKindLabel } from '../providerPresets'

const props = defineProps<{
  provider: ProviderSetting
  editing: boolean
  busy: boolean
  signingIn: boolean
  testing: boolean
  showManageModels?: boolean
  testResult?: TestProviderResult
}>()

const emit = defineEmits<{
  manageModels: [provider: ProviderSetting]
  test: [provider: ProviderSetting]
  edit: [provider: ProviderSetting]
  remove: [name: string]
}>()

const status = computed<{ label: string; variant: 'default' | 'secondary' | 'destructive' | 'outline' }>(() => {
  const p = props.provider
  if (p.kind === 'chatgpt-account') {
    return p.account?.needsSignIn ? { label: 'Sign-in required', variant: 'destructive' } : { label: 'Signed in', variant: 'default' }
  }
  if (p.keyUnreadable) return { label: 'Key unreadable', variant: 'destructive' }
  return { label: 'Configured', variant: 'default' }
})

const subtitle = computed(() => {
  const p = props.provider
  if (p.kind === 'chatgpt-account') {
    if (p.account?.needsSignIn) return 'Signed out. Sign in again to keep using it.'
    const planLabel = p.account?.plan ? ` · ${p.account.plan.charAt(0).toUpperCase() + p.account.plan.slice(1)}` : ''
    return p.account ? `Signed in as ${p.account.email ?? 'unknown account'}${planLabel}` : 'ChatGPT account'
  }
  const parts = [providerKindLabel(p)]
  if (p.keySet) parts.push(p.keyLast4 ? `Key •••• ${p.keyLast4}` : 'Key saved')
  else if (p.baseUrl) parts.push(p.baseUrl)
  return parts.join(' · ')
})
</script>

<template>
  <Card :data-provider-card="provider.name">
    <CardHeader class="flex flex-col gap-3 md:flex-row md:items-center md:justify-between">
      <div class="min-w-0 space-y-1">
        <div class="flex flex-wrap items-center gap-2">
          <CardTitle class="text-base">{{ provider.name }}</CardTitle>
          <Badge :variant="status.variant">{{ status.label }}</Badge>
          <Badge v-if="provider.source === 'config'" variant="outline">Server config</Badge>
        </div>
        <CardDescription class="truncate sm:whitespace-normal">{{ subtitle }}</CardDescription>
      </div>
      <div class="flex flex-wrap items-center gap-2 md:shrink-0">
        <Button
          v-if="showManageModels"
          type="button"
          variant="outline"
          size="sm"
          data-manage-ollama-models
          class="pointer-coarse:min-h-11"
          :disabled="signingIn"
          @click="emit('manageModels', provider)"
        >
          Models
        </Button>
        <Button
          v-if="provider.kind !== 'chatgpt-account'"
          type="button"
          variant="outline"
          size="sm"
          class="pointer-coarse:min-h-11"
          :disabled="busy || testing"
          @click="emit('test', provider)"
        >
          {{ testing ? 'Testing…' : 'Test' }}
        </Button>
        <Button
          type="button"
          :variant="editing ? 'secondary' : 'outline'"
          size="sm"
          data-edit-provider
          class="pointer-coarse:min-h-11"
          :disabled="signingIn"
          @click="emit('edit', provider)"
        >
          {{ provider.source === 'config' ? 'View' : 'Edit' }}
        </Button>
        <Button
          v-if="provider.source !== 'config'"
          type="button"
          variant="outline"
          size="sm"
          data-remove-provider
          class="pointer-coarse:min-h-11 text-destructive hover:bg-destructive/10"
          :disabled="busy"
          @click="emit('remove', provider.name)"
        >
          Remove
        </Button>
      </div>
    </CardHeader>
    <CardContent v-if="testResult" class="pt-0">
      <p
        data-provider-card-test-result
        :role="testResult.ok ? 'status' : 'alert'"
        :class="testResult.ok
          ? 'rounded-xl border border-status-success/40 bg-status-success/10 px-3.5 py-2 text-xs font-semibold text-status-success'
          : 'rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2 text-xs font-semibold text-destructive'"
      >
        {{ testResult.ok ? `Ok · ${testResult.modelCount} ${testResult.modelCount === 1 ? 'model' : 'models'}` : `Error: ${testResult.error || 'Connection test failed.'}` }}
      </p>
    </CardContent>
  </Card>
</template>
