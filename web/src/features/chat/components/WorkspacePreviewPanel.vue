<script setup lang="ts">
import { ExternalLink, Globe, RefreshCw, X } from '@lucide/vue'
import { useEventListener } from '@vueuse/core'
import { ref, shallowRef, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Sheet, SheetContent, SheetDescription, SheetTitle } from '@/shared/ui/sheet'
import * as chatApi from '../api'
import type { PreviewTarget } from '../types'

const props = defineProps<{ threadId: string; wide: boolean; target: PreviewTarget | null }>()
const open = defineModel<boolean>('open', { required: true })
const emit = defineEmits<{ close: []; openTab: [target: PreviewTarget] }>()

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
  [open, () => props.threadId, () => props.target],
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
    class="flex w-[28rem] shrink-0 flex-col border-l bg-background lg:w-[34rem] xl:w-[40rem]"
    aria-label="Workspace preview"
    data-preview-panel
  >
    <div class="flex items-center gap-2 border-b px-4 py-3">
      <Globe class="size-4 shrink-0 text-primary" />
      <div class="flex min-w-0 flex-1 items-baseline gap-2">
        <h2 class="truncate font-serif text-base font-semibold tracking-[-0.01em]">{{ target?.title ?? 'Preview' }}</h2>
        <span v-if="target" class="shrink-0 font-mono text-xs text-muted-foreground tabular-nums">:{{ target.port }}{{ target.path !== '/' ? target.path : '' }}</span>
      </div>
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
        referrerpolicy="no-referrer"
        data-preview-iframe
        class="h-full w-full flex-1 border-0 bg-white"
      />
    </div>
  </aside>

  <Sheet v-else v-model:open="open">
    <SheetContent side="right" class="flex flex-col p-0 data-[side=right]:w-full data-[side=right]:sm:max-w-none">
      <div class="flex items-center gap-2 border-b px-4 py-3 pr-12">
        <Globe class="size-4 shrink-0 text-primary" />
        <div class="flex min-w-0 flex-1 items-baseline gap-2">
          <SheetTitle class="truncate font-serif text-base font-semibold">{{ target?.title ?? 'Preview' }}</SheetTitle>
          <span v-if="target" class="shrink-0 font-mono text-xs text-muted-foreground tabular-nums">:{{ target.port }}</span>
        </div>
        <Button variant="ghost" size="icon" class="rounded-pill" aria-label="Refresh preview" @click="loadUrl">
          <RefreshCw class="size-4" />
        </Button>
        <Button v-if="target" variant="ghost" size="icon" class="rounded-pill" aria-label="Open preview in new tab" @click="emit('openTab', target)">
          <ExternalLink class="size-4" />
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
          referrerpolicy="no-referrer"
          data-preview-iframe
          class="h-full w-full flex-1 border-0 bg-white"
        />
      </div>
    </SheetContent>
  </Sheet>
</template>
