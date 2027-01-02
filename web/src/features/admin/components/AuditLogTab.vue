<script setup lang="ts">
import { ClipboardList } from '@lucide/vue'
import { useQuery } from '@tanstack/vue-query'
import { computed, shallowRef } from 'vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import { type AuditCategory, type AuditLogRow, listAdminAuditLog, listPeople } from '../api'

const categories: readonly { id: AuditCategory; label: string }[] = [
  { id: 'all', label: 'All' },
  { id: 'org', label: 'Organization' },
  { id: 'room', label: 'Rooms' },
  { id: 'agent', label: 'Agents' },
  { id: 'network', label: 'Network' },
]

const selectedCategory = shallowRef<AuditCategory>('all')

const auditQuery = useQuery({
  queryKey: computed(() => keys.adminAudit.list(selectedCategory.value, 200)),
  queryFn: () => listAdminAuditLog(selectedCategory.value, 200),
})

const peopleQuery = useQuery({
  queryKey: keys.people.all(),
  queryFn: listPeople,
})

const peopleById = computed(() => {
  const map = new Map<string, string>()
  for (const p of peopleQuery.data.value ?? []) {
    map.set(p.id, p.displayName)
  }
  return map
})

function personName(id: string | null): string {
  if (!id) return '—'
  return peopleById.value.get(id) ?? `Former member (${id.slice(0, 8)})`
}

const categoryLabels: Record<AuditLogRow['category'], string> = {
  org: 'Organization',
  room: 'Room',
  agent: 'Agent',
  network: 'Network',
}

const kindLabels: Record<string, string> = {
  JobsPaused: 'Paused all scheduled jobs',
  JobsResumed: 'Resumed scheduled jobs',
  JobPaused: 'Paused scheduled job',
  WorkspaceNetworkOn: 'Enabled workspace network',
  WorkspaceNetworkOff: 'Disabled workspace network',
  WorkspaceNetworkAllowlist: 'Updated workspace network allowlist',
  RecoveryInviteIssued: 'Issued recovery invite',
  OrgRenamed: 'Renamed organization',
  SystemEmailUpdated: 'Updated system email',
  OAuthClientsUpdated: 'Updated OAuth clients',
  CostGovernanceUpdated: 'Updated cost governance',
  SkillReviewModelUpdated: 'Updated skill review model',
  ToolOutputRetentionUpdated: 'Updated tool output retention',
  AuditRetentionUpdated: 'Updated audit log retention',
  OllamaModelPullStarted: 'Started Ollama model pull',
  OllamaModelPullCancelled: 'Cancelled Ollama model pull',
  OllamaModelRemoved: 'Removed Ollama model',
  PersonErased: 'Erased member data',
  PersonTotpReset: 'Reset member two-factor authentication',
  Created: 'Created',
  OwnerChanged: 'Changed owner',
  Archived: 'Archived',
  Restored: 'Restored',
  AdminJoined: 'Admin joined room',
  Renamed: 'Renamed',
  PeopleChanged: 'Updated members',
  AgentsChanged: 'Updated agents',
  Deleted: 'Deleted',
  MachineReset: 'Reset workspace machine',
  RetentionChanged: 'Updated chat retention',
  ContainersOn: 'Enabled agent containers',
  ContainersOff: 'Disabled agent containers',
  Updated: 'Updated',
  Allowed: 'Allowed internal destination',
  Removed: 'Removed internal destination',
}

function formatKind(row: AuditLogRow): string {
  return kindLabels[row.kind] ?? row.kind
}

function formatTarget(row: AuditLogRow): string {
  const parts: string[] = []
  if (row.subject) parts.push(`Member: ${personName(row.subject)}`)
  if (row.agentId) parts.push(`Agent: ${row.agentId}`)
  if (row.host) parts.push(row.port ? `${row.host}:${row.port}` : row.host)
  if (row.roomId) parts.push(`Room ${row.roomId.slice(0, 8)}`)
  if (row.jobId) parts.push(`Job ${row.jobId.slice(0, 8)}`)
  return parts.length ? parts.join(' · ') : '—'
}

function formatTime(iso: string): string {
  const date = new Date(iso)
  if (Number.isNaN(date.getTime())) return iso
  return date.toLocaleString('en-US', {
    month: 'short',
    day: 'numeric',
    hour: 'numeric',
    minute: '2-digit',
  })
}

const errorMessage = computed(() =>
  auditQuery.error.value
    ? auditQuery.error.value instanceof ApiError
      ? auditQuery.error.value.message
      : 'Could not load audit log.'
    : null,
)
</script>

<template>
  <Card data-audit-log-tab>
    <CardHeader>
      <CardTitle>Audit log</CardTitle>
      <CardDescription>
        Administrative actions across organization settings, rooms, agents, and network rules. Stores IDs and configuration metadata only.
      </CardDescription>
    </CardHeader>
    <CardContent class="flex flex-col gap-4">
      <div class="flex flex-wrap items-center gap-1.5" role="group" aria-label="Filter audit category">
        <Button
          v-for="cat in categories"
          :key="cat.id"
          type="button"
          size="sm"
          :variant="selectedCategory === cat.id ? 'secondary' : 'outline'"
          :data-audit-category="cat.id"
          class="min-h-9 rounded-pill pointer-coarse:min-h-11"
          @click="selectedCategory = cat.id"
        >
          {{ cat.label }}
        </Button>
      </div>

      <p
        v-if="errorMessage"
        data-audit-error
        role="alert"
        class="flex flex-wrap items-center gap-3 rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive"
      >
        {{ errorMessage }}
        <Button type="button" variant="outline" size="sm" @click="auditQuery.refetch()">Try again</Button>
      </p>

      <div v-if="auditQuery.isPending.value" class="flex flex-col gap-3" aria-busy="true" aria-label="Loading audit log">
        <Skeleton v-for="n in 4" :key="n" class="h-6" :style="{ width: `${100 - n * 8}%` }" />
      </div>

      <Empty v-else-if="auditQuery.data.value && !auditQuery.data.value.length" data-audit-empty class="rounded-2xl border border-solid bg-card py-10">
        <EmptyHeader>
          <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground">
            <ClipboardList class="size-5" />
          </EmptyMedia>
          <EmptyTitle class="font-serif text-lg font-semibold text-foreground">No audit events yet</EmptyTitle>
          <EmptyDescription class="text-muted-foreground">Administrative changes in this category will appear here.</EmptyDescription>
        </EmptyHeader>
      </Empty>

      <div v-else-if="auditQuery.data.value" class="overflow-x-auto rounded-2xl border bg-card shadow-soft" tabindex="0" role="region" aria-label="Administrative audit log">
        <table class="w-full min-w-[38rem] border-collapse text-sm">
          <thead>
            <tr class="border-b bg-muted/60 text-left text-muted-foreground">
              <th scope="col" class="px-4 py-2.5 font-semibold">When</th>
              <th scope="col" class="px-4 py-2.5 font-semibold">Category</th>
              <th scope="col" class="px-4 py-2.5 font-semibold">Action</th>
              <th scope="col" class="px-4 py-2.5 font-semibold">Actor</th>
              <th scope="col" class="px-4 py-2.5 font-semibold">Target</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="row in auditQuery.data.value" :key="row.id" data-audit-row class="border-b transition-colors hover:bg-muted/40">
              <td class="px-4 py-2.5 whitespace-nowrap text-muted-foreground tabular-nums">{{ formatTime(row.at) }}</td>
              <td class="px-4 py-2.5">
                <Badge variant="secondary">{{ categoryLabels[row.category] }}</Badge>
              </td>
              <td class="px-4 py-2.5 font-semibold text-foreground">{{ formatKind(row) }}</td>
              <td class="px-4 py-2.5">{{ personName(row.actor) }}</td>
              <td class="px-4 py-2.5 text-muted-foreground">{{ formatTarget(row) }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </CardContent>
  </Card>
</template>
