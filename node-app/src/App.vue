<script setup lang="ts">
import { RotateCcw } from '@lucide/vue'
import { shallowRef } from 'vue'
import ActivityPanel from '@/components/ActivityPanel.vue'
import ApprovalQueueCard from '@/components/ApprovalQueueCard.vue'
import LocalAppsPanel from '@/components/LocalAppsPanel.vue'
import PairCard from '@/components/PairCard.vue'
import PermissionsPanel from '@/components/PermissionsPanel.vue'
import StatusHeader from '@/components/StatusHeader.vue'
import { useNodeBridge } from '@/composables/useNodeBridge'
import type { BridgeTransport } from '@/lib/bridgeClient'

const props = defineProps<{
  transport?: BridgeTransport
}>()

const {
  status,
  version,
  tokenStorage,
  cuaDriverInstalled,
  cuaDriverPath,
  policy,
  pendingApprovals,
  recentLogs,
  cuaDoctor,
  mcpServers,
  mcpPresets,
  mcpDoctorResults,
  pendingPairLink,
  sidecarRunning,
  sidecarError,
  autostartEnabled,
  busyAction,
  bannerError,
  bannerSuccess,
  isPaired,
  pair,
  unpair,
  updatePolicy,
  addAllowedFolder,
  removeAllowedFolder,
  decideApproval,
  revokeCua,
  runCuaDoctor,
  addMcpServer,
  removeMcpServer,
  runMcpDoctor,
  revokeMcpLease,
  refreshMcpTools,
  updateMcpServer,
  reconnect,
  toggleAutostart,
  restartSidecar,
  dismissPendingPairLink,
} = useNodeBridge(props.transport)

const activeTab = shallowRef<'permissions' | 'apps' | 'activity'>('permissions')
</script>

<template>
  <div class="flex min-h-screen flex-col bg-background text-foreground">
    <StatusHeader
      :status="status"
      :sidecar-running="sidecarRunning"
      :busy-action="busyAction"
      @revoke-cua="revokeCua()"
      @revoke-mcp-lease="revokeMcpLease($event)"
    />

    <main class="flex-1 space-y-4 overflow-y-auto p-4">
      <div
        v-if="!sidecarRunning"
        data-sidecar-error
        role="alert"
        class="flex items-center justify-between gap-3 rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-xs text-destructive"
      >
        <span class="font-medium">{{ sidecarError || 'meshstead-node background service is not running.' }}</span>
        <button
          type="button"
          class="inline-flex shrink-0 cursor-pointer items-center gap-1 rounded-lg border border-destructive/40 bg-card px-2.5 py-1 font-semibold text-destructive hover:bg-destructive/10"
          @click="restartSidecar()"
        >
          <RotateCcw class="size-3" aria-hidden="true" />
          Restart
        </button>
      </div>

      <p
        v-if="bannerError"
        data-banner-error
        role="alert"
        class="rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2 text-xs font-medium text-destructive"
      >
        {{ bannerError }}
      </p>

      <p
        v-if="bannerSuccess"
        data-banner-success
        role="status"
        class="rounded-xl border border-status-success/40 bg-status-success/10 px-3.5 py-2 text-xs font-medium text-status-success"
      >
        {{ bannerSuccess }}
      </p>

      <ApprovalQueueCard
        :approvals="pendingApprovals"
        :cua-lease-minutes="policy?.cuaLeaseMinutes ?? 5"
        :busy-action="busyAction"
        @decide="decideApproval($event.approvalId, $event.decision, $event.leaseMinutes)"
      />

      <PairCard
        v-if="!isPaired || pendingPairLink"
        :pending-pair-link="pendingPairLink"
        :busy-action="busyAction"
        :sidecar-running="sidecarRunning"
        @pair="pair($event.serverUrl, $event.code, $event.deviceName)"
        @dismiss-link="dismissPendingPairLink()"
      />

      <template v-if="isPaired">
        <div role="tablist" aria-label="Companion sections" class="grid grid-cols-3 gap-1 rounded-xl border bg-muted/50 p-1">
          <button
            type="button"
            role="tab"
            data-tab="permissions"
            :aria-selected="activeTab === 'permissions'"
            :class="[
              'cursor-pointer rounded-lg px-3 py-1.5 text-xs font-semibold transition-colors',
              activeTab === 'permissions'
                ? 'bg-card text-foreground shadow-xs'
                : 'text-muted-foreground hover:text-foreground',
            ]"
            @click="activeTab = 'permissions'"
          >
            Permissions
          </button>
          <button
            type="button"
            role="tab"
            data-tab="apps"
            :aria-selected="activeTab === 'apps'"
            :class="[
              'cursor-pointer rounded-lg px-3 py-1.5 text-xs font-semibold transition-colors',
              activeTab === 'apps'
                ? 'bg-card text-foreground shadow-xs'
                : 'text-muted-foreground hover:text-foreground',
            ]"
            @click="activeTab = 'apps'"
          >
            Local Apps
          </button>
          <button
            type="button"
            role="tab"
            data-tab="activity"
            :aria-selected="activeTab === 'activity'"
            :class="[
              'cursor-pointer rounded-lg px-3 py-1.5 text-xs font-semibold transition-colors',
              activeTab === 'activity'
                ? 'bg-card text-foreground shadow-xs'
                : 'text-muted-foreground hover:text-foreground',
            ]"
            @click="activeTab = 'activity'"
          >
            Activity & Device
          </button>
        </div>

        <PermissionsPanel
          v-if="activeTab === 'permissions'"
          :policy="policy"
          :cua-driver-installed="cuaDriverInstalled"
          :cua-driver-path="cuaDriverPath"
          :cua-doctor="cuaDoctor"
          :autostart-enabled="autostartEnabled"
          :busy-action="busyAction"
          @update-policy="updatePolicy($event)"
          @add-folder="addAllowedFolder()"
          @remove-folder="removeAllowedFolder($event)"
          @run-cua-doctor="runCuaDoctor()"
          @toggle-autostart="toggleAutostart($event)"
        />

        <LocalAppsPanel
          v-else-if="activeTab === 'apps'"
          :configured-servers="policy?.localMcpServers ?? []"
          :advertised-servers="mcpServers"
          :presets="mcpPresets"
          :doctor-results="mcpDoctorResults"
          :lease-expiries="status?.mcpLeaseExpiries ?? {}"
          :busy-action="busyAction"
          @add-preset="addMcpServer($event)"
          @add-custom="addMcpServer(undefined, $event, $event.slug)"
          @update-server="updateMcpServer($event)"
          @remove-server="removeMcpServer($event)"
          @run-doctor="runMcpDoctor($event)"
          @refresh-tools="refreshMcpTools($event)"
          @revoke-lease="revokeMcpLease($event)"
        />

        <ActivityPanel
          v-else
          :status="status"
          :version="version"
          :token-storage="tokenStorage"
          :recent-logs="recentLogs"
          :busy-action="busyAction"
          :is-paired="isPaired"
          @reconnect="reconnect()"
          @unpair="unpair()"
        />
      </template>
    </main>
  </div>
</template>
