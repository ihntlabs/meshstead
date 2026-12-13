<script setup lang="ts">
import { Check, Copy, Laptop, Pause, Pencil, Play, Plus, RefreshCw, ShieldAlert, Trash2 } from '@lucide/vue'
import { useId } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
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

const deviceNameInputId = useId()
const renameInputId = useId()

function formatDateTime(iso: string | null) {
  if (!iso) return 'Never'
  return new Date(iso).toLocaleString(undefined, {
    month: 'short',
    day: 'numeric',
    hour: 'numeric',
    minute: '2-digit',
  })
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
  const shell = d.shellPosture === 'Allow'
    ? 'Shell: Allow'
    : d.shellPosture === 'Ask'
      ? 'Shell: Ask locally'
      : 'Shell: Off'
  const screen = d.screenPosture === 'Allow'
    ? 'Screen: Allow'
    : d.screenPosture === 'Ask'
      ? 'Screen: Ask locally'
      : null
  return screen ? `${files} · ${shell} · ${screen}` : `${files} · ${shell}`
}
</script>

<template>
  <AdminPage
    title="Devices"
    description="Pair your own laptop or workstation with meshstead-node for local file access inside your private 1-on-1 chats."
  >
    <p
      v-if="loadError"
      data-error
      role="alert"
      class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive"
    >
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

    <Card>
      <CardHeader>
        <CardTitle>Pair a device</CardTitle>
        <CardDescription>
          Generate a single-use 5-minute command and run it on your computer. Your device enforces its own local
          <code class="font-mono text-xs">policy.json</code> and only responds inside your private 1-on-1 chats.
        </CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <form class="flex flex-col gap-3 sm:flex-row sm:items-end" @submit.prevent="generatePairCode.mutate()">
          <div class="flex-1 space-y-1.5">
            <Label :for="deviceNameInputId">Device name (optional)</Label>
            <Input
              :id="deviceNameInputId"
              v-model="suggestedName"
              placeholder="e.g. Work Laptop"
              maxlength="80"
              :disabled="!allowPersonalDevices || generatePairCode.isPending.value"
            />
          </div>
          <Button
            type="submit"
            data-generate-pair-code
            class="pointer-coarse:min-h-11 sm:self-end"
            :disabled="!allowPersonalDevices || generatePairCode.isPending.value"
          >
            <Plus data-icon="inline-start" />
            {{ generatePairCode.isPending.value ? 'Generating…' : 'Generate pairing command' }}
          </Button>
        </form>

        <p
          v-if="pairError"
          data-pair-error
          role="alert"
          class="rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm font-medium text-destructive"
        >
          {{ pairError }}
        </p>

        <div
          v-if="activePairCode"
          data-pair-code-panel
          class="space-y-3 rounded-2xl border bg-muted/40 p-4"
        >
          <div class="flex flex-wrap items-center justify-between gap-2">
            <div class="flex flex-wrap items-center gap-2">
              <span class="text-sm font-semibold">Pairing code</span>
              <Badge variant="outline" class="font-mono text-xs">{{ activePairCode.code }}</Badge>
            </div>
            <span class="text-xs text-muted-foreground">
              Expires {{ formatDateTime(activePairCode.expiresAt) }}
            </span>
          </div>

          <div class="flex flex-col gap-2 sm:flex-row sm:items-center">
            <pre
              data-pair-command
              class="flex-1 overflow-x-auto rounded-xl border bg-card px-3 py-2.5 font-mono text-xs leading-relaxed text-foreground"
            ><code>{{ activePairCode.command }}</code></pre>
            <Button
              type="button"
              variant="outline"
              data-copy-pair-command
              class="shrink-0 pointer-coarse:min-h-11"
              @click="copyCommand"
            >
              <Check v-if="copied" data-icon="inline-start" />
              <Copy v-else data-icon="inline-start" />
              {{ copied ? 'Copied' : 'Copy command' }}
            </Button>
          </div>

          <p class="text-xs text-muted-foreground">
            Then run <code class="font-mono">meshstead-node run</code> to bring the device online. Configure allowed directories locally with
            <code class="font-mono">meshstead-node policy</code>.
          </p>
        </div>
      </CardContent>
    </Card>

    <Card>
      <CardHeader class="flex flex-row items-center justify-between gap-2">
        <div class="space-y-1">
          <CardTitle>Paired devices</CardTitle>
          <CardDescription>
            Live status and coarse local policy posture reported by each connected <code class="font-mono text-xs">meshstead-node</code>.
          </CardDescription>
        </div>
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
      </CardHeader>
      <CardContent>
        <div v-if="query.isPending.value" class="space-y-3" aria-busy="true" aria-label="Loading paired devices">
          <Skeleton class="h-20 w-full rounded-xl" />
          <Skeleton class="h-20 w-full rounded-xl" />
        </div>

        <Empty v-else-if="devices.length === 0" data-devices-empty>
          <EmptyHeader>
            <EmptyMedia variant="icon">
              <Laptop />
            </EmptyMedia>
            <EmptyTitle>No paired devices yet</EmptyTitle>
            <EmptyDescription>
              Generate a pairing command above to connect your laptop or workstation. Until a device is online, device tools stay hidden from your agents.
            </EmptyDescription>
          </EmptyHeader>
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
              <Button
                type="button"
                variant="outline"
                size="sm"
                data-rename-device
                class="pointer-coarse:min-h-11"
                @click="startRename(device)"
              >
                <Pencil data-icon="inline-start" />
                Rename
              </Button>
              <Button
                type="button"
                variant="destructive"
                size="sm"
                data-revoke-device
                class="pointer-coarse:min-h-11"
                @click="confirmingRevoke = device"
              >
                <Trash2 data-icon="inline-start" />
                Revoke
              </Button>
            </div>
          </li>
        </ul>
      </CardContent>
    </Card>

    <Dialog :open="editingDevice !== null" @update:open="(open) => { if (!open) editingDevice = null }">
      <DialogContent class="sm:max-w-md">
        <DialogHeader>
          <DialogTitle>Rename device</DialogTitle>
          <DialogDescription>
            Choose a clear name so you can identify this computer in Settings and when targeting multiple devices.
          </DialogDescription>
        </DialogHeader>
        <form class="space-y-4" @submit.prevent="submitRename">
          <div class="space-y-1.5">
            <Label :for="renameInputId">Device name</Label>
            <Input :id="renameInputId" v-model="renameDraft" maxlength="80" required />
            <p v-if="renameError" role="alert" class="text-sm font-medium text-destructive">{{ renameError }}</p>
          </div>
          <DialogFooter>
            <Button type="button" variant="outline" class="pointer-coarse:min-h-11" @click="editingDevice = null">
              Cancel
            </Button>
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
      destructive
      :busy="confirmRevoke.isPending.value"
      @cancel="confirmingRevoke = null"
      @confirm="confirmingRevoke && confirmRevoke.mutate(confirmingRevoke.id)"
    />
  </AdminPage>
</template>
