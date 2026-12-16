<script setup lang="ts">
import { Check, Copy, Home, Network, Pause, Pencil, Play, Plus, Server, Settings2, ShieldAlert, Trash2 } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, reactive, ref, useId } from 'vue'
import { toast } from 'vue-sonner'
import { useLanBridges } from '@/features/admin/composables/useLanBridges'
import type { AdminLanBridgeView, LanBridgePairCodeCreatedView, LanBridgeRoomScopeMode } from '@/features/admin/lanBridgesApi'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'

const {
  query,
  allowLanBridges,
  bridges,
  orgRooms,
  killSwitchMutation,
  createPairCodeMutation,
  updateScopeMutation,
  renameMutation,
  pauseMutation,
  revokeMutation,
} = useLanBridges()

const { copy } = useClipboard({ legacy: true })

type SetupMethod = 'docker' | 'ha-addon' | 'cli'
const setupMethod = ref<SetupMethod>('docker')
const bridgeNameInput = ref('')
const pairCodeResult = ref<LanBridgePairCodeCreatedView | null>(null)
const copiedKey = ref<string | null>(null)

const scopeTarget = ref<AdminLanBridgeView | null>(null)
const scopeForm = reactive<{
  roomScope: LanBridgeRoomScopeMode
  allowedRoomIds: string[]
  allowScheduledJobs: boolean
  allowExternalChannels: boolean
  allowSubagents: boolean
}>({
  roomScope: 'AllOrgRooms',
  allowedRoomIds: [],
  allowScheduledJobs: true,
  allowExternalChannels: true,
  allowSubagents: false,
})

const renameTarget = ref<AdminLanBridgeView | null>(null)
const renameDraft = ref('')
const revokeTarget = ref<AdminLanBridgeView | null>(null)
const revokeDialogOpen = computed({
  get: () => Boolean(revokeTarget.value),
  set: (value: boolean) => {
    if (!value && !revokeMutation.isPending.value) revokeTarget.value = null
  },
})

const pairNameId = useId()
const renameInputId = useId()

const setupSnippet = computed(() => {
  if (!pairCodeResult.value) return ''
  switch (setupMethod.value) {
    case 'docker':
      return pairCodeResult.value.dockerComposeYaml
    case 'ha-addon':
      return pairCodeResult.value.haAddonConfigSnippet
    case 'cli':
      return pairCodeResult.value.cliCommand
    default:
      return ''
  }
})

async function generatePairCode() {
  const name = bridgeNameInput.value.trim() || null
  const created = await createPairCodeMutation.mutateAsync({ name })
  pairCodeResult.value = created
}

async function copyText(key: string, text: string) {
  await copy(text)
  copiedKey.value = key
  toast.success('Copied to clipboard.')
  setTimeout(() => {
    if (copiedKey.value === key) copiedKey.value = null
  }, 2000)
}

function openScopeEditor(bridge: AdminLanBridgeView) {
  scopeTarget.value = bridge
  scopeForm.roomScope = bridge.scope.roomScope
  scopeForm.allowedRoomIds = [...bridge.scope.allowedRoomIds]
  scopeForm.allowScheduledJobs = bridge.scope.allowScheduledJobs
  scopeForm.allowExternalChannels = bridge.scope.allowExternalChannels
  scopeForm.allowSubagents = bridge.scope.allowSubagents
}

function toggleRoomSelection(roomId: string) {
  if (scopeForm.allowedRoomIds.includes(roomId)) {
    scopeForm.allowedRoomIds = scopeForm.allowedRoomIds.filter((id) => id !== roomId)
  } else {
    scopeForm.allowedRoomIds = [...scopeForm.allowedRoomIds, roomId]
  }
}

async function saveScope() {
  if (!scopeTarget.value) return
  await updateScopeMutation.mutateAsync({
    deviceId: scopeTarget.value.id,
    scope: {
      roomScope: scopeForm.roomScope,
      allowedRoomIds: scopeForm.roomScope === 'SelectedRooms' ? scopeForm.allowedRoomIds : [],
      allowScheduledJobs: scopeForm.allowScheduledJobs,
      allowExternalChannels: scopeForm.allowExternalChannels,
      allowSubagents: scopeForm.allowSubagents,
    },
  })
  scopeTarget.value = null
}

function openRename(bridge: AdminLanBridgeView) {
  renameTarget.value = bridge
  renameDraft.value = bridge.name
}

async function saveRename() {
  if (!renameTarget.value || !renameDraft.value.trim()) return
  await renameMutation.mutateAsync({
    deviceId: renameTarget.value.id,
    name: renameDraft.value.trim(),
  })
  renameTarget.value = null
}

async function confirmRevoke() {
  if (!revokeTarget.value || revokeMutation.isPending.value) return
  try {
    await revokeMutation.mutateAsync(revokeTarget.value.id)
    revokeTarget.value = null
  } catch {
    // Error toast is handled by useLanBridges.
  }
}

function statusBadge(bridge: AdminLanBridgeView) {
  if (bridge.paused) return { label: 'Paused', variant: 'secondary' as const }
  if (bridge.online) return { label: 'Online', variant: 'default' as const }
  if (bridge.inGraceWindow) return { label: 'Reconnecting', variant: 'outline' as const }
  return { label: 'Offline', variant: 'outline' as const }
}

function scopeSummary(bridge: AdminLanBridgeView) {
  const parts: string[] = []
  parts.push(
    bridge.scope.roomScope === 'AllOrgRooms'
      ? 'All org rooms'
      : `${bridge.scope.allowedRoomIds.length} selected room${bridge.scope.allowedRoomIds.length === 1 ? '' : 's'}`,
  )
  if (bridge.scope.allowScheduledJobs) parts.push('Jobs')
  if (bridge.scope.allowExternalChannels) parts.push('Channels')
  if (bridge.scope.allowSubagents) parts.push('Subagents')
  return parts.join(' · ')
}
</script>

<template>
  <div class="space-y-6">
    <!-- Org kill-switch banner -->
    <Card :class="!allowLanBridges ? 'border-destructive/50 bg-destructive/5' : ''">
      <CardHeader class="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
        <div class="space-y-1">
          <CardTitle class="flex items-center gap-2 text-base">
            <ShieldAlert v-if="!allowLanBridges" class="h-4 w-4 text-destructive" />
            <Network v-else class="h-4 w-4 text-primary" />
            Organization LAN Bridges
          </CardTitle>
          <CardDescription>
            Connect Home Assistant and local-network MCP servers from a Raspberry Pi, Docker container, or HA Add-on over an outbound-only WebSocket.
          </CardDescription>
        </div>
        <div class="flex items-center gap-2">
          <Badge :variant="allowLanBridges ? 'default' : 'destructive'">
            {{ allowLanBridges ? 'Enabled' : 'Disabled' }}
          </Badge>
          <Button
            size="sm"
            :variant="allowLanBridges ? 'outline' : 'default'"
            :disabled="killSwitchMutation.isPending.value"
            @click="killSwitchMutation.mutate(!allowLanBridges)"
          >
            {{ allowLanBridges ? 'Disable all bridges' : 'Enable LAN bridges' }}
          </Button>
        </div>
      </CardHeader>
    </Card>

    <!-- Pair a new LAN bridge -->
    <Card>
      <CardHeader>
        <CardTitle class="text-base">Pair a LAN Bridge</CardTitle>
        <CardDescription>
          Generate a 5-minute single-use pairing code and choose your deployment method.
        </CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <div class="flex flex-col gap-3 sm:flex-row sm:items-end">
          <div class="flex-1 space-y-1.5">
            <Label :for="pairNameId">Bridge name (optional)</Label>
            <Input
              :id="pairNameId"
              v-model="bridgeNameInput"
              placeholder="e.g. Home Assistant Bridge"
              :disabled="!allowLanBridges"
            />
          </div>
          <Button
            :disabled="!allowLanBridges || createPairCodeMutation.isPending.value"
            @click="generatePairCode"
          >
            <Plus class="mr-1.5 h-4 w-4" />
            {{ createPairCodeMutation.isPending.value ? 'Generating…' : 'Generate pairing code' }}
          </Button>
        </div>

        <div v-if="pairCodeResult" class="space-y-3 rounded-lg border border-border bg-muted/40 p-4">
          <div class="flex flex-wrap items-center justify-between gap-2">
            <div class="flex items-center gap-2">
              <span class="text-xs font-medium uppercase tracking-wide text-muted-foreground">Pairing Code</span>
              <code class="rounded bg-background px-2 py-0.5 font-mono text-sm font-semibold text-foreground border border-border">
                {{ pairCodeResult.code }}
              </code>
            </div>
            <Button size="sm" variant="ghost" @click="copyText('code', pairCodeResult.code)">
              <Check v-if="copiedKey === 'code'" class="mr-1 h-3.5 w-3.5" />
              <Copy v-else class="mr-1 h-3.5 w-3.5" />
              Copy code
            </Button>
          </div>

          <div class="flex flex-wrap gap-1.5 border-b border-border pb-2" role="tablist" aria-label="Bridge setup method">
            <Button
              size="sm"
              :variant="setupMethod === 'docker' ? 'default' : 'ghost'"
              role="tab"
              :aria-selected="setupMethod === 'docker'"
              @click="setupMethod = 'docker'"
            >
              Docker Compose
            </Button>
            <Button
              size="sm"
              :variant="setupMethod === 'ha-addon' ? 'default' : 'ghost'"
              role="tab"
              :aria-selected="setupMethod === 'ha-addon'"
              @click="setupMethod = 'ha-addon'"
            >
              Home Assistant Add-on
            </Button>
            <Button
              size="sm"
              :variant="setupMethod === 'cli' ? 'default' : 'ghost'"
              role="tab"
              :aria-selected="setupMethod === 'cli'"
              @click="setupMethod = 'cli'"
            >
              Raspberry Pi / Linux CLI
            </Button>
          </div>

          <div class="relative">
            <pre class="overflow-x-auto rounded-md border border-border bg-background p-3 font-mono text-xs text-foreground">{{ setupSnippet }}</pre>
            <Button
              size="sm"
              variant="secondary"
              class="mt-2"
              @click="copyText('snippet', setupSnippet)"
            >
              <Check v-if="copiedKey === 'snippet'" class="mr-1.5 h-3.5 w-3.5" />
              <Copy v-else class="mr-1.5 h-3.5 w-3.5" />
              Copy setup snippet
            </Button>
          </div>
        </div>
      </CardContent>
    </Card>

    <!-- Paired bridges list -->
    <div class="space-y-3">
      <h2 class="text-sm font-medium text-muted-foreground">
        Paired LAN Bridges ({{ bridges.length }})
      </h2>

      <div v-if="query.isLoading.value" class="space-y-3">
        <Skeleton class="h-28 w-full rounded-lg" />
        <Skeleton class="h-28 w-full rounded-lg" />
      </div>

      <Card v-else-if="bridges.length === 0">
        <CardContent class="py-8 text-center text-sm text-muted-foreground">
          No LAN bridges paired yet. Generate a pairing code above to connect Home Assistant or local MCP tools.
        </CardContent>
      </Card>

      <Card v-for="bridge in bridges" :key="bridge.id">
        <CardContent class="flex flex-col gap-4 pt-6 sm:flex-row sm:items-start sm:justify-between">
          <div class="space-y-2">
            <div class="flex flex-wrap items-center gap-2">
              <span class="font-medium text-foreground">{{ bridge.name }}</span>
              <Badge :variant="statusBadge(bridge).variant">
                {{ statusBadge(bridge).label }}
              </Badge>
              <span class="font-mono text-xs text-muted-foreground">{{ bridge.tokenPrefix }}…</span>
            </div>

            <div class="flex flex-wrap items-center gap-2 text-xs text-muted-foreground">
              <span>Scope: {{ scopeSummary(bridge) }}</span>
              <span v-if="bridge.os || bridge.clientVersion">
                · {{ [bridge.os, bridge.arch, bridge.clientVersion].filter(Boolean).join(' · ') }}
              </span>
            </div>

            <!-- Services & MCP servers -->
            <div v-if="bridge.services.length > 0 || bridge.mcpServers.length > 0" class="flex flex-wrap gap-2 pt-1">
              <Badge
                v-for="svc in bridge.services"
                :key="svc.slug"
                :variant="svc.healthy ? 'secondary' : 'destructive'"
                class="gap-1"
              >
                <Home class="h-3 w-3" />
                {{ svc.name }}
                <span v-if="svc.readOnly">(read-only)</span>
                <span v-if="!svc.healthy && svc.error">· {{ svc.error }}</span>
              </Badge>
              <Badge
                v-for="mcp in bridge.mcpServers"
                :key="mcp.slug"
                :variant="mcp.healthy ? 'outline' : 'destructive'"
                class="gap-1"
              >
                <Server class="h-3 w-3" />
                {{ mcp.name }} ({{ mcp.toolCount }} tools)
              </Badge>
            </div>
          </div>

          <div class="flex flex-wrap items-center gap-2">
            <Button size="sm" variant="outline" @click="openScopeEditor(bridge)">
              <Settings2 class="mr-1.5 h-3.5 w-3.5" />
              Scope
            </Button>
            <Button
              size="sm"
              variant="outline"
              :disabled="pauseMutation.isPending.value"
              @click="pauseMutation.mutate({ deviceId: bridge.id, paused: !bridge.paused })"
            >
              <Play v-if="bridge.paused" class="mr-1.5 h-3.5 w-3.5" />
              <Pause v-else class="mr-1.5 h-3.5 w-3.5" />
              {{ bridge.paused ? 'Resume' : 'Pause' }}
            </Button>
            <Button size="sm" variant="outline" @click="openRename(bridge)">
              <Pencil class="mr-1.5 h-3.5 w-3.5" />
              Rename
            </Button>
            <Button size="sm" variant="destructive" @click="revokeTarget = bridge">
              <Trash2 class="mr-1.5 h-3.5 w-3.5" />
              Revoke
            </Button>
          </div>
        </CardContent>
      </Card>
    </div>

    <!-- Scope Editor Dialog -->
    <Dialog :open="Boolean(scopeTarget)" @update:open="(v) => !v && (scopeTarget = null)">
      <DialogContent class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-lg">
        <DialogHeader>
          <DialogTitle>Bridge Scope — {{ scopeTarget?.name }}</DialogTitle>
          <DialogDescription>
            Control which rooms, scheduled jobs, external channels, and subagents may use this LAN bridge.
          </DialogDescription>
        </DialogHeader>
        <div class="space-y-4 py-2">
          <div class="space-y-2">
            <Label>Room Access</Label>
            <div class="flex flex-wrap gap-2">
              <Button
                size="sm"
                :variant="scopeForm.roomScope === 'AllOrgRooms' ? 'default' : 'outline'"
                @click="scopeForm.roomScope = 'AllOrgRooms'"
              >
                All Org Rooms
              </Button>
              <Button
                size="sm"
                :variant="scopeForm.roomScope === 'SelectedRooms' ? 'default' : 'outline'"
                @click="scopeForm.roomScope = 'SelectedRooms'"
              >
                Selected Rooms
              </Button>
            </div>
            <div v-if="scopeForm.roomScope === 'SelectedRooms'" class="mt-2 max-h-40 space-y-1.5 overflow-y-auto rounded-md border border-border p-2">
              <p v-if="orgRooms.length === 0" class="text-xs text-muted-foreground">No shared rooms found.</p>
              <label
                v-for="room in orgRooms"
                :key="room.id"
                class="flex cursor-pointer items-center gap-2 rounded px-2 py-1 text-sm hover:bg-muted"
              >
                <Checkbox
                  :model-value="scopeForm.allowedRoomIds.includes(room.id)"
                  @update:model-value="() => toggleRoomSelection(room.id)"
                />
                <span>{{ room.name }}</span>
              </label>
            </div>
          </div>

          <div class="space-y-2 border-t border-border pt-3">
            <label class="flex cursor-pointer items-center justify-between gap-3 text-sm">
              <span>Allow scheduled jobs</span>
              <Checkbox
                :model-value="scopeForm.allowScheduledJobs"
                @update:model-value="(v) => { scopeForm.allowScheduledJobs = v === true }"
              />
            </label>
            <label class="flex cursor-pointer items-center justify-between gap-3 text-sm">
              <span>Allow external channels (Telegram / Discord / Slack)</span>
              <Checkbox
                :model-value="scopeForm.allowExternalChannels"
                @update:model-value="(v) => { scopeForm.allowExternalChannels = v === true }"
              />
            </label>
            <label class="flex cursor-pointer items-center justify-between gap-3 text-sm">
              <span>Allow delegated subagents</span>
              <Checkbox
                :model-value="scopeForm.allowSubagents"
                @update:model-value="(v) => { scopeForm.allowSubagents = v === true }"
              />
            </label>
          </div>
        </div>
        <DialogFooter>
          <Button variant="outline" @click="scopeTarget = null">Cancel</Button>
          <Button :disabled="updateScopeMutation.isPending.value" @click="saveScope">
            {{ updateScopeMutation.isPending.value ? 'Saving…' : 'Save scope' }}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <!-- Rename Dialog -->
    <Dialog :open="Boolean(renameTarget)" @update:open="(v) => !v && (renameTarget = null)">
      <DialogContent class="max-w-[calc(100vw-2rem)] sm:max-w-md">
        <DialogHeader>
          <DialogTitle>Rename LAN Bridge</DialogTitle>
          <DialogDescription>Give this bridge a clear name (e.g. Home Assistant Bridge).</DialogDescription>
        </DialogHeader>
        <div class="space-y-2 py-2">
          <Label :for="renameInputId">Bridge name</Label>
          <Input :id="renameInputId" v-model="renameDraft" />
        </div>
        <DialogFooter>
          <Button variant="outline" @click="renameTarget = null">Cancel</Button>
          <Button :disabled="renameMutation.isPending.value || !renameDraft.trim()" @click="saveRename">
            Save
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <!-- Revoke Confirmation -->
    <ConfirmDialog
      v-model:open="revokeDialogOpen"
      title="Revoke LAN bridge?"
      :description="revokeTarget ? `Revoking '${revokeTarget.name}' will immediately disconnect it and invalidate its token.` : ''"
      confirm-label="Revoke"
      confirming-label="Revoking…"
      confirm-test-id="confirm-revoke-lan-bridge"
      variant="destructive"
      :busy="revokeMutation.isPending.value"
      @confirm="confirmRevoke"
    />
  </div>
</template>
