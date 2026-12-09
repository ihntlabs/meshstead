<script setup lang="ts">
import { ShieldCheck } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Skeleton } from '@/shared/ui/skeleton'
import { listStandingApprovals, revokeStandingApproval } from '../api'

const queryClient = useQueryClient()

// The server's answer. When a refetch fails, the stale list stays and the error line above it says why.
const rules = useQuery({ queryKey: keys.standingApprovals.mine(), queryFn: listStandingApprovals })
const data = computed(() => rules.data.value)

const confirmingRevokeRule = shallowRef<{ id: string; label: string } | null>(null)

// Stopping a rule changes what both this page and the admin list show, so the whole group is refetched.
const stop = useMutation({
  mutationFn: revokeStandingApproval,
  onSuccess: () => {
    confirmingRevokeRule.value = null
    toast.success('Standing approval revoked.')
    return queryClient.invalidateQueries({ queryKey: keys.standingApprovals.root() })
  },
  onError: (e) => {
    toast.error(e instanceof ApiError ? e.message : 'Could not revoke approval.')
  },
})

const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')

const error = computed(() => {
  if (stop.error.value) return stop.error.value instanceof ApiError ? stop.error.value.message : 'Could not revoke approval.'
  if (rules.error.value) return rules.error.value instanceof ApiError ? rules.error.value.message : 'Could not load standing approvals.'
  return null
})
</script>

<template>
  <AdminPage
    title="Standing approvals"
    description="Actions you have allowed agents to run without asking. These rules apply only to your own requests."
  >
    <!-- Outside the chain below, so a message can never hide the list or the empty state next to it. -->
        <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
          {{ error }}
        </p>

        <div v-if="rules.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading your standing approvals">
          <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
        </div>

        <template v-else>
          <div v-if="data && !data.active.length" class="flex items-center gap-3.5 rounded-2xl border bg-card p-4 shadow-soft sm:p-5">
            <span class="grid size-11 shrink-0 place-items-center rounded-xl bg-secondary text-secondary-foreground" aria-hidden="true">
              <ShieldCheck class="size-5" />
            </span>
            <p data-empty class="min-w-0 flex-1 self-center text-[0.9375rem] leading-relaxed text-card-foreground">No standing approvals.</p>
          </div>

          <ul v-else-if="data" class="flex flex-col gap-3">
            <li v-for="rule in data.active" :key="rule.id" data-rule class="flex items-center justify-between gap-3 rounded-2xl border bg-card p-4 shadow-soft">
              <div class="min-w-0">
                <p class="text-[0.9375rem] font-semibold text-foreground">{{ rule.label }}</p>
                <p class="text-sm text-muted-foreground">{{ rule.tool }} · {{ rule.where }} · since {{ date(rule.createdAt) }}</p>
              </div>
              <Button variant="outline" size="sm" class="min-h-9 shrink-0 pointer-coarse:min-h-11" data-revoke :disabled="stop.isPending.value" @click="confirmingRevokeRule = { id: rule.id, label: rule.label }">Revoke</Button>
            </li>
          </ul>

          <section v-if="data?.takenBack.length" class="flex flex-col gap-3">
            <h2 class="font-serif text-lg font-semibold tracking-[-0.01em]">Revoked by an admin</h2>
            <ul class="flex flex-col gap-3">
              <li v-for="rule in data.takenBack" :key="rule.id" data-taken-back class="rounded-2xl border bg-card p-4 shadow-soft">
                <p class="text-[0.9375rem] font-semibold text-foreground">{{ rule.label }}</p>
                <p class="text-sm text-muted-foreground">Revoked by {{ rule.revokedByName }} on {{ rule.revokedAt ? date(rule.revokedAt) : '' }}</p>
              </li>
            </ul>
          </section>
        </template>

    <ConfirmDialog
      :open="confirmingRevokeRule !== null"
      :title="`Revoke ${confirmingRevokeRule?.label ?? 'standing approval'}?`"
      description="Agents will ask for your approval again before running this action."
      confirm-label="Revoke approval"
      confirming-label="Revoking…"
      confirm-test-id="confirm-revoke-approval"
      :busy="stop.isPending.value"
      @update:open="(open) => { if (!open) confirmingRevokeRule = null }"
      @confirm="confirmingRevokeRule && stop.mutate(confirmingRevokeRule.id)"
    />
  </AdminPage>
</template>
