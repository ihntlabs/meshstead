<script setup lang="ts">
import { Check, Copy, ShieldCheck } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef, watch } from 'vue'
import { RouterLink } from 'vue-router'
import { Button } from '@/shared/ui/button'
import type {
  EligibleSshTargetView,
  EligibleWorkspaceDeviceView,
  GitCheckpointMode,
  PutRoomWorkspaceBindingInput,
  RoomWorkspaceBindingView,
  WorkspaceTargetKind,
} from '../types'
import NodeWorkspaceOptionsSection from './NodeWorkspaceOptionsSection.vue'
import SshTargetPickerSection from './SshTargetPickerSection.vue'
import WorkspaceTargetRadioList from './WorkspaceTargetRadioList.vue'

const props = defineProps<{
  binding: RoomWorkspaceBindingView
  saving: boolean
}>()

const emit = defineEmits<{
  save: [input: PutRoomWorkspaceBindingInput]
  close: []
}>()

const ADD_ROOT_CMD = 'meshstead-node policy add-root myrepo ~/src/myrepo'
const { copy, copied } = useClipboard({ source: ADD_ROOT_CMD, legacy: true })

const draftTarget = shallowRef<WorkspaceTargetKind>(props.binding.targetKind)
const draftDeviceId = shallowRef<string>(props.binding.deviceId ?? '')
const draftRootAlias = shallowRef<string>(props.binding.rootAlias ?? '')
const draftCheckpoint = shallowRef<GitCheckpointMode>(props.binding.gitCheckpointMode)
const draftSshTargetId = shallowRef<string>(props.binding.sshTargetId ?? '')

const cloneDevices = computed<EligibleWorkspaceDeviceView[]>(() =>
  props.binding.eligibleDevices
    .filter((d) => d.allowGitClones !== false && d.roots.some((r) => r.isGitRepo))
    .map((d) => ({ ...d, roots: d.roots.filter((r) => r.isGitRepo) })),
)

const allWorktreeCapableDevices = computed<EligibleWorkspaceDeviceView[]>(() =>
  props.binding.eligibleDevices.filter((d) => d.allowGitWorktrees && d.roots.some((r) => r.isGitRepo)),
)

const worktreeDevices = computed<EligibleWorkspaceDeviceView[]>(() =>
  allWorktreeCapableDevices.value
    .filter((d) => !d.cloneOnly)
    .map((d) => ({ ...d, roots: d.roots.filter((r) => r.isGitRepo) })),
)

const allDirectCapableDevices = computed<EligibleWorkspaceDeviceView[]>(() =>
  props.binding.eligibleDevices.filter((d) => d.roots.length > 0),
)

const directDevices = computed<EligibleWorkspaceDeviceView[]>(() =>
  allDirectCapableDevices.value.filter((d) => !d.cloneOnly),
)

const worktreeBlockedByCloneOnly = computed(
  () => allWorktreeCapableDevices.value.length > 0 && worktreeDevices.value.length === 0,
)
const directBlockedByCloneOnly = computed(
  () => props.binding.allowDirectNodeWorkspaces && allDirectCapableDevices.value.length > 0 && directDevices.value.length === 0,
)

const cloneOnlyExcludedNames = computed<string[]>(() => {
  if (draftTarget.value === 'node_worktree') {
    return allWorktreeCapableDevices.value.filter((d) => d.cloneOnly).map((d) => d.name)
  }
  if (draftTarget.value === 'node_direct') {
    return allDirectCapableDevices.value.filter((d) => d.cloneOnly).map((d) => d.name)
  }
  return []
})

const sshTargets = computed<EligibleSshTargetView[]>(() => props.binding.eligibleSshTargets ?? [])
const canUseSsh = computed(() => sshTargets.value.length > 0)
const showSshOption = computed(() => Boolean(props.binding.allowSshWorkspaces || canUseSsh.value || props.binding.targetKind === 'ssh_host'))
const selectedSshTarget = computed<EligibleSshTargetView | null>(() => {
  if (sshTargets.value.length === 0) return null
  return sshTargets.value.find((t) => t.id === draftSshTargetId.value) ?? sshTargets.value[0] ?? null
})

const hasAnyRoots = computed(() => allDirectCapableDevices.value.length > 0)
const canUseClone = computed(() => cloneDevices.value.length > 0)
const canUseWorktree = computed(() => worktreeDevices.value.length > 0)
const canUseDirect = computed(() => props.binding.allowDirectNodeWorkspaces && directDevices.value.length > 0)

const activeDevices = computed<EligibleWorkspaceDeviceView[]>(() => {
  if (draftTarget.value === 'node_clone') return cloneDevices.value
  if (draftTarget.value === 'node_worktree') return worktreeDevices.value
  if (draftTarget.value === 'node_direct') return directDevices.value
  return []
})

const selectedDevice = computed<EligibleWorkspaceDeviceView | null>(() => {
  const list = activeDevices.value
  if (list.length === 0) return null
  return list.find((d) => d.id === draftDeviceId.value) ?? list[0] ?? null
})

const availableRoots = computed(() => selectedDevice.value?.roots ?? [])

const selectedRoot = computed(() => {
  const list = availableRoots.value
  if (list.length === 0) return null
  return list.find((r) => r.alias === draftRootAlias.value) ?? list[0] ?? null
})

const isShared = computed(() => Boolean(props.binding.isSharedRoom))

const showCloneSnippet = computed(() => {
  const b = props.binding
  if (draftTarget.value !== 'node_clone' || b.targetKind !== 'node_clone') return false
  if (!b.cloneBranch && !b.cloneFetchCommand) return false
  if (selectedDevice.value && selectedDevice.value.id !== b.deviceId) return false
  if (selectedRoot.value && selectedRoot.value.alias !== b.rootAlias) return false
  return true
})

function syncDraftFromBinding(b: RoomWorkspaceBindingView) {
  draftTarget.value = b.targetKind
  draftDeviceId.value = b.deviceId ?? ''
  draftRootAlias.value = b.rootAlias ?? ''
  draftCheckpoint.value = b.gitCheckpointMode
  draftSshTargetId.value = b.sshTargetId ?? ''
}

watch(() => props.binding, syncDraftFromBinding)

watch([draftTarget, activeDevices, draftDeviceId, sshTargets], () => {
  if (draftTarget.value === 'managed_sandbox') return
  if (draftTarget.value === 'ssh_host') {
    if (selectedSshTarget.value && selectedSshTarget.value.id !== draftSshTargetId.value) {
      draftSshTargetId.value = selectedSshTarget.value.id
    }
    return
  }
  const dev = selectedDevice.value
  if (dev && dev.id !== draftDeviceId.value) {
    draftDeviceId.value = dev.id
  }
  const root = selectedRoot.value
  if (root && root.alias !== draftRootAlias.value) {
    draftRootAlias.value = root.alias
  }
})

const isDirty = computed(() => {
  const b = props.binding
  if (draftTarget.value !== b.targetKind) return true
  if (draftTarget.value === 'managed_sandbox') return false
  if (draftTarget.value === 'ssh_host') return (selectedSshTarget.value?.id ?? null) !== (b.sshTargetId ?? null)
  if ((selectedDevice.value?.id ?? null) !== b.deviceId) return true
  if ((selectedRoot.value?.alias ?? null) !== b.rootAlias) return true
  if (draftTarget.value === 'node_worktree' && draftCheckpoint.value !== b.gitCheckpointMode) return true
  return false
})

const canApply = computed(() => {
  if (props.saving || !isDirty.value) return false
  if (draftTarget.value === 'managed_sandbox') return true
  if (draftTarget.value === 'ssh_host') return Boolean(selectedSshTarget.value)
  if (draftTarget.value === 'node_direct' && !props.binding.allowDirectNodeWorkspaces) return false
  return Boolean(selectedDevice.value && selectedRoot.value)
})

function applySelection() {
  if (!canApply.value) return
  if (draftTarget.value === 'managed_sandbox') {
    emit('save', { targetKind: 'managed_sandbox' })
    return
  }
  if (draftTarget.value === 'ssh_host') {
    emit('save', { targetKind: 'ssh_host', sshTargetId: selectedSshTarget.value!.id })
    return
  }
  emit('save', {
    targetKind: draftTarget.value,
    deviceId: selectedDevice.value!.id,
    rootAlias: selectedRoot.value!.alias,
    gitCheckpointMode: draftTarget.value === 'node_worktree' ? draftCheckpoint.value : 'off',
  })
}

function switchToSandboxNow() {
  emit('save', { targetKind: 'managed_sandbox' })
}
</script>

<template>
  <div class="space-y-3" data-workspace-switcher-body>
    <div v-if="binding.targetKind === 'node_direct'" class="border-b border-border/60 pb-3">
      <Button
        type="button"
        variant="outline"
        size="sm"
        data-switch-managed-sandbox
        class="w-full justify-center gap-1.5 pointer-coarse:min-h-11"
        :disabled="saving"
        @click="switchToSandboxNow"
      >
        <ShieldCheck class="size-3.5" aria-hidden="true" />
        Switch to Managed Sandbox
      </Button>
    </div>

    <WorkspaceTargetRadioList
      v-model="draftTarget"
      :is-shared="isShared"
      :can-use-clone="canUseClone"
      :can-use-worktree="canUseWorktree"
      :can-use-direct="canUseDirect"
      :can-use-ssh="canUseSsh"
      :allow-direct-node-workspaces="binding.allowDirectNodeWorkspaces"
      :show-ssh-option="showSshOption"
      :has-any-roots="hasAnyRoots"
      :worktree-blocked-by-clone-only="worktreeBlockedByCloneOnly"
      :direct-blocked-by-clone-only="directBlockedByCloneOnly"
    />

    <SshTargetPickerSection
      v-if="draftTarget === 'ssh_host'"
      v-model="draftSshTargetId"
      :targets="sshTargets"
      :is-shared="isShared"
      @close="emit('close')"
    />

    <NodeWorkspaceOptionsSection
      v-else-if="draftTarget === 'node_clone' || draftTarget === 'node_worktree' || draftTarget === 'node_direct'"
      v-model:device-id="draftDeviceId"
      v-model:root-alias="draftRootAlias"
      v-model:checkpoint="draftCheckpoint"
      :target-kind="draftTarget"
      :is-shared="isShared"
      :active-devices="activeDevices"
      :selected-device="selectedDevice"
      :available-roots="availableRoots"
      :selected-root="selectedRoot"
      :clone-only-excluded-names="cloneOnlyExcludedNames"
      :show-clone-snippet="showCloneSnippet"
      :clone-branch="binding.cloneBranch"
      :clone-fetch-command="binding.cloneFetchCommand"
    />

    <div
      v-if="!hasAnyRoots && draftTarget !== 'ssh_host'"
      data-no-roots-hint
      class="space-y-1.5 border-t border-border/60 pt-3 text-xs text-muted-foreground"
    >
      <div class="flex items-center gap-1.5 rounded-md bg-muted px-2 py-1.5">
        <code class="min-w-0 flex-1 truncate font-mono text-[0.6875rem] text-foreground">{{ ADD_ROOT_CMD }}</code>
        <Button
          type="button"
          variant="ghost"
          size="icon"
          data-copy-add-root
          class="size-7 shrink-0 pointer-coarse:min-h-11 pointer-coarse:min-w-11"
          aria-label="Copy add-root command"
          @click="copy(ADD_ROOT_CMD)"
        >
          <Check v-if="copied" class="size-3.5 text-status-success" aria-hidden="true" />
          <Copy v-else class="size-3.5" aria-hidden="true" />
        </Button>
      </div>
      <RouterLink
        v-if="!isShared"
        to="/settings/devices"
        class="inline-block font-medium text-primary hover:underline"
        @click="emit('close')"
      >
        Manage devices &amp; roots
      </RouterLink>
      <p v-else class="text-muted-foreground">
        Configure workspace hosts in <RouterLink to="/admin/infrastructure?tab=hosts" class="font-medium text-primary hover:underline" @click="emit('close')">Admin → Hosts &amp; bridges</RouterLink>.
      </p>
    </div>

    <div class="flex items-center justify-end gap-2 border-t border-border/60 pt-3">
      <Button type="button" variant="ghost" size="sm" class="pointer-coarse:min-h-11" @click="emit('close')">
        Cancel
      </Button>
      <Button
        type="button"
        size="sm"
        data-apply-workspace-binding
        class="pointer-coarse:min-h-11"
        :disabled="!canApply"
        @click="applySelection"
      >
        {{ saving ? 'Switching…' : 'Apply' }}
      </Button>
    </div>
  </div>
</template>
