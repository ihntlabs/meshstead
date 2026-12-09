<script setup lang="ts">
import { X } from '@lucide/vue'
import { useEventListener } from '@vueuse/core'
import { computed, nextTick, ref, shallowRef, useTemplateRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { clockTime } from '@/shared/lib/time'
import { Button } from '@/shared/ui/button'
import { Sheet, SheetContent, SheetDescription, SheetTitle } from '@/shared/ui/sheet'
import * as chatApi from '../api'
import { usePreviewConfigQuery } from '../composables/useChatConfig'
import { useChat } from '../store'
import type { PreviewTarget, ThreadWorkspace, WorkspaceFolder, WorkspacePorts } from '../types'
import WorkspaceFilesPanelBody from './WorkspaceFilesPanelBody.vue'
import WorkspaceHistory from './WorkspaceHistory.vue'

/**
 * The read-only files panel: the workspaces this chat's turns touched, one folder at a time (a folder's entries load only
 * when it is opened), the latest measured turn's changes badged. Nothing here edits or downloads. On a wide screen the
 * panel is a right-hand column; on a phone a full-width sheet.
 *
 * Every answer is checked against a generation: switching the thread or the workspace bumps it, so a response still on its
 * way cannot populate a newer selection. `refreshKey` bumps when the thread's checkpoints reload (a turn was measured):
 * the workspaces and the open folder are re-read for fresh badges, keeping the folder path and the open file.
 */
const props = withDefaults(defineProps<{ threadId: string; wide: boolean; refreshKey?: number }>(), { refreshKey: 0 })
const open = defineModel<boolean>('open', { required: true })
const emit = defineEmits<{ close: []; openPreview: [target: PreviewTarget, newTab: boolean] }>()

const chat = useChat()
const previewConfigQuery = usePreviewConfigQuery()
const previewEnabled = computed(() => previewConfigQuery.data.value?.enabled ?? false)

const workspaces = shallowRef<ThreadWorkspace[] | null>(null)
const workspacesFailed = shallowRef(false)
const selectedRef = shallowRef<string | null>(null)
/** The loaded folders of the selected workspace, keyed by their workspace-relative path ("." is the top). */
const folders = shallowRef<Record<string, WorkspaceFolder>>({})
const folderFailed = shallowRef<Record<string, boolean>>({})
/** The latest measured turn's diff was itself capped: the Changed marks may be incomplete, and the panel says so. */
const changesTruncated = shallowRef(false)
const openFile = shallowRef<string | null>(null)
const fileView = shallowRef<{ text: string; size: number; cut: boolean; binary: boolean } | null>(null)
const fileFailed = shallowRef(false)
const ports = shallowRef<WorkspacePorts | null>(null)
const portsFailed = shallowRef(false)

/** Bumped on every thread or selection change; an answer from an older generation is dropped. */
let generation = 0
const stale = (gen: number, ref: string | null) => gen !== generation || ref !== selectedRef.value

function clearSelection() {
  selectedRef.value = null
  folders.value = {}
  folderFailed.value = {}
  changesTruncated.value = false
  openFile.value = null
  fileView.value = null
  fileFailed.value = false
  ports.value = null
  portsFailed.value = false
}

/** The folders the tree shows, derived from what has loaded; the tree walks the loaded rows by path. */
const treeRows = computed(() => {
  const rows: { path: string; name: string; kind: string; changed: boolean; depth: number }[] = []
  const walk = (path: string, depth: number) => {
    const folder = folders.value[path]
    if (!folder) return
    for (const entry of folder.entries) {
      const full = path === '.' ? entry.name : `${path}/${entry.name}`
      rows.push({ path: full, name: entry.name, kind: entry.kind, changed: entry.changed, depth })
      if (entry.kind === 'dir' && full in folders.value) walk(full, depth + 1)
    }
  }
  walk('.', 0)
  return rows
})

/** The selected workspace's stable group, for its history list (null until one is picked, or for an older core). */
const selectedGroup = computed(() => (workspaces.value ?? []).find((w) => w.ref === selectedRef.value)?.group ?? null)

/** The workspace picker's options: a label a person recognizes, the agent's name, and when it last changed. */
const pickerRows = computed(() =>
  (workspaces.value ?? []).map((w) => ({ ref: w.ref, text: `${w.label} · ${chat.agentName(w.agent)} · ${clockTime(w.lastUsedAt)}` })),
)

async function loadWorkspaces() {
  const gen = generation
  const threadId = props.threadId
  workspacesFailed.value = false
  try {
    const list = await chatApi.listThreadWorkspaces(threadId)
    if (gen !== generation || props.threadId !== threadId) return
    // A new turn moves a workspace's reference (it names the latest turn): the same workspace, by its group, stays selected.
    const before = (workspaces.value ?? []).find((w) => w.ref === selectedRef.value)?.group
    const moved = before && !list.some((w) => w.ref === selectedRef.value) ? list.find((w) => w.group === before) : undefined
    workspaces.value = list
    if (moved) {
      selectedRef.value = moved.ref
      for (const path of Object.keys(folders.value)) void loadFolder(path)
      if (openFile.value) void loadFile(openFile.value)
      if (previewEnabled.value) void loadPorts()
    } else if (selectedRef.value && !list.some((w) => w.ref === selectedRef.value)) {
      // The newest read no longer names this workspace: the selection cannot stand, so the panel falls back to the list.
      generation++
      clearSelection()
    } else if (selectedRef.value) {
      // Fresh badges for the folder the reader is looking at, and fresh text for the open file; the paths are kept.
      for (const path of Object.keys(folders.value)) void loadFolder(path)
      if (openFile.value) void loadFile(openFile.value)
      if (previewEnabled.value) void loadPorts()
    }
  } catch {
    if (gen !== generation || props.threadId !== threadId) return
    workspacesFailed.value = true
  }
}

async function loadFolder(path: string) {
  const ref = selectedRef.value
  if (!ref) return
  const gen = generation
  const threadId = props.threadId
  try {
    const view = await chatApi.listWorkspaceFiles(threadId, ref, path)
    if (stale(gen, ref) || props.threadId !== threadId) return
    folders.value = { ...folders.value, [path]: view }
    folderFailed.value = { ...folderFailed.value, [path]: false }
    changesTruncated.value = view.changesTruncated
  } catch (e) {
    if (stale(gen, ref) || props.threadId !== threadId) return
    if (path === '.' && e instanceof ApiError && e.status === 404) {
      // The workspace itself is gone: back to the list, as the fresh workspaces read will confirm.
      generation++
      clearSelection()
      return
    }
    folderFailed.value = { ...folderFailed.value, [path]: true }
  }
}

async function loadFile(path: string) {
  const ref = selectedRef.value
  if (!ref) return
  const gen = generation
  const threadId = props.threadId
  openFile.value = path
  fileView.value = null
  fileFailed.value = false
  try {
    const view = await chatApi.readWorkspaceFile(threadId, ref, path)
    if (stale(gen, ref) || props.threadId !== threadId || openFile.value !== path) return
    fileView.value = view
  } catch {
    if (stale(gen, ref) || props.threadId !== threadId || openFile.value !== path) return
    fileFailed.value = true
  }
}

async function loadPorts() {
  if (!previewEnabled.value) return
  const ref = selectedRef.value
  if (!ref) return
  const gen = generation
  const threadId = props.threadId
  portsFailed.value = false
  try {
    const view = await chatApi.listWorkspacePorts(threadId, ref)
    if (stale(gen, ref) || props.threadId !== threadId) return
    ports.value = view
  } catch {
    if (stale(gen, ref) || props.threadId !== threadId) return
    portsFailed.value = true
  }
}

function handleOpenPort(port: number, newTab: boolean) {
  const ref = selectedRef.value
  if (!ref) return
  emit('openPreview', { reference: ref, port, path: '/', title: `Port ${port}` }, newTab)
}

const stoppingPreview = ref(false)
async function handleStopPreview() {
  const refVal = selectedRef.value
  const roomId = chat.currentRoomId
  if (!refVal || !roomId || stoppingPreview.value) return
  stoppingPreview.value = true
  try {
    await chat.stopPreviewWorkspace({ roomId, threadId: props.threadId, reference: refVal })
    toast.success('Preview stopped.')
    await loadPorts()
  } catch (err) {
    toast.error(err instanceof Error ? err.message : 'Could not stop preview.')
  } finally {
    stoppingPreview.value = false
  }
}

function pick(ref: string) {
  if (ref === selectedRef.value) return
  generation++
  selectedRef.value = ref
  folders.value = {}
  folderFailed.value = {}
  changesTruncated.value = false
  openFile.value = null
  fileView.value = null
  fileFailed.value = false
  ports.value = null
  portsFailed.value = false
  void loadFolder('.')
  if (previewEnabled.value) void loadPorts()
}

/** A directory row opens its folder on demand and folds it away when open; a file row opens the preview. */
function activate(row: { path: string; kind: string }) {
  if (row.kind === 'dir') {
    if (row.path in folders.value) {
      const next = { ...folders.value }
      delete next[row.path]
      folders.value = next
    } else {
      void loadFolder(row.path)
    }
  } else {
    void loadFile(row.path)
  }
}

const closeEl = useTemplateRef<InstanceType<typeof Button>>('closeEl')
const opener = shallowRef<HTMLElement | null>(null)

function close() {
  open.value = false
  emit('close')
}

watch(open, async (isOpen) => {
  if (!isOpen) {
    await nextTick()
    const back = opener.value
    if (back?.isConnected) back.focus()
    return
  }
  // Whoever opened the panel (the Files button, under the caret right now) gets it back when the panel closes.
  // ChatPage keeps the panel mounted closed, so this is captured on each closed→open transition, not at mount.
  opener.value = document.activeElement instanceof HTMLElement ? document.activeElement : null
  if (workspaces.value === null && !workspacesFailed.value) void loadWorkspaces()
  await nextTick()
  ;(closeEl.value?.$el as HTMLElement | undefined)?.focus()
}, { immediate: true })

watch(() => props.refreshKey, () => {
  if (open.value) void loadWorkspaces()
})

// A different thread: the selection and every outstanding answer belong to the old one.
watch(() => props.threadId, () => {
  generation++
  workspaces.value = null
  workspacesFailed.value = false
  clearSelection()
  if (open.value) void loadWorkspaces()
})

useEventListener(window, 'keydown', (e: KeyboardEvent) => {
  if (e.key === 'Escape' && open.value && props.wide) close()
})

const fileUrl = (path: string) =>
  `/api/threads/${props.threadId}/workspaces/${encodeURIComponent(selectedRef.value ?? '')}/file?path=${encodeURIComponent(path)}`
</script>

<template>
  <!-- Wide screen: a right-hand column beside the conversation. -->
  <aside v-if="wide" v-show="open" class="flex w-80 shrink-0 flex-col border-l bg-background" aria-label="Workspace files">
    <div class="flex items-center gap-2 border-b px-4 py-3">
      <h2 class="min-w-0 flex-1 font-serif text-base font-semibold tracking-[-0.01em]">Files</h2>
      <Button ref="closeEl" variant="ghost" size="icon" class="rounded-pill" aria-label="Close" data-close @click="close"><X /></Button>
    </div>
    <div class="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto p-4">
      <WorkspaceFilesPanelBody
        :workspaces="workspaces"
        :workspaces-failed="workspacesFailed"
        :picker-rows="pickerRows"
        :selected-ref="selectedRef"
        :tree-rows="treeRows"
        :folders="folders"
        :folder-failed="folderFailed"
        :changes-truncated="changesTruncated"
        :open-file="openFile"
        :file-view="fileView"
        :file-failed="fileFailed"
        :file-url="fileUrl"
        :preview-enabled="previewEnabled"
        :ports="ports"
        :ports-failed="portsFailed"
        :stopping-preview="stoppingPreview"
        @pick="pick"
        @activate="activate"
        @retry-workspaces="loadWorkspaces"
        @refresh-ports="loadPorts"
        @open-port="handleOpenPort"
        @stop-preview="handleStopPreview"
      />
      <WorkspaceHistory v-if="selectedGroup" :thread-id="threadId" :group="selectedGroup" :refresh-key="refreshKey" />
    </div>
  </aside>

  <!-- Phone: a full-width sheet over the conversation. -->
  <Sheet v-else v-model:open="open">
    <SheetContent side="right" class="data-[side=right]:w-full data-[side=right]:sm:max-w-none">
      <SheetTitle class="font-serif text-base font-semibold">Files</SheetTitle>
      <SheetDescription class="sr-only">The files this chat's turns touched.</SheetDescription>
      <div class="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto">
        <WorkspaceFilesPanelBody
          :workspaces="workspaces"
          :workspaces-failed="workspacesFailed"
          :picker-rows="pickerRows"
          :selected-ref="selectedRef"
          :tree-rows="treeRows"
          :folders="folders"
          :folder-failed="folderFailed"
          :changes-truncated="changesTruncated"
          :open-file="openFile"
          :file-view="fileView"
          :file-failed="fileFailed"
          :file-url="fileUrl"
          :preview-enabled="previewEnabled"
          :ports="ports"
          :ports-failed="portsFailed"
          :stopping-preview="stoppingPreview"
          @pick="pick"
          @activate="activate"
          @retry-workspaces="loadWorkspaces"
          @refresh-ports="loadPorts"
          @open-port="handleOpenPort"
          @stop-preview="handleStopPreview"
        />
        <WorkspaceHistory v-if="selectedGroup" :thread-id="threadId" :group="selectedGroup" :refresh-key="refreshKey" />
      </div>
    </SheetContent>
  </Sheet>
</template>
