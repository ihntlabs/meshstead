<script setup lang="ts">
import { ChevronRight, FileText, Folder, RefreshCw } from '@lucide/vue'
import { computed } from 'vue'
import { Button } from '@/shared/ui/button'
import type { WorkspaceFolder } from '../types'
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

const props = defineProps<{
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
}>()

const emit = defineEmits<{
  pick: [ref: string]
  activate: [row: TreeRow]
  retryWorkspaces: []
}>()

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
    <p class="text-sm text-muted-foreground">This chat's turns haven't changed any files yet.</p>
  </template>

  <template v-else-if="workspaces">
    <label class="flex flex-col gap-1 text-xs font-medium text-muted-foreground">
      Workspace
      <select
        class="h-9 rounded-lg border border-input bg-background px-2 text-sm text-foreground"
        :value="selectedRef ?? ''"
        @change="emit('pick', ($event.target as HTMLSelectElement).value)"
      >
        <option v-if="!selectedRef" value="" disabled>Choose a workspace</option>
        <option v-for="row in pickerRows" :key="row.ref" :value="row.ref" :data-workspace="row.ref">{{ row.text }}</option>
      </select>
    </label>

    <template v-if="selectedRef">
      <p v-if="changesTruncated" data-truncated role="note" class="rounded-lg border border-border bg-muted/60 px-3 py-2 text-xs text-muted-foreground">
        The latest turn changed more files than are listed: the Changed marks may be incomplete.
      </p>

      <div data-tree class="min-w-0">
        <p v-if="rootFailed" class="text-sm text-muted-foreground">Couldn't load this folder.</p>
        <p v-else-if="root && root.entries.length === 0" class="text-sm text-muted-foreground">This folder is empty.</p>
        <template v-else-if="root">
          <p v-if="root.cut" data-cut class="mb-1 text-xs text-muted-foreground">Showing the first entries — this folder holds more.</p>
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
        <p v-else-if="fileView && fileView.binary" data-binary class="text-sm text-muted-foreground">binary file, {{ fileView.size }} bytes</p>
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
