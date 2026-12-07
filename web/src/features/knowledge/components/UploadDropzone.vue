<script setup lang="ts">
import { Upload } from '@lucide/vue'
import { ref } from 'vue'
import type { KnowledgeUploadResult } from '../types'

defineProps<{
  uploading?: boolean
  result?: KnowledgeUploadResult | null
  error?: string | null
}>()

const emit = defineEmits<{
  upload: [files: File[]]
}>()

const dragging = ref(false)
const fileInput = ref<HTMLInputElement | null>(null)

function onDrop(e: DragEvent) {
  dragging.value = false
  const files = Array.from(e.dataTransfer?.files ?? [])
  if (files.length > 0) emit('upload', files)
}

function onPick(e: Event) {
  const input = e.target as HTMLInputElement
  const files = Array.from(input.files ?? [])
  if (files.length > 0) emit('upload', files)
  input.value = ''
}
</script>

<template>
  <div class="grid gap-2">
    <div
      class="flex cursor-pointer flex-col items-center justify-center gap-1.5 rounded-xl border-2 border-dashed px-4 py-6 text-center transition-colors"
      :class="dragging ? 'border-primary bg-primary/5' : 'border-muted-foreground/25 hover:border-primary/50'"
      @dragover.prevent="dragging = true"
      @dragleave.prevent="dragging = false"
      @drop.prevent="onDrop"
      @click="fileInput?.click()"
    >
      <Upload class="size-5 text-muted-foreground" />
      <p class="text-sm font-medium">
        {{ uploading ? 'Uploading and indexing…' : 'Drop .md, .pdf, .txt, .json, .csv, .html, or .zip files here' }}
      </p>
      <p class="text-xs text-muted-foreground">Or click to browse (max 50 MB / 500 files per upload)</p>
      <input
        ref="fileInput"
        type="file"
        class="hidden"
        multiple
        accept=".md,.markdown,.txt,.json,.csv,.html,.htm,.pdf,.zip"
        @change="onPick"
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
  </div>
</template>
