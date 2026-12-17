<script setup lang="ts">
import { Check, Globe, ShieldAlert, X } from '@lucide/vue'
import { computed } from 'vue'
import { Alert } from '@/shared/ui/alert'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import type { EgressApprovalDecision, EgressApprovalRequest } from '../types'

const props = defineProps<{
  request: EgressApprovalRequest
  agentName: string
  busy?: boolean
  error?: string | null
}>()

const emit = defineEmits<{
  decide: [decision: EgressApprovalDecision]
}>()

const statusLabel = computed(() => {
  switch (props.request.status) {
    case 'approved_once':
      return 'Allowed (15m)'
    case 'approved_workspace':
      return 'Allowed for workspace'
    case 'denied':
      return 'Denied'
    default:
      return 'Pending'
  }
})

const isPending = computed(() => props.request.status === 'pending')
const isApproved = computed(() => props.request.status === 'approved_once' || props.request.status === 'approved_workspace')
</script>

<template>
  <Alert
    data-egress-approval-card
    :data-egress-status="request.status"
    class="flex min-w-0 flex-col gap-3 rounded-2xl border-notice-border bg-notice p-4 text-notice-foreground shadow-soft sm:p-5"
  >
    <div class="flex items-start gap-3">
      <span
        class="grid size-10 shrink-0 place-items-center rounded-xl bg-notice-strong/15 text-notice-strong"
        aria-hidden="true"
      >
        <Check v-if="isApproved" class="size-5" />
        <X v-else-if="request.status === 'denied'" class="size-5" />
        <ShieldAlert v-else class="size-5" />
      </span>
      <div class="flex min-w-0 flex-1 flex-col gap-1 pt-0.5">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <span class="inline-flex items-center gap-1.5 text-xs font-medium text-notice-foreground/75">
            <Globe class="size-3.5" aria-hidden="true" />
            <span>Outbound network · Allow-list</span>
          </span>
          <Badge
            v-if="isApproved"
            data-egress-badge="approved"
            variant="outline"
            class="border-status-success/30 bg-status-success/15 text-status-success"
          >
            ✓ {{ statusLabel }}
          </Badge>
          <Badge
            v-else-if="request.status === 'denied'"
            data-egress-badge="denied"
            variant="outline"
            class="border-destructive/30 bg-destructive/10 text-destructive"
          >
            {{ statusLabel }}
          </Badge>
          <Badge
            v-else
            data-egress-badge="pending"
            variant="outline"
            class="border-notice-border bg-card/70 text-notice-foreground"
          >
            {{ statusLabel }}
          </Badge>
        </div>
        <p data-egress-title class="text-[1.0625rem] leading-snug font-semibold break-words">
          {{ agentName }} tried to reach {{ request.hosts.length === 1 ? 'a blocked host' : `${request.hosts.length} blocked hosts` }}
        </p>
        <p class="text-sm leading-relaxed text-notice-foreground/85">
          Your organization’s workspace network is in allow-list mode. Allow access for this workspace temporarily (15 minutes) or persistently, or deny the request.
        </p>
      </div>
    </div>

    <div class="flex flex-wrap items-center gap-1.5 rounded-xl border border-notice-border/70 bg-card/70 px-3 py-2 text-xs text-card-foreground">
      <span class="font-medium text-muted-foreground">Blocked host(s):</span>
      <code
        v-for="host in request.hosts"
        :key="host"
        data-egress-host
        class="rounded-md bg-notice-strong/10 px-1.5 py-0.5 font-mono text-[0.85em] break-all"
      >{{ host }}</code>
    </div>

    <p v-if="error" data-egress-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-semibold text-destructive">
      {{ error }}
    </p>

    <div v-if="isPending && request.canDecide" class="flex flex-wrap gap-2">
      <Button
        type="button"
        size="sm"
        data-egress-allow-once
        class="pointer-coarse:min-h-11"
        :disabled="busy"
        @click="emit('decide', 'once')"
      >
        Allow once (15m)
      </Button>
      <Button
        type="button"
        size="sm"
        variant="outline"
        data-egress-allow-workspace
        class="pointer-coarse:min-h-11"
        :disabled="busy"
        @click="emit('decide', 'workspace')"
      >
        Allow for workspace
      </Button>
      <Button
        type="button"
        size="sm"
        variant="ghost"
        data-egress-deny
        class="text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11"
        :disabled="busy"
        @click="emit('decide', 'deny')"
      >
        Deny
      </Button>
    </div>

    <p v-else-if="isPending" data-egress-admin-only class="text-xs text-notice-foreground/80">
      Waiting for an organization administrator to allow or deny this outbound host.
    </p>
  </Alert>
</template>
