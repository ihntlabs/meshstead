<script setup lang="ts">
import { FolderUp, Upload } from '@lucide/vue'
import { ref, useId, useTemplateRef } from 'vue'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { collectDroppedFolderEntries, entriesFromFileList, type FolderSyncEntry, type FolderSyncResult } from '../folderSync'
import type { KnowledgeUploadResult } from '../types'

defineProps<{
  uploading?: boolean
  result?: KnowledgeUploadResult | null
  folderResult?: FolderSyncResult | null
  error?: string | null
}>()

const emit = defineEmits<{
  upload: [files: File[]]
  'sync-folder': [payload: { entries: FolderSyncEntry[]; deleteMissing: boolean }]
}>()

const deleteMissingId = useId()
const dragging = ref(false)
const deleteMissing = ref(false)
const fileInput = useTemplateRef<HTMLInputElement>('fileInput')
const folderInput = useTemplateRef<HTMLInputElement>('folderInput')

async function onDrop(e: DragEvent) {
  dragging.value = false
  if (!e.dataTransfer) return
  const { isDirectoryDrop, entries, files } = await collectDroppedFolderEntries(e.dataTransfer)
  if (isDirectoryDrop && entries.length > 0) {
    emit('sync-folder', { entries, deleteMissing: deleteMissing.value })
    return
  }
  if (files.length > 0) emit('upload', files)
}

function onPick(e: Event) {
  const input = e.target as HTMLInputElement
  const files = Array.from(input.files ?? [])
  if (files.length > 0) emit('upload', files)
  input.value = ''
}

function onPickFolder(e: Event) {
  const input = e.target as HTMLInputElement
  const files = Array.from(input.files ?? [])
  if (files.length > 0) {
    emit('sync-folder', {
      entries: entriesFromFileList(files),
      deleteMissing: deleteMissing.value,
    })
  }
  input.value = ''
}
</script>

<template>
  <div class="grid min-w-0 gap-2.5">
    <div
      class="flex min-w-0 flex-col items-center justify-center gap-2 rounded-xl border-2 border-dashed px-4 py-5 text-center transition-colors"
      :class="dragging ? 'border-primary bg-primary/5' : 'border-muted-foreground/25 hover:border-primary/50'"
      @dragover.prevent="dragging = true"
      @dragleave.prevent="dragging = false"
      @drop.prevent="onDrop"
    >
      <Upload class="size-5 text-muted-foreground" />
      <p class="max-w-full break-words text-sm font-medium">
        {{ uploading ? 'Syncing and indexing…' : 'Drop an Obsidian vault folder, .zip, or .md / .pdf files here' }}
      </p>
      <p class="max-w-full break-words text-xs text-muted-foreground">
        Folder sync skips .obsidian/ and .trash/, preserves subfolders, and only uploads new or changed notes.
      </p>
      <div class="mt-1 flex flex-wrap items-center justify-center gap-2">
        <Button type="button" size="sm" variant="outline" :disabled="uploading" @click="fileInput?.click()">
          <Upload class="mr-1.5 size-3.5" />
          Browse files / .zip
        </Button>
        <Button type="button" size="sm" variant="secondary" :disabled="uploading" @click="folderInput?.click()">
          <FolderUp class="mr-1.5 size-3.5" />
          Import / sync folder
        </Button>
      </div>
      <label :for="deleteMissingId" class="mt-1 flex cursor-pointer items-center gap-2 text-xs text-muted-foreground">
        <Checkbox
          :id="deleteMissingId"
          :model-value="deleteMissing"
          @update:model-value="(v) => { deleteMissing = v === true }"
        />
        <span>Remove notes deleted from folder</span>
      </label>
      <input
        ref="fileInput"
        type="file"
        class="hidden"
        multiple
        accept=".md,.markdown,.txt,.json,.csv,.html,.htm,.pdf,.zip"
        @change="onPick"
      />
      <input
        ref="folderInput"
        type="file"
        class="hidden"
        webkitdirectory
        directory
        multiple
        @change="onPickFolder"
      />
    </div>

    <p v-if="error" class="text-xs text-destructive">{{ error }}</p>
    <div v-if="result" class="rounded-lg border bg-muted/30 px-3 py-2 text-xs">
      <span class="font-medium">Uploaded {{ result.uploaded }}</span>
      <span v-if="result.skipped > 0"> · Skipped {{ result.skipped }}</span>
      <ul v-if="result.errors.length > 0" class="mt-1 list-disc pl-4 text-destructive">
        <li v-for="(err, idx) in result.errors" :key="idx">{{ err }}</li>
      </ul>
    </div>
    <div v-if="folderResult" class="rounded-lg border bg-muted/30 px-3 py-2 text-xs">
      <span class="font-medium">
        Synced {{ folderResult.upserted + folderResult.pdfsUploaded }} updated
      </span>
      <span v-if="folderResult.unchanged > 0"> · {{ folderResult.unchanged }} unchanged</span>
      <span v-if="folderResult.deleted > 0"> · {{ folderResult.deleted }} deleted</span>
      <span v-if="folderResult.skipped > 0"> · {{ folderResult.skipped }} skipped</span>
      <ul v-if="folderResult.errors.length > 0" class="mt-1 list-disc pl-4 text-destructive">
        <li v-for="(err, idx) in folderResult.errors" :key="idx">{{ err }}</li>
      </ul>
    </div>
  </div>
</template>
