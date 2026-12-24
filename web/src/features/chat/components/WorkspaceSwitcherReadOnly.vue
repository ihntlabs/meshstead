<script setup lang="ts">
import { AlertTriangle, Box, GitBranch, ShieldCheck, Terminal } from '@lucide/vue'
import { computed } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import type { RoomWorkspaceBindingView } from '../types'
import CloneFetchSnippet from './CloneFetchSnippet.vue'

const props = defineProps<{
  binding: RoomWorkspaceBindingView
}>()

const emit = defineEmits<{
  close: []
}>()

const targetLabel = computed(() => {
  if (props.binding.targetKind === 'ssh_host') return 'SSH Remote Host'
  if (props.binding.targetKind === 'node_clone') return 'Local Git Clone'
  if (props.binding.targetKind === 'node_worktree') return 'Host Worktree'
  if (props.binding.targetKind === 'node_direct') return 'Host Direct'
  return 'Managed Sandbox'
})

const hostStatus = computed(() => {
  if (props.binding.devicePaused) return { label: 'Paused', cls: 'border-border bg-muted text-muted-foreground' }
  if (props.binding.deviceOnline) return { label: 'Online', cls: 'border-status-success/40 bg-status-success/15 text-status-success' }
  return { label: 'Offline', cls: 'border-border bg-muted text-muted-foreground' }
})
</script>

<template>
  <div class="space-y-3" data-workspace-switcher-readonly>
    <div class="space-y-2 rounded-lg border border-border bg-muted/30 p-3">
      <div class="flex flex-wrap items-center gap-1.5">
        <AlertTriangle v-if="binding.targetKind === 'node_direct'" class="size-4 shrink-0 text-status-warning" aria-hidden="true" />
        <ShieldCheck v-else-if="binding.targetKind === 'node_clone'" class="size-4 shrink-0 text-primary" aria-hidden="true" />
        <GitBranch v-else-if="binding.targetKind === 'node_worktree'" class="size-4 shrink-0 text-primary" aria-hidden="true" />
        <Terminal v-else-if="binding.targetKind === 'ssh_host'" class="size-4 shrink-0 text-primary" aria-hidden="true" />
        <Box v-else class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
        <span data-readonly-target-label class="text-sm font-semibold text-foreground">{{ targetLabel }}</span>
        <Badge
          v-if="binding.targetKind !== 'managed_sandbox' && binding.targetKind !== 'ssh_host'"
          variant="outline"
          data-readonly-host-status
          :class="['text-[0.6875rem]', hostStatus.cls]"
        >
          {{ hostStatus.label }}
        </Badge>
      </div>

      <dl v-if="binding.targetKind === 'ssh_host'" class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-xs">
        <dt class="text-muted-foreground">Target</dt>
        <dd data-readonly-ssh-name class="truncate font-medium text-foreground">{{ binding.sshTargetName ?? 'SSH target' }}</dd>
        <template v-if="binding.sshDisplayHost">
          <dt class="text-muted-foreground">Remote</dt>
          <dd data-readonly-ssh-host class="truncate font-mono text-foreground">{{ binding.sshDisplayHost }}</dd>
        </template>
      </dl>
      <dl v-else-if="binding.targetKind !== 'managed_sandbox'" class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-xs">
        <dt class="text-muted-foreground">Host</dt>
        <dd data-readonly-host-name class="truncate font-medium text-foreground">{{ binding.deviceName ?? 'Unknown host' }}</dd>
        <template v-if="binding.rootAlias">
          <dt class="text-muted-foreground">Root</dt>
          <dd data-readonly-root-alias class="truncate font-mono text-foreground">{{ binding.rootAlias }}</dd>
        </template>
        <template v-if="binding.targetKind === 'node_worktree' && binding.worktreeBranch">
          <dt class="text-muted-foreground">Branch</dt>
          <dd data-readonly-worktree-branch class="truncate font-mono text-foreground">{{ binding.worktreeBranch }}</dd>
        </template>
      </dl>
      <p v-else class="text-xs text-muted-foreground">Isolated server container with snapshot undo.</p>
    </div>

    <CloneFetchSnippet
      v-if="binding.targetKind === 'node_clone' && (binding.cloneBranch || binding.cloneFetchCommand)"
      :branch="binding.cloneBranch"
      :fetch-command="binding.cloneFetchCommand"
    />

    <p
      v-if="binding.targetKind === 'node_direct'"
      data-readonly-direct-warning
      role="status"
      class="rounded-lg border border-status-warning/40 bg-status-warning/10 px-2.5 py-2 text-xs text-status-warning"
    >
      Writes directly to the live shared host folder. Snapshot undo and vault secret injection are disabled.
    </p>

    <p data-readonly-admin-note class="text-xs text-muted-foreground">
      Workspace bindings for shared rooms are managed by an organization admin.
    </p>

    <div class="flex justify-end border-t border-border/60 pt-2.5">
      <Button type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" @click="emit('close')">
        Close
      </Button>
    </div>
  </div>
</template>
