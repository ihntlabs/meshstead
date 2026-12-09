<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, useTemplateRef, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardFooter, CardHeader, CardTitle } from '@/shared/ui/card'
import { sanitizeSvg } from '../svgSanitizer'
import ImageViewer from './ImageViewer.vue'

/**
 * The first screen of a shared text file, read over the checked fetch. The preview stops at 40 lines;
 * "Show all" drops the limit (the server still caps the file at 2 MiB). A file that cannot be read says so.
 * When the text is a valid SVG document, it is sanitized and rendered as a sandboxed `<img>` blob by default,
 * with a toggle to inspect the raw source.
 * The file is fetched when the card first comes into view, not when the thread opens: a long thread with many text
 * files fetches only the ones someone scrolls to. Without IntersectionObserver it is fetched at once.
 *
 * A caller that has already read the text (the workspace files panel) passes it as `text` and the card skips its own
 * fetch entirely; `failed` there says the read failed. `downloadable` false drops the footer link - the panel is read-only.
 */
const props = withDefaults(defineProps<{ url: string; title: string; label: string; text?: string; failed?: boolean; downloadable?: boolean }>(), {
  downloadable: true,
})

const PREVIEW_LINES = 40
const fetched = ref<string | null>(null)
const fetchFailed = ref(false)
const provided = computed(() => props.text !== undefined)
const content = computed(() => (provided.value ? props.text! : fetched.value))
const failed = computed(() => (provided.value ? props.failed ?? false : fetchFailed.value))
const showAll = ref(false)
const showSource = ref(false)
const viewerOpen = ref(false)

const sanitizedSvg = computed(() => (content.value !== null ? sanitizeSvg(content.value) : null))
const svgBlobUrl = ref<string | null>(null)

function revokeBlobUrl() {
  if (svgBlobUrl.value && typeof URL.revokeObjectURL === 'function') {
    URL.revokeObjectURL(svgBlobUrl.value)
  }
  svgBlobUrl.value = null
}

watch(
  sanitizedSvg,
  (svg) => {
    revokeBlobUrl()
    if (svg && typeof URL.createObjectURL === 'function') {
      svgBlobUrl.value = URL.createObjectURL(new Blob([svg], { type: 'image/svg+xml' }))
    }
  },
  { immediate: true },
)

const isSvgPreview = computed(() => Boolean(sanitizedSvg.value && svgBlobUrl.value))

const lineCount = (text: string) => text.split('\n').length
const preview = computed(() => {
  const text = content.value ?? ''
  return showAll.value || lineCount(text) <= PREVIEW_LINES ? text : text.split('\n').slice(0, PREVIEW_LINES).join('\n')
})
const canShowAll = computed(
  () =>
    content.value !== null &&
    !showAll.value &&
    lineCount(content.value) > PREVIEW_LINES &&
    (!isSvgPreview.value || showSource.value),
)

async function load() {
  try {
    const res = await fetch(props.url, { credentials: 'same-origin' })
    if (!res.ok) throw new Error(`HTTP ${res.status}`)
    fetched.value = await res.text()
  } catch {
    fetchFailed.value = true
  }
}

const card = useTemplateRef<{ $el: Element }>('card')
let observer: IntersectionObserver | null = null
onMounted(() => {
  if (provided.value || typeof IntersectionObserver === 'undefined') {
    if (!provided.value) void load()
    return
  }
  const el = card.value?.$el
  if (!(el instanceof Element)) {
    void load()
    return
  }
  observer = new IntersectionObserver((entries) => {
    if (!entries.some((e) => e.isIntersecting)) return
    observer?.disconnect()
    observer = null
    void load()
  })
  observer.observe(el)
})
onBeforeUnmount(() => {
  observer?.disconnect()
  revokeBlobUrl()
})
</script>

<template>
  <Card ref="card" class="py-4">
    <CardHeader class="flex flex-row items-start justify-between gap-2 border-b">
      <div class="min-w-0 flex-1">
        <CardTitle class="text-base break-words">{{ title }}</CardTitle>
        <CardDescription class="text-xs">{{ label }}</CardDescription>
      </div>
      <Button
        v-if="isSvgPreview"
        variant="ghost"
        size="sm"
        class="h-7 shrink-0 px-2 text-xs"
        data-svg-toggle
        @click="showSource = !showSource"
      >
        {{ showSource ? 'Preview' : 'Source' }}
      </Button>
    </CardHeader>
    <CardContent class="min-w-0 pt-3">
      <p v-if="failed" class="text-sm text-muted-foreground">Couldn't load this file.</p>
      <template v-else-if="isSvgPreview && !showSource">
        <Button
          variant="ghost"
          size="sm"
          class="h-auto pointer-coarse:h-auto w-full p-0"
          :aria-label="`View ${title}`"
          @click="viewerOpen = true"
        >
          <div class="w-full overflow-hidden rounded-lg border bg-canvas p-2">
            <img
              :src="svgBlobUrl!"
              :alt="title"
              referrerpolicy="no-referrer"
              class="block max-h-[28rem] w-full object-contain"
            />
          </div>
        </Button>
      </template>
      <pre
        v-else-if="content !== null"
        class="max-h-80 overflow-auto rounded-lg bg-muted px-3 py-2 font-mono text-xs leading-relaxed whitespace-pre-wrap break-words"
      >{{ preview }}</pre>
    </CardContent>
    <div v-if="canShowAll" class="px-4 pb-2 sm:px-6">
      <Button variant="ghost" size="sm" class="h-7 px-2 text-xs" @click="showAll = true">Show all</Button>
    </div>
    <CardFooter v-if="props.downloadable" class="justify-end">
      <a :href="url" :download="title" class="text-sm font-medium underline underline-offset-2">Download</a>
    </CardFooter>
    <ImageViewer
      v-if="svgBlobUrl"
      v-model:open="viewerOpen"
      :src="svgBlobUrl"
      :alt="title"
      :title="title"
      :label="label"
      :download-url="props.downloadable ? props.url : undefined"
    />
  </Card>
</template>
