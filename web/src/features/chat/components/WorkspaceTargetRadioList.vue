<script setup lang="ts">
import { AlertTriangle, GitBranch, ShieldCheck, Terminal } from '@lucide/vue'
import { computed, useId } from 'vue'
import { RadioGroup, RadioGroupItem } from '@/shared/ui/radio-group'
import type { WorkspaceTargetKind } from '../types'

const props = defineProps<{
  isShared: boolean
  canUseClone: boolean
  canUseWorktree: boolean
  canUseDirect: boolean
  canUseSsh: boolean
  allowDirectNodeWorkspaces: boolean
  showSshOption: boolean
  hasAnyRoots: boolean
  worktreeBlockedByCloneOnly: boolean
  directBlockedByCloneOnly: boolean
}>()

const draftTarget = defineModel<WorkspaceTargetKind>({ required: true })

const sandboxRadioId = useId()
const cloneRadioId = useId()
const worktreeRadioId = useId()
const directRadioId = useId()
const sshRadioId = useId()

const worktreeLabel = computed(() => (props.isShared ? 'Host Git Worktree' : 'WSL Git Worktree'))
const directLabel = computed(() => (props.isShared ? 'Host Direct Folder' : 'WSL Direct Folder'))

const noRootsCloneText = computed(() =>
  props.isShared ? 'No shared host has a Git repo ready to clone.' : 'No connected device has a Git repo ready to clone.',
)
const noRootsWorktreeText = computed(() =>
  props.isShared ? 'No shared host has a Git repo configured.' : 'No connected device has a Git repo configured.',
)
const noRootsDirectText = computed(() =>
  props.isShared ? 'No shared host has a folder configured yet.' : 'No connected device has a folder configured yet.',
)
</script>

<template>
  <RadioGroup
    :model-value="draftTarget"
    class="gap-0 divide-y divide-border/60"
    aria-label="Workspace execution target"
    @update:model-value="(v) => { draftTarget = v as WorkspaceTargetKind }"
  >
    <label :for="sandboxRadioId" class="flex cursor-pointer items-start gap-2.5 py-2.5 first:pt-0">
      <RadioGroupItem :id="sandboxRadioId" value="managed_sandbox" data-target-option="managed_sandbox" class="mt-0.5" />
      <div class="min-w-0 space-y-0.5">
        <p class="text-sm leading-tight font-medium text-foreground">
          Managed Sandbox <span class="text-xs font-normal text-muted-foreground">(default)</span>
        </p>
        <p class="text-xs text-muted-foreground">Server sandbox with rollback.</p>
      </div>
    </label>

    <label
      :for="cloneRadioId"
      :class="['flex items-start gap-2.5 py-2.5', canUseClone ? 'cursor-pointer' : 'cursor-not-allowed opacity-60']"
    >
      <RadioGroupItem
        :id="cloneRadioId"
        value="node_clone"
        data-target-option="node_clone"
        :disabled="!canUseClone"
        class="mt-0.5"
      />
      <div class="min-w-0 space-y-0.5">
        <div class="flex flex-wrap items-center gap-1.5">
          <ShieldCheck class="size-3.5 shrink-0 text-primary" aria-hidden="true" />
          <p class="text-sm leading-tight font-medium text-foreground">Local Git Clone</p>
        </div>
        <p class="text-xs text-muted-foreground">
          {{ canUseClone ? 'Works in a separate clone so your local checkout stays clean.' : noRootsCloneText }}
        </p>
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
        </div>
        <p class="text-xs text-muted-foreground">
          <template v-if="worktreeBlockedByCloneOnly">Only clone workspaces are enabled on this device.</template>
          <template v-else-if="canUseWorktree">{{ isShared ? 'Separate Git worktree on the shared host.' : 'Separate Git worktree in your local repo.' }}</template>
          <template v-else>{{ noRootsWorktreeText }}</template>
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
          <template v-if="!allowDirectNodeWorkspaces">Disabled by your organization admin.</template>
          <template v-else-if="directBlockedByCloneOnly">Only clone workspaces are enabled on this device.</template>
          <template v-else-if="!hasAnyRoots">{{ noRootsDirectText }}</template>
          <template v-else>{{ isShared ? 'Edits files directly in the shared folder.' : 'Edits files directly in your folder.' }}</template>
        </p>
      </div>
    </label>

    <label
      v-if="showSshOption"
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
          {{ canUseSsh ? 'Run commands over SSH.' : 'No SSH targets available yet.' }}
        </p>
      </div>
    </label>
  </RadioGroup>
</template>
