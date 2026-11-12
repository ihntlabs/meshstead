<script setup lang="ts">
import { computed, ref } from 'vue'
import { artifactUrl } from '../api'
import type { FilePartData, TurnPart } from '../types'
import { Button } from '@/shared/ui/button'
import FileTextPreview from './FileTextPreview.vue'
import ImageViewer from './ImageViewer.vue'

/**
 * The files a turn shared, drawn under its answer. A well-formed version 1 file part draws by its
 * display kind; anything else is the part's own summary (the versioning fallback).
 */
const props = defineProps<{ threadId: string; parts: TurnPart[] }>()

/** The file part's data: kind `file`, version 1, every field present. Null for anything else. */
function fileData(part: TurnPart): FilePartData | null {
  const inner = part.part
  if (inner.kind !== 'file' || inner.kindVersion !== 1 || typeof inner.data !== 'object' || inner.data === null) return null
  const d = inner.data as Record<string, unknown>
  const prov = d.provenance as Record<string, unknown> | null
  if (
    typeof d.artifactId !== 'string' ||
    typeof d.title !== 'string' ||
    typeof d.mediaType !== 'string' ||
    typeof d.size !== 'number' ||
    typeof d.sha256 !== 'string' ||
    typeof d.source !== 'boolean' ||
    (d.display !== 'image' && d.display !== 'text' && d.display !== 'download') ||
    typeof prov !== 'object' ||
    prov === null ||
    typeof prov.class !== 'string' ||
    typeof prov.by !== 'string' ||
    typeof prov.label !== 'string' ||
    (prov.tool !== null && typeof prov.tool !== 'string')
  ) {
    return null
  }
  return d as unknown as FilePartData
}

/** A file's size in the words a person uses (the C# FileSizes.Text): bytes, whole KB, or MB with one decimal. */
function fileSize(bytes: number): string {
  if (bytes < 1_024) return `${bytes} bytes`
  if (bytes < 1_048_576) return `${Math.floor(bytes / 1_024)} KB`
  return `${(bytes / 1_048_576).toFixed(1)} MB`
}

type Item =
  | { key: string; view: 'summary'; summary: string }
  | { key: string; view: FilePartData['display']; data: FilePartData }

const items = computed<Item[]>(() =>
  props.parts.map((p) => {
    const data = fileData(p)
    return data ? { key: p.part.partId, view: data.display, data } : { key: p.part.partId, view: 'summary' as const, summary: p.part.summary }
  }),
)

const viewing = ref<FilePartData | null>(null)
const viewerOpen = ref(false)
function openViewer(data: FilePartData) {
  viewing.value = data
  viewerOpen.value = true
}
const viewingUrl = computed(() => (viewing.value ? artifactUrl(props.threadId, viewing.value.artifactId) : ''))
</script>

<template>
  <div class="flex flex-col gap-2.5">
    <template v-for="item in items" :key="item.key">
      <div v-if="item.view === 'image'" class="flex flex-col gap-1">
        <Button
          variant="ghost"
          size="sm"
          class="h-auto w-fit p-0"
          :aria-label="`View ${item.data.title}`"
          @click="openViewer(item.data)"
        >
          <img
            :src="artifactUrl(threadId, item.data.artifactId)"
            :alt="item.data.title"
            referrerpolicy="no-referrer"
            loading="lazy"
            class="block max-h-80 max-w-full rounded-xl"
          />
        </Button>
        <p class="text-xs text-muted-foreground">{{ item.data.provenance.label }}</p>
      </div>
      <FileTextPreview
        v-else-if="item.view === 'text'"
        :url="artifactUrl(threadId, item.data.artifactId)"
        :title="item.data.title"
        :label="item.data.provenance.label"
      />
      <div
        v-else-if="item.view === 'download'"
        class="flex flex-wrap items-baseline gap-x-2 gap-y-0.5 rounded-xl border bg-card px-3 py-2.5 text-card-foreground"
      >
        <span class="text-sm font-medium break-words">{{ item.data.title }}</span>
        <span class="text-xs text-muted-foreground tabular-nums">{{ fileSize(item.data.size) }}</span>
        <span class="text-xs text-muted-foreground">{{ item.data.provenance.label }}</span>
        <a :href="artifactUrl(threadId, item.data.artifactId)" :download="item.data.title" class="text-sm font-medium underline underline-offset-2">Download</a>
      </div>
      <p v-else-if="item.view === 'summary'" class="text-sm text-muted-foreground break-words">{{ item.summary }}</p>
    </template>
    <ImageViewer
      v-if="viewing"
      v-model:open="viewerOpen"
      :src="viewingUrl"
      :alt="viewing.title"
      :title="viewing.title"
      :label="viewing.provenance.label"
      :download-url="viewingUrl"
    />
  </div>
</template>
