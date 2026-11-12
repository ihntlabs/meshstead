<script setup lang="ts">
import { ShieldCheck } from '@lucide/vue'
import { onMounted, ref } from 'vue'
import { ApiError } from '@/shared/api/client'
import { Button } from '@/shared/ui/button'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import { listAllStandingApprovals, takeBackStandingApproval, type AdminStandingApproval } from '../api'
import AdminPage from '../components/AdminPage.vue'

const rows = ref<AdminStandingApproval[]>([])
const loaded = ref(false)
const error = ref<string | null>(null)

async function load() {
  try {
    rows.value = await listAllStandingApprovals()
  } finally {
    loaded.value = true
  }
}

onMounted(load)

const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')

async function takeBack(id: string) {
  error.value = null
  try {
    await takeBackStandingApproval(id)
    await load()
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : 'It could not be taken back.'
  }
}
</script>

<template>
  <AdminPage title="Always allowed" description="What people have told their agents they may do without asking. You can take any of these back; the person is told.">
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>
    <div v-if="!loaded" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading standing approvals">
      <Skeleton v-for="n in 5" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>
    <Empty v-else-if="!rows.length" class="rounded-2xl border border-solid bg-card py-12 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><ShieldCheck class="size-5" /></EmptyMedia>
        <EmptyTitle data-empty class="font-serif text-lg font-semibold text-foreground">Nobody has allowed anything always.</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">When someone tells an agent it may do something without asking, it shows here.</EmptyDescription>
      </EmptyHeader>
    </Empty>
    <!-- Wide tables scroll sideways inside the card on a phone, rather than squeezing. -->
    <div v-else class="overflow-x-auto rounded-2xl border bg-card shadow-soft" tabindex="0" role="region" aria-label="Standing approvals">
      <table class="w-full min-w-[38rem] border-collapse text-sm">
        <thead>
          <tr class="border-b bg-muted/60 text-left text-muted-foreground">
            <th scope="col" class="px-4 py-2.5 font-semibold">Person</th>
            <th scope="col" class="px-4 py-2.5 font-semibold">Allows</th>
            <th scope="col" class="px-4 py-2.5 font-semibold">Where</th>
            <th scope="col" class="px-4 py-2.5 font-semibold">Since</th>
            <th scope="col" class="px-4 py-2.5 text-right font-semibold">Take back</th>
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
              <Button variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" data-revoke @click="takeBack(row.id)">Take back</Button>
            </td>
          </tr>
        </tbody>
      </table>
    </div>
  </AdminPage>
</template>
