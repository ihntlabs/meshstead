<script setup lang="ts">
import { ExternalLink, Globe, RefreshCw, Square, X } from '@lucide/vue'
import { useEventListener } from '@vueuse/core'
import { ref, shallowRef, useTemplateRef, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Sheet, SheetContent, SheetDescription, SheetTitle } from '@/shared/ui/sheet'
import * as chatApi from '../api'
import { useResizablePanel } from '../composables/useResizablePanel'
import type { PreviewTarget } from '../types'

const props = defineProps<{ threadId: string; wide: boolean; target: PreviewTarget | null; stopping?: boolean; refreshKey?: number }>()
const emit = defineEmits<{ close: []; openTab: [target: PreviewTarget]; stop: [] }>()
const open = defineModel<boolean>('open', { required: true })

const PREVIEW_IFRAME_SANDBOX = 'allow-scripts allow-same-origin allow-forms allow-popups allow-modals allow-downloads'

const asideRef = useTemplateRef<HTMLElement>('asideRef')
const {
  minWidth: MIN_WIDTH,
  maxWidth,
  clampedWidth,
  dragging,
  onResizeStart,
  onResizeKeydown,
  resetWidth,
} = useResizablePanel({
  storageKey: 'meshstead.previewPanelWidth',
  minWidth: 320,
  defaultWidth: 480,
  maxRatio: 0.75,
  panelRef: asideRef,
})

const url = shallowRef<string | null>(null)
const loading = ref(false)
const failed = ref(false)
const renderKey = ref(0)
let generation = 0

async function loadUrl() {
  const target = props.target
  const threadId = props.threadId
  if (!open.value || !target || !threadId) return
  const gen = ++generation
  loading.value = true
  failed.value = false
  try {
    const res = await chatApi.openPreview(threadId, {
      reference: target.reference,
      agent: target.agent,
      port: target.port,
      path: target.path,
    })
    if (gen !== generation || !open.value || props.threadId !== threadId) return
    url.value = res.url
    renderKey.value++
  } catch {
    if (gen !== generation || !open.value || props.threadId !== threadId) return
    failed.value = true
    url.value = null
  } finally {
    if (gen === generation) loading.value = false
  }
}

watch(
  [open, () => props.threadId, () => props.target, () => props.refreshKey],
  ([isOpen]) => {
    if (!isOpen) {
      generation++
      url.value = null
      loading.value = false
      failed.value = false
      return
    }
    void loadUrl()
  },
  { immediate: true },
)

function close() {
  open.value = false
  emit('close')
}

useEventListener(window, 'keydown', (e: KeyboardEvent) => {
  if (e.key === 'Escape' && open.value && props.wide) close()
})
</script>

<template>
  <aside
    v-if="wide"
    v-show="open"
    ref="asideRef"
    :style="clampedWidth !== null ? { width: `${clampedWidth}px` } : undefined"
    class="relative flex w-[28rem] shrink-0 flex-col border-l bg-background lg:w-[30rem] xl:w-[32rem]"
    aria-label="Workspace preview"
    data-preview-panel
  >
    <div
      role="separator"
      aria-orientation="vertical"
      aria-label="Resize preview panel"
      :aria-valuemin="MIN_WIDTH"
      :aria-valuemax="maxWidth"
      :aria-valuenow="clampedWidth ?? undefined"
      tabindex="0"
      data-preview-resize-handle
      class="group absolute inset-y-0 -left-1.5 z-10 flex w-3 cursor-col-resize touch-none items-stretch justify-center select-none focus-visible:outline-none"
      @pointerdown="onResizeStart"
      @dblclick="resetWidth"
      @keydown="onResizeKeydown"
    >
      <span
        :class="[
          'h-full w-0.5 transition-colors',
          dragging ? 'bg-primary' : 'bg-transparent group-hover:bg-border group-focus-visible:bg-primary',
        ]"
        aria-hidden="true"
      />
    </div>
    <div class="flex items-center gap-2 border-b px-4 py-3">
      <Globe class="size-4 shrink-0 text-primary" />
      <div class="flex min-w-0 flex-1 items-baseline gap-2">
        <h2 class="truncate font-serif text-base font-semibold tracking-[-0.01em]">{{ target?.title ?? 'Preview' }}</h2>
        <span v-if="target" class="shrink-0 font-mono text-xs text-muted-foreground tabular-nums">:{{ target.port }}{{ target.path !== '/' ? target.path : '' }}</span>
      </div>
      <Button v-if="target" variant="ghost" size="icon" class="rounded-pill text-muted-foreground hover:text-destructive" :disabled="stopping" aria-label="Stop preview server" title="Stop preview server" data-preview-stop @click="emit('stop')">
        <Square class="size-4 fill-current" />
      </Button>
      <Button variant="ghost" size="icon" class="rounded-pill" aria-label="Refresh preview" data-preview-refresh @click="loadUrl">
        <RefreshCw class="size-4" />
      </Button>
      <Button v-if="target" variant="ghost" size="icon" class="rounded-pill" aria-label="Open preview in new tab" data-preview-new-tab @click="emit('openTab', target)">
        <ExternalLink class="size-4" />
      </Button>
      <Button variant="ghost" size="icon" class="rounded-pill" aria-label="Close preview" data-preview-close @click="close">
        <X />
      </Button>
    </div>

    <div class="relative flex min-h-0 flex-1 flex-col bg-muted/20">
      <p v-if="loading && !url" class="p-4 text-sm text-muted-foreground">Connecting to preview…</p>
      <div v-else-if="failed" class="flex flex-col gap-2 p-4" role="alert" data-preview-error>
        <p class="text-sm text-muted-foreground">Couldn't open the live preview.</p>
        <Button variant="outline" size="sm" class="self-start" @click="loadUrl">Try again</Button>
      </div>
      <iframe
        v-else-if="url"
        :key="renderKey"
        :src="url"
        title="Workspace live preview"
        :sandbox="PREVIEW_IFRAME_SANDBOX"
        referrerpolicy="no-referrer"
        data-preview-iframe
        :class="['h-full w-full flex-1 border-0 bg-canvas', dragging && 'pointer-events-none']"
      />
    </div>
  </aside>

  <Sheet v-else v-model:open="open">
    <SheetContent
      side="bottom"
      :show-close-button="false"
      class="flex h-[88dvh] max-h-[90dvh] flex-col gap-0 overflow-hidden rounded-t-2xl p-0"
      data-preview-sheet
    >
      <div class="flex items-center gap-1.5 border-b px-3 py-2.5">
        <Globe class="size-4 shrink-0 text-primary" />
        <div class="flex min-w-0 flex-1 items-baseline gap-2">
          <SheetTitle class="truncate font-serif text-base font-semibold">{{ target?.title ?? 'Preview' }}</SheetTitle>
          <span v-if="target" class="shrink-0 font-mono text-xs text-muted-foreground tabular-nums">:{{ target.port }}</span>
        </div>
        <Button v-if="target" variant="ghost" size="icon" class="rounded-pill text-muted-foreground hover:text-destructive pointer-coarse:min-h-11 pointer-coarse:min-w-11" :disabled="stopping" aria-label="Stop preview server" data-preview-stop @click="emit('stop')">
          <Square class="size-4 fill-current" />
        </Button>
        <Button variant="ghost" size="icon" class="rounded-pill pointer-coarse:min-h-11 pointer-coarse:min-w-11" aria-label="Refresh preview" data-preview-refresh @click="loadUrl">
          <RefreshCw class="size-4" />
        </Button>
        <Button v-if="target" variant="ghost" size="icon" class="rounded-pill pointer-coarse:min-h-11 pointer-coarse:min-w-11" aria-label="Open preview in new tab" data-preview-new-tab @click="emit('openTab', target)">
          <ExternalLink class="size-4" />
        </Button>
        <Button variant="ghost" size="icon" class="rounded-pill pointer-coarse:min-h-11 pointer-coarse:min-w-11" aria-label="Close preview" data-preview-close @click="close">
          <X />
        </Button>
      </div>
      <SheetDescription class="sr-only">Live web preview of a server running inside the workspace.</SheetDescription>
      <div class="relative flex min-h-0 flex-1 flex-col bg-muted/20">
        <p v-if="loading && !url" class="p-4 text-sm text-muted-foreground">Connecting to preview…</p>
        <div v-else-if="failed" class="flex flex-col gap-2 p-4" role="alert" data-preview-error>
          <p class="text-sm text-muted-foreground">Couldn't open the live preview.</p>
          <Button variant="outline" size="sm" class="self-start" @click="loadUrl">Try again</Button>
        </div>
        <iframe
          v-else-if="url"
          :key="renderKey"
          :src="url"
          title="Workspace live preview"
          :sandbox="PREVIEW_IFRAME_SANDBOX"
          referrerpolicy="no-referrer"
          data-preview-iframe
          class="h-full w-full flex-1 border-0 bg-canvas"
        />
      </div>
    </SheetContent>
  </Sheet>
</template>
