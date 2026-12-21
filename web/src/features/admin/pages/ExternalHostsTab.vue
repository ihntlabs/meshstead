<script setup lang="ts">
import { Network, Plus, Server, Terminal } from '@lucide/vue'
import { computed, shallowRef, useTemplateRef } from 'vue'
import ConnectionChooserDialog, { type ConnectionChoice } from '@/shared/components/ConnectionChooserDialog.vue'
import { Button } from '@/shared/ui/button'
import AdminPage from '../components/AdminPage.vue'
import LanBridgesPanel from '../components/LanBridgesPanel.vue'
import SshTargetsPanel from '../components/SshTargetsPanel.vue'
import WorkspaceHostsPanel from '../components/WorkspaceHostsPanel.vue'

const chooserOpen = shallowRef(false)
const workspaceHostsRef = useTemplateRef<InstanceType<typeof WorkspaceHostsPanel>>('workspaceHostsRef')
const sshTargetsRef = useTemplateRef<InstanceType<typeof SshTargetsPanel>>('sshTargetsRef')
const lanBridgesRef = useTemplateRef<InstanceType<typeof LanBridgesPanel>>('lanBridgesRef')

const hostChoices = computed<ConnectionChoice[]>(() => [
  {
    id: 'workspace-host',
    title: 'Workspace Host',
    badge: 'meshstead-node',
    subtitle: 'Dedicated Linux or WSL build box for shared-room Git worktrees, live folders, and shared CLI agents (Claude Code, Hermes, Codex).',
    icon: Server,
    testId: 'choose-workspace-host',
  },
  {
    id: 'ssh-server',
    title: 'SSH Server',
    badge: 'No daemon',
    subtitle: 'Remote Linux or macOS VM, LXC, or server accessed over OpenSSH with pinned host keys and memory-only credentials.',
    icon: Terminal,
    testId: 'choose-ssh-server',
  },
  {
    id: 'lan-bridge',
    title: 'LAN Bridge',
    badge: 'Home Assistant & LAN MCP',
    subtitle: 'Homelab bridge on a Raspberry Pi, Docker host, or HA Add-on for Home Assistant and local-network MCP tools.',
    icon: Network,
    testId: 'choose-lan-bridge',
  },
])

function handleChoose(id: string) {
  if (id === 'workspace-host') workspaceHostsRef.value?.openCreate()
  else if (id === 'ssh-server') sshTargetsRef.value?.openCreate()
  else if (id === 'lan-bridge') lanBridgesRef.value?.openCreate()
}
</script>

<template>
  <AdminPage
    title="External hosts & bridges"
    description="Connect shared machines to your organization — build boxes for team rooms, agentless SSH servers, or homelab LAN bridges."
  >
    <div class="flex flex-wrap items-center justify-between gap-3 rounded-2xl border bg-card px-4 py-3.5 shadow-soft sm:px-5">
      <p class="min-w-0 flex-1 text-sm text-muted-foreground">
        Not sure which option fits? Use <strong class="font-medium text-foreground">Connect host</strong> to pick by use case.
      </p>
      <Button
        type="button"
        size="sm"
        data-open-connect-host
        class="shrink-0 pointer-coarse:min-h-11"
        @click="chooserOpen = true"
      >
        <Plus class="size-3.5" aria-hidden="true" />
        Connect host
      </Button>
    </div>

    <div class="flex flex-col gap-4">
      <WorkspaceHostsPanel ref="workspaceHostsRef" />
      <SshTargetsPanel ref="sshTargetsRef" />
      <LanBridgesPanel ref="lanBridgesRef" />
    </div>

    <ConnectionChooserDialog
      v-model:open="chooserOpen"
      title="Connect an external host or bridge"
      description="Choose how this machine connects to your organization."
      :options="hostChoices"
      @select="handleChoose"
    />
  </AdminPage>
</template>
