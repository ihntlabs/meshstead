<script setup lang="ts">
import { AlertTriangle, Box, GitBranch, ShieldCheck, Terminal } from '@lucide/vue'
import { useMediaQuery } from '@vueuse/core'
import { computed, shallowRef } from 'vue'
import { Popover, PopoverContent, PopoverTrigger } from '@/shared/ui/popover'
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from '@/shared/ui/sheet'
import { useRoomWorkspaceBinding } from '../composables/useRoomWorkspaceBinding'
import type { PutRoomWorkspaceBindingInput } from '../types'
import WorkspaceSwitcherBody from './WorkspaceSwitcherBody.vue'
import WorkspaceSwitcherReadOnly from './WorkspaceSwitcherReadOnly.vue'

const props = defineProps<{
  roomId: string | null
  isPrivateRoom: boolean
}>()

const open = shallowRef(false)
const isDesktop = useMediaQuery('(min-width: 640px)')

const { binding, isVisible, updateMutation } = useRoomWorkspaceBinding(
  () => props.roomId,
  () => props.isPrivateRoom,
)

const pillClasses = computed(() => {
  const kind = binding.value?.targetKind ?? 'managed_sandbox'
  if (kind === 'node_direct') {
    return 'border-status-warning/40 bg-status-warning/15 text-status-warning hover:bg-status-warning/20'
  }
  if (kind === 'node_clone' || kind === 'node_worktree' || kind === 'ssh_host') {
    return 'border-primary/30 bg-primary/10 text-primary hover:bg-primary/15'
  }
  return 'border-border bg-muted text-muted-foreground hover:bg-muted/80'
})

const deviceSuffix = computed(() => {
  const b = binding.value
  if (!b || b.targetKind === 'managed_sandbox') return ''
  if (b.targetKind === 'ssh_host') return b.sshTargetName ? ` · ${b.sshTargetName}` : ''
  if (b.targetKind === 'node_clone') {
    const label = b.rootAlias || b.deviceName
    return label ? ` · ${label}` : ''
  }
  return b.deviceName ? ` · ${b.deviceName}` : ''
})

const isShared = computed(() => binding.value?.isSharedRoom ?? !props.isPrivateRoom)
const isReadOnly = computed(() => binding.value?.canManageBinding === false)

const shortDesktopPrefix = computed(() => {
  const kind = binding.value?.targetKind ?? 'managed_sandbox'
  if (kind === 'ssh_host') return 'SSH'
  if (kind === 'node_clone') return 'Clone'
  const prefix = isShared.value ? 'Host' : 'WSL'
  if (kind === 'node_direct') return `${prefix} Direct`
  if (kind === 'node_worktree') return `${prefix} Worktree`
  return 'Sandbox'
})

const pillLabel = computed(() => `${shortDesktopPrefix.value}${deviceSuffix.value}`)

const shortLabel = computed(() => {
  const kind = binding.value?.targetKind ?? 'managed_sandbox'
  if (kind === 'ssh_host') return 'SSH'
  if (kind === 'node_clone') return 'Clone'
  if (kind === 'node_direct') return isShared.value ? 'Host Direct' : 'WSL Direct'
  if (kind === 'node_worktree') return 'Worktree'
  return 'Sandbox'
})

const sheetDescription = computed(() => {
  if (isShared.value) {
    return isReadOnly.value
      ? 'Where this shared room executes workspace commands.'
      : 'Choose where this shared room runs files and shell commands.'
  }
  return 'Choose where this private chat runs files and shell commands.'
})

const showOfflineDot = computed(() => {
  const b = binding.value
  if (!b || b.targetKind === 'managed_sandbox' || b.targetKind === 'ssh_host') return false
  return !b.deviceOnline || b.devicePaused
})

function handleSave(input: PutRoomWorkspaceBindingInput) {
  updateMutation.mutate(input, {
    onSuccess: () => {
      open.value = false
    },
  })
}
</script>

<template>
  <template v-if="isVisible && binding">
    <Popover v-if="isDesktop" v-model:open="open">
      <PopoverTrigger as-child>
        <button
          type="button"
          data-workspace-switcher-pill
          :data-workspace-target="binding.targetKind"
          :class="[
            'inline-flex max-w-[14rem] shrink-0 items-center gap-1.5 rounded-full border px-2.5 py-1 text-xs font-medium transition-colors focus-visible:outline-2 focus-visible:outline-ring pointer-coarse:min-h-11',
            pillClasses,
          ]"
          :aria-label="`Workspace: ${pillLabel}`"
          :title="pillLabel"
        >
          <span
            v-if="showOfflineDot"
            data-workspace-offline-dot
            class="size-1.5 shrink-0 rounded-full bg-muted-foreground/60"
            aria-hidden="true"
          />
          <AlertTriangle v-if="binding.targetKind === 'node_direct'" class="size-3.5 shrink-0" aria-hidden="true" />
          <ShieldCheck v-else-if="binding.targetKind === 'node_clone'" class="size-3.5 shrink-0" aria-hidden="true" />
          <GitBranch v-else-if="binding.targetKind === 'node_worktree'" class="size-3.5 shrink-0" aria-hidden="true" />
          <Terminal v-else-if="binding.targetKind === 'ssh_host'" class="size-3.5 shrink-0" aria-hidden="true" />
          <Box v-else class="size-3.5 shrink-0" aria-hidden="true" />
          <span class="truncate">{{ shortDesktopPrefix }}<span v-if="deviceSuffix" :class="binding.targetKind === 'ssh_host' || binding.targetKind === 'node_clone' ? 'inline' : 'hidden 2xl:inline'">{{ deviceSuffix }}</span></span>
        </button>
      </PopoverTrigger>
      <PopoverContent align="end" class="w-80 max-w-[calc(100vw-2rem)] p-3.5">
        <div class="mb-2.5 flex items-baseline justify-between gap-2">
          <h3 class="text-xs font-semibold tracking-wide text-muted-foreground uppercase">Workspace</h3>
          <span v-if="binding.rootAlias" class="truncate font-mono text-[0.6875rem] text-muted-foreground">
            {{ binding.rootAlias }}
          </span>
        </div>
        <WorkspaceSwitcherReadOnly
          v-if="isReadOnly"
          :binding="binding"
          @close="open = false"
        />
        <WorkspaceSwitcherBody
          v-else
          :binding="binding"
          :saving="updateMutation.isPending.value"
          @save="handleSave"
          @close="open = false"
        />
      </PopoverContent>
    </Popover>

    <template v-else>
      <button
        type="button"
        data-workspace-switcher-pill
        :data-workspace-target="binding.targetKind"
        :class="[
          'inline-flex min-h-8 max-w-[6.25rem] shrink-0 items-center gap-1 rounded-full border px-2 py-1 text-xs font-medium transition-colors focus-visible:outline-2 focus-visible:outline-ring pointer-coarse:min-h-11',
          pillClasses,
        ]"
        :aria-label="`Workspace: ${pillLabel}`"
        @click="open = true"
      >
        <span
          v-if="showOfflineDot"
          data-workspace-offline-dot
          class="size-1.5 shrink-0 rounded-full bg-muted-foreground/60"
          aria-hidden="true"
        />
        <AlertTriangle v-if="binding.targetKind === 'node_direct'" class="size-3.5 shrink-0" aria-hidden="true" />
        <ShieldCheck v-else-if="binding.targetKind === 'node_clone'" class="size-3.5 shrink-0" aria-hidden="true" />
        <GitBranch v-else-if="binding.targetKind === 'node_worktree'" class="size-3.5 shrink-0" aria-hidden="true" />
        <Terminal v-else-if="binding.targetKind === 'ssh_host'" class="size-3.5 shrink-0" aria-hidden="true" />
        <Box v-else class="size-3.5 shrink-0" aria-hidden="true" />
        <span class="truncate">{{ shortLabel }}</span>
      </button>

      <Sheet v-model:open="open">
        <SheetContent
          side="bottom"
          class="max-h-[85dvh] overflow-y-auto rounded-t-2xl p-4 pb-[max(1rem,env(safe-area-inset-bottom))]"
        >
          <SheetHeader class="mb-3 p-0 text-left">
            <SheetTitle>Workspace</SheetTitle>
            <SheetDescription>{{ sheetDescription }}</SheetDescription>
          </SheetHeader>
          <WorkspaceSwitcherReadOnly
            v-if="isReadOnly"
            :binding="binding"
            @close="open = false"
          />
          <WorkspaceSwitcherBody
            v-else
            :binding="binding"
            :saving="updateMutation.isPending.value"
            @save="handleSave"
            @close="open = false"
          />
        </SheetContent>
      </Sheet>
    </template>
  </template>
</template>
