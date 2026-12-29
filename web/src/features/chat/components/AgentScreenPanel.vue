<script setup lang="ts">
import { ExternalLink, Hand, Monitor, Power, RefreshCw, X } from '@lucide/vue'
import { ref, shallowRef, useTemplateRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { Button } from '@/shared/ui/button'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Sheet, SheetContent, SheetDescription, SheetTitle } from '@/shared/ui/sheet'
import * as chatApi from '../api'
import { useResizablePanel } from '../composables/useResizablePanel'
import type { CompiledBrowserSkillDraft } from '../types'
import RecordToSkillDialog from './RecordToSkillDialog.vue'
import ScreenSessionToolbar from './ScreenSessionToolbar.vue'

const props = withDefaults(defineProps<{
  threadId: string
  wide: boolean
  agents: { id: string; displayName: string }[]
  defaultAgent: string | null
  preferredViewOnly?: boolean
  isPrivateRoom?: boolean
  roomId?: string | null
}>(), {
  isPrivateRoom: false,
  roomId: null,
})
const open = defineModel<boolean>('open', { required: true })

const DEFAULT_WIDTH = 640
const SCREEN_IFRAME_SANDBOX = 'allow-scripts allow-same-origin allow-forms allow-pointer-lock'

const asideRef = useTemplateRef<HTMLElement>('asideRef')
const {
  clampedWidth,
  onResizeStart,
  onResizeMove,
  onResizeEnd,
  onResizeKeydown,
  resetWidth,
} = useResizablePanel({
  storageKey: 'meshstead.screenPanelWidth',
  minWidth: 360,
  defaultWidth: DEFAULT_WIDTH,
  maxRatio: 0.8,
  panelRef: asideRef,
})

const selectedAgent = shallowRef('')
const viewOnly = ref(true)
const url = shallowRef<string | null>(null)
const loading = ref(false)
const error = shallowRef<string | null>(null)
const renderKey = ref(0)
const skillDraft = shallowRef<CompiledBrowserSkillDraft | null>(null)
const skillDialogOpen = ref(false)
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

function handleRecordingStarted() {
  viewOnly.value = false
}

function handleRecordingStopped(draft: CompiledBrowserSkillDraft) {
  skillDraft.value = draft
  if (!props.wide) open.value = false
  skillDialogOpen.value = true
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
      <Select v-if="agents.length > 1" v-model="selectedAgent">
        <SelectTrigger aria-label="Select agent screen" class="h-8 w-auto min-w-[7rem] text-sm font-medium">
          <SelectValue />
        </SelectTrigger>
        <SelectContent>
          <SelectItem v-for="a in agents" :key="a.id" :value="a.id">{{ a.displayName }}</SelectItem>
        </SelectContent>
      </Select>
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

    <ScreenSessionToolbar
      v-if="isPrivateRoom && threadId && selectedAgent"
      :open="open"
      :is-private-room="isPrivateRoom"
      :thread-id="threadId"
      :agent="selectedAgent"
      @recording-started="handleRecordingStarted"
      @recording-stopped="handleRecordingStopped"
    />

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
        :sandbox="SCREEN_IFRAME_SANDBOX"
        referrerpolicy="no-referrer"
        class="size-full border-0 bg-screen"
        allow="clipboard-read; clipboard-write"
      />
    </div>
  </aside>

  <Sheet v-else-if="open && !wide" :open="open" @update:open="open = $event">
    <SheetContent side="right" :show-close-button="false" class="flex w-full flex-col gap-0 p-0 sm:max-w-lg">
      <SheetTitle class="sr-only">Agent screen</SheetTitle>
      <SheetDescription class="sr-only">Live virtual desktop for the workspace browser.</SheetDescription>
      <header class="flex min-h-14 items-center gap-2 border-b px-3 py-2">
        <Monitor class="size-4 shrink-0 text-primary" />
        <span class="truncate text-sm font-semibold">Agent screen</span>
        <div class="ml-auto flex items-center gap-1">
          <Button type="button" size="sm" :variant="viewOnly ? 'outline' : 'secondary'" class="h-8 gap-1 px-2 text-xs pointer-coarse:min-h-11" @click="toggleControl">
            <Hand class="size-3.5" />
            {{ viewOnly ? 'Take control' : 'View only' }}
          </Button>
          <Button v-if="url" type="button" variant="ghost" size="icon" class="size-8 pointer-coarse:min-h-11 pointer-coarse:min-w-11" aria-label="Open screen in new tab" @click="openNewTab">
            <ExternalLink class="size-4" />
          </Button>
          <Button type="button" variant="ghost" size="icon" class="size-8 text-muted-foreground hover:text-destructive pointer-coarse:min-h-11 pointer-coarse:min-w-11" aria-label="Stop agent screen" @click="stopDesktop">
            <Power class="size-4" />
          </Button>
          <Button type="button" variant="ghost" size="icon" class="size-8 pointer-coarse:min-h-11 pointer-coarse:min-w-11" aria-label="Close screen" @click="open = false">
            <X class="size-4" />
          </Button>
        </div>
      </header>
      <ScreenSessionToolbar
        v-if="isPrivateRoom && threadId && selectedAgent"
        :open="open"
        :is-private-room="isPrivateRoom"
        :thread-id="threadId"
        :agent="selectedAgent"
        @recording-started="handleRecordingStarted"
        @recording-stopped="handleRecordingStopped"
      />
      <div class="relative min-h-0 flex-1 bg-screen">
        <div v-if="loading" class="flex size-full items-center justify-center text-sm text-screen-foreground/80">Starting agent screen…</div>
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
          :sandbox="SCREEN_IFRAME_SANDBOX"
          referrerpolicy="no-referrer"
          class="size-full border-0 bg-screen"
          allow="clipboard-read; clipboard-write"
        />
      </div>
    </SheetContent>
  </Sheet>

  <RecordToSkillDialog
    v-if="isPrivateRoom"
    v-model:open="skillDialogOpen"
    :draft="skillDraft"
    :agent-id="selectedAgent"
    :agent-name="agents.find((a) => a.id === selectedAgent)?.displayName"
    :room-id="roomId"
  />
</template>
