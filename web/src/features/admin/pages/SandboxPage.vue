<script setup lang="ts">
import { Box, TriangleAlert } from '@lucide/vue'
import { useQuery } from '@tanstack/vue-query'
import { computed } from 'vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { cn } from '@/shared/lib/utils'
import { Skeleton } from '@/shared/ui/skeleton'
import { getSandbox, type BackupSummaryView, type SandboxView } from '../api'
import AdminPage from '../components/AdminPage.vue'
import DatabaseStorageCard from '../components/DatabaseStorageCard.vue'
import OriginStatusCard from '../components/OriginStatusCard.vue'
import WorkspaceNetworkCard from '../components/WorkspaceNetworkCard.vue'

// The server's answer. When a refetch fails, the stale status stays and the error line above it says why.
const status = useQuery({ queryKey: keys.sandbox.status(), queryFn: getSandbox })
const view = computed(() => status.data.value)

const error = computed(() => (status.error.value ? (status.error.value instanceof ApiError ? status.error.value.message : 'Could not load sandbox status.') : null))

// A sandbox with no workspace backend (no KVM here) says no isolation and no image, and its first warning says why.
const line = (view: SandboxView) =>
  !view.configured
    ? 'Not configured. Agents cannot run commands or store workspace files until enabled.'
    : !view.reachable
      ? `Unreachable: ${view.problem} Check docker compose logs sandbox.`
      : view.imagePresent
        ? 'Connected.'
        : view.isolation == null && view.warnings.length
          ? `Workspace tools are off: ${view.warnings[0]}`
          : view.isolation === 'microvm'
            ? 'Connected, but the microVM boot image is missing. Run sudo deploy/setup.sh.'
            : 'Connected, but the agent container image is missing. Build it as the sandbox user.'

/** What the machines are: the two words the sandbox says, as the owner reads them. */
// The sandbox's own wall time (its offset as sent), so it reads as the host's clock wherever the browser is.
const backupsLine = (b: BackupSummaryView) =>
  b.night && b.finishedAt
    ? `Workspace backups: ${b.finishedAt.slice(0, 10)} ${b.finishedAt.slice(11, 16)}, ${b.copied} copied, ${b.unchanged} unchanged, ${b.skipped} skipped, ${b.failed} failed.`
    : `Workspace backups: none yet (nightly at ${String(b.hour).padStart(2, '0')}:30).`
const isolationLine = (isolation: NonNullable<SandboxView['isolation']>) =>
  isolation === 'microvm' ? 'Isolation: microVM' : 'Isolation: container (shared kernel; personal or trusted team)'
const machinesLine = (n: number, reservedMb: number) => `Running now: ${n} ${n === 1 ? 'machine' : 'machines'}, ${reservedMb} MB reserved`

/** How the status reads at a glance: ready, needs attention, or not there at all. Presentation only. */
const tone = computed(() => {
  const view = status.data.value
  if (!view || !view.configured) return 'off'
  return view.reachable && view.imagePresent ? 'ok' : 'problem'
})
</script>

<template>
  <AdminPage title="Sandbox" description="Execution environment where agents run commands and manage workspace files.">
    <!-- Outside the chain below, so a message can never hide the status next to it. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>
    <div v-if="status.isPending.value" class="flex items-center gap-3.5 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading the sandbox status">
      <Skeleton class="size-11 shrink-0 rounded-xl" />
      <Skeleton class="h-5 w-2/3" />
    </div>
    <div v-else-if="view" class="flex flex-col gap-3">
      <section class="flex items-start gap-3.5 rounded-2xl border bg-card p-4 shadow-soft sm:p-5" aria-label="Sandbox status">
        <span
          :class="cn(
            'grid size-11 shrink-0 place-items-center rounded-xl',
            tone === 'ok' && 'bg-primary/12 text-primary',
            tone === 'problem' && 'bg-destructive/10 text-destructive',
            tone === 'off' && 'bg-secondary text-secondary-foreground',
          )"
          aria-hidden="true"
        >
          <Box class="size-5" />
        </span>
        <div class="flex min-w-0 flex-1 flex-col gap-1 self-center">
          <p data-status class="text-[0.9375rem] leading-relaxed text-card-foreground">{{ line(view) }}</p>
          <template v-if="view.isolation">
            <p data-isolation class="text-sm font-semibold leading-snug text-card-foreground">{{ isolationLine(view.isolation) }}</p>
            <p v-if="view.isolationReason" data-isolation-reason class="text-sm leading-snug text-muted-foreground">{{ view.isolationReason }}</p>
          </template>
          <p v-if="view.backups" data-backups class="text-sm leading-snug text-muted-foreground">{{ backupsLine(view.backups) }}</p>
          <p v-if="view.machines" data-machines-running class="text-sm leading-snug text-muted-foreground">{{ machinesLine(view.machines.count, view.machines.reservedMemoryMb) }}</p>
          <template v-if="view.machine">
            <p data-machine-memory class="text-sm leading-snug text-muted-foreground">Each machine: {{ view.machine.memoryMb }} MB</p>
            <p v-if="view.machine.totalMemoryMb > 0" data-machine-total class="text-sm leading-snug text-muted-foreground">All machines: {{ view.machine.totalMemoryMb }} MB</p>
          </template>
        </div>
      </section>
      <WorkspaceNetworkCard :network="view.network" />
      <OriginStatusCard v-if="view.origin" :origin="view.origin" />
      <DatabaseStorageCard />
      <p data-hosts-callout class="rounded-2xl border bg-card px-4 py-3 text-sm text-muted-foreground shadow-soft">
        Want agents to run on a dedicated Linux/WSL build box or SSH server? Manage shared hosts in
        <RouterLink to="/admin/infrastructure?tab=hosts" class="font-medium text-primary hover:underline">Hosts &amp; bridges</RouterLink>.
      </p>
      <ul v-if="view.warnings.length" class="flex flex-col divide-y divide-notice-border/70 overflow-hidden rounded-2xl border border-notice-border bg-notice text-notice-foreground" aria-label="Warnings">
        <li v-for="(warning, i) in view.warnings" :key="i" class="flex items-start gap-3 px-4 py-3">
          <TriangleAlert class="mt-0.5 size-4 shrink-0 text-notice-strong" aria-hidden="true" />
          <p data-warning class="min-w-0 text-sm leading-snug">{{ warning }}</p>
        </li>
      </ul>
    </div>
  </AdminPage>
</template>
