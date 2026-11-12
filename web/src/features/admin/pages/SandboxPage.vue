<script setup lang="ts">
import { Box, TriangleAlert } from '@lucide/vue'
import { useQuery } from '@tanstack/vue-query'
import { computed } from 'vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { cn } from '@/shared/lib/utils'
import { Skeleton } from '@/shared/ui/skeleton'
import { getSandbox, type SandboxView } from '../api'
import AdminPage from '../components/AdminPage.vue'

// The server's answer. When a refetch fails, the stale status stays and the error line above it says why.
const status = useQuery({ queryKey: keys.sandbox.status(), queryFn: getSandbox })
const view = computed(() => status.data.value)

const error = computed(() => (status.error.value ? (status.error.value instanceof ApiError ? status.error.value.message : 'It could not be loaded.') : null))

const line = (view: SandboxView) =>
  !view.configured
    ? "Not set up. Agents can't run commands or keep files until it is."
    : !view.reachable
      ? `Can't be reached: ${view.problem}`
      : view.imagePresent
        ? 'Connected.'
        : 'Connected, but the image agents run in is missing. Build it as the sandbox user (see the README).'

/** How the status reads at a glance: ready, needs attention, or not there at all. Presentation only. */
const tone = computed(() => {
  const view = status.data.value
  if (!view || !view.configured) return 'off'
  return view.reachable && view.imagePresent ? 'ok' : 'problem'
})
</script>

<template>
  <AdminPage title="Sandbox" description="Where agents run commands and keep files.">
    <!-- Outside the chain below, so a message can never hide the status next to it. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>
    <div v-if="status.isPending.value" class="flex items-center gap-3.5 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading the sandbox status">
      <Skeleton class="size-11 shrink-0 rounded-xl" />
      <Skeleton class="h-5 w-2/3" />
    </div>
    <div v-else-if="view" class="flex flex-col gap-3">
      <section class="flex items-start gap-3.5 rounded-2xl border bg-card p-4 shadow-soft sm:p-5" aria-label="Sandbox status">
        <span
          :class="cn(
            'grid size-11 shrink-0 place-items-center rounded-xl',
            tone === 'ok' && 'bg-primary/12 text-primary',
            tone === 'problem' && 'bg-destructive/10 text-destructive',
            tone === 'off' && 'bg-secondary text-secondary-foreground',
          )"
          aria-hidden="true"
        >
          <Box class="size-5" />
        </span>
        <p data-status class="min-w-0 flex-1 self-center text-[0.9375rem] leading-relaxed text-card-foreground">{{ line(view) }}</p>
      </section>
      <ul v-if="view.warnings.length" class="flex flex-col divide-y divide-notice-border/70 overflow-hidden rounded-2xl border border-notice-border bg-notice text-notice-foreground" aria-label="Warnings">
        <li v-for="(warning, i) in view.warnings" :key="i" class="flex items-start gap-3 px-4 py-3">
          <TriangleAlert class="mt-0.5 size-4 shrink-0 text-notice-strong" aria-hidden="true" />
          <p data-warning class="min-w-0 text-sm leading-snug">{{ warning }}</p>
        </li>
      </ul>
    </div>
  </AdminPage>
</template>
