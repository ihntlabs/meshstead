<script setup lang="ts">
import { Trash2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { listWorkspaceEgressGrants, revokeWorkspaceEgressGrant, type WorkspaceEgressGrant } from '../api'

const props = defineProps<{
  showWhenEmpty?: boolean
}>()

const queryClient = useQueryClient()
const query = useQuery({
  queryKey: keys.sandbox.grants(),
  queryFn: listWorkspaceEgressGrants,
})

const grants = computed(() => query.data.value ?? [])
const visible = computed(() => grants.value.length > 0 || Boolean(props.showWhenEmpty))

const revoking = ref<WorkspaceEgressGrant | null>(null)
const revokeOpen = computed({
  get: () => revoking.value !== null,
  set: (open: boolean) => { if (!open) revoking.value = null },
})

const revoke = useMutation({
  mutationFn: (grantId: string) => revokeWorkspaceEgressGrant(grantId),
  onSuccess: () => {
    toast.success('Workspace host grant revoked. Active connections were closed.')
    revoking.value = null
    return queryClient.invalidateQueries({ queryKey: keys.sandbox.grants() })
  },
  onError: () => {
    toast.error('Could not revoke workspace host grant.')
  },
})

const formatExpiry = (grant: WorkspaceEgressGrant) =>
  grant.expiresAt
    ? `Expires ${new Date(grant.expiresAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}`
    : 'Workspace persistent'
</script>

<template>
  <div v-if="visible" data-workspace-egress-grants class="flex flex-col gap-2 rounded-xl border bg-background/60 p-3.5">
    <div class="flex items-center justify-between gap-2">
      <p class="text-sm font-semibold text-card-foreground">Active workspace host grants</p>
      <span class="text-xs text-muted-foreground">{{ grants.length }} active</span>
    </div>
    <p v-if="!grants.length" class="text-xs text-muted-foreground">
      No temporary or per-workspace exceptions granted yet.
    </p>
    <ul v-else class="flex flex-col gap-2">
      <li
        v-for="g in grants"
        :key="g.id"
        :data-workspace-grant="g.hostPattern"
        class="flex flex-wrap items-center justify-between gap-2 rounded-lg border bg-card px-3 py-2 text-xs"
      >
        <div class="flex min-w-0 flex-wrap items-center gap-2">
          <code class="font-mono font-semibold text-card-foreground">{{ g.hostPattern }}</code>
          <Badge variant="outline">{{ g.scope === 'temporary' ? '15m' : 'Workspace' }}</Badge>
          <span class="text-muted-foreground">{{ formatExpiry(g) }} · by {{ g.grantedByName }}</span>
        </div>
        <Button
          type="button"
          size="sm"
          variant="ghost"
          :data-revoke-grant="g.id"
          class="text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11"
          :disabled="revoke.isPending.value"
          @click="revoking = g"
        >
          <Trash2 class="size-3.5" />
          <span>Revoke</span>
        </Button>
      </li>
    </ul>

    <ConfirmDialog
      v-model:open="revokeOpen"
      :title="`Revoke access to '${revoking?.hostPattern ?? ''}'?`"
      description="This workspace will no longer be able to reach this host unless allowed by the org allow-list."
      confirm-label="Revoke grant"
      confirming-label="Revoking…"
      confirm-test-id="confirm-revoke-grant"
      variant="destructive"
      :busy="revoke.isPending.value"
      @confirm="revoking && revoke.mutate(revoking.id)"
    />
  </div>
</template>
