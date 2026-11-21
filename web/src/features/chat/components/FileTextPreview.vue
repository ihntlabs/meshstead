<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, useTemplateRef } from 'vue'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardFooter, CardHeader, CardTitle } from '@/shared/ui/card'

/**
 * The first screen of a shared text file, read over the checked fetch. The preview stops at 40 lines;
 * "Show all" drops the limit (the server still caps the file at 2 MiB). A file that cannot be read says so.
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

const lineCount = (text: string) => text.split('\n').length
const preview = computed(() => {
  const text = content.value ?? ''
  return showAll.value || lineCount(text) <= PREVIEW_LINES ? text : text.split('\n').slice(0, PREVIEW_LINES).join('\n')
})
const canShowAll = computed(() => content.value !== null && !showAll.value && lineCount(content.value) > PREVIEW_LINES)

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
onBeforeUnmount(() => observer?.disconnect())
</script>

<template>
  <Card ref="card" class="py-4">
    <CardHeader class="border-b">
      <CardTitle class="text-base break-words">{{ title }}</CardTitle>
      <CardDescription class="text-xs">{{ label }}</CardDescription>
    </CardHeader>
    <CardContent class="min-w-0 pt-3">
      <p v-if="failed" class="text-sm text-muted-foreground">Couldn't load this file.</p>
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
  </Card>
</template>
