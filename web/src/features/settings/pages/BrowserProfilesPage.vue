<script setup lang="ts">
import { AlertCircle, Clock, Globe, Trash2, User } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { formatTimeAgo } from '@vueuse/core'
import { computed, shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Alert, AlertDescription, AlertTitle } from '@/shared/ui/alert'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import { listBrowserProfiles, wipeBrowserProfile, type BrowserProfileView } from '../browserProfilesApi'

const MAX_VISIBLE_DOMAINS = 4

const queryClient = useQueryClient()
const query = useQuery({
  queryKey: keys.browserProfiles.all(),
  queryFn: listBrowserProfiles,
})

const profiles = computed(() => query.data.value ?? [])
const loadError = computed(() => {
  const e = query.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Your browser profiles could not be loaded.'
})

const wipingTarget = shallowRef<BrowserProfileView | null>(null)
const confirmOpen = computed({
  get: () => wipingTarget.value !== null,
  set: (open: boolean) => {
    if (!open) wipingTarget.value = null
  },
})

const wipe = useMutation({
  mutationFn: (id: string) => wipeBrowserProfile(id),
  onSuccess: async () => {
    wipingTarget.value = null
    toast.success('Browser profile wiped.')
    await queryClient.invalidateQueries({ queryKey: keys.browserProfiles.root() })
  },
  onError: (err) => {
    toast.error(err instanceof ApiError ? err.message : 'Could not wipe browser profile.')
  },
})

function scopeKindLabel(p: BrowserProfileView): string {
  return p.scopeKind === 'Job' ? 'Scheduled job' : 'Personal'
}

function scopeTargetName(p: BrowserProfileView): string {
  if (p.scopeKind === 'Job') return p.jobName || p.jobId || 'Unnamed job'
  return p.agentName || p.agentId || 'Agent'
}

function plural(count: number, singular: string, pluralForm = `${singular}s`): string {
  return `${count} ${count === 1 ? singular : pluralForm}`
}

function updatedLabel(iso: string): string {
  const d = new Date(iso)
  if (Number.isNaN(d.getTime())) return iso
  return formatTimeAgo(d)
}

function visibleDomains(domains: string[]): string[] {
  return domains.slice(0, MAX_VISIBLE_DOMAINS)
}

function extraDomainCount(domains: string[]): number {
  return Math.max(0, domains.length - MAX_VISIBLE_DOMAINS)
}

const confirmDescription = computed(() => {
  const target = wipingTarget.value
  if (!target) return ''
  const who = `${scopeKindLabel(target)} · ${scopeTargetName(target)}`
  const hostSuffix = target.domains.length
    ? ` for ${target.domains.slice(0, 3).join(', ')}${target.domains.length > 3 ? ` and ${target.domains.length - 3} more` : ''}`
    : ''
  return `This deletes the encrypted cookies and local storage saved under ${who}${hostSuffix}. It will need to sign in again the next time it opens these sites.`
})

function confirmWipe() {
  if (!wipingTarget.value) return
  wipe.mutate(wipingTarget.value.id)
}
</script>

<template>
  <Card data-browser-profiles-card>
    <CardHeader>
      <CardTitle>Browser profiles</CardTitle>
      <CardDescription>
        Encrypted cookies and local storage saved from private chats and scheduled jobs. Only hostnames are listed here.
      </CardDescription>
    </CardHeader>
    <CardContent>
      <div
        v-if="query.isPending.value"
        class="-mx-4 divide-y divide-border/60 border-t border-border/60 sm:-mx-6"
        aria-busy="true"
        aria-label="Loading browser profiles"
      >
        <div v-for="n in 2" :key="n" class="flex items-center justify-between gap-4 px-4 py-4 sm:px-6">
          <div class="flex flex-1 flex-col gap-2">
            <Skeleton class="h-4 w-44" />
            <Skeleton class="h-3.5 w-64 max-w-full" />
          </div>
          <Skeleton class="h-8 w-16 shrink-0" />
        </div>
      </div>

      <Alert v-else-if="query.isError.value" variant="destructive" data-browser-profiles-error>
        <AlertCircle class="size-4" />
        <AlertTitle>Could not load browser profiles</AlertTitle>
        <AlertDescription>{{ loadError }}</AlertDescription>
      </Alert>

      <Empty v-else-if="profiles.length === 0" data-browser-profiles-empty>
        <EmptyHeader>
          <EmptyMedia variant="icon">
            <Globe />
          </EmptyMedia>
          <EmptyTitle>No saved browser profiles</EmptyTitle>
          <EmptyDescription>
            Save a signed-in session from the agent screen inside a private chat to keep your agent or job signed in across restarts.
          </EmptyDescription>
        </EmptyHeader>
      </Empty>

      <ul
        v-else
        data-browser-profiles-list
        class="-mx-4 -mb-5 divide-y divide-border/60 border-t border-border/60 sm:-mx-6"
      >
        <li
          v-for="p in profiles"
          :key="p.id"
          :data-browser-profile-id="p.id"
          class="flex flex-col gap-3 px-4 py-4 sm:flex-row sm:items-center sm:justify-between sm:px-6"
        >
          <div class="flex min-w-0 flex-1 flex-col gap-1">
            <div class="flex flex-wrap items-center gap-x-2 gap-y-0.5 text-sm">
              <Clock v-if="p.scopeKind === 'Job'" class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
              <User v-else class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
              <span class="font-medium text-foreground">{{ scopeKindLabel(p) }}</span>
              <span class="text-muted-foreground" aria-hidden="true">·</span>
              <span class="truncate text-foreground">{{ scopeTargetName(p) }}</span>
            </div>

            <p class="text-xs text-muted-foreground tabular-nums">
              {{ plural(p.cookieCount, 'cookie') }} · {{ plural(p.originCount, 'origin') }} · Updated {{ updatedLabel(p.updatedAt) }}
            </p>

            <div v-if="p.domains.length" class="mt-1 flex flex-wrap items-center gap-1.5">
              <span
                v-for="domain in visibleDomains(p.domains)"
                :key="domain"
                data-browser-profile-domain
                class="rounded-md bg-muted px-2 py-0.5 font-mono text-xs text-muted-foreground"
              >
                {{ domain }}
              </span>
              <span v-if="extraDomainCount(p.domains) > 0" class="text-xs text-muted-foreground tabular-nums">
                +{{ extraDomainCount(p.domains) }} more
              </span>
            </div>
          </div>

          <Button
            type="button"
            variant="outline"
            size="sm"
            data-wipe-browser-profile
            class="self-start text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11 sm:self-center"
            :disabled="wipe.isPending.value"
            @click="wipingTarget = p"
          >
            <Trash2 class="size-3.5" aria-hidden="true" />
            Wipe
          </Button>
        </li>
      </ul>
    </CardContent>
  </Card>

  <ConfirmDialog
    v-model:open="confirmOpen"
    variant="destructive"
    title="Wipe browser profile?"
    :description="confirmDescription"
    confirm-label="Wipe profile"
    confirming-label="Wiping…"
    confirm-test-id="confirm-wipe-browser-profile"
    :busy="wipe.isPending.value"
    @confirm="confirmWipe"
  />
</template>
