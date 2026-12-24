<script setup lang="ts">
import { computed, useId } from 'vue'
import { Checkbox } from '@/shared/ui/checkbox'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import type {
  AdvertisedWorkspaceRootView,
  EligibleWorkspaceDeviceView,
  GitCheckpointMode,
  WorkspaceTargetKind,
} from '../types'
import CloneFetchSnippet from './CloneFetchSnippet.vue'

const props = defineProps<{
  targetKind: WorkspaceTargetKind
  isShared: boolean
  activeDevices: EligibleWorkspaceDeviceView[]
  selectedDevice: EligibleWorkspaceDeviceView | null
  availableRoots: AdvertisedWorkspaceRootView[]
  selectedRoot: AdvertisedWorkspaceRootView | null
  cloneOnlyExcludedNames: string[]
  showCloneSnippet: boolean
  cloneBranch?: string | null
  cloneFetchCommand?: string | null
}>()

const draftDeviceId = defineModel<string>('deviceId', { required: true })
const draftRootAlias = defineModel<string>('rootAlias', { required: true })
const draftCheckpoint = defineModel<GitCheckpointMode>('checkpoint', { required: true })

const deviceSelectId = useId()
const rootSelectId = useId()
const stashCheckboxId = useId()

const targetNoun = computed(() => (props.isShared ? 'Shared workspace host' : 'Device'))
const directWarningText = computed(() =>
  props.isShared
    ? 'Writes directly to the live shared host folder. Snapshot undo and vault secret injection are disabled.'
    : 'Writes directly to your live host folder. Snapshot undo and vault secret injection are disabled.',
)
</script>

<template>
  <div class="space-y-2.5 border-t border-border/60 pt-3" data-node-workspace-options>
    <div class="space-y-1">
      <Label :for="activeDevices.length > 1 ? deviceSelectId : undefined" class="text-xs text-muted-foreground">{{ targetNoun }}</Label>
      <Select v-if="activeDevices.length > 1" v-model="draftDeviceId">
        <SelectTrigger :id="deviceSelectId" data-workspace-device-select class="w-full pointer-coarse:min-h-11">
          <SelectValue placeholder="Choose device…" />
        </SelectTrigger>
        <SelectContent>
          <SelectItem v-for="d in activeDevices" :key="d.id" :value="d.id">
            {{ d.name }}{{ d.paused ? ' (paused)' : d.online ? '' : ' (offline)' }}
          </SelectItem>
        </SelectContent>
      </Select>
      <p v-else-if="selectedDevice" class="text-sm font-medium text-foreground">
        {{ selectedDevice.name }}
        <span v-if="!selectedDevice.online || selectedDevice.paused" class="text-xs font-normal text-muted-foreground">
          ({{ selectedDevice.paused ? 'paused' : 'offline' }})
        </span>
      </p>
    </div>

    <div v-if="availableRoots.length > 0" class="space-y-1">
      <Label :for="availableRoots.length > 1 ? rootSelectId : undefined" class="text-xs text-muted-foreground">Root alias</Label>
      <Select v-if="availableRoots.length > 1" v-model="draftRootAlias">
        <SelectTrigger :id="rootSelectId" data-workspace-root-select class="w-full pointer-coarse:min-h-11">
          <SelectValue placeholder="Choose root…" />
        </SelectTrigger>
        <SelectContent>
          <SelectItem v-for="r in availableRoots" :key="r.alias" :value="r.alias">
            {{ r.displayLeaf && r.displayLeaf !== r.alias ? `${r.alias} · ${r.displayLeaf}` : r.alias }}
          </SelectItem>
        </SelectContent>
      </Select>
      <p v-else-if="selectedRoot" class="font-mono text-xs text-foreground">
        {{ selectedRoot.displayLeaf && selectedRoot.displayLeaf !== selectedRoot.alias ? `${selectedRoot.alias} · ${selectedRoot.displayLeaf}` : selectedRoot.alias }}
      </p>
    </div>

    <p
      v-if="cloneOnlyExcludedNames.length > 0 && (targetKind === 'node_worktree' || targetKind === 'node_direct')"
      data-clone-only-excluded-note
      class="text-xs text-muted-foreground"
    >
      Device is running in --clone isolation mode ({{ cloneOnlyExcludedNames.join(', ') }}).
    </p>

    <CloneFetchSnippet
      v-if="showCloneSnippet"
      :branch="cloneBranch"
      :fetch-command="cloneFetchCommand"
    />

    <label
      v-if="targetKind === 'node_worktree'"
      :for="stashCheckboxId"
      class="flex cursor-pointer items-center gap-2 pt-0.5 text-xs text-foreground pointer-coarse:min-h-11"
    >
      <Checkbox
        :id="stashCheckboxId"
        data-workspace-git-stash
        :model-value="draftCheckpoint === 'git_stash'"
        @update:model-value="(v) => { draftCheckpoint = v === true ? 'git_stash' : 'off' }"
      />
      <span>Create a git stash ref before each turn</span>
    </label>

    <p
      v-if="targetKind === 'node_direct'"
      data-direct-warning
      role="status"
      class="rounded-lg border border-status-warning/40 bg-status-warning/10 px-2.5 py-2 text-xs text-status-warning"
    >
      {{ directWarningText }}
    </p>
  </div>
</template>
