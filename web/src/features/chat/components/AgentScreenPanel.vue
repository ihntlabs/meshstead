<script setup lang="ts">
import { ExternalLink, Hand, Monitor, Power, RefreshCw, X } from '@lucide/vue'
import { useEventListener } from '@vueuse/core'
import { computed, onUnmounted, ref, shallowRef, useTemplateRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { Button } from '@/shared/ui/button'
import { Sheet, SheetContent, SheetDescription, SheetTitle } from '@/shared/ui/sheet'
import * as chatApi from '../api'

const STORAGE_KEY = 'meshstead.screenPanelWidth'
const MIN_WIDTH = 360
const DEFAULT_WIDTH = 640
const MAX_RATIO = 0.8
const KEYBOARD_STEP = 32

function readSavedWidth(): number | null {
  try {
    const raw = window.localStorage.getItem(STORAGE_KEY)
    if (!raw) return null
    const parsed = Number(raw)
    return Number.isFinite(parsed) && parsed >= MIN_WIDTH ? parsed : null
  } catch {
    return null
  }
}

function writeSavedWidth(width: number | null) {
  try {
    if (width === null) window.localStorage.removeItem(STORAGE_KEY)
    else window.localStorage.setItem(STORAGE_KEY, String(width))
  } catch {
    // Storage may be unavailable in restricted contexts.
  }
}

const props = defineProps<{
  threadId: string
  wide: boolean
  agents: { id: string; displayName: string }[]
  defaultAgent: string | null
  preferredViewOnly?: boolean
}>()
const open = defineModel<boolean>('open', { required: true })

const asideRef = useTemplateRef<HTMLElement>('asideRef')
const viewportWidth = ref(typeof window !== 'undefined' ? window.innerWidth : 1280)
const savedWidth = ref<number | null>(typeof window !== 'undefined' ? readSavedWidth() : null)
const dragging = ref(false)
let dragStartX = 0
let dragStartWidth = DEFAULT_WIDTH

const maxWidth = computed(() => Math.max(MIN_WIDTH, Math.floor(viewportWidth.value * MAX_RATIO)))
const clampWidth = (w: number) => Math.min(maxWidth.value, Math.max(MIN_WIDTH, Math.round(w)))
const clampedWidth = computed(() => (savedWidth.value === null ? null : clampWidth(savedWidth.value)))

function currentWidth(): number {
  if (clampedWidth.value !== null) return clampedWidth.value
  const measured = asideRef.value?.getBoundingClientRect().width ?? 0
  return measured > 0 ? clampWidth(measured) : clampWidth(DEFAULT_WIDTH)
}

function onResizeStart(e: PointerEvent) {
  if (e.button !== 0 && e.pointerType === 'mouse') return
  e.preventDefault()
  ;(e.currentTarget as HTMLElement | null)?.setPointerCapture?.(e.pointerId)
  dragStartX = e.clientX
  dragStartWidth = currentWidth()
  dragging.value = true
  document.body.classList.add('select-none')
}

function onResizeMove(e: PointerEvent) {
  if (!dragging.value) return
  savedWidth.value = clampWidth(dragStartWidth + (dragStartX - e.clientX))
}

function onResizeEnd() {
  if (!dragging.value) return
  dragging.value = false
  document.body.classList.remove('select-none')
  if (clampedWidth.value !== null) writeSavedWidth(clampedWidth.value)
}

function resetWidth() {
  savedWidth.value = null
  writeSavedWidth(null)
}

function onResizeKeydown(e: KeyboardEvent) {
  if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return
  e.preventDefault()
  const delta = e.key === 'ArrowLeft' ? KEYBOARD_STEP : -KEYBOARD_STEP
  const next = clampWidth(currentWidth() + delta)
  savedWidth.value = next
  writeSavedWidth(next)
}

onUnmounted(() => {
  document.body.classList.remove('select-none')
})

if (typeof window !== 'undefined') {
  useEventListener(window, 'resize', () => {
    viewportWidth.value = window.innerWidth
  })
}

const selectedAgent = shallowRef('')
const viewOnly = ref(true)
const url = shallowRef<string | null>(null)
const loading = ref(false)
const error = shallowRef<string | null>(null)
const renderKey = ref(0)
let generation = 0

watch(
  () => [props.defaultAgent, props.agents] as const,
  ([def, list]) => {
    if (def && list.some((a) => a.id === def)) {
      selectedAgent.value = def
    } else if (!selectedAgent.value || !list.some((a) => a.id === selectedAgent.value)) {
      selectedAgent.value = def ?? list[0]?.id ?? ''
    }
  },
  { immediate: true },
)

watch(
  () => props.preferredViewOnly,
  (val) => {
    if (typeof val === 'boolean') viewOnly.value = val
  },
)

async function loadScreen() {
  const threadId = props.threadId
  const agent = selectedAgent.value || props.defaultAgent || props.agents[0]?.id
  if (!open.value || !threadId || !agent) return
  const gen = ++generation
  loading.value = true
  error.value = null
  try {
    const res = await chatApi.openScreen(threadId, {
      agent,
      viewOnly: viewOnly.value,
    })
    if (gen !== generation || !open.value || props.threadId !== threadId) return
    url.value = res.url
    renderKey.value++
  } catch (e) {
    if (gen !== generation) return
    error.value = e instanceof Error ? e.message : 'Could not start agent screen.'
  } finally {
    if (gen === generation) loading.value = false
  }
}

watch(
  () => [open.value, props.threadId, selectedAgent.value, viewOnly.value] as const,
  ([isOpen]) => {
    if (!isOpen) {
      generation++
      url.value = null
      error.value = null
      return
    }
    void loadScreen()
  },
  { immediate: true },
)

function toggleControl() {
  viewOnly.value = !viewOnly.value
}

async function stopDesktop() {
  const agent = selectedAgent.value || undefined
  try {
    await chatApi.stopScreen(props.threadId, agent)
  } finally {
    open.value = false
  }
}

async function openNewTab() {
  const threadId = props.threadId
  const agent = selectedAgent.value || props.defaultAgent || props.agents[0]?.id
  if (!threadId || !agent) return
  const blank = window.open('', '_blank')
  try {
    const res = await chatApi.openScreen(threadId, {
      agent,
      viewOnly: viewOnly.value,
    })
    if (blank) {
      blank.opener = null
      blank.location.href = res.url
    } else {
      window.open(res.url, '_blank', 'noopener,noreferrer')
    }
  } catch (e) {
    blank?.close()
    toast.error(e instanceof Error ? e.message : 'Could not open agent screen.')
  }
}
</script>

<template>
  <aside
    v-if="open && wide"
    ref="asideRef"
    data-agent-screen-panel
    class="relative flex shrink-0 flex-col border-l bg-background"
    :style="{ width: clampedWidth !== null ? `${clampedWidth}px` : `${DEFAULT_WIDTH}px` }"
    aria-label="Agent screen"
  >
    <div
      role="separator"
      aria-orientation="vertical"
      aria-label="Resize screen panel"
      tabindex="0"
      class="absolute inset-y-0 left-0 z-10 w-1.5 cursor-col-resize hover:bg-primary/25 focus-visible:bg-primary/40 focus-visible:outline-none"
      @pointerdown="onResizeStart"
      @pointermove="onResizeMove"
      @pointerup="onResizeEnd"
      @pointercancel="onResizeEnd"
      @dblclick="resetWidth"
      @keydown="onResizeKeydown"
    />

    <header class="flex min-h-14 items-center gap-2 border-b px-3 py-2">
      <Monitor class="size-4 shrink-0 text-primary" />
      <select
        v-if="agents.length > 1"
        v-model="selectedAgent"
        aria-label="Select agent screen"
        class="h-8 rounded-lg border bg-background px-2 text-sm font-medium"
      >
        <option v-for="a in agents" :key="a.id" :value="a.id">{{ a.displayName }}</option>
      </select>
      <span v-else class="truncate text-sm font-semibold">
        {{ agents[0]?.displayName ?? 'Agent' }} screen
      </span>

      <span
        v-if="!viewOnly"
        data-screen-controlling-pill
        class="rounded-pill border border-status-warning/40 bg-status-warning/10 px-2 py-0.5 text-[0.6875rem] font-semibold text-status-warning"
      >
        Controlling
      </span>

      <div class="ml-auto flex items-center gap-1">
        <Button
          type="button"
          size="sm"
          :variant="viewOnly ? 'outline' : 'secondary'"
          class="h-8 gap-1 px-2.5 text-xs"
          data-screen-control-toggle
          @click="toggleControl"
        >
          <Hand class="size-3.5" />
          {{ viewOnly ? 'Take control' : 'View only' }}
        </Button>
        <Button type="button" variant="ghost" size="icon" class="size-8" aria-label="Refresh screen" @click="loadScreen">
          <RefreshCw class="size-4" />
        </Button>
        <Button v-if="url" type="button" variant="ghost" size="icon" class="size-8" aria-label="Open screen in new tab" @click="openNewTab">
          <ExternalLink class="size-4" />
        </Button>
        <Button type="button" variant="ghost" size="icon" class="size-8 text-muted-foreground hover:text-destructive" aria-label="Stop agent screen" data-screen-stop @click="stopDesktop">
          <Power class="size-4" />
        </Button>
        <Button type="button" variant="ghost" size="icon" class="size-8" aria-label="Close screen" @click="open = false">
          <X class="size-4" />
        </Button>
      </div>
    </header>

    <div class="relative min-h-0 flex-1 bg-screen">
      <div v-if="loading" class="flex size-full flex-col items-center justify-center gap-2 text-sm text-screen-foreground/80">
        <span>Starting agent screen…</span>
      </div>
      <div v-else-if="error" class="flex size-full flex-col items-center justify-center gap-3 p-6 text-center text-sm text-screen-foreground/85">
        <p>{{ error }}</p>
        <Button type="button" size="sm" variant="secondary" @click="loadScreen">Retry</Button>
      </div>
      <iframe
        v-else-if="url"
        :key="renderKey"
        :src="url"
        data-agent-screen-frame
        title="Agent screen"
        class="size-full border-0 bg-screen"
        allow="clipboard-read; clipboard-write"
      />
    </div>
  </aside>

  <Sheet v-else-if="open && !wide" :open="open" @update:open="open = $event">
    <SheetContent side="right" class="flex w-full flex-col p-0 sm:max-w-lg">
      <SheetTitle class="sr-only">Agent screen</SheetTitle>
      <SheetDescription class="sr-only">Live virtual desktop for the workspace browser.</SheetDescription>
      <header class="flex min-h-14 items-center gap-2 border-b px-3 py-2">
        <Monitor class="size-4 shrink-0 text-primary" />
        <span class="truncate text-sm font-semibold">Agent screen</span>
        <div class="ml-auto flex items-center gap-1">
          <Button type="button" size="sm" :variant="viewOnly ? 'outline' : 'secondary'" class="h-8 gap-1 px-2 text-xs" @click="toggleControl">
            <Hand class="size-3.5" />
            {{ viewOnly ? 'Take control' : 'View only' }}
          </Button>
          <Button v-if="url" type="button" variant="ghost" size="icon" class="size-8" aria-label="Open screen in new tab" @click="openNewTab">
            <ExternalLink class="size-4" />
          </Button>
          <Button type="button" variant="ghost" size="icon" class="size-8" aria-label="Stop agent screen" @click="stopDesktop">
            <Power class="size-4" />
          </Button>
        </div>
      </header>
      <div class="relative min-h-0 flex-1 bg-screen">
        <div v-if="loading" class="flex size-full items-center justify-center text-sm text-screen-foreground/80">Starting agent screen…</div>
        <div v-else-if="error" class="flex size-full flex-col items-center justify-center gap-3 p-6 text-center text-sm text-screen-foreground/85">
          <p>{{ error }}</p>
          <Button type="button" size="sm" variant="secondary" @click="loadScreen">Retry</Button>
        </div>
        <iframe v-else-if="url" :key="renderKey" :src="url" title="Agent screen" class="size-full border-0 bg-screen" />
      </div>
    </SheetContent>
  </Sheet>
</template>
