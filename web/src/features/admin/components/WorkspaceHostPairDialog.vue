<script setup lang="ts">
import { Check, Copy, ShieldCheck } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import type {
  WorkspaceHostPairCodeCreatedView,
  WorkspaceHostScopeInput,
} from '@/features/admin/workspaceHostsApi'
import { Button } from '@/shared/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'

const props = defineProps<{
  generating: boolean
  disabled?: boolean
}>()

const emit = defineEmits<{
  generate: [payload: { name: string | null; scope: WorkspaceHostScopeInput }, onCreated: (res: WorkspaceHostPairCodeCreatedView) => void]
}>()

const open = defineModel<boolean>('open', { default: false })

const nameId = useId()
const hostName = shallowRef('')
const created = shallowRef<WorkspaceHostPairCodeCreatedView | null>(null)
const copiedTarget = shallowRef<'code' | 'cli' | null>(null)
const { copy } = useClipboard({ legacy: true })

watch(open, (isOpen) => {
  if (!isOpen) {
    hostName.value = ''
    created.value = null
    copiedTarget.value = null
  }
})

const expiryLabel = computed(() => {
  if (!created.value) return ''
  const parsed = new Date(created.value.expiresAt)
  if (Number.isNaN(parsed.getTime())) return created.value.expiresAt
  return parsed.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
})

function submit() {
  if (props.generating || props.disabled) return
  emit(
    'generate',
    {
      name: hostName.value.trim() || null,
      scope: {
        roomScope: 'SelectedRooms',
        allowedRoomIds: [],
        allowedBoardIds: [],
        allowScheduledJobs: false,
        allowSubagents: true,
      },
    },
    (res) => {
      created.value = res
    },
  )
}

async function copyValue(target: 'code' | 'cli', text: string) {
  await copy(text)
  copiedTarget.value = target
  toast.success(target === 'cli' ? 'CLI command copied.' : 'Pairing code copied.')
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-lg">
      <DialogHeader>
        <DialogTitle>Pair workspace host</DialogTitle>
        <DialogDescription>
          Generate a single-use code for a headless build server or WSL host running <code>meshstead-node</code>.
        </DialogDescription>
      </DialogHeader>

      <div class="space-y-4 py-1">
        <div v-if="!created" class="space-y-2">
          <Label :for="nameId">Host name (optional)</Label>
          <Input
            :id="nameId"
            v-model="hostName"
            data-workspace-host-name-input
            placeholder="e.g. build-box-01"
            autocorrect="off"
            autocapitalize="off"
            spellcheck="false"
            :disabled="generating || disabled"
            @keydown.enter.prevent="submit"
          />
          <p class="text-xs text-muted-foreground">
            Defaults to selected rooms only with scheduled jobs off and subagents allowed. You can adjust scope after pairing.
          </p>
        </div>

        <div v-else data-workspace-host-pair-result class="space-y-3">
          <div class="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-border bg-muted/40 px-3 py-2.5">
            <div class="flex min-w-0 items-center gap-2">
              <span class="text-xs font-medium tracking-wide text-muted-foreground uppercase">Code</span>
              <code data-workspace-host-pair-code class="rounded border border-border bg-background px-2 py-0.5 font-mono text-sm font-semibold text-foreground">
                {{ created.code }}
              </code>
            </div>
            <Button
              type="button"
              size="sm"
              variant="ghost"
              data-copy-pair-code
              class="pointer-coarse:min-h-11"
              @click="copyValue('code', created.code)"
            >
              <Check v-if="copiedTarget === 'code'" class="size-3.5 text-status-success" aria-hidden="true" />
              <Copy v-else class="size-3.5" aria-hidden="true" />
              Copy code
            </Button>
          </div>

          <div class="space-y-1.5">
            <div class="flex items-center justify-between gap-2">
              <span class="text-xs font-medium text-muted-foreground">Run on the host</span>
              <span class="text-xs text-muted-foreground">Expires {{ expiryLabel }}</span>
            </div>
            <pre
              data-workspace-host-cli-command
              class="overflow-x-auto rounded-lg border border-border bg-muted/40 p-3 font-mono text-xs text-foreground"
            >{{ created.cliCommand }}</pre>
            <Button
              type="button"
              size="sm"
              variant="secondary"
              data-copy-pair-cli
              class="pointer-coarse:min-h-11"
              @click="copyValue('cli', created.cliCommand)"
            >
              <Check v-if="copiedTarget === 'cli'" class="size-3.5 text-status-success" aria-hidden="true" />
              <Copy v-else class="size-3.5" aria-hidden="true" />
              Copy CLI command
            </Button>
          </div>
        </div>

        <p class="flex items-start gap-2 rounded-lg border border-border bg-muted/30 px-3 py-2 text-xs text-muted-foreground">
          <ShieldCheck class="mt-0.5 size-3.5 shrink-0 text-primary" aria-hidden="true" />
          <span>Desktop files, shell, screen, and CUA are permanently disabled on workspace hosts.</span>
        </p>
      </div>

      <DialogFooter>
        <Button type="button" variant="outline" class="pointer-coarse:min-h-11" @click="open = false">
          {{ created ? 'Done' : 'Cancel' }}
        </Button>
        <Button
          v-if="!created"
          type="button"
          data-generate-workspace-host-code
          class="pointer-coarse:min-h-11"
          :disabled="generating || disabled"
          @click="submit"
        >
          {{ generating ? 'Generating…' : 'Generate pair code' }}
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
