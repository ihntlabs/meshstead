<script setup lang="ts">
import { AlertCircle, Maximize2, Minimize2, RotateCw, ShieldAlert } from '@lucide/vue'
import { computed, onBeforeUnmount, onWatcherCleanup, ref, shallowRef, useTemplateRef, watch } from 'vue'
import { ApiError } from '@/shared/api/client'
import { cn } from '@/shared/lib/utils'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { getMcpAppResource } from '../../uiPartsApi'
import { injectCspIntoSrcdoc } from './csp'
import McpAppConfirmDialog from './McpAppConfirmDialog.vue'
import type { McpAppConfirmRequest, McpAppPartData, McpAppResourceResponse } from './types'
import { useMcpAppBridge } from './useMcpAppBridge'

const props = defineProps<{
  threadId: string
  partId: string
  data: McpAppPartData
}>()

const emit = defineEmits<{
  actionPrompt: [text: string, autoSend: boolean]
}>()

const EXPANDED_HEIGHT = 680

const iframeEl = useTemplateRef<HTMLIFrameElement>('iframeEl')
const userApprovedLoad = ref(!props.data.untrusted)
const expanded = ref(false)
const reloadKey = ref(0)
const loading = ref(false)
const errorMessage = ref<string | null>(null)
const resource = shallowRef<McpAppResourceResponse | null>(null)

const confirmRequest = ref<McpAppConfirmRequest | null>(null)
let resolveConfirm: ((confirmed: boolean) => void) | null = null

function requestToolConfirmation(request: McpAppConfirmRequest): Promise<boolean> {
  if (resolveConfirm) {
    resolveConfirm(false)
    resolveConfirm = null
  }
  confirmRequest.value = request
  const { promise, resolve } = Promise.withResolvers<boolean>()
  resolveConfirm = resolve
  return promise
}

function settleConfirmation(confirmed: boolean) {
  const resolver = resolveConfirm
  resolveConfirm = null
  confirmRequest.value = null
  resolver?.(confirmed)
}

onBeforeUnmount(() => {
  if (resolveConfirm) {
    resolveConfirm(false)
    resolveConfirm = null
  }
})

const { height, reset } = useMcpAppBridge({
  iframeRef: iframeEl,
  threadId: () => props.threadId,
  partId: () => props.partId,
  data: () => props.data,
  onConfirmToolCall: requestToolConfirmation,
  onActionPrompt: (text, autoSend) => emit('actionPrompt', text, autoSend),
})

watch(
  () => props.data.untrusted,
  (untrusted) => {
    if (!untrusted) userApprovedLoad.value = true
  },
)

watch(
  [() => props.threadId, () => props.partId, userApprovedLoad, reloadKey],
  async ([threadId, partId, approved]) => {
    if (!approved || !threadId || !partId) return

    const controller = new AbortController()
    onWatcherCleanup(() => controller.abort())

    loading.value = true
    errorMessage.value = null
    try {
      const res = await getMcpAppResource(threadId, partId, controller.signal)
      if (controller.signal.aborted) return
      resource.value = res
    } catch (err) {
      if (controller.signal.aborted) return
      resource.value = null
      errorMessage.value = err instanceof ApiError ? err.message : 'Unable to load interactive app.'
    } finally {
      if (!controller.signal.aborted) loading.value = false
    }
  },
  { immediate: true },
)

const srcdoc = computed(() => {
  if (!resource.value) return ''
  return injectCspIntoSrcdoc(resource.value.html, resource.value.csp ?? props.data.csp)
})

const allowAttr = computed(() => {
  const allowClipboard =
    (resource.value?.clipboardWrite ?? props.data.clipboardWrite) &&
    !props.data.untrusted &&
    !(resource.value?.untrusted ?? false)
  return allowClipboard ? 'clipboard-write' : ''
})

const showBorder = computed(() => resource.value?.prefersBorder ?? props.data.prefersBorder)
const displayHeight = computed(() => (expanded.value ? Math.max(height.value, EXPANDED_HEIGHT) : height.value))

function loadUntrustedApp() {
  userApprovedLoad.value = true
}

function reloadApp() {
  settleConfirmation(false)
  reset()
  reloadKey.value += 1
}

function toggleExpanded() {
  expanded.value = !expanded.value
}
</script>

<template>
  <section
    data-mcp-app
    :class="cn('flex flex-col overflow-hidden rounded-xl bg-card text-card-foreground', showBorder && 'border border-border shadow-xs')"
  >
    <header class="flex flex-wrap items-center justify-between gap-2 border-b border-border/70 bg-muted/35 px-3 py-2">
      <div class="flex min-w-0 flex-wrap items-center gap-2">
        <span class="truncate text-sm font-semibold text-card-foreground">{{ data.title }}</span>
        <span
          data-mcp-app-server
          class="inline-flex items-center rounded-pill border border-border bg-muted px-2 py-0.5 text-xs font-medium text-muted-foreground"
        >
          {{ data.serverName }}
        </span>
        <span
          v-if="data.untrusted"
          class="inline-flex items-center rounded-pill border border-status-warning/35 bg-status-warning/10 px-2 py-0.5 text-xs font-medium text-status-warning"
        >
          Untrusted
        </span>
      </div>

      <div class="flex shrink-0 items-center gap-1">
        <Button
          v-if="userApprovedLoad && srcdoc"
          type="button"
          variant="ghost"
          size="icon-sm"
          data-mcp-app-expand
          :aria-label="expanded ? 'Collapse app height' : 'Expand app height'"
          @click="toggleExpanded"
        >
          <Minimize2 v-if="expanded" class="size-3.5" />
          <Maximize2 v-else class="size-3.5" />
        </Button>
        <Button
          v-if="userApprovedLoad"
          type="button"
          variant="ghost"
          size="icon-sm"
          data-mcp-app-reload
          aria-label="Reload app"
          @click="reloadApp"
        >
          <RotateCw class="size-3.5" />
        </Button>
      </div>
    </header>

    <div
      v-if="!userApprovedLoad"
      data-mcp-app-shield
      class="flex flex-col items-start gap-2.5 px-3.5 py-4 sm:flex-row sm:items-center sm:justify-between"
    >
      <div class="flex items-start gap-2.5">
        <ShieldAlert class="mt-0.5 size-4 shrink-0 text-status-warning" />
        <div class="text-xs text-muted-foreground">
          <p class="font-medium text-foreground">Interactive app from untrusted server "{{ data.serverName }}"</p>
          <p class="mt-0.5">This app runs inside a sandboxed frame and is paused until you choose to load it.</p>
        </div>
      </div>
      <Button type="button" size="sm" variant="outline" data-mcp-app-load @click="loadUntrustedApp">
        Load app
      </Button>
    </div>

    <div v-else-if="loading" data-mcp-app-loading class="flex items-center justify-center gap-2 px-4 py-8 text-xs text-muted-foreground">
      <Spinner class="size-4" />
      <span>Loading interactive app…</span>
    </div>

    <div v-else-if="errorMessage" data-mcp-app-error class="flex flex-wrap items-center justify-between gap-2 px-3.5 py-3 text-xs text-destructive">
      <div class="flex items-center gap-2">
        <AlertCircle class="size-4 shrink-0" />
        <span>{{ errorMessage }}</span>
      </div>
      <Button type="button" size="sm" variant="outline" @click="reloadApp">Retry</Button>
    </div>

    <iframe
      v-else-if="srcdoc"
      ref="iframeEl"
      :key="reloadKey"
      data-mcp-app-frame
      sandbox="allow-scripts"
      referrerpolicy="no-referrer"
      :allow="allowAttr"
      :srcdoc="srcdoc"
      :title="data.title"
      :style="{ height: `${displayHeight}px` }"
      class="block w-full border-0 bg-card transition-[height] duration-150"
    />

    <McpAppConfirmDialog
      :open="confirmRequest !== null"
      :request="confirmRequest"
      @confirm="settleConfirmation(true)"
      @cancel="settleConfirmation(false)"
    />
  </section>
</template>
