<script setup lang="ts">
import { Check, Clock, ShieldAlert, X } from '@lucide/vue'
import { useTimestamp } from '@vueuse/core'
import type { NodeApprovalDecision, NodeApprovalPrompt } from '@/lib/bridgeTypes'

defineProps<{
  approvals: NodeApprovalPrompt[]
  cuaLeaseMinutes: number
  busyAction: string | null
}>()

const emit = defineEmits<{
  decide: [payload: { approvalId: string; decision: NodeApprovalDecision; leaseMinutes?: number }]
}>()

const now = useTimestamp()

function remainingSeconds(expiresAt: string): number {
  const ms = Date.parse(expiresAt) - now.value
  if (!Number.isFinite(ms) || ms <= 0) return 0
  return Math.ceil(ms / 1000)
}
</script>

<template>
  <section
    v-if="approvals.length > 0"
    data-approval-queue
    aria-label="Pending approval requests"
    class="space-y-2.5"
  >
    <div
      v-for="item in approvals"
      :key="item.approvalId"
      :data-approval-id="item.approvalId"
      class="space-y-2.5 rounded-xl border border-notice-border bg-notice p-3.5 text-notice-foreground shadow-xs"
    >
      <div class="flex items-start justify-between gap-2">
        <div class="flex items-center gap-2">
          <ShieldAlert class="size-4 shrink-0" aria-hidden="true" />
          <span class="text-xs font-semibold uppercase tracking-wide">Approval needed</span>
          <span v-if="item.agentName" class="rounded-md bg-card/80 px-1.5 py-0.5 text-xs font-medium text-foreground">
            {{ item.agentName }}
          </span>
        </div>
        <span class="inline-flex items-center gap-1 text-xs opacity-80">
          <Clock class="size-3" aria-hidden="true" />
          {{ remainingSeconds(item.expiresAt) }}s
        </span>
      </div>

      <div class="space-y-1">
        <div class="flex flex-wrap items-center gap-1.5">
          <code class="rounded bg-card/80 px-1.5 py-0.5 font-mono text-xs text-foreground">{{ item.tool }}</code>
          <span class="text-sm font-medium">{{ item.summary }}</span>
        </div>
        <p v-if="item.path" class="break-all font-mono text-xs opacity-90">
          {{ item.path }}
        </p>
        <pre
          v-if="item.detail"
          class="max-h-24 overflow-auto rounded-lg border border-border/70 bg-card px-2.5 py-1.5 font-mono text-xs text-foreground select-text"
        ><code>{{ item.detail }}</code></pre>
      </div>

      <div class="flex flex-wrap items-center justify-end gap-2 pt-0.5">
        <button
          type="button"
          data-approval-deny
          :disabled="busyAction === `decide:${item.approvalId}`"
          class="inline-flex cursor-pointer items-center gap-1 rounded-lg border border-destructive/40 bg-card px-3 py-1.5 text-xs font-semibold text-destructive transition-colors hover:bg-destructive/10 disabled:opacity-50"
          @click="emit('decide', { approvalId: item.approvalId, decision: 'Deny' })"
        >
          <X class="size-3.5" aria-hidden="true" />
          Deny
        </button>
        <button
          type="button"
          data-approval-allow-once
          :disabled="busyAction === `decide:${item.approvalId}`"
          class="inline-flex cursor-pointer items-center gap-1 rounded-lg border bg-card px-3 py-1.5 text-xs font-semibold text-foreground transition-colors hover:bg-muted disabled:opacity-50"
          @click="emit('decide', { approvalId: item.approvalId, decision: 'AllowOnce', leaseMinutes: 0 })"
        >
          <Check class="size-3.5" aria-hidden="true" />
          Allow once
        </button>
        <button
          v-if="item.tool === 'device_cua' || item.tool.startsWith('device_mcp_')"
          type="button"
          data-approval-allow-lease
          :disabled="busyAction === `decide:${item.approvalId}`"
          class="inline-flex cursor-pointer items-center gap-1 rounded-lg bg-primary px-3 py-1.5 text-xs font-semibold text-primary-foreground transition-opacity hover:opacity-90 disabled:opacity-50"
          @click="emit('decide', { approvalId: item.approvalId, decision: 'AllowOnce', leaseMinutes: cuaLeaseMinutes })"
        >
          <Check class="size-3.5" aria-hidden="true" />
          Allow {{ cuaLeaseMinutes }}m lease
        </button>
      </div>
    </div>
  </section>
</template>
