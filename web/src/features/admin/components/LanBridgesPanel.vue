<script setup lang="ts">
import { Home, Network, Pause, Pencil, Play, Plus, Server, Settings2, Trash2 } from '@lucide/vue'
import { computed, reactive, shallowRef, useId } from 'vue'
import { useLanBridges } from '@/features/admin/composables/useLanBridges'
import type { AdminLanBridgeView, LanBridgeRoomScopeMode } from '@/features/admin/lanBridgesApi'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
import LanBridgePairDialog from './LanBridgePairDialog.vue'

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

const killSwitchId = useId()
const renameInputId = useId()
const pairOpen = shallowRef(false)
const scopeTarget = shallowRef<AdminLanBridgeView | null>(null)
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

const renameTarget = shallowRef<AdminLanBridgeView | null>(null)
const renameDraft = shallowRef('')
const revokeTarget = shallowRef<AdminLanBridgeView | null>(null)
const revokeDialogOpen = computed({
  get: () => Boolean(revokeTarget.value),
  set: (value: boolean) => {
    if (!value && !revokeMutation.isPending.value) revokeTarget.value = null
  },
})

function openCreate() {
  if (allowLanBridges.value) pairOpen.value = true
}

defineExpose({ openCreate })

async function handleGenerate(name: string | null) {
  return createPairCodeMutation.mutateAsync({ name })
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
  await renameMutation.mutateAsync({ deviceId: renameTarget.value.id, name: renameDraft.value.trim() })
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

function statusLabel(bridge: AdminLanBridgeView) {
  if (bridge.paused) return 'Paused'
  if (bridge.online) return 'Online'
  if (bridge.inGraceWindow) return 'Reconnecting'
  return 'Offline'
}

function scopeSummary(bridge: AdminLanBridgeView) {
  const parts = [
    bridge.scope.roomScope === 'AllOrgRooms'
      ? 'All org rooms'
      : `${bridge.scope.allowedRoomIds.length} selected room${bridge.scope.allowedRoomIds.length === 1 ? '' : 's'}`,
  ]
  if (bridge.scope.allowScheduledJobs) parts.push('Jobs')
  if (bridge.scope.allowExternalChannels) parts.push('Channels')
  if (bridge.scope.allowSubagents) parts.push('Subagents')
  return parts.join(' · ')
}
</script>

<template>
  <section
    data-lan-bridges-panel
    class="flex flex-col gap-4 rounded-2xl border bg-card p-4 shadow-soft sm:p-5"
    aria-labelledby="lan-bridges-title"
  >
    <div class="flex flex-col gap-3 sm:flex-row sm:items-start sm:justify-between">
      <div class="flex min-w-0 items-start gap-3.5">
        <span class="grid size-11 shrink-0 place-items-center rounded-xl bg-secondary text-secondary-foreground" aria-hidden="true">
          <Network class="size-5" />
        </span>
        <div class="min-w-0 space-y-0.5">
          <h2 id="lan-bridges-title" class="font-serif text-base font-semibold text-card-foreground">LAN Bridges</h2>
          <p class="text-sm leading-snug text-muted-foreground">Homelab bridge for Home Assistant and local-network MCP tools.</p>
        </div>
      </div>

      <div class="flex flex-wrap items-center gap-2 sm:shrink-0">
        <div class="flex items-center gap-2">
          <Label :for="killSwitchId" class="text-xs text-muted-foreground">Allow LAN bridges</Label>
          <Button
            :id="killSwitchId"
            type="button"
            role="switch"
            :aria-checked="allowLanBridges"
            data-lan-bridges-toggle
            size="sm"
            :variant="allowLanBridges ? 'secondary' : 'outline'"
            :disabled="killSwitchMutation.isPending.value || query.isLoading.value"
            class="min-h-9 shrink-0 pointer-coarse:min-h-11"
            @click="killSwitchMutation.mutate(!allowLanBridges)"
          >
            {{ allowLanBridges ? 'On' : 'Off' }}
          </Button>
        </div>
        <Button
          type="button"
          size="sm"
          data-open-pair-lan-bridge
          class="min-h-9 pointer-coarse:min-h-11"
          :disabled="!allowLanBridges"
          @click="pairOpen = true"
        >
          <Plus class="size-3.5" aria-hidden="true" />
          Pair LAN bridge
        </Button>
      </div>
    </div>

    <div v-if="query.isLoading.value" class="space-y-2" aria-busy="true" aria-label="Loading LAN bridges">
      <Skeleton class="h-16 w-full rounded-xl" />
    </div>
    <div v-else-if="!allowLanBridges" data-lan-bridges-disabled class="rounded-xl border border-border bg-muted/40 px-4 py-3 text-sm text-muted-foreground">
      LAN bridges are disabled for this organization. Home Assistant and local-network MCP tools are paused until re-enabled.
    </div>
    <div v-else-if="bridges.length === 0" data-lan-bridges-empty class="rounded-xl border border-dashed border-border bg-background/50 px-4 py-4 text-sm text-muted-foreground">
      <p class="font-medium text-foreground">No LAN bridges paired yet.</p>
      <p class="mt-1">Pair a Raspberry Pi, Docker host, or Home Assistant Add-on to expose smart-home or local MCP tools.</p>
    </div>

    <ul v-else data-lan-bridges-list class="divide-y divide-border overflow-hidden rounded-xl border border-border bg-background/40">
      <li v-for="bridge in bridges" :key="bridge.id" class="flex flex-col gap-3 p-3.5 sm:flex-row sm:items-start sm:justify-between">
        <div class="min-w-0 flex-1 space-y-1.5">
          <div class="flex flex-wrap items-center gap-1.5">
            <span class="truncate text-sm font-semibold text-foreground">{{ bridge.name }}</span>
            <Badge
              variant="outline"
              :class="[
                'text-[0.6875rem]',
                bridge.paused
                  ? 'border-status-warning/40 bg-status-warning/10 text-status-warning'
                  : bridge.online
                    ? 'border-status-success/40 bg-status-success/15 text-status-success'
                    : 'text-muted-foreground',
              ]"
            >
              {{ statusLabel(bridge) }}
            </Badge>
            <span class="font-mono text-xs text-muted-foreground">{{ bridge.tokenPrefix }}…</span>
          </div>
          <p class="text-xs text-muted-foreground">
            Scope: {{ scopeSummary(bridge) }}
            <span v-if="bridge.os || bridge.clientVersion"> · {{ [bridge.os, bridge.arch, bridge.clientVersion].filter(Boolean).join(' · ') }}</span>
          </p>
          <div v-if="bridge.services.length > 0 || bridge.mcpServers.length > 0" class="flex flex-wrap gap-1.5 pt-0.5">
            <Badge v-for="svc in bridge.services" :key="svc.slug" :variant="svc.healthy ? 'secondary' : 'destructive'" class="gap-1">
              <Home class="size-3" aria-hidden="true" />
              {{ svc.name }}
              <span v-if="svc.readOnly">(read-only)</span>
              <span v-if="!svc.healthy && svc.error">· {{ svc.error }}</span>
            </Badge>
            <Badge v-for="mcp in bridge.mcpServers" :key="mcp.slug" :variant="mcp.healthy ? 'outline' : 'destructive'" class="gap-1">
              <Server class="size-3" aria-hidden="true" />
              {{ mcp.name }} ({{ mcp.toolCount }} tools)
            </Badge>
          </div>
        </div>

        <div class="flex flex-wrap items-center gap-1.5 sm:shrink-0">
          <Button type="button" size="sm" variant="outline" class="pointer-coarse:min-h-11" @click="openScopeEditor(bridge)">
            <Settings2 class="size-3.5" aria-hidden="true" />
            Scope
          </Button>
          <Button
            type="button"
            size="sm"
            variant="outline"
            class="pointer-coarse:min-h-11"
            :disabled="pauseMutation.isPending.value"
            @click="pauseMutation.mutate({ deviceId: bridge.id, paused: !bridge.paused })"
          >
            <Play v-if="bridge.paused" class="size-3.5" aria-hidden="true" />
            <Pause v-else class="size-3.5" aria-hidden="true" />
            {{ bridge.paused ? 'Resume' : 'Pause' }}
          </Button>
          <Button type="button" size="sm" variant="outline" class="pointer-coarse:min-h-11" @click="openRename(bridge)">
            <Pencil class="size-3.5" aria-hidden="true" />
            Rename
          </Button>
          <Button type="button" size="sm" variant="outline" class="text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11" @click="revokeTarget = bridge">
            <Trash2 class="size-3.5" aria-hidden="true" />
            Revoke
          </Button>
        </div>
      </li>
    </ul>

    <LanBridgePairDialog v-model:open="pairOpen" :generating="createPairCodeMutation.isPending.value" :disabled="!allowLanBridges" :on-generate="handleGenerate" />

    <Dialog :open="Boolean(scopeTarget)" @update:open="(v) => !v && (scopeTarget = null)">
      <DialogContent class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-lg">
        <DialogHeader>
          <DialogTitle>Bridge Scope — {{ scopeTarget?.name }}</DialogTitle>
          <DialogDescription>Control which rooms, scheduled jobs, external channels, and subagents may use this LAN bridge.</DialogDescription>
        </DialogHeader>
        <div class="space-y-4 py-2">
          <div class="space-y-2">
            <Label>Room Access</Label>
            <div class="flex flex-wrap gap-2">
              <Button type="button" size="sm" :variant="scopeForm.roomScope === 'AllOrgRooms' ? 'default' : 'outline'" class="pointer-coarse:min-h-11" @click="scopeForm.roomScope = 'AllOrgRooms'">All Org Rooms</Button>
              <Button type="button" size="sm" :variant="scopeForm.roomScope === 'SelectedRooms' ? 'default' : 'outline'" class="pointer-coarse:min-h-11" @click="scopeForm.roomScope = 'SelectedRooms'">Selected Rooms</Button>
            </div>
            <div v-if="scopeForm.roomScope === 'SelectedRooms'" class="mt-2 max-h-40 space-y-1.5 overflow-y-auto rounded-md border border-border p-2">
              <p v-if="orgRooms.length === 0" class="text-xs text-muted-foreground">No shared rooms found.</p>
              <label v-for="room in orgRooms" :key="room.id" class="flex cursor-pointer items-center gap-2 rounded px-2 py-1 text-sm hover:bg-muted">
                <Checkbox :model-value="scopeForm.allowedRoomIds.includes(room.id)" @update:model-value="() => toggleRoomSelection(room.id)" />
                <span>{{ room.name }}</span>
              </label>
            </div>
          </div>
          <div class="space-y-2 border-t border-border pt-3">
            <label class="flex cursor-pointer items-center justify-between gap-3 text-sm">
              <span>Allow scheduled jobs</span>
              <Checkbox :model-value="scopeForm.allowScheduledJobs" @update:model-value="(v) => { scopeForm.allowScheduledJobs = v === true }" />
            </label>
            <label class="flex cursor-pointer items-center justify-between gap-3 text-sm">
              <span>Allow external channels (Telegram / Discord / Slack)</span>
              <Checkbox :model-value="scopeForm.allowExternalChannels" @update:model-value="(v) => { scopeForm.allowExternalChannels = v === true }" />
            </label>
            <label class="flex cursor-pointer items-center justify-between gap-3 text-sm">
              <span>Allow delegated subagents</span>
              <Checkbox :model-value="scopeForm.allowSubagents" @update:model-value="(v) => { scopeForm.allowSubagents = v === true }" />
            </label>
          </div>
        </div>
        <DialogFooter>
          <Button type="button" variant="outline" class="pointer-coarse:min-h-11" @click="scopeTarget = null">Cancel</Button>
          <Button type="button" class="pointer-coarse:min-h-11" :disabled="updateScopeMutation.isPending.value" @click="saveScope">{{ updateScopeMutation.isPending.value ? 'Saving…' : 'Save scope' }}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <Dialog :open="Boolean(renameTarget)" @update:open="(v) => !v && (renameTarget = null)">
      <DialogContent class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-md">
        <DialogHeader>
          <DialogTitle>Rename LAN Bridge</DialogTitle>
          <DialogDescription>Give this bridge a clear name (e.g. Home Assistant Bridge).</DialogDescription>
        </DialogHeader>
        <div class="space-y-2 py-2">
          <Label :for="renameInputId">Bridge name</Label>
          <Input :id="renameInputId" v-model="renameDraft" />
        </div>
        <DialogFooter>
          <Button type="button" variant="outline" class="pointer-coarse:min-h-11" @click="renameTarget = null">Cancel</Button>
          <Button type="button" class="pointer-coarse:min-h-11" :disabled="renameMutation.isPending.value || !renameDraft.trim()" @click="saveRename">Save</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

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
  </section>
</template>
