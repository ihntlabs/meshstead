<script setup lang="ts">
import { Terminal } from '@lucide/vue'
import { computed } from 'vue'
import { formatAcpPresetLabel } from '../lib/acpPreset'
import type { AgentSummary } from '../types'

const props = defineProps<{
  agent: AgentSummary | null | undefined
}>()

const isExternal = computed(() => props.agent?.runtime === 'ExternalAcp')
const external = computed(() => props.agent?.external ?? null)

const presetLabel = computed(() => formatAcpPresetLabel(external.value?.presetKind))

const status = computed<'online' | 'paused' | 'offline'>(() => {
  if (!external.value?.deviceOnline) return 'offline'
  if (external.value.devicePaused) return 'paused'
  return 'online'
})

const statusLabel = computed(() => {
  if (status.value === 'paused') return 'Paused'
  if (status.value === 'offline') return 'Offline'
  return null
})

const pillClasses = computed(() => {
  if (status.value === 'online') {
    return 'border-primary/30 bg-primary/10 text-primary'
  }
  return 'border-border bg-muted text-muted-foreground'
})

const dotClasses = computed(() => {
  if (status.value === 'online') return 'bg-status-success'
  return 'bg-muted-foreground/60'
})

const fullLabel = computed(() => {
  const parts = [`Bridged ACP · ${presetLabel.value}`]
  if (statusLabel.value) parts.push(statusLabel.value)
  if (external.value?.deviceName) parts.push(`on ${external.value.deviceName}`)
  return parts.join(' · ')
})
</script>

<template>
  <span
    v-if="isExternal"
    role="status"
    data-bridged-agent-pill
    :data-bridged-status="status"
    :aria-label="fullLabel"
    :title="fullLabel"
    :class="[
      'inline-flex max-w-[11rem] shrink-0 items-center gap-1.5 rounded-full border px-2 py-1 text-xs font-medium sm:max-w-[18rem] sm:px-2.5',
      pillClasses,
    ]"
  >
    <span
      data-bridged-status-dot
      :class="['size-1.5 shrink-0 rounded-full', dotClasses]"
      aria-hidden="true"
    />
    <Terminal class="hidden size-3.5 shrink-0 sm:block" aria-hidden="true" />
    <span class="truncate">
      <span class="hidden sm:inline">Bridged ACP · </span>{{ presetLabel }}<span v-if="statusLabel" data-bridged-status-label> · {{ statusLabel }}</span>
    </span>
  </span>
</template>
