<script setup lang="ts">
import { ShieldCheck } from '@lucide/vue'
import { onMounted, ref } from 'vue'
import AppShell from '@/app/AppShell.vue'
import { ApiError } from '@/shared/api/client'
import { Button } from '@/shared/ui/button'
import { Skeleton } from '@/shared/ui/skeleton'
import { listStandingApprovals, revokeStandingApproval, type MyStandingApprovals } from '../api'

const data = ref<MyStandingApprovals>({ active: [], takenBack: [] })
const loaded = ref(false)
const error = ref<string | null>(null)

async function load() {
  try {
    data.value = await listStandingApprovals()
  } finally {
    loaded.value = true
  }
}

onMounted(load)

const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')

async function revoke(id: string) {
  error.value = null
  try {
    await revokeStandingApproval(id)
    await load()
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : 'It could not be stopped.'
  }
}
</script>

<template>
  <AppShell>
    <div class="min-h-0 flex-1 overflow-y-auto">
      <div class="page-in mx-auto flex w-full max-w-3xl flex-col gap-7 px-4 pt-[max(1rem,env(safe-area-inset-top))] pb-10 sm:px-8 lg:pt-10">
        <header class="flex flex-col gap-1.5">
          <h1 class="font-serif text-[2rem] leading-[1.15] font-semibold tracking-[-0.015em]">Always allowed</h1>
          <p class="max-w-prose text-[1.0625rem] leading-relaxed text-muted-foreground">Things you told your agents they may do without asking. They apply only when you are the one asking.</p>
        </header>

        <div v-if="!loaded" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading your standing approvals">
          <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
        </div>

        <template v-else>
          <div v-if="!data.active.length" class="flex items-center gap-3.5 rounded-2xl border bg-card p-4 shadow-soft sm:p-5">
            <span class="grid size-11 shrink-0 place-items-center rounded-xl bg-secondary text-secondary-foreground" aria-hidden="true">
              <ShieldCheck class="size-5" />
            </span>
            <p data-empty class="min-w-0 flex-1 self-center text-[0.9375rem] leading-relaxed text-card-foreground">Nothing is always allowed.</p>
          </div>

          <ul v-else class="flex flex-col gap-3">
            <li v-for="rule in data.active" :key="rule.id" data-rule class="flex items-center justify-between gap-3 rounded-2xl border bg-card p-4 shadow-soft">
              <div class="min-w-0">
                <p class="text-[0.9375rem] font-semibold text-foreground">{{ rule.label }}</p>
                <p class="text-sm text-muted-foreground">{{ rule.tool }} · {{ rule.where }} · since {{ date(rule.createdAt) }}</p>
              </div>
              <Button variant="outline" size="sm" class="min-h-9 shrink-0 pointer-coarse:min-h-11" data-revoke @click="revoke(rule.id)">Stop allowing</Button>
            </li>
          </ul>

          <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
            {{ error }}
          </p>

          <section v-if="data.takenBack.length" class="flex flex-col gap-3">
            <h2 class="font-serif text-lg font-semibold tracking-[-0.01em]">Taken back by an admin</h2>
            <ul class="flex flex-col gap-3">
              <li v-for="rule in data.takenBack" :key="rule.id" data-taken-back class="rounded-2xl border bg-card p-4 shadow-soft">
                <p class="text-[0.9375rem] font-semibold text-foreground">{{ rule.label }}</p>
                <p class="text-sm text-muted-foreground">{{ rule.revokedByName }} took this back on {{ rule.revokedAt ? date(rule.revokedAt) : '' }}</p>
              </li>
            </ul>
          </section>
        </template>
      </div>
    </div>
  </AppShell>
</template>
