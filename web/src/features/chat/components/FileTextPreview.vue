<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardFooter, CardHeader, CardTitle } from '@/shared/ui/card'

/**
 * The first screen of a shared text file, read over the checked fetch. The preview stops at 40 lines;
 * "Show all" drops the limit (the server still caps the file at 2 MiB). A file that cannot be read says so.
 */
const props = defineProps<{ url: string; title: string; label: string }>()

const PREVIEW_LINES = 40
const content = ref<string | null>(null)
const failed = ref(false)
const showAll = ref(false)

const lineCount = (text: string) => text.split('\n').length
const preview = computed(() => {
  const text = content.value ?? ''
  return showAll.value || lineCount(text) <= PREVIEW_LINES ? text : text.split('\n').slice(0, PREVIEW_LINES).join('\n')
})
const canShowAll = computed(() => content.value !== null && !showAll.value && lineCount(content.value) > PREVIEW_LINES)

onMounted(async () => {
  try {
    const res = await fetch(props.url, { credentials: 'same-origin' })
    if (!res.ok) throw new Error(`HTTP ${res.status}`)
    content.value = await res.text()
  } catch {
    failed.value = true
  }
})
</script>

<template>
  <Card class="py-4">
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
    <CardFooter class="justify-end">
      <a :href="url" :download="title" class="text-sm font-medium underline underline-offset-2">Download</a>
    </CardFooter>
  </Card>
</template>
