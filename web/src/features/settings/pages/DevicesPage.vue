<script setup lang="ts">
import { Check, Copy, Laptop, Pause, Pencil, Play, Plus, RefreshCw, ShieldAlert, Terminal, Trash2 } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef, useId, useTemplateRef } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import ConnectionChooserDialog, { type ConnectionChoice } from '@/shared/components/ConnectionChooserDialog.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
import DeviceAcpAgents from '../components/DeviceAcpAgents.vue'
import DevicePairPanel from '../components/DevicePairPanel.vue'
import DeviceWorkspaceRoots from '../components/DeviceWorkspaceRoots.vue'
import PersonalSshTargetsPanel from '../components/PersonalSshTargetsPanel.vue'
import { useDevices } from '../composables/useDevices'
import type { UserDeviceView } from '../devicesApi'

const {
  query,
  allowPersonalDevices,
  devices,
  loadError,
  suggestedName,
  pairError,
  activePairCode,
  pairDeepLink,
  copied,
  editingDevice,
  renameDraft,
  renameError,
  confirmingRevoke,
  generatePairCode,
  saveRename,
  confirmRevoke,
  togglePause,
  startRename,
  submitRename,
  copyCommand,
} = useDevices()

const renameInputId = useId()
const showPairPanel = shallowRef(false)
const connectChooserOpen = shallowRef(false)
const personalSshRef = useTemplateRef<InstanceType<typeof PersonalSshTargetsPanel>>('personalSshRef')
const machineChoices = computed<ConnectionChoice[]>(() => [
  {
    id: 'personal-node',
    title: 'Pair workstation (meshstead-node)',
    badge: 'Recommended',
    subtitle: 'Install on your laptop or WSL for Git worktree / direct workspaces, bridged CLI agents (Claude Code, Hermes, Codex), and optional desktop tools.',
    icon: Laptop,
    disabled: !allowPersonalDevices.value,
    disabledReason: 'Personal companion devices are disabled by your organization administrator.',
    testId: 'choose-personal-node',
  },
  {
    id: 'personal-ssh',
    title: 'Personal SSH server (ssh://)',
    badge: 'No daemon',
    subtitle: 'Connect a remote VM or server over OpenSSH with a pinned host fingerprint and memory-only key.',
    icon: Terminal,
    testId: 'choose-personal-ssh',
  },
])

function handleChooseMachine(id: string) {
  if (id === 'personal-node') {
    showPairPanel.value = true
  } else if (id === 'personal-ssh') {
    personalSshRef.value?.openCreate()
  }
}

const ROOT_SETUP_SNIPPET = [
  'meshstead-node policy set-posture dev-toolchain',
  'meshstead-node policy add-root myrepo ~/src/myrepo',
  'meshstead-node agent add claude-code --root myrepo',
].join('\n')
const { copy: copyRootSnippet, copied: copiedRootSnippet } = useClipboard({ source: ROOT_SETUP_SNIPPET })
const pairPanelVisible = computed(
  () => showPairPanel.value || (!query.isPending.value && devices.value.length === 0) || activePairCode.value !== null,
)

function formatDateTime(iso: string | null) {
  if (!iso) return 'Never'
  return new Date(iso).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' })
}

function statusLabel(d: UserDeviceView): string {
  if (d.paused && (d.online || d.inGraceWindow)) return 'Paused'
  if (d.online) return 'Online'
  if (d.inGraceWindow) return 'Reconnecting'
  return 'Offline'
}

function postureSummary(d: UserDeviceView): string {
  const files = d.filesPosture === 'AllowInRoots'
    ? `Files: Allow in roots (${d.allowedRootCount === 1 ? '1 allowed root' : `${d.allowedRootCount} allowed roots`})`
    : d.filesPosture === 'Ask'
      ? 'Files: Ask locally'
      : 'Files: Off'
  const shell = d.shellPosture === 'Allow' ? 'Shell: Allow' : d.shellPosture === 'Ask' ? 'Shell: Ask locally' : 'Shell: Off'
  const parts = [files, shell]
  if (d.screenPosture === 'Allow') parts.push('Screen: Allow')
  else if (d.screenPosture === 'Ask') parts.push('Screen: Ask locally')
  if (d.cuaPosture && d.cuaPosture !== 'Off') parts.push(`CUA: ${d.cuaPosture}`)
  return parts.join(' · ')
}
</script>

<template>
  <AdminPage
    title="Devices"
    description="Connect your own machines for private 1-on-1 chats — pair a laptop or WSL workstation for local workspaces, CLI agents, and desktop tools, or add an agentless personal SSH server."
  >
    <div class="flex flex-wrap items-center justify-between gap-3 rounded-2xl border bg-card px-4 py-3.5 shadow-soft sm:px-5">
      <p class="min-w-0 flex-1 text-sm text-muted-foreground">
        Need a local workstation or a remote SSH server for your private 1-on-1 chats?
      </p>
      <Button
        type="button"
        size="sm"
        data-open-connect-machine
        class="shrink-0 pointer-coarse:min-h-11"
        @click="connectChooserOpen = true"
      >
        <Plus class="size-3.5" aria-hidden="true" />
        Connect machine
      </Button>
    </div>
    <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ loadError }}
    </p>

    <div
      v-if="!query.isPending.value && !allowPersonalDevices"
      data-org-disabled-banner
      role="status"
      class="flex items-start gap-3 rounded-2xl border border-notice-border bg-notice px-4 py-3 text-sm text-notice-foreground"
    >
      <ShieldAlert class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
      <p>
        Personal companion devices are currently disabled by your organization administrator. Existing connections are paused and new pairings are blocked until re-enabled.
      </p>
    </div>

    <Card data-paired-devices-card>
      <CardHeader class="flex flex-row flex-wrap items-center justify-between gap-2">
        <div class="space-y-1">
          <CardTitle>Paired devices</CardTitle>
          <CardDescription>
            Live status and coarse local policy posture reported by each connected <code class="font-mono text-xs">meshstead-node</code>.
          </CardDescription>
        </div>
        <div class="flex flex-wrap items-center gap-2">
          <Button
            v-if="devices.length > 0"
            type="button"
            variant="outline"
            size="sm"
            data-toggle-pair-panel
            class="shrink-0 pointer-coarse:min-h-11"
            @click="showPairPanel = !showPairPanel"
          >
            <Plus v-if="!pairPanelVisible" data-icon="inline-start" />
            {{ pairPanelVisible ? 'Hide pairing' : 'Pair a device' }}
          </Button>
          <Button
            type="button"
            variant="outline"
            size="sm"
            class="shrink-0 pointer-coarse:min-h-11"
            :disabled="query.isFetching.value"
            @click="query.refetch()"
          >
            <RefreshCw :class="['size-4', query.isFetching.value && 'animate-spin']" aria-hidden="true" />
            <span class="sr-only sm:not-sr-only">Refresh</span>
          </Button>
        </div>
      </CardHeader>
      <CardContent>
        <div v-if="query.isPending.value" class="space-y-3" aria-busy="true" aria-label="Loading paired devices">
          <Skeleton class="h-20 w-full rounded-xl" />
          <Skeleton class="h-20 w-full rounded-xl" />
        </div>

        <Empty v-else-if="devices.length === 0" data-devices-empty>
          <EmptyHeader>
            <EmptyMedia variant="icon"><Laptop /></EmptyMedia>
            <EmptyTitle>No paired devices yet</EmptyTitle>
            <EmptyDescription>
              Install <code class="font-mono text-xs">meshstead-node</code> on your laptop or WSL to run local workspaces, bridged CLI agents, or optional desktop tools.
            </EmptyDescription>
          </EmptyHeader>
          <Button
            v-if="!pairPanelVisible"
            type="button"
            size="sm"
            data-empty-pair-workstation
            class="mt-2 pointer-coarse:min-h-11"
            :disabled="!allowPersonalDevices"
            @click="showPairPanel = true"
          >
            <Plus class="size-3.5" aria-hidden="true" />
            Pair workstation
          </Button>
        </Empty>

        <ul v-else data-devices-list class="divide-y rounded-xl border bg-card">
          <li
            v-for="device in devices"
            :key="device.id"
            :data-device-id="device.id"
            class="flex flex-col gap-3 p-4 sm:flex-row sm:items-center sm:justify-between"
          >
            <div class="min-w-0 space-y-1.5">
              <div class="flex flex-wrap items-center gap-2">
                <span
                  aria-hidden="true"
                  :class="[
                    'inline-block size-2.5 shrink-0 rounded-full',
                    device.paused && (device.online || device.inGraceWindow)
                      ? 'bg-status-warning'
                      : device.online
                        ? 'bg-status-success'
                        : device.inGraceWindow
                          ? 'bg-status-warning'
                          : 'bg-muted-foreground/40',
                  ]"
                />
                <span class="font-semibold text-foreground break-words">{{ device.name }}</span>
                <Badge
                  variant="outline"
                  :class="
                    device.paused && (device.online || device.inGraceWindow)
                      ? 'border-status-warning/40 text-status-warning'
                      : device.online
                        ? 'border-status-success/40 text-status-success'
                        : 'text-muted-foreground'
                  "
                >
                  {{ statusLabel(device) }}
                </Badge>
                <Badge variant="secondary" class="font-mono text-xs">{{ device.slug }}</Badge>
              </div>

              <div class="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-muted-foreground">
                <span data-device-posture>{{ postureSummary(device) }}</span>
                <span v-if="device.os">{{ device.os }}<template v-if="device.arch"> ({{ device.arch }})</template></span>
                <span class="font-mono">{{ device.tokenPrefix }}…</span>
                <span>Last seen {{ formatDateTime(device.lastSeenAt) }}</span>
              </div>

              <div v-if="device.mcpServers?.length" data-device-mcp-servers class="flex flex-wrap items-center gap-1.5 pt-0.5">
                <Badge
                  v-for="app in device.mcpServers"
                  :key="app.slug"
                  variant="outline"
                  :data-device-mcp-app="app.slug"
                  :class="!app.healthy ? 'border-destructive/40 text-destructive' : app.posture === 'Off' ? 'text-muted-foreground' : 'border-status-success/40 text-status-success'"
                >
                  {{ app.name }} · {{ app.posture }} ({{ app.toolCount }})
                </Badge>
              </div>

              <DeviceWorkspaceRoots :posture="device.workspacePosture" :roots="device.workspaceRoots" />
              <DeviceAcpAgents :agents="device.acpAgents" />
            </div>

            <div class="flex flex-wrap items-center gap-2 sm:shrink-0">
              <Button
                v-if="device.online || device.inGraceWindow"
                type="button"
                :variant="device.paused ? 'default' : 'outline'"
                size="sm"
                data-toggle-pause-device
                class="pointer-coarse:min-h-11"
                :disabled="togglePause.isPending.value"
                @click="togglePause.mutate({ id: device.id, paused: !device.paused })"
              >
                <Play v-if="device.paused" data-icon="inline-start" />
                <Pause v-else data-icon="inline-start" />
                {{ device.paused ? 'Resume' : 'Pause' }}
              </Button>
              <Button type="button" variant="outline" size="sm" data-rename-device class="pointer-coarse:min-h-11" @click="startRename(device)">
                <Pencil data-icon="inline-start" />
                Rename
              </Button>
              <Button type="button" variant="outline" size="sm" data-revoke-device class="text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11" @click="confirmingRevoke = device">
                <Trash2 data-icon="inline-start" />
                Revoke
              </Button>
            </div>
          </li>
        </ul>

        <details v-if="devices.length > 0" data-workspace-roots-help class="mt-3 rounded-xl border border-border/60 bg-muted/20 px-3.5 py-2.5 text-sm">
          <summary class="cursor-pointer select-none font-medium text-foreground pointer-coarse:min-h-11 pointer-coarse:content-center">
            Configure workspace roots &amp; bridged agents
          </summary>
          <div class="mt-2.5 space-y-2 border-t border-border/60 pt-2.5">
            <p class="text-xs text-muted-foreground">
              Only root aliases and folder names are shared with Meshstead — raw host paths stay local to your device.
            </p>
            <div class="flex items-start gap-2 rounded-lg bg-muted p-2.5">
              <pre class="min-w-0 flex-1 overflow-x-auto font-mono text-xs text-foreground">{{ ROOT_SETUP_SNIPPET }}</pre>
              <Button
                type="button"
                variant="ghost"
                size="icon"
                data-copy-root-snippet
                class="size-8 shrink-0 pointer-coarse:min-h-11 pointer-coarse:min-w-11"
                aria-label="Copy workspace root commands"
                @click="copyRootSnippet(ROOT_SETUP_SNIPPET)"
              >
                <Check v-if="copiedRootSnippet" class="size-4 text-status-success" aria-hidden="true" />
                <Copy v-else class="size-4" aria-hidden="true" />
              </Button>
            </div>
          </div>
        </details>
      </CardContent>
    </Card>

    <DevicePairPanel
      v-if="pairPanelVisible"
      v-model:suggested-name="suggestedName"
      :allow-personal-devices="allowPersonalDevices"
      :generating="generatePairCode.isPending.value"
      :pair-error="pairError"
      :active-pair-code="activePairCode"
      :pair-deep-link="pairDeepLink"
      :copied="copied"
      @generate="generatePairCode.mutate()"
      @copy-command="copyCommand"
    />

    <PersonalSshTargetsPanel ref="personalSshRef" />

    <ConnectionChooserDialog
      v-model:open="connectChooserOpen"
      title="Connect a personal machine"
      description="Both options stay private to your own 1-on-1 chats."
      :options="machineChoices"
      @select="handleChooseMachine"
    />

    <Dialog :open="editingDevice !== null" @update:open="(open) => { if (!open) editingDevice = null }">
      <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-md">
        <DialogHeader>
          <DialogTitle>Rename device</DialogTitle>
          <DialogDescription>Choose a clear name so you can identify this computer in Settings and when targeting multiple devices.</DialogDescription>
        </DialogHeader>
        <form class="space-y-4" @submit.prevent="submitRename">
          <div class="space-y-1.5">
            <Label :for="renameInputId">Device name</Label>
            <Input :id="renameInputId" v-model="renameDraft" maxlength="80" required />
            <p v-if="renameError" role="alert" class="text-sm font-medium text-destructive">{{ renameError }}</p>
          </div>
          <DialogFooter>
            <Button type="button" variant="outline" class="pointer-coarse:min-h-11" @click="editingDevice = null">Cancel</Button>
            <Button type="submit" data-confirm-rename class="pointer-coarse:min-h-11" :disabled="saveRename.isPending.value">
              {{ saveRename.isPending.value ? 'Saving…' : 'Save name' }}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>

    <ConfirmDialog
      :open="confirmingRevoke !== null"
      :title="`Revoke ${confirmingRevoke?.name ?? 'device'}?`"
      description="This immediately disconnects the device and invalidates its token. You can pair it again later with a new code."
      confirm-label="Revoke device"
      confirming-label="Revoking…"
      confirm-test-id="confirm-revoke-device"
      :busy="confirmRevoke.isPending.value"
      @update:open="(open) => { if (!open) confirmingRevoke = null }"
      @confirm="confirmingRevoke && confirmRevoke.mutate(confirmingRevoke.id)"
    />
  </AdminPage>
</template>
