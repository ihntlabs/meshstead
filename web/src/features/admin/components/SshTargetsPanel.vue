<script setup lang="ts">
import { Check, CheckCircle2, Copy, Loader2, Plus, Settings2, Terminal, Trash2, XCircle } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef, useId } from 'vue'
import { toast } from 'vue-sonner'
import type { WorkspaceHostScopeInput } from '@/features/admin/workspaceHostsApi'
import { ApiError } from '@/shared/api/client'
import {
  deleteAdminSshTarget,
  listAdminSshTargets,
  setAdminSshWorkspaces,
  testAdminSshTarget,
  updateAdminSshTargetScope,
  type AdminSshTargetView,
  type SshTargetTestView,
} from '@/shared/api/sshTargetsApi'
import SshTargetCreateDialog from '@/shared/components/SshTargetCreateDialog.vue'
import { keys } from '@/shared/query/keys'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
import WorkspaceHostScopeDialog from './WorkspaceHostScopeDialog.vue'

const qc = useQueryClient()
const killSwitchId = useId()
const { copy } = useClipboard()

const query = useQuery({ queryKey: keys.sshTargets.admin(), queryFn: listAdminSshTargets })
const allowSshWorkspaces = computed(() => query.data.value?.allowSshWorkspaces ?? true)
const targets = computed(() => query.data.value?.targets ?? [])
const loadError = computed(() => (query.error.value ? (query.error.value instanceof ApiError ? query.error.value.message : 'Could not load SSH targets.') : null))

const createOpen = shallowRef(false)
const copiedId = shallowRef<string | null>(null)
const testingId = shallowRef<string | null>(null)
const testResults = shallowRef<Record<string, SshTargetTestView>>({})
const scopeTarget = shallowRef<AdminSshTargetView | null>(null)
const scopeOpen = computed({
  get: () => Boolean(scopeTarget.value),
  set: (v) => { if (!v && !scopeMutation.isPending.value) scopeTarget.value = null },
})
const removeTarget = shallowRef<AdminSshTargetView | null>(null)
const removeOpen = computed({
  get: () => Boolean(removeTarget.value),
  set: (v) => { if (!v && !removeMutation.isPending.value) removeTarget.value = null },
})

function invalidate() {
  void qc.invalidateQueries({ queryKey: keys.sshTargets.root() })
  void qc.invalidateQueries({ queryKey: keys.rooms.root() })
  void qc.invalidateQueries({ queryKey: keys.adminOrg.root() })
}

const killSwitchMutation = useMutation({
  mutationFn: (enabled: boolean) => setAdminSshWorkspaces(enabled),
  onSuccess: (res) => {
    invalidate()
    toast.success(res.allowSshWorkspaces ? 'SSH workspaces enabled for this organization.' : 'SSH workspaces disabled.')
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not update SSH workspaces setting.'),
})

const scopeMutation = useMutation({
  mutationFn: ({ id, scope }: { id: string; scope: WorkspaceHostScopeInput }) => updateAdminSshTargetScope(id, scope),
  onSuccess: () => {
    invalidate()
    scopeTarget.value = null
    toast.success('SSH target scope updated.')
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not update SSH target scope.'),
})

const removeMutation = useMutation({
  mutationFn: (id: string) => deleteAdminSshTarget(id),
  onSuccess: () => {
    invalidate()
    removeTarget.value = null
    toast.success('SSH target removed.')
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not remove SSH target.'),
})

function scopeSummary(t: AdminSshTargetView): string {
  const s = t.scope
  const rooms = s.roomScope === 'AllOrgRooms' ? 'All org rooms' : `Selected rooms (${s.allowedRoomIds.length})`
  const parts = [rooms, s.allowSubagents ? 'Subagents allowed' : 'Subagents off']
  if (s.allowScheduledJobs) parts.push('Jobs allowed')
  return parts.join(' · ')
}

async function copyPublicKey(t: AdminSshTargetView) {
  await copy(t.publicKeyLine)
  copiedId.value = t.id
  toast.success('Public key copied.')
}

async function runTest(t: AdminSshTargetView) {
  testingId.value = t.id
  try {
    const res = await testAdminSshTarget(t.id)
    testResults.value = { ...testResults.value, [t.id]: res }
    invalidate()
  } catch (e) {
    testResults.value = {
      ...testResults.value,
      [t.id]: { ok: false, message: e instanceof ApiError ? e.message : 'Connection test failed.', verifiedAt: null },
    }
  } finally {
    testingId.value = null
  }
}

defineExpose({
  openCreate: () => {
    if (allowSshWorkspaces.value) createOpen.value = true
  },
})
</script>

<template>
  <section data-ssh-targets-panel class="flex flex-col gap-4 rounded-2xl border bg-card p-4 shadow-soft sm:p-5" aria-labelledby="ssh-targets-title">
    <div class="flex flex-col gap-3 sm:flex-row sm:items-start sm:justify-between">
      <div class="flex min-w-0 items-start gap-3.5">
        <span class="grid size-11 shrink-0 place-items-center rounded-xl bg-secondary text-secondary-foreground" aria-hidden="true">
          <Terminal class="size-5" />
        </span>
        <div class="min-w-0 space-y-0.5">
          <h2 id="ssh-targets-title" class="font-serif text-base font-semibold text-card-foreground">SSH Servers</h2>
          <p class="text-sm leading-snug text-muted-foreground">Agentless remote VMs, LXCs, or servers over OpenSSH with pinned host keys.</p>
        </div>
      </div>

      <div class="flex flex-wrap items-center gap-2 sm:shrink-0">
        <div class="flex items-center gap-2">
          <Label :for="killSwitchId" class="text-xs text-muted-foreground">Allow SSH workspaces</Label>
          <Button
            :id="killSwitchId"
            type="button"
            role="switch"
            :aria-checked="allowSshWorkspaces"
            data-ssh-workspaces-toggle
            size="sm"
            :variant="allowSshWorkspaces ? 'secondary' : 'outline'"
            :disabled="killSwitchMutation.isPending.value || query.isPending.value"
            class="min-h-9 shrink-0 pointer-coarse:min-h-11"
            @click="killSwitchMutation.mutate(!allowSshWorkspaces)"
          >
            {{ allowSshWorkspaces ? 'On' : 'Off' }}
          </Button>
        </div>
        <Button type="button" size="sm" data-open-add-ssh-target class="min-h-9 pointer-coarse:min-h-11" :disabled="!allowSshWorkspaces" @click="createOpen = true">
          <Plus class="size-3.5" aria-hidden="true" />
          Add SSH target
        </Button>
      </div>
    </div>

    <p v-if="loadError" data-ssh-targets-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm font-medium text-destructive">{{ loadError }}</p>
    <div v-else-if="query.isPending.value" class="space-y-2" aria-busy="true" aria-label="Loading SSH targets">
      <Skeleton class="h-16 w-full rounded-xl" />
    </div>
    <div v-else-if="!allowSshWorkspaces" data-ssh-targets-disabled class="rounded-xl border border-border bg-muted/40 px-4 py-3 text-sm text-muted-foreground">
      SSH workspaces are disabled for this organization. Shared and personal rooms cannot bind SSH targets until re-enabled.
    </div>
    <div v-else-if="targets.length === 0" data-ssh-targets-empty class="rounded-xl border border-dashed border-border bg-background/50 px-4 py-4 text-sm text-muted-foreground">
      <p class="font-medium text-foreground">No SSH targets configured yet.</p>
      <p class="mt-1">Add a remote Linux server to let scoped shared rooms run commands over SSH without installing <code class="font-mono text-xs text-foreground">meshstead-node</code>.</p>
    </div>

    <ul v-else data-ssh-targets-list class="divide-y divide-border overflow-hidden rounded-xl border border-border bg-background/40">
      <li v-for="t in targets" :key="t.id" :data-ssh-target-row="t.id" class="flex flex-col gap-3 p-3.5 sm:flex-row sm:items-start sm:justify-between">
        <div class="min-w-0 flex-1 space-y-1.5">
          <div class="flex flex-wrap items-center gap-1.5">
            <span class="truncate text-sm font-semibold text-foreground">{{ t.name }}</span>
            <Badge
              variant="outline"
              :data-ssh-verified-badge="t.lastVerifiedAt ? 'verified' : 'unverified'"
              :class="['text-[0.6875rem]', t.lastVerifiedAt ? 'border-status-success/40 bg-status-success/15 text-status-success' : 'border-status-warning/40 bg-status-warning/10 text-status-warning']"
            >
              {{ t.lastVerifiedAt ? 'Verified' : 'Unverified' }}
            </Badge>
            <Badge variant="secondary" class="font-mono text-[0.6875rem]">{{ t.pinnedHostKeyFingerprint }}</Badge>
          </div>
          <p class="font-mono text-xs break-words text-muted-foreground">{{ t.username }}@{{ t.host }}:{{ t.port }} · {{ t.rootPath }}</p>
          <p data-ssh-scope-summary class="text-xs text-muted-foreground">{{ scopeSummary(t) }}</p>
          <p
            v-if="testResults[t.id]"
            role="status"
            :class="['flex items-center gap-1.5 text-xs font-medium', testResults[t.id]!.ok ? 'text-status-success' : 'text-destructive']"
          >
            <CheckCircle2 v-if="testResults[t.id]!.ok" class="size-3.5 shrink-0" aria-hidden="true" />
            <XCircle v-else class="size-3.5 shrink-0" aria-hidden="true" />
            <span class="break-words">{{ testResults[t.id]!.message }}</span>
          </p>
        </div>

        <div class="flex flex-wrap items-center gap-1.5 sm:shrink-0">
          <Button type="button" size="sm" variant="outline" :data-ssh-copy-key-btn="t.id" class="pointer-coarse:min-h-11" @click="copyPublicKey(t)">
            <Check v-if="copiedId === t.id" class="size-3.5 text-status-success" aria-hidden="true" />
            <Copy v-else class="size-3.5" aria-hidden="true" />
            Copy public key
          </Button>
          <Button type="button" size="sm" variant="outline" :data-ssh-scope-btn="t.id" class="pointer-coarse:min-h-11" @click="scopeTarget = t">
            <Settings2 class="size-3.5" aria-hidden="true" />
            Scope
          </Button>
          <Button type="button" size="sm" variant="outline" :data-ssh-test-btn="t.id" class="pointer-coarse:min-h-11" :disabled="testingId === t.id" @click="runTest(t)">
            <Loader2 v-if="testingId === t.id" class="size-3.5 animate-spin" aria-hidden="true" />
            Test
          </Button>
          <Button type="button" size="sm" variant="outline" :data-ssh-remove-btn="t.id" class="text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11" @click="removeTarget = t">
            <Trash2 class="size-3.5" aria-hidden="true" />
            Remove
          </Button>
        </div>
      </li>
    </ul>

    <SshTargetCreateDialog v-model:open="createOpen" mode="admin" @saved="invalidate" @tested="invalidate" />
    <WorkspaceHostScopeDialog
      v-model:open="scopeOpen"
      :host="scopeTarget"
      :saving="scopeMutation.isPending.value"
      description="Control which shared rooms, boards, scheduled jobs, and subagents may connect to this SSH target."
      @save="(id, scope) => scopeMutation.mutate({ id, scope })"
    />
    <ConfirmDialog
      v-model:open="removeOpen"
      title="Remove SSH target?"
      :description="removeTarget ? `Removing '${removeTarget.name}' deletes its sealed SSH key immediately and disconnects any bound shared rooms. Remote files at ${removeTarget.rootPath} are never deleted.` : ''"
      confirm-label="Remove"
      confirming-label="Removing…"
      confirm-test-id="confirm-remove-ssh-target"
      variant="destructive"
      :busy="removeMutation.isPending.value"
      @confirm="removeTarget && removeMutation.mutate(removeTarget.id)"
    />
  </section>
</template>
