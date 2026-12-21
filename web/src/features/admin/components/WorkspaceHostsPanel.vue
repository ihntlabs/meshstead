<script setup lang="ts">
import { Plus, Server } from '@lucide/vue'
import { computed, shallowRef, useId } from 'vue'
import { useWorkspaceHosts } from '@/features/admin/composables/useWorkspaceHosts'
import type {
  AdminWorkspaceHostView,
  WorkspaceHostPairCodeCreatedView,
  WorkspaceHostScopeInput,
} from '@/features/admin/workspaceHostsApi'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
import WorkspaceHostPairDialog from './WorkspaceHostPairDialog.vue'
import WorkspaceHostRow from './WorkspaceHostRow.vue'
import WorkspaceHostScopeDialog from './WorkspaceHostScopeDialog.vue'

const {
  query,
  allowWorkspaceHosts,
  hosts,
  loadError,
  killSwitchMutation,
  createPairCodeMutation,
  updateScopeMutation,
  renameMutation,
  pauseMutation,
  revokeMutation,
} = useWorkspaceHosts()

const killSwitchId = useId()
const renameInputId = useId()
const pairOpen = shallowRef(false)
const scopeTarget = shallowRef<AdminWorkspaceHostView | null>(null)
const scopeOpen = computed({
  get: () => Boolean(scopeTarget.value),
  set: (v) => { if (!v && !updateScopeMutation.isPending.value) scopeTarget.value = null },
})
const renameTarget = shallowRef<AdminWorkspaceHostView | null>(null)
const renameDraft = shallowRef('')
const renameOpen = computed({
  get: () => Boolean(renameTarget.value),
  set: (v) => { if (!v && !renameMutation.isPending.value) renameTarget.value = null },
})
const revokeTarget = shallowRef<AdminWorkspaceHostView | null>(null)
const revokeOpen = computed({
  get: () => Boolean(revokeTarget.value),
  set: (v) => { if (!v && !revokeMutation.isPending.value) revokeTarget.value = null },
})

async function handleGenerate(
  payload: { name: string | null; scope: WorkspaceHostScopeInput },
  onCreated: (res: WorkspaceHostPairCodeCreatedView) => void,
) {
  const res = await createPairCodeMutation.mutateAsync(payload)
  onCreated(res)
}

async function handleSaveScope(deviceId: string, scope: WorkspaceHostScopeInput) {
  await updateScopeMutation.mutateAsync({ deviceId, scope })
  scopeTarget.value = null
}

function openRename(host: AdminWorkspaceHostView) {
  renameTarget.value = host
  renameDraft.value = host.name
}

async function handleSaveRename() {
  if (!renameTarget.value || !renameDraft.value.trim()) return
  await renameMutation.mutateAsync({ deviceId: renameTarget.value.id, name: renameDraft.value.trim() })
  renameTarget.value = null
}

async function confirmRevoke() {
  if (!revokeTarget.value || revokeMutation.isPending.value) return
  try {
    await revokeMutation.mutateAsync(revokeTarget.value.id)
    revokeTarget.value = null
  } catch {
    // Error toast is handled by useWorkspaceHosts.
  }
}

defineExpose({
  openCreate: () => {
    if (allowWorkspaceHosts.value) pairOpen.value = true
  },
})
</script>

<template>
  <section
    data-workspace-hosts-panel
    class="flex flex-col gap-4 rounded-2xl border bg-card p-4 shadow-soft sm:p-5"
    aria-labelledby="workspace-hosts-title"
  >
    <div class="flex flex-col gap-3 sm:flex-row sm:items-start sm:justify-between">
      <div class="flex min-w-0 items-start gap-3.5">
        <span class="grid size-11 shrink-0 place-items-center rounded-xl bg-secondary text-secondary-foreground" aria-hidden="true">
          <Server class="size-5" />
        </span>
        <div class="min-w-0 space-y-0.5">
          <h2 id="workspace-hosts-title" class="font-serif text-base font-semibold text-card-foreground">Workspace Hosts</h2>
          <p class="text-sm leading-snug text-muted-foreground">Headless build boxes and WSL hosts shared with scoped rooms and org agents.</p>
        </div>
      </div>

      <div class="flex flex-wrap items-center gap-2 sm:shrink-0">
        <div class="flex items-center gap-2">
          <Label :for="killSwitchId" class="text-xs text-muted-foreground">Allow workspace hosts</Label>
          <Button
            :id="killSwitchId"
            type="button"
            role="switch"
            :aria-checked="allowWorkspaceHosts"
            data-workspace-hosts-toggle
            size="sm"
            :variant="allowWorkspaceHosts ? 'secondary' : 'outline'"
            :disabled="killSwitchMutation.isPending.value || query.isPending.value"
            class="min-h-9 shrink-0 pointer-coarse:min-h-11"
            @click="killSwitchMutation.mutate(!allowWorkspaceHosts)"
          >
            {{ allowWorkspaceHosts ? 'On' : 'Off' }}
          </Button>
        </div>
        <Button
          type="button"
          size="sm"
          data-open-pair-workspace-host
          class="min-h-9 pointer-coarse:min-h-11"
          :disabled="!allowWorkspaceHosts"
          @click="pairOpen = true"
        >
          <Plus class="size-3.5" aria-hidden="true" />
          Pair workspace host
        </Button>
      </div>
    </div>

    <p v-if="loadError" data-workspace-hosts-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm font-medium text-destructive">
      {{ loadError }}
    </p>

    <div v-else-if="query.isPending.value" class="space-y-2" aria-busy="true" aria-label="Loading workspace hosts">
      <Skeleton class="h-16 w-full rounded-xl" />
    </div>

    <div v-else-if="!allowWorkspaceHosts" data-workspace-hosts-disabled class="rounded-xl border border-border bg-muted/40 px-4 py-3 text-sm text-muted-foreground">
      Workspace hosts are disabled for this organization. Shared rooms can only use Managed Sandbox until re-enabled.
    </div>

    <div v-else-if="hosts.length === 0" data-workspace-hosts-empty class="rounded-xl border border-dashed border-border bg-background/50 px-4 py-4 text-sm text-muted-foreground">
      <p class="font-medium text-foreground">No workspace hosts paired yet.</p>
      <p class="mt-1">
        Pair a headless Linux or WSL host with
        <code class="rounded bg-muted px-1.5 py-0.5 font-mono text-xs text-foreground">meshstead-node pair &lt;url&gt; &lt;code&gt; --profile workspace-host</code>.
      </p>
    </div>

    <ul v-else class="divide-y divide-border overflow-hidden rounded-xl border border-border bg-background/40" data-workspace-hosts-list>
      <WorkspaceHostRow
        v-for="host in hosts"
        :key="host.id"
        :host="host"
        :busy="pauseMutation.isPending.value"
        @scope="scopeTarget = $event"
        @toggle-pause="(h) => pauseMutation.mutate({ deviceId: h.id, paused: !h.paused })"
        @rename="openRename"
        @revoke="revokeTarget = $event"
      />
    </ul>

    <WorkspaceHostPairDialog v-model:open="pairOpen" :generating="createPairCodeMutation.isPending.value" :disabled="!allowWorkspaceHosts" @generate="handleGenerate" />
    <WorkspaceHostScopeDialog v-model:open="scopeOpen" :host="scopeTarget" :saving="updateScopeMutation.isPending.value" @save="handleSaveScope" />

    <Dialog v-model:open="renameOpen">
      <DialogContent class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-md">
        <DialogHeader>
          <DialogTitle>Rename workspace host</DialogTitle>
          <DialogDescription>Give this host a clear label for admins and shared-room trust pills.</DialogDescription>
        </DialogHeader>
        <div class="space-y-2 py-1">
          <Label :for="renameInputId">Host name</Label>
          <Input :id="renameInputId" v-model="renameDraft" autocorrect="off" autocapitalize="off" spellcheck="false" @keydown.enter.prevent="handleSaveRename" />
        </div>
        <DialogFooter>
          <Button type="button" variant="outline" class="pointer-coarse:min-h-11" @click="renameOpen = false">Cancel</Button>
          <Button type="button" class="pointer-coarse:min-h-11" :disabled="renameMutation.isPending.value || !renameDraft.trim()" @click="handleSaveRename">Save</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <ConfirmDialog
      v-model:open="revokeOpen"
      title="Revoke workspace host?"
      :description="revokeTarget ? `Revoking '${revokeTarget.name}' invalidates its token immediately and disconnects any bound shared rooms.` : ''"
      confirm-label="Revoke"
      confirming-label="Revoking…"
      confirm-test-id="confirm-revoke-workspace-host"
      variant="destructive"
      :busy="revokeMutation.isPending.value"
      @confirm="confirmRevoke"
    />
  </section>
</template>
