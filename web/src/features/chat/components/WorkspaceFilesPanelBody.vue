<script setup lang="ts">
import { ChevronRight, ExternalLink, FileText, Folder, Globe, RefreshCw, Square } from '@lucide/vue'
import { computed, ref, useId } from 'vue'
import { Button } from '@/shared/ui/button'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import type { WorkspaceFolder, WorkspacePorts } from '../types'
import FileTextPreview from './FileTextPreview.vue'

/**
 * The files panel's contents, shared by the desktop column and the phone sheet: the workspace picker, the lazy folder
 * tree with its changed badges and its uncertainty/cut/empty/failure states, and the read-only file view. Presentational:
 * every load decision belongs to WorkspaceFilesPanel, which owns the stale-answer guard.
 */
interface TreeRow {
  path: string
  name: string
  kind: string
  changed: boolean
  depth: number
}

const props = withDefaults(defineProps<{
  /** Null while the first read is on its way. */
  workspaces: unknown[] | null
  workspacesFailed: boolean
  pickerRows: { ref: string; text: string }[]
  selectedRef: string | null
  treeRows: TreeRow[]
  folders: Record<string, WorkspaceFolder>
  folderFailed: Record<string, boolean>
  changesTruncated: boolean
  openFile: string | null
  fileView: { text: string; size: number; cut: boolean; binary: boolean } | null
  fileFailed: boolean
  fileUrl: (path: string) => string
  previewEnabled?: boolean
  ports?: WorkspacePorts | null
  portsFailed?: boolean
  stoppingPreview?: boolean
}>(), {
  previewEnabled: false,
  ports: null,
  portsFailed: false,
  stoppingPreview: false,
})

const emit = defineEmits<{
  pick: [ref: string]
  activate: [row: TreeRow]
  retryWorkspaces: []
  refreshPorts: []
  openPort: [port: number, newTab: boolean]
  stopPreview: []
}>()

const workspaceSelectId = useId()
const customPort = ref<string | number>('')
function submitCustomPort() {
  const port = Number.parseInt(String(customPort.value).trim(), 10)
  if (!Number.isInteger(port) || port < 1 || port > 65535 || port === 3128) return
  emit('openPort', port, false)
  customPort.value = ''
}

const root = computed(() => props.folders['.'] ?? null)
const rootFailed = computed(() => props.folderFailed['.'] === true)
const expanded = (path: string) => path in props.folders
const isDir = (row: TreeRow) => row.kind === 'dir'
const fileName = computed(() => (props.openFile ? props.openFile.split('/').at(-1)! : ''))
</script>

<template>
  <template v-if="workspacesFailed">
    <p data-error role="alert" class="text-sm text-muted-foreground">Couldn't load the workspaces.</p>
    <Button variant="outline" size="sm" class="self-start" data-retry @click="emit('retryWorkspaces')"><RefreshCw class="size-3.5" />Try again</Button>
  </template>

  <template v-else-if="workspaces && workspaces.length === 0">
    <p class="text-sm text-muted-foreground">No files have been modified in this thread yet.</p>
  </template>

  <template v-else-if="workspaces">
    <div class="flex flex-col gap-1">
      <Label :for="workspaceSelectId" class="text-xs font-medium text-muted-foreground">Workspace</Label>
      <Select
        :model-value="selectedRef ?? undefined"
        @update:model-value="(v) => { if (v) emit('pick', String(v)) }"
      >
        <SelectTrigger :id="workspaceSelectId" data-workspace-select class="h-9 w-full text-sm">
          <SelectValue placeholder="Choose a workspace" />
        </SelectTrigger>
        <SelectContent>
          <SelectItem v-for="row in pickerRows" :key="row.ref" :value="row.ref" :data-workspace="row.ref">
            {{ row.text }}
          </SelectItem>
        </SelectContent>
      </Select>
    </div>

    <template v-if="selectedRef">
      <div v-if="previewEnabled" data-preview-ports class="flex flex-col gap-2 rounded-lg border bg-card p-2.5">
        <div class="flex items-center justify-between gap-2">
          <span class="flex items-center gap-1.5 text-xs font-medium text-muted-foreground">
            <Globe class="size-3.5" />Live preview
          </span>
          <div class="flex items-center gap-1">
            <Button
              v-if="ports && ports.running && ports.ports.length > 0"
              type="button"
              variant="ghost"
              size="sm"
              data-stop-workspace-preview
              class="h-6 px-2 text-xs text-muted-foreground hover:text-destructive"
              :disabled="stoppingPreview"
              @click="emit('stopPreview')"
            >
              <Square class="size-3 fill-current" />
              Stop
            </Button>
            <Button variant="ghost" size="icon" class="size-6" aria-label="Refresh listening ports" data-refresh-ports @click="emit('refreshPorts')">
              <RefreshCw class="size-3" />
            </Button>
          </div>
        </div>
        <p v-if="portsFailed" class="text-xs text-muted-foreground">Couldn't check listening ports.</p>
        <p v-else-if="ports && !ports.running" class="text-xs text-muted-foreground">Workspace is stopped; open a port or start a server to resume it.</p>
        <div v-else-if="ports && ports.ports.length > 0" class="flex flex-wrap gap-1.5">
          <div v-for="port in ports.ports" :key="port" class="inline-flex items-center rounded-md border bg-background">
            <button
              type="button"
              :data-port-pill="port"
              class="px-2 py-1 font-mono text-xs font-medium hover:bg-muted"
              @click="emit('openPort', port, false)"
            >
              :{{ port }}
            </button>
            <button
              type="button"
              :data-port-tab="port"
              :aria-label="`Open port ${port} in new tab`"
              class="border-l px-1.5 py-1 text-muted-foreground hover:bg-muted hover:text-foreground"
              @click="emit('openPort', port, true)"
            >
              <ExternalLink class="size-3" />
            </button>
          </div>
        </div>
        <p v-else-if="ports" class="text-xs text-muted-foreground">No listening ports detected.</p>
        <form class="flex items-center gap-1.5" @submit.prevent="submitCustomPort">
          <input
            v-model="customPort"
            type="number"
            min="1"
            max="65535"
            placeholder="Port (e.g. 5173)"
            aria-label="Preview port"
            data-custom-port
            class="h-7 min-w-0 flex-1 rounded-md border border-input bg-background px-2 font-mono text-xs"
          />
          <Button type="submit" variant="outline" size="sm" class="h-7 px-2 text-xs" data-custom-port-open>Open</Button>
        </form>
      </div>

      <p v-if="changesTruncated" data-truncated role="note" class="rounded-lg border border-border bg-muted/60 px-3 py-2 text-xs text-muted-foreground">
        The latest turn modified more files than shown; Changed badges may be incomplete.
      </p>

      <div data-tree class="min-w-0">
        <p v-if="rootFailed" class="text-sm text-muted-foreground">Couldn't load this folder.</p>
        <p v-else-if="root && root.entries.length === 0" class="text-sm text-muted-foreground">This folder is empty.</p>
        <template v-else-if="root">
          <p v-if="root.cut" data-cut class="mb-1 text-xs text-muted-foreground">Showing partial entries; this folder contains more items.</p>
          <ul class="flex list-none flex-col">
            <li v-for="row in treeRows" :key="row.path">
              <button
                type="button"
                :data-entry="row.path"
                class="flex w-full items-center gap-1.5 rounded-md px-1.5 py-1 text-left text-sm hover:bg-muted"
                :style="{ paddingLeft: `${0.375 + row.depth * 1.125}rem` }"
                :aria-expanded="isDir(row) ? expanded(row.path) : undefined"
                @click="emit('activate', row)"
              >
                <ChevronRight v-if="isDir(row)" class="size-3.5 shrink-0 text-muted-foreground transition-transform" :class="{ 'rotate-90': expanded(row.path) }" />
                <Folder v-if="isDir(row)" class="size-3.5 shrink-0 text-muted-foreground" />
                <FileText v-else class="size-3.5 shrink-0 text-muted-foreground" />
                <span class="min-w-0 flex-1 truncate">{{ row.name }}</span>
                <span v-if="row.changed" data-changed class="shrink-0 rounded-full bg-primary/10 px-1.5 py-0.5 text-[0.6875rem] font-medium text-primary">Changed</span>
              </button>
              <p v-if="folderFailed[row.path] && !expanded(row.path)" class="py-1 pl-8 text-xs text-muted-foreground">Couldn't load this folder.</p>
            </li>
          </ul>
        </template>
      </div>

      <div v-if="openFile" data-file class="min-w-0 border-t pt-3">
        <p v-if="fileFailed" data-file-error role="alert" class="text-sm text-muted-foreground">Couldn't load this file.</p>
        <p v-else-if="fileView && fileView.binary" data-binary class="text-sm text-muted-foreground">Binary file ({{ fileView.size }} bytes)</p>
        <FileTextPreview
          v-else-if="fileView"
          :url="fileUrl(openFile)"
          :title="fileName"
          :label="openFile"
          :text="fileView.text"
          :downloadable="false"
        />
      </div>
    </template>
  </template>
</template>
