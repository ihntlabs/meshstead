<script setup lang="ts">
import { LayoutGrid, Plus } from '@lucide/vue'
import { computed, defineAsyncComponent, ref } from 'vue'
import AppShell from '@/app/AppShell.vue'
import NavButton from '@/app/NavButton.vue'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { Alert, AlertDescription, AlertTitle } from '@/shared/ui/alert'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import AppBuilderHero from '../components/AppBuilderHero.vue'
import AppCard from '../components/AppCard.vue'
import AppRunnerView from '../components/AppRunnerView.vue'
import { useApps } from '../composables/useApps'
import type { AppFilter, AppScopeKind, UpdateAppInput } from '../types'

const AppEditDialog = defineAsyncComponent(() => import('../components/AppEditDialog.vue'))
const AppSettingsDialog = defineAsyncComponent(() => import('../components/AppSettingsDialog.vue'))

const {
  appsQuery,
  detailQuery,
  bundleQuery,
  allApps,
  storageLimits,
  filteredApps,
  filterCounts,
  groups,
  availableAgents,
  selectedAppId,
  activeFilter,
  launchBusy,
  launchError,
  selectApp,
  backToGallery,
  clearFilter,
  updateMutation,
  rollbackMutation,
  deleteMutation,
  launchBuilderChat,
  openEditInChat,
} = useApps()

const session = useSession()
const builderDialogOpen = ref(false)
const editDialogOpen = ref(false)
const editBusy = ref(false)
const settingsOpen = ref(false)
const pendingSettingsAppId = ref<string | null>(null)

const filterTabs = computed<Array<{ key: AppFilter; label: string; count: number }>>(() => [
  { key: 'all', label: 'All', count: filterCounts.value.all },
  { key: 'mine', label: 'Mine', count: filterCounts.value.mine },
  { key: 'groups', label: 'Groups', count: filterCounts.value.groups },
  { key: 'everyone', label: 'Everyone', count: filterCounts.value.everyone },
])

const activeFilterLabel = computed(() => {
  if (activeFilter.value === 'mine') return 'Mine'
  if (activeFilter.value === 'groups') return 'Groups'
  if (activeFilter.value === 'everyone') return 'Everyone'
  return null
})

const settingsApp = computed(() => {
  const detail = detailQuery.data.value
  if (detail && (detail.id === selectedAppId.value || detail.id === pendingSettingsAppId.value)) {
    return detail
  }
  return null
})

function openSettingsForCard(appId: string) {
  pendingSettingsAppId.value = appId
  selectApp(appId)
  settingsOpen.value = true
}

function openSettingsForRunner() {
  if (!detailQuery.data.value) return
  pendingSettingsAppId.value = detailQuery.data.value.id
  settingsOpen.value = true
}

async function handleLaunch(payload: {
  idea: string
  agentId: string
  scopeKind: AppScopeKind
  groupIds: string[]
}) {
  const ok = await launchBuilderChat(payload)
  if (ok) builderDialogOpen.value = false
}

async function handleEditSubmit(payload: { changeNote: string; agentId: string }) {
  const target = detailQuery.data.value
  if (!target || editBusy.value) return
  editBusy.value = true
  try {
    const ok = await openEditInChat(target, payload)
    if (ok) editDialogOpen.value = false
  } finally {
    editBusy.value = false
  }
}

function handleSaveSettings(input: UpdateAppInput) {
  const target = settingsApp.value
  if (!target) return
  updateMutation.mutate(
    { appId: target.id, input },
    {
      onSuccess: () => {
        settingsOpen.value = false
      },
    },
  )
}

function handleRollback(version: number) {
  const target = settingsApp.value
  if (!target) return
  rollbackMutation.mutate({ appId: target.id, version })
}

function handleDelete() {
  const target = settingsApp.value
  if (!target) return
  deleteMutation.mutate(target.id, {
    onSuccess: () => {
      settingsOpen.value = false
      pendingSettingsAppId.value = null
    },
  })
}
</script>

<template>
  <AppShell>
    <div
      :class="selectedAppId
        ? 'mx-auto flex h-full min-h-0 w-full max-w-6xl flex-1 flex-col overflow-hidden px-4 pt-[max(1rem,env(safe-area-inset-top))] pb-4 sm:px-6 sm:pb-6 lg:pt-6'
        : 'h-full min-h-0 flex-1 overflow-y-auto overscroll-y-contain'"
      :data-apps-scroll-container="!selectedAppId ? '' : undefined"
    >
      <div
        :class="selectedAppId
          ? 'flex h-full min-h-0 flex-1 flex-col gap-4'
          : 'mx-auto flex w-full max-w-6xl flex-col gap-4 px-4 pt-[max(1rem,env(safe-area-inset-top))] pb-[max(1.5rem,env(safe-area-inset-bottom))] sm:px-6 sm:pb-8 lg:pt-6'"
      >
      <template v-if="selectedAppId">
        <Skeleton v-if="detailQuery.isPending.value" class="min-h-[28rem] flex-1 rounded-2xl" />
        <Alert v-else-if="detailQuery.isError.value" variant="destructive" data-app-detail-error>
          <AlertTitle>Couldn't load app</AlertTitle>
          <AlertDescription class="flex flex-wrap items-center justify-between gap-3">
            <span>{{ detailQuery.error.value instanceof ApiError ? detailQuery.error.value.message : 'Something went wrong while loading this app.' }}</span>
            <div class="flex items-center gap-2">
              <Button type="button" variant="outline" size="sm" @click="backToGallery">Back to apps</Button>
              <Button type="button" variant="outline" size="sm" @click="detailQuery.refetch()">Try again</Button>
            </div>
          </AlertDescription>
        </Alert>
        <AppRunnerView
          v-else-if="detailQuery.data.value"
          :key="`${session.me?.personId ?? ''}:${detailQuery.data.value.id}`"
          :app="detailQuery.data.value"
          :bundle="bundleQuery.data.value"
          :bundle-loading="bundleQuery.isPending.value"
          :bundle-error="bundleQuery.error.value"
          :limits="storageLimits"
          @back="backToGallery"
          @reload="() => { detailQuery.refetch(); bundleQuery.refetch() }"
          @settings="openSettingsForRunner"
          @open-edit-dialog="editDialogOpen = true"
          @edit-in-chat="(prompt) => openEditInChat(detailQuery.data.value!, prompt)"
        />
      </template>

      <template v-else>
        <header class="flex flex-wrap items-center justify-between gap-3">
          <div class="flex items-center gap-3">
            <NavButton />
            <div>
              <h1 class="font-serif text-2xl font-semibold tracking-tight">Apps</h1>
              <p class="text-sm text-muted-foreground">Persistent mini-apps built by your agents and saved in Meshstead.</p>
            </div>
          </div>
          <Button
            v-if="allApps.length > 0"
            type="button"
            class="min-h-10 pointer-coarse:min-h-11"
            data-build-app-btn
            @click="builderDialogOpen = true"
          >
            <Plus class="mr-1.5 size-4" aria-hidden="true" />
            Build an app
          </Button>
        </header>

        <div v-if="appsQuery.isPending.value" class="grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
          <Skeleton class="h-36 rounded-2xl" />
          <Skeleton class="h-36 rounded-2xl" />
          <Skeleton class="h-36 rounded-2xl" />
        </div>

        <Alert v-else-if="appsQuery.isError.value" variant="destructive" data-apps-error>
          <AlertTitle>Couldn't load apps</AlertTitle>
          <AlertDescription class="flex flex-wrap items-center justify-between gap-3">
            <span>{{ appsQuery.error.value instanceof ApiError ? appsQuery.error.value.message : 'Something went wrong while loading apps.' }}</span>
            <Button type="button" variant="outline" size="sm" @click="appsQuery.refetch()">Try again</Button>
          </AlertDescription>
        </Alert>

        <div v-else-if="allApps.length === 0" class="py-2">
          <AppBuilderHero
            :agents="availableAgents"
            :groups="groups"
            :limits="storageLimits"
            :busy="launchBusy"
            :error="launchError"
            @launch="handleLaunch"
          />
        </div>

        <template v-else>
          <div class="flex flex-wrap items-center gap-1.5" role="tablist" aria-label="Filter apps">
            <button
              v-for="tab in filterTabs"
              :key="tab.key"
              type="button"
              role="tab"
              :aria-selected="activeFilter === tab.key"
              class="inline-flex min-h-9 items-center gap-1.5 rounded-full border px-3.5 py-1.5 text-sm font-medium transition-colors pointer-coarse:min-h-11"
              :class="activeFilter === tab.key
                ? 'border-primary/40 bg-primary/10 text-primary'
                : 'border-border bg-card text-muted-foreground hover:bg-muted hover:text-foreground'"
              :data-apps-filter="tab.key"
              @click="activeFilter = tab.key"
            >
              <span>{{ tab.label }}</span>
              <span class="font-mono text-xs opacity-75 tabular-nums">{{ tab.count }}</span>
            </button>
          </div>

          <Empty
            v-if="filteredApps.length === 0"
            class="rounded-2xl border border-dashed border-border bg-card/50 p-10"
            data-apps-filtered-empty
          >
            <EmptyHeader>
              <EmptyMedia variant="icon">
                <LayoutGrid class="size-6" aria-hidden="true" />
              </EmptyMedia>
              <EmptyTitle>No apps match this filter</EmptyTitle>
              <EmptyDescription>
                <Badge v-if="activeFilterLabel" variant="secondary" class="mr-1">{{ activeFilterLabel }}</Badge>
                has no apps yet. Show all apps or ask an agent to build one.
              </EmptyDescription>
            </EmptyHeader>
            <div class="mt-4 flex flex-wrap items-center justify-center gap-2">
              <Button type="button" variant="outline" class="min-h-10 pointer-coarse:min-h-11" data-clear-apps-filter @click="clearFilter">
                Show all apps
              </Button>
              <Button type="button" class="min-h-10 pointer-coarse:min-h-11" @click="builderDialogOpen = true">
                <Plus class="mr-1.5 size-4" aria-hidden="true" />
                Build an app
              </Button>
            </div>
          </Empty>

          <div v-else class="grid gap-4 sm:grid-cols-2 lg:grid-cols-3" data-apps-grid>
            <AppCard
              v-for="app in filteredApps"
              :key="app.id"
              :app="app"
              @open="selectApp"
              @settings="openSettingsForCard"
            />
          </div>
        </template>
      </template>

      <Dialog v-model:open="builderDialogOpen">
        <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-2xl" data-app-builder-dialog>
          <DialogHeader>
            <DialogTitle>Build a Meshstead App with an agent</DialogTitle>
            <DialogDescription>
              Pick a starter or describe what you need. Meshstead opens a chat with your prompt ready to send.
            </DialogDescription>
          </DialogHeader>
          <AppBuilderHero
            compact
            :agents="availableAgents"
            :groups="groups"
            :limits="storageLimits"
            :busy="launchBusy"
            :error="launchError"
            @launch="handleLaunch"
          />
        </DialogContent>
      </Dialog>

      <AppEditDialog
        v-if="editDialogOpen"
        v-model:open="editDialogOpen"
        :app="detailQuery.data.value ?? null"
        :agents="availableAgents"
        :busy="editBusy"
        @submit="handleEditSubmit"
      />

      <AppSettingsDialog
        v-if="settingsOpen"
        v-model:open="settingsOpen"
        :app="settingsApp"
        :groups="groups"
        :saving="updateMutation.isPending.value"
        :rolling-back="rollbackMutation.isPending.value"
        :deleting="deleteMutation.isPending.value"
        :error="updateMutation.error.value ?? rollbackMutation.error.value ?? deleteMutation.error.value"
        @save="handleSaveSettings"
        @rollback="handleRollback"
        @delete="handleDelete"
      />
      </div>
    </div>
  </AppShell>
</template>
