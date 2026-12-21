<script setup lang="ts">
import { AlertTriangle, Check, Copy, GitBranch, ShieldCheck, Terminal } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef, useId, watch } from 'vue'
import { RouterLink } from 'vue-router'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Label } from '@/shared/ui/label'
import { RadioGroup, RadioGroupItem } from '@/shared/ui/radio-group'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import type {
  EligibleSshTargetView,
  EligibleWorkspaceDeviceView,
  GitCheckpointMode,
  PutRoomWorkspaceBindingInput,
  RoomWorkspaceBindingView,
  WorkspaceTargetKind,
} from '../types'
import SshTargetPickerSection from './SshTargetPickerSection.vue'

const props = defineProps<{
  binding: RoomWorkspaceBindingView
  saving: boolean
}>()

const emit = defineEmits<{
  save: [input: PutRoomWorkspaceBindingInput]
  close: []
}>()

const ADD_ROOT_CMD = 'meshstead-node policy add-root myrepo ~/src/myrepo'
const { copy, copied } = useClipboard({ source: ADD_ROOT_CMD })

const sandboxRadioId = useId()
const worktreeRadioId = useId()
const directRadioId = useId()
const sshRadioId = useId()
const deviceSelectId = useId()
const rootSelectId = useId()
const stashCheckboxId = useId()

const draftTarget = shallowRef<WorkspaceTargetKind>(props.binding.targetKind)
const draftDeviceId = shallowRef<string>(props.binding.deviceId ?? '')
const draftRootAlias = shallowRef<string>(props.binding.rootAlias ?? '')
const draftCheckpoint = shallowRef<GitCheckpointMode>(props.binding.gitCheckpointMode)
const draftSshTargetId = shallowRef<string>(props.binding.sshTargetId ?? '')

const worktreeDevices = computed<EligibleWorkspaceDeviceView[]>(() =>
  props.binding.eligibleDevices
    .filter((d) => d.allowGitWorktrees && d.roots.some((r) => r.isGitRepo))
    .map((d) => ({ ...d, roots: d.roots.filter((r) => r.isGitRepo) })),
)

const directDevices = computed<EligibleWorkspaceDeviceView[]>(() =>
  props.binding.eligibleDevices.filter((d) => d.roots.length > 0),
)

const sshTargets = computed<EligibleSshTargetView[]>(() => props.binding.eligibleSshTargets ?? [])
const canUseSsh = computed(() => sshTargets.value.length > 0)
const selectedSshTarget = computed<EligibleSshTargetView | null>(() => {
  if (sshTargets.value.length === 0) return null
  return sshTargets.value.find((t) => t.id === draftSshTargetId.value) ?? sshTargets.value[0] ?? null
})
const hasAnyRoots = computed(() => directDevices.value.length > 0)
const canUseWorktree = computed(() => worktreeDevices.value.length > 0)
const canUseDirect = computed(() => props.binding.allowDirectNodeWorkspaces && directDevices.value.length > 0)

const activeDevices = computed<EligibleWorkspaceDeviceView[]>(() => {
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

const isShared = computed(() => Boolean(props.binding.isSharedRoom))
const worktreeLabel = computed(() => (isShared.value ? 'Host Git Worktree' : 'WSL Git Worktree'))
const directLabel = computed(() => (isShared.value ? 'Host Direct Folder' : 'WSL Direct Folder'))
const targetNoun = computed(() => (isShared.value ? 'Shared workspace host' : 'Device'))
const noRootsWorktreeText = computed(() =>
  isShared.value ? 'No workspace host advertises a Git repository root.' : 'No device advertises a Git repository root.',
)
const noRootsDirectText = computed(() =>
  isShared.value ? 'No workspace host advertises a workspace root yet.' : 'No device advertises a workspace root yet.',
)
const directWarningText = computed(() =>
  isShared.value
    ? 'Writes directly to the live shared host folder. Snapshot undo and vault secret injection are disabled.'
    : 'Writes directly to your live host folder. Snapshot undo and vault secret injection are disabled.',
)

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
    ...(draftTarget.value === 'node_worktree' ? { gitCheckpointMode: draftCheckpoint.value } : { gitCheckpointMode: 'off' }),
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

    <RadioGroup
      :model-value="draftTarget"
      class="gap-0 divide-y divide-border/60"
      aria-label="Workspace execution target"
      @update:model-value="(v) => { draftTarget = v as WorkspaceTargetKind }"
    >
      <label :for="sandboxRadioId" class="flex cursor-pointer items-start gap-2.5 py-2.5 first:pt-0">
        <RadioGroupItem :id="sandboxRadioId" value="managed_sandbox" data-target-option="managed_sandbox" class="mt-0.5" />
        <div class="min-w-0 space-y-0.5">
          <p class="text-sm leading-tight font-medium text-foreground">Managed Sandbox</p>
          <p class="text-xs text-muted-foreground">Isolated server container with snapshot undo.</p>
        </div>
      </label>

      <label
        :for="worktreeRadioId"
        :class="['flex items-start gap-2.5 py-2.5', canUseWorktree ? 'cursor-pointer' : 'cursor-not-allowed opacity-60']"
      >
        <RadioGroupItem
          :id="worktreeRadioId"
          value="node_worktree"
          data-target-option="node_worktree"
          :disabled="!canUseWorktree"
          class="mt-0.5"
        />
        <div class="min-w-0 space-y-0.5">
          <div class="flex flex-wrap items-center gap-1.5">
            <GitBranch class="size-3.5 shrink-0 text-primary" aria-hidden="true" />
            <p class="text-sm leading-tight font-medium text-foreground">{{ worktreeLabel }}</p>
            <span class="text-[0.6875rem] font-medium text-primary">Recommended</span>
          </div>
          <p class="text-xs text-muted-foreground">
            {{ canUseWorktree ? (isShared ? 'Isolated worktree checkout inside a shared host Git repo.' : 'Isolated worktree checkout inside your local Git repo.') : noRootsWorktreeText }}
          </p>
        </div>
      </label>

      <label
        :for="directRadioId"
        :class="['flex items-start gap-2.5 py-2.5', canUseDirect ? 'cursor-pointer' : 'cursor-not-allowed opacity-60']"
      >
        <RadioGroupItem
          :id="directRadioId"
          value="node_direct"
          data-target-option="node_direct"
          :disabled="!canUseDirect"
          class="mt-0.5"
        />
        <div class="min-w-0 space-y-0.5">
          <div class="flex flex-wrap items-center gap-1.5">
            <AlertTriangle class="size-3.5 shrink-0 text-status-warning" aria-hidden="true" />
            <p class="text-sm leading-tight font-medium text-foreground">
              {{ directLabel }} <span class="text-xs font-normal text-status-warning">(Unsandboxed)</span>
            </p>
          </div>
          <p class="text-xs text-muted-foreground">
            <template v-if="!binding.allowDirectNodeWorkspaces">Disabled by your organization admin.</template>
            <template v-else-if="!hasAnyRoots">{{ noRootsDirectText }}</template>
            <template v-else>{{ isShared ? 'Edits files directly inside the shared host directory.' : 'Edits files directly inside your live host directory.' }}</template>
          </p>
        </div>
      </label>
      <label
        v-if="binding.allowSshWorkspaces || canUseSsh || binding.targetKind === 'ssh_host'"
        :for="sshRadioId"
        :class="['flex items-start gap-2.5 py-2.5', canUseSsh ? 'cursor-pointer' : 'cursor-not-allowed opacity-60']"
      >
        <RadioGroupItem :id="sshRadioId" value="ssh_host" data-target-option="ssh_host" :disabled="!canUseSsh" class="mt-0.5" />
        <div class="min-w-0 space-y-0.5">
          <div class="flex flex-wrap items-center gap-1.5">
            <Terminal class="size-3.5 shrink-0 text-primary" aria-hidden="true" />
            <p class="text-sm leading-tight font-medium text-foreground">SSH Remote Host</p>
          </div>
          <p class="text-xs text-muted-foreground">
            {{ canUseSsh ? 'Run commands directly over SSH with pinned host keys.' : 'No SSH targets available yet.' }}
          </p>
        </div>
      </label>
    </RadioGroup>

    <SshTargetPickerSection
      v-if="draftTarget === 'ssh_host'"
      v-model="draftSshTargetId"
      :targets="sshTargets"
      :is-shared="isShared"
      @close="emit('close')"
    />

    <div
      v-else-if="draftTarget === 'node_worktree' || draftTarget === 'node_direct'"
      class="space-y-2.5 border-t border-border/60 pt-3"
    >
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
              {{ r.alias }} · {{ r.displayLeaf }}
            </SelectItem>
          </SelectContent>
        </Select>
        <p v-else-if="selectedRoot" class="font-mono text-xs text-foreground">
          {{ selectedRoot.alias }} · {{ selectedRoot.displayLeaf }}
        </p>
      </div>

      <label
        v-if="draftTarget === 'node_worktree'"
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
        v-if="draftTarget === 'node_direct'"
        data-direct-warning
        role="status"
        class="rounded-lg border border-status-warning/40 bg-status-warning/10 px-2.5 py-2 text-xs text-status-warning"
      >
        {{ directWarningText }}
      </p>
    </div>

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
