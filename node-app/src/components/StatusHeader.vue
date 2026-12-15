<script setup lang="ts">
import { Laptop, MonitorUp, ShieldOff } from '@lucide/vue'
import { useTimestamp } from '@vueuse/core'
import { computed } from 'vue'
import type { NodeDaemonStatus } from '@/lib/bridgeTypes'

const props = defineProps<{
  status: NodeDaemonStatus | null
  sidecarRunning: boolean
  busyAction: string | null
}>()

const emit = defineEmits<{
  revokeCua: []
  revokeMcpLease: [slug: string]
}>()

const now = useTimestamp()

const statusBadge = computed(() => {
  if (!props.sidecarRunning) {
    return { label: 'Service stopped', dotClass: 'bg-destructive', textClass: 'text-destructive border-destructive/40' }
  }
  const s = props.status
  if (!s || s.state === 'unpaired') {
    return { label: 'Not paired', dotClass: 'bg-muted-foreground/50', textClass: 'text-muted-foreground border-border' }
  }
  if (s.connected) {
    return { label: 'Online', dotClass: 'bg-status-success', textClass: 'text-status-success border-status-success/40' }
  }
  if (s.lastError) {
    return { label: 'Retrying', dotClass: 'bg-status-warning', textClass: 'text-status-warning border-status-warning/40' }
  }
  return { label: 'Connecting…', dotClass: 'bg-status-warning', textClass: 'text-status-warning border-status-warning/40' }
})

const serverHost = computed(() => {
  const url = props.status?.serverUrl
  if (!url) return null
  try {
    return new URL(url).host
  } catch {
    return url
  }
})

const cuaRemainingLabel = computed(() => {
  const expiresAt = props.status?.cuaLeaseExpiresAt
  if (!expiresAt) return null
  const ms = Date.parse(expiresAt) - now.value
  if (!Number.isFinite(ms) || ms <= 0) return null
  const totalSec = Math.ceil(ms / 1000)
  const mins = Math.floor(totalSec / 60)
  const secs = totalSec % 60
  return mins > 0 ? `${mins}m ${secs}s` : `${secs}s`
})

const activeMcpLeases = computed(() => {
  const expiries = props.status?.mcpLeaseExpiries
  if (!expiries) return []
  const items: Array<{ slug: string; remaining: string }> = []
  for (const [slug, expiresAt] of Object.entries(expiries)) {
    const ms = Date.parse(expiresAt) - now.value
    if (!Number.isFinite(ms) || ms <= 0) continue
    const totalSec = Math.ceil(ms / 1000)
    const mins = Math.floor(totalSec / 60)
    const secs = totalSec % 60
    items.push({ slug, remaining: mins > 0 ? `${mins}m ${secs}s` : `${secs}s` })
  }
  return items
})
</script>

<template>
  <header class="space-y-3 border-b bg-card px-4 py-3.5">
    <div class="flex items-center justify-between gap-3">
      <div class="flex min-w-0 items-center gap-2.5">
        <div class="flex size-9 shrink-0 items-center justify-center rounded-xl bg-primary/12 text-primary">
          <Laptop class="size-5" aria-hidden="true" />
        </div>
        <div class="min-w-0">
          <h1 class="truncate text-sm font-semibold text-foreground">
            {{ status?.deviceName || 'Meshstead Node' }}
          </h1>
          <p class="truncate text-xs text-muted-foreground">
            <template v-if="serverHost">{{ serverHost }}</template>
            <template v-else>Personal device companion</template>
          </p>
        </div>
      </div>

      <span
        data-connection-badge
        :class="[
          'inline-flex shrink-0 items-center gap-1.5 rounded-full border px-2.5 py-1 text-xs font-medium',
          statusBadge.textClass,
        ]"
      >
        <span :class="['size-2 rounded-full', statusBadge.dotClass]" aria-hidden="true" />
        {{ statusBadge.label }}
      </span>
    </div>

    <div
      v-if="cuaRemainingLabel"
      data-cua-lease-banner
      class="flex items-center justify-between gap-2 rounded-xl border border-status-warning/40 bg-accent/70 px-3 py-2 text-xs text-accent-foreground"
    >
      <div class="flex min-w-0 items-center gap-2">
        <MonitorUp class="size-4 shrink-0 text-status-warning" aria-hidden="true" />
        <span class="font-medium">
          Desktop control active ({{ cuaRemainingLabel }} left)
        </span>
      </div>
      <button
        type="button"
        data-revoke-cua-button
        :disabled="busyAction === 'revoke_cua'"
        class="inline-flex shrink-0 cursor-pointer items-center gap-1 rounded-lg border border-destructive/40 bg-card px-2.5 py-1 text-xs font-semibold text-destructive transition-colors hover:bg-destructive/10 disabled:opacity-50"
        @click="emit('revokeCua')"
      >
        <ShieldOff class="size-3.5" aria-hidden="true" />
        Revoke CUA
      </button>
    </div>

    <div
      v-for="lease in activeMcpLeases"
      :key="lease.slug"
      :data-mcp-lease-banner="lease.slug"
      class="flex items-center justify-between gap-2 rounded-xl border border-status-warning/40 bg-accent/70 px-3 py-2 text-xs text-accent-foreground"
    >
      <div class="flex min-w-0 items-center gap-2">
        <MonitorUp class="size-4 shrink-0 text-status-warning" aria-hidden="true" />
        <span class="truncate font-medium">
          {{ lease.slug }} MCP lease active ({{ lease.remaining }} left)
        </span>
      </div>
      <button
        type="button"
        :data-revoke-mcp-button="lease.slug"
        :disabled="busyAction === `revoke_mcp:${lease.slug}`"
        class="inline-flex shrink-0 cursor-pointer items-center gap-1 rounded-lg border border-destructive/40 bg-card px-2.5 py-1 text-xs font-semibold text-destructive transition-colors hover:bg-destructive/10 disabled:opacity-50"
        @click="emit('revokeMcpLease', lease.slug)"
      >
        <ShieldOff class="size-3.5" aria-hidden="true" />
        Revoke
      </button>
    </div>
  </header>
</template>
