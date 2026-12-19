<script setup lang="ts">
import { GitBranch, Pause, Pencil, Play, Settings2, Trash2 } from '@lucide/vue'
import { computed } from 'vue'
import type { AdminWorkspaceHostView } from '@/features/admin/workspaceHostsApi'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'

const props = defineProps<{
  host: AdminWorkspaceHostView
  busy: boolean
}>()

const emit = defineEmits<{
  scope: [host: AdminWorkspaceHostView]
  togglePause: [host: AdminWorkspaceHostView]
  rename: [host: AdminWorkspaceHostView]
  revoke: [host: AdminWorkspaceHostView]
}>()

const statusMeta = computed(() => {
  if (props.host.paused) return { label: 'Paused', cls: 'border-border bg-muted text-muted-foreground' }
  if (props.host.online) return { label: 'Online', cls: 'border-status-success/40 bg-status-success/15 text-status-success' }
  if (props.host.inGraceWindow) return { label: 'Reconnecting', cls: 'border-status-warning/40 bg-status-warning/15 text-status-warning' }
  return { label: 'Offline', cls: 'border-border bg-muted text-muted-foreground' }
})

const postureClass = computed(() => {
  if (props.host.workspacePosture === 'Unconfined') return 'border-status-warning/40 bg-status-warning/15 text-status-warning'
  if (props.host.workspacePosture === 'DevToolchain') return 'border-primary/30 bg-primary/10 text-primary'
  return 'border-border text-muted-foreground'
})

const scopeSummary = computed(() => {
  const s = props.host.scope
  const rooms = s.roomScope === 'AllOrgRooms' ? 'All org rooms' : `Selected rooms (${s.allowedRoomIds.length})`
  const parts = [
    rooms,
    s.allowSubagents ? 'Subagents allowed' : 'Subagents off',
    s.allowScheduledJobs ? 'Scheduled jobs allowed' : 'Scheduled jobs off',
  ]
  if (s.allowedBoardIds.length > 0) parts.push(`Boards (${s.allowedBoardIds.length})`)
  return parts.join(' · ')
})

const metaLine = computed(() =>
  [props.host.os, props.host.arch, props.host.clientVersion ? `v${props.host.clientVersion}` : null]
    .filter(Boolean)
    .join(' · '),
)
</script>

<template>
  <li :data-workspace-host-row="host.id" class="flex flex-col gap-3 p-3.5 sm:flex-row sm:items-start sm:justify-between">
    <div class="min-w-0 flex-1 space-y-1.5">
      <div class="flex flex-wrap items-center gap-1.5">
        <span class="truncate text-sm font-semibold text-foreground">{{ host.name }}</span>
        <Badge variant="outline" :data-host-status="statusMeta.label.toLowerCase()" :class="['text-[0.6875rem]', statusMeta.cls]">
          {{ statusMeta.label }}
        </Badge>
        <Badge variant="outline" :data-host-posture="host.workspacePosture" :class="['text-[0.6875rem]', postureClass]">
          {{ host.workspacePosture }}
        </Badge>
        <Badge v-if="host.allowGitWorktrees" variant="secondary" class="text-[0.6875rem]">Worktrees</Badge>
        <span v-if="metaLine" class="text-xs text-muted-foreground">{{ metaLine }}</span>
      </div>

      <div v-if="host.workspaceRoots.length > 0 || host.acpAgents.length > 0" class="flex flex-wrap items-center gap-1.5">
        <Badge
          v-for="root in host.workspaceRoots"
          :key="`r-${root.alias}`"
          variant="secondary"
          :data-host-root="root.alias"
          class="gap-1 font-mono text-[0.6875rem] font-normal"
        >
          <GitBranch v-if="root.gitRepo" class="size-3 shrink-0 text-primary" aria-hidden="true" />
          <span>{{ root.alias }}</span>
        </Badge>
        <Badge
          v-for="agent in host.acpAgents"
          :key="`a-${agent.slug}`"
          variant="outline"
          :data-host-acp="agent.slug"
          class="gap-1.5 text-[0.6875rem] font-normal"
          :title="agent.error ?? agent.preset"
        >
          <span :class="['size-1.5 shrink-0 rounded-full', agent.healthy ? 'bg-status-success' : 'bg-destructive']" aria-hidden="true" />
          <span>{{ agent.displayName }}</span>
        </Badge>
      </div>

      <p data-host-scope-summary class="text-xs text-muted-foreground">{{ scopeSummary }}</p>
    </div>

    <div class="flex flex-wrap items-center gap-1.5 sm:shrink-0">
      <Button type="button" size="sm" variant="outline" :data-host-scope-btn="host.id" class="pointer-coarse:min-h-11" @click="emit('scope', host)">
        <Settings2 class="size-3.5" aria-hidden="true" />
        Scope
      </Button>
      <Button
        type="button"
        size="sm"
        variant="outline"
        :data-host-pause-btn="host.id"
        class="pointer-coarse:min-h-11"
        :disabled="busy"
        @click="emit('togglePause', host)"
      >
        <Play v-if="host.paused" class="size-3.5" aria-hidden="true" />
        <Pause v-else class="size-3.5" aria-hidden="true" />
        {{ host.paused ? 'Resume' : 'Pause' }}
      </Button>
      <Button type="button" size="sm" variant="outline" :data-host-rename-btn="host.id" class="pointer-coarse:min-h-11" @click="emit('rename', host)">
        <Pencil class="size-3.5" aria-hidden="true" />
        Rename
      </Button>
      <Button
        type="button"
        size="sm"
        variant="outline"
        :data-host-revoke-btn="host.id"
        class="text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11"
        @click="emit('revoke', host)"
      >
        <Trash2 class="size-3.5" aria-hidden="true" />
        Revoke
      </Button>
    </div>
  </li>
</template>
