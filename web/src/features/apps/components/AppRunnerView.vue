<script setup lang="ts">
import {
  ArrowLeft,
  Globe,
  Lock,
  MessageSquarePlus,
  RotateCw,
  Settings2,
  Users,
} from '@lucide/vue'
import { computed, onWatcherCleanup, ref, shallowRef, useTemplateRef, watch } from 'vue'
import { useSession } from '@/features/auth/store'
import { readHostStyleVariables, readHostTheme } from '@/features/chat/components/mcp-apps/hostStyles'
import { ApiError } from '@/shared/api/client'
import { Alert, AlertDescription, AlertTitle } from '@/shared/ui/alert'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Skeleton } from '@/shared/ui/skeleton'
import { getAppState } from '../api'
import { useAppBridge } from '../composables/useAppBridge'
import { resolveAppIcon, scopeLabel } from '../lib/appIcons'
import { buildAppSrcdoc, MAX_APP_FILE_BYTES } from '../lib/appSdkShim'
import type { AppBundleResponse, AppDetailView, AppStorageLimitsView } from '../types'

const props = defineProps<{
  app: AppDetailView
  bundle?: AppBundleResponse | null
  bundleLoading?: boolean
  bundleError?: unknown
  limits?: AppStorageLimitsView
}>()

const emit = defineEmits<{
  back: []
  reload: []
  settings: []
  openEditDialog: []
  editInChat: [prompt?: string]
}>()

const session = useSession()
const iframeEl = useTemplateRef<HTMLIFrameElement>('iframeEl')

const stateEntries = shallowRef<Record<string, unknown>>({})
const stateLoading = ref(false)
const stateError = ref<string | null>(null)
const reloadTick = ref(0)

const { hydrateState, reset } = useAppBridge({
  iframeRef: iframeEl,
  appId: () => props.app.id,
  maxFileBytes: () => props.limits?.maxFileBytes ?? MAX_APP_FILE_BYTES,
  onOpenChat: (prompt) => emit('editInChat', prompt),
})

watch(
  [() => props.app.id, reloadTick],
  async ([appId]) => {
    let active = true
    onWatcherCleanup(() => {
      active = false
    })
    stateLoading.value = true
    stateError.value = null
    try {
      const res = await getAppState(appId)
      if (!active) return
      const entries = res.entries ?? {}
      stateEntries.value = entries
      hydrateState(entries)
    } catch (err) {
      if (!active) return
      stateEntries.value = {}
      stateError.value = err instanceof ApiError ? err.message : 'Unable to load saved app data.'
    } finally {
      if (active) stateLoading.value = false
    }
  },
  { immediate: true },
)

const srcdoc = computed(() => {
  if (!props.bundle?.html || stateLoading.value || stateError.value) return ''
  return buildAppSrcdoc(props.bundle.html, {
    appId: props.app.id,
    theme: readHostTheme(),
    styleVars: readHostStyleVariables(),
    user: {
      personId: session.me?.personId ?? '',
      displayName: session.me?.displayName ?? 'Member',
      role: session.me?.role ?? 'Member',
    },
    initialState: stateEntries.value,
    maxFileBytes: props.limits?.maxFileBytes ?? MAX_APP_FILE_BYTES,
  })
})

const iconComponent = computed(() => resolveAppIcon(props.app.icon))
const scopeIcon = computed(() => {
  if (props.app.scopeKind === 'Personal') return Lock
  if (props.app.scopeKind === 'Org') return Globe
  return Users
})
const formattedScope = computed(() => scopeLabel(props.app.scopeKind, props.app.groupNames))

const isLoading = computed(() => props.bundleLoading || stateLoading.value)
const activeError = computed(() => {
  if (stateError.value) return stateError.value
  if (props.bundleError) {
    return props.bundleError instanceof ApiError ? props.bundleError.message : 'Unable to load app bundle.'
  }
  return null
})

function handleReload() {
  reset()
  reloadTick.value += 1
  emit('reload')
}
</script>

<template>
  <div class="flex h-full min-h-0 flex-1 flex-col gap-3" data-app-runner>
    <header class="flex flex-wrap items-center justify-between gap-2 rounded-2xl border border-border bg-card px-3 py-2.5 sm:px-4">
      <div class="flex min-w-0 items-center gap-2.5">
        <Button
          type="button"
          variant="ghost"
          size="icon-sm"
          class="shrink-0 pointer-coarse:min-h-11 pointer-coarse:min-w-11"
          aria-label="Back to apps"
          data-app-back
          @click="emit('back')"
        >
          <ArrowLeft class="size-4" aria-hidden="true" />
        </Button>
        <div class="flex size-9 shrink-0 items-center justify-center rounded-xl bg-primary/10 text-primary">
          <component :is="iconComponent" class="size-4" aria-hidden="true" />
        </div>
        <div class="min-w-0">
          <div class="flex flex-wrap items-center gap-2">
            <h1 class="truncate font-serif text-lg font-semibold leading-tight">{{ app.name }}</h1>
            <Badge variant="secondary" class="inline-flex items-center gap-1 px-2 py-0.5 text-xs font-normal">
              <component :is="scopeIcon" class="size-3 shrink-0" aria-hidden="true" />
              <span>{{ formattedScope }}</span>
            </Badge>
            <span class="font-mono text-xs text-muted-foreground tabular-nums">v{{ app.currentVersion }}</span>
          </div>
          <p v-if="app.description" class="truncate text-xs text-muted-foreground">{{ app.description }}</p>
        </div>
      </div>

      <div class="flex flex-wrap items-center gap-1.5">
        <Button
          type="button"
          variant="outline"
          size="sm"
          class="min-h-9 pointer-coarse:min-h-11"
          data-app-edit-chat
          @click="emit('openEditDialog')"
        >
          <MessageSquarePlus class="mr-1.5 size-4" aria-hidden="true" />
          <span class="hidden sm:inline">Edit with agent</span>
          <span class="sm:hidden">Edit</span>
        </Button>
        <Button
          type="button"
          variant="ghost"
          size="icon-sm"
          class="pointer-coarse:min-h-11 pointer-coarse:min-w-11"
          aria-label="Reload app"
          data-app-reload
          @click="handleReload"
        >
          <RotateCw class="size-4" aria-hidden="true" />
        </Button>
        <Button
          v-if="app.canManage"
          type="button"
          variant="ghost"
          size="icon-sm"
          class="pointer-coarse:min-h-11 pointer-coarse:min-w-11"
          aria-label="App settings"
          data-app-runner-settings
          @click="emit('settings')"
        >
          <Settings2 class="size-4" aria-hidden="true" />
        </Button>
      </div>
    </header>

    <Skeleton v-if="isLoading" class="min-h-[28rem] flex-1 rounded-2xl" />

    <Alert v-else-if="activeError" variant="destructive" data-app-runner-error>
      <AlertTitle>Couldn't open this app</AlertTitle>
      <AlertDescription class="flex flex-wrap items-center justify-between gap-3">
        <span>{{ activeError }}</span>
        <Button type="button" variant="outline" size="sm" @click="handleReload">Try again</Button>
      </AlertDescription>
    </Alert>

    <div
      v-else-if="srcdoc"
      class="flex min-h-[28rem] flex-1 flex-col overflow-hidden rounded-2xl border border-border bg-card shadow-soft"
    >
      <iframe
        ref="iframeEl"
        :key="`${app.id}-${bundle?.version ?? 0}-${reloadTick}`"
        :srcdoc="srcdoc"
        sandbox="allow-scripts"
        referrerpolicy="no-referrer"
        :title="app.name"
        class="min-h-[28rem] w-full flex-1 border-0 bg-background"
        data-app-iframe
      />
    </div>
  </div>
</template>
