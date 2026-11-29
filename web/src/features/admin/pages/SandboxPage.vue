<script setup lang="ts">
import { Box, Globe, TriangleAlert } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, nextTick, useTemplateRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { cn } from '@/shared/lib/utils'
import { Button } from '@/shared/ui/button'
import { Skeleton } from '@/shared/ui/skeleton'
import { getSandbox, type BackupSummaryView, type SandboxView, setWorkspaceNetwork, type WorkspaceNetworkView } from '../api'
import AdminPage from '../components/AdminPage.vue'

// The server's answer. When a refetch fails, the stale status stays and the error line above it says why.
const status = useQuery({ queryKey: keys.sandbox.status(), queryFn: getSandbox })
const view = computed(() => status.data.value)

const error = computed(() => (status.error.value ? (status.error.value instanceof ApiError ? status.error.value.message : 'It could not be loaded.') : null))

// A sandbox with no workspace backend (no KVM here) says no isolation and no image, and its first warning says why.
const line = (view: SandboxView) =>
  !view.configured
    ? "Not set up. Agents can't run commands or keep files until it is."
    : !view.reachable
      ? `Can't be reached: ${view.problem} Run docker compose logs sandbox to see why.`
      : view.imagePresent
        ? 'Connected.'
        : view.isolation == null && view.warnings.length
          ? `Workspace tools are off: ${view.warnings[0]}`
          : view.isolation === 'microvm'
            ? 'Connected, but the image the microVMs boot from is missing. Run sudo deploy/setup.sh again (see the README).'
            : 'Connected, but the image agents run in is missing. Build it as the sandbox user (see the README).'

/** What the machines are: the two words the sandbox says, as the owner reads them. */
// The sandbox's own wall time (its offset as sent), so it reads as the host's clock wherever the browser is.
const backupsLine = (b: BackupSummaryView) =>
  b.night && b.finishedAt
    ? `Workspace backups: ${b.finishedAt.slice(0, 10)} ${b.finishedAt.slice(11, 16)}, ${b.copied} copied, ${b.unchanged} unchanged, ${b.skipped} skipped, ${b.failed} failed.`
    : `Workspace backups: none yet (nightly at ${String(b.hour).padStart(2, '0')}:30).`
const isolationLine = (isolation: NonNullable<SandboxView['isolation']>) => (isolation === 'microvm' ? 'Isolation: microVM' : 'Isolation: containers (shared kernel)')
const machinesLine = (n: number, reservedMb: number) => `Running now: ${n} ${n === 1 ? 'machine' : 'machines'}, ${reservedMb} MB reserved`

const queryClient = useQueryClient()

/** "On (the default)" until an admin has changed it; after that, when and by whom. */
const networkLine = (n: WorkspaceNetworkView) => {
  const state = n.on ? 'On' : 'Off'
  if (!n.since) return n.on ? 'On (the default)' : 'Off'
  const date = new Date(n.since).toLocaleDateString('en-US')
  return `${state} since ${date}${n.byName ? `, by ${n.byName}` : ''}`
}
/** Under the description: what turning it on means (while it is off), and what it accepts (always). Text only; the button is the whole control. */
const MEANS =
  'When this is on, commands an agent runs in a private chat or a shared room can reach the public internet: package installs (pip, npm, NuGet), git over https, downloads and public APIs, with no card for each request. Machines on the local network, this server and its services stay out of reach.'
const ACCEPTS =
  'An agent that reads a hostile page can be made to send anything in that conversation or its workspace (in a shared room, other people\'s words and files too) to any site on the internet, be driven remotely while a command runs, and act from this server\'s internet address.'
const networkAbout = (on: boolean) =>
  on
    ? 'Commands an agent runs in a private chat or a shared room can reach the public internet.'
    : "Commands in agents' workspaces can't reach the internet. Agents can still read public web pages with their fetch tool."

// One button, one request. While it is under way the button is disabled (a second press would send the same value, so this only stops a duplicate request). Whatever the
// answer, the sandbox view is read again (so a change by another admin shows too), and focus goes back to the button, which a disabled
// button drops (below).
const card = useTemplateRef<HTMLElement>('card')
const change = useMutation({
  mutationFn: setWorkspaceNetwork,
  onSuccess: (_result, on) => {
    toast.success(on ? 'Workspace network is on.' : 'Workspace network is off. Open connections were closed.')
  },
  onSettled: () => queryClient.invalidateQueries({ queryKey: keys.sandbox.root() }),
})
// Only once the request is no longer pending is the button enabled again, and only an enabled button takes focus.
watch(change.isPending, async (pending, was) => {
  if (!was || pending) return
  await nextTick()
  card.value?.querySelector<HTMLButtonElement>('[data-network-toggle]')?.focus()
})
const changeError = computed(() => {
  const e = change.error.value
  if (!e) return null
  if (e instanceof ApiError) return e.status === 409 ? "It wasn't changed: something else was saved at the same moment. The card now shows where it stands." : e.message
  return 'It could not be changed.'
})

/** How the status reads at a glance: ready, needs attention, or not there at all. Presentation only. */
const tone = computed(() => {
  const view = status.data.value
  if (!view || !view.configured) return 'off'
  return view.reachable && view.imagePresent ? 'ok' : 'problem'
})
</script>

<template>
  <AdminPage title="Sandbox" description="Where agents run commands and keep files.">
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
      <section ref="card" data-network class="flex items-start gap-3.5 rounded-2xl border bg-card p-4 shadow-soft sm:p-5" aria-labelledby="workspace-network-title">
        <span class="grid size-11 shrink-0 place-items-center rounded-xl bg-secondary text-secondary-foreground" aria-hidden="true">
          <Globe class="size-5" />
        </span>
        <div class="flex min-w-0 flex-1 flex-col gap-3">
          <div class="flex flex-col gap-1">
            <h2 id="workspace-network-title" class="font-serif text-base font-semibold text-card-foreground">Workspace network</h2>
            <p data-network-state class="text-[0.9375rem] font-semibold leading-relaxed text-card-foreground">{{ networkLine(view.network) }}</p>
            <p data-network-about class="text-sm leading-snug text-muted-foreground">{{ networkAbout(view.network.on) }}</p>
            <p v-if="!view.network.on" data-network-means class="text-sm leading-snug text-muted-foreground">{{ MEANS }}</p>
            <!-- Shown in both states: on is the default, so the risk must be visible while it is on. -->
            <p data-network-accepts class="text-sm leading-snug text-muted-foreground">{{ ACCEPTS }}</p>
          </div>
          <p v-if="changeError" data-network-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ changeError }}</p>
          <div class="flex flex-wrap items-center gap-x-3 gap-y-2">
            <Button
              type="button"
              data-network-toggle
              :variant="view.network.on ? 'outline' : 'default'"
              :disabled="change.isPending.value"
              :aria-describedby="view.network.on ? 'workspace-network-hint' : undefined"
              @click="change.mutate(!view.network.on)"
            >{{ view.network.on ? 'Turn off' : 'Turn on' }}</Button>
            <p v-if="view.network.on" id="workspace-network-hint" class="text-sm text-muted-foreground">Turning it off closes every open connection at once.</p>
          </div>
        </div>
      </section>
      <ul v-if="view.warnings.length" class="flex flex-col divide-y divide-notice-border/70 overflow-hidden rounded-2xl border border-notice-border bg-notice text-notice-foreground" aria-label="Warnings">
        <li v-for="(warning, i) in view.warnings" :key="i" class="flex items-start gap-3 px-4 py-3">
          <TriangleAlert class="mt-0.5 size-4 shrink-0 text-notice-strong" aria-hidden="true" />
          <p data-warning class="min-w-0 text-sm leading-snug">{{ warning }}</p>
        </li>
      </ul>
    </div>
  </AdminPage>
</template>
