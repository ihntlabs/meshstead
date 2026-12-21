<script setup lang="ts">
import { Check, CheckCircle2, Copy, Loader2, Plus, ShieldAlert, Terminal, Trash2, XCircle } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import {
  deletePersonalSshTarget,
  listPersonalSshTargets,
  testPersonalSshTarget,
  type PersonalSshTargetView,
  type SshTargetTestView,
} from '@/shared/api/sshTargetsApi'
import SshTargetCreateDialog from '@/shared/components/SshTargetCreateDialog.vue'
import { keys } from '@/shared/query/keys'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'

const qc = useQueryClient()
const { copy } = useClipboard()

const query = useQuery({ queryKey: keys.sshTargets.personal(), queryFn: listPersonalSshTargets })
const allowSsh = computed(() => (query.data.value?.allowSshWorkspaces ?? true) && (query.data.value?.allowPersonalSshWorkspaces ?? true))
const targets = computed(() => query.data.value?.targets ?? [])
const loadError = computed(() => (query.error.value ? (query.error.value instanceof ApiError ? query.error.value.message : 'Could not load personal SSH targets.') : null))

const createOpen = shallowRef(false)
const copiedId = shallowRef<string | null>(null)
const testingId = shallowRef<string | null>(null)
const testResults = shallowRef<Record<string, SshTargetTestView>>({})
const removeTarget = shallowRef<PersonalSshTargetView | null>(null)
const removeOpen = computed({
  get: () => Boolean(removeTarget.value),
  set: (v) => { if (!v && !removeMutation.isPending.value) removeTarget.value = null },
})

function invalidate() {
  void qc.invalidateQueries({ queryKey: keys.sshTargets.root() })
  void qc.invalidateQueries({ queryKey: keys.rooms.root() })
}

const removeMutation = useMutation({
  mutationFn: (id: string) => deletePersonalSshTarget(id),
  onSuccess: () => {
    invalidate()
    removeTarget.value = null
    toast.success('Personal SSH target removed.')
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not remove personal SSH target.'),
})

async function copyPublicKey(t: PersonalSshTargetView) {
  await copy(t.publicKeyLine)
  copiedId.value = t.id
  toast.success('Public key copied.')
}

async function runTest(t: PersonalSshTargetView) {
  testingId.value = t.id
  try {
    const res = await testPersonalSshTarget(t.id)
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
    if (allowSsh.value) createOpen.value = true
  },
})
</script>

<template>
  <Card data-personal-ssh-targets-panel>
    <CardHeader class="flex flex-row flex-wrap items-center justify-between gap-2">
      <div class="space-y-1">
        <CardTitle>Personal SSH servers</CardTitle>
        <CardDescription>
          Agentless remote Linux or macOS servers over OpenSSH for private 1-on-1 workspaces.
        </CardDescription>
      </div>
      <Button
        type="button"
        size="sm"
        data-open-add-personal-ssh-target
        class="shrink-0 pointer-coarse:min-h-11"
        :disabled="!allowSsh"
        @click="createOpen = true"
      >
        <Plus class="size-3.5" aria-hidden="true" />
        Add SSH target
      </Button>
    </CardHeader>

    <CardContent class="space-y-3">
      <p v-if="loadError" data-personal-ssh-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm font-medium text-destructive">
        {{ loadError }}
      </p>

      <div
        v-if="!query.isPending.value && !allowSsh"
        data-personal-ssh-disabled-banner
        role="status"
        class="flex items-start gap-3 rounded-xl border border-notice-border bg-notice px-3.5 py-2.5 text-sm text-notice-foreground"
      >
        <ShieldAlert class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
        <p>Personal SSH workspaces are currently disabled by your organization administrator.</p>
      </div>

      <div v-if="query.isPending.value" class="space-y-2" aria-busy="true" aria-label="Loading personal SSH targets">
        <Skeleton class="h-16 w-full rounded-xl" />
      </div>

      <Empty v-else-if="targets.length === 0" data-personal-ssh-empty>
        <EmptyHeader>
          <EmptyMedia variant="icon"><Terminal /></EmptyMedia>
          <EmptyTitle>No SSH targets yet</EmptyTitle>
          <EmptyDescription>
            Add a server you control to run commands over SSH inside private 1-on-1 chats without installing <code class="font-mono text-xs">meshstead-node</code>.
          </EmptyDescription>
        </EmptyHeader>
      </Empty>

      <ul v-else data-personal-ssh-list class="divide-y divide-border rounded-xl border bg-card">
        <li v-for="t in targets" :key="t.id" :data-personal-ssh-row="t.id" class="flex flex-col gap-3 p-4 sm:flex-row sm:items-start sm:justify-between">
          <div class="min-w-0 flex-1 space-y-1.5">
            <div class="flex flex-wrap items-center gap-1.5">
              <span class="truncate text-sm font-semibold text-foreground">{{ t.name }}</span>
              <Badge
                variant="outline"
                :data-personal-ssh-verified="t.lastVerifiedAt ? 'verified' : 'unverified'"
                :class="['text-[0.6875rem]', t.lastVerifiedAt ? 'border-status-success/40 bg-status-success/15 text-status-success' : 'border-status-warning/40 bg-status-warning/10 text-status-warning']"
              >
                {{ t.lastVerifiedAt ? 'Verified' : 'Unverified' }}
              </Badge>
              <Badge variant="secondary" class="font-mono text-[0.6875rem]">{{ t.pinnedHostKeyFingerprint }}</Badge>
            </div>
            <p class="font-mono text-xs break-words text-muted-foreground">{{ t.username }}@{{ t.host }}:{{ t.port }} · {{ t.rootPath }}</p>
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
            <Button type="button" size="sm" variant="outline" :data-personal-ssh-copy-btn="t.id" class="pointer-coarse:min-h-11" @click="copyPublicKey(t)">
              <Check v-if="copiedId === t.id" class="size-3.5 text-status-success" aria-hidden="true" />
              <Copy v-else class="size-3.5" aria-hidden="true" />
              Copy public key
            </Button>
            <Button type="button" size="sm" variant="outline" :data-personal-ssh-test-btn="t.id" class="pointer-coarse:min-h-11" :disabled="testingId === t.id || !allowSsh" @click="runTest(t)">
              <Loader2 v-if="testingId === t.id" class="size-3.5 animate-spin" aria-hidden="true" />
              Test
            </Button>
            <Button type="button" size="sm" variant="outline" :data-personal-ssh-remove-btn="t.id" class="text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11" @click="removeTarget = t">
              <Trash2 class="size-3.5" aria-hidden="true" />
              Remove
            </Button>
          </div>
        </li>
      </ul>
    </CardContent>

    <SshTargetCreateDialog v-model:open="createOpen" mode="personal" @saved="invalidate" @tested="invalidate" />
    <ConfirmDialog
      v-model:open="removeOpen"
      title="Remove personal SSH target?"
      :description="removeTarget ? `Removing '${removeTarget.name}' deletes its sealed SSH key immediately and unbinds any private chats using it. Remote files at ${removeTarget.rootPath} are never deleted.` : ''"
      confirm-label="Remove"
      confirming-label="Removing…"
      confirm-test-id="confirm-remove-personal-ssh-target"
      variant="destructive"
      :busy="removeMutation.isPending.value"
      @confirm="removeTarget && removeMutation.mutate(removeTarget.id)"
    />
  </Card>
</template>
