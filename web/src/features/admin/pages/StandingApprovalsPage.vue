<script setup lang="ts">
import { ShieldCheck } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed } from 'vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import { listAllStandingApprovals, takeBackStandingApproval } from '../api'
import AdminPage from '../components/AdminPage.vue'

const queryClient = useQueryClient()

// The server's answer. When a refetch fails, the stale list stays and the error line above it says why.
const list = useQuery({ queryKey: keys.standingApprovals.all(), queryFn: listAllStandingApprovals })
const rows = computed(() => list.data.value)

// Taking a rule back changes what the owner's page shows too, so the whole group is refetched.
const takeBack = useMutation({
  mutationFn: takeBackStandingApproval,
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.standingApprovals.root() }),
})

const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')

const error = computed(() => {
  if (takeBack.error.value) return takeBack.error.value instanceof ApiError ? takeBack.error.value.message : 'Could not revoke approval.'
  if (list.error.value) return list.error.value instanceof ApiError ? list.error.value.message : 'Could not load standing approvals.'
  return null
})
</script>

<template>
  <AdminPage title="Standing approvals" description="Actions members have allowed their agents to run without asking. Revoking a rule does not notify the owner; it moves to their revoked list under Jobs & Safety → Approvals and prompts again on next use.">
    <!-- Outside the chain below, so a message can never hide the table or the empty state next to it. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>
    <div v-if="list.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading standing approvals">
      <Skeleton v-for="n in 5" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>
    <Empty v-else-if="rows && !rows.length" class="rounded-2xl border border-solid bg-card py-12 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><ShieldCheck class="size-5" /></EmptyMedia>
        <EmptyTitle data-empty class="font-serif text-lg font-semibold text-foreground">No standing approvals</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">Standing approvals granted by members appear here.</EmptyDescription>
      </EmptyHeader>
    </Empty>
    <!-- Wide tables scroll sideways inside the card on a phone, rather than squeezing. -->
    <div v-else-if="rows" class="overflow-x-auto rounded-2xl border bg-card shadow-soft" tabindex="0" role="region" aria-label="Standing approvals">
      <table class="w-full min-w-[38rem] border-collapse text-sm">
        <thead>
          <tr class="border-b bg-muted/60 text-left text-muted-foreground">
            <th scope="col" class="px-4 py-2.5 font-semibold">Member</th>
            <th scope="col" class="px-4 py-2.5 font-semibold">Allows</th>
            <th scope="col" class="px-4 py-2.5 font-semibold">Scope</th>
            <th scope="col" class="px-4 py-2.5 font-semibold">Granted</th>
            <th scope="col" class="px-4 py-2.5 text-right font-semibold">Action</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="row in rows" :key="row.id" data-rule class="border-b transition-colors hover:bg-muted/40">
            <td class="px-4 py-2.5 font-semibold whitespace-nowrap">{{ row.ownerName }}</td>
            <td class="px-4 py-2.5 text-card-foreground">
              <template v-if="row.label">{{ row.label }}</template>
              <span v-else data-hidden class="text-muted-foreground italic">Hidden</span>
            </td>
            <td class="px-4 py-2.5 text-muted-foreground whitespace-nowrap">{{ row.tool }} · {{ row.where }}</td>
            <td class="px-4 py-2.5 whitespace-nowrap">{{ date(row.createdAt) }}</td>
            <td class="px-4 py-2.5 text-right">
              <Button
                variant="outline"
                size="sm"
                class="min-h-9 pointer-coarse:min-h-11"
                data-revoke
                :disabled="takeBack.isPending.value"
                @click="takeBack.mutate(row.id)"
              >
                {{ takeBack.isPending.value && takeBack.variables.value === row.id ? 'Revoking…' : 'Revoke' }}
              </Button>
            </td>
          </tr>
        </tbody>
      </table>
    </div>
  </AdminPage>
</template>
