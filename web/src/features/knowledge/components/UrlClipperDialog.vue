<script setup lang="ts">
import { Globe } from '@lucide/vue'
import { computed, ref, useId, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import type { ClipKnowledgeUrlInput } from '../types'

const props = defineProps<{
  open: boolean
  clipping?: boolean
  error?: string | null
}>()

const emit = defineEmits<{
  'update:open': [value: boolean]
  clip: [payload: ClipKnowledgeUrlInput]
}>()

const fieldId = useId()
const urlInput = ref('')
const titleInput = ref('')
const pathInput = ref('')
const tagsInput = ref('')

watch(
  () => props.open,
  (isOpen) => {
    if (isOpen) {
      urlInput.value = ''
      titleInput.value = ''
      pathInput.value = ''
      tagsInput.value = ''
    }
  },
)

const canSubmit = computed(() => {
  const trimmed = urlInput.value.trim()
  return trimmed.startsWith('http://') || trimmed.startsWith('https://')
})

function submit() {
  if (!canSubmit.value) return
  const tags = tagsInput.value
    .split(',')
    .map((t) => t.trim().replace(/^#/, ''))
    .filter(Boolean)

  emit('clip', {
    url: urlInput.value.trim(),
    ...(titleInput.value.trim() ? { title: titleInput.value.trim() } : {}),
    ...(pathInput.value.trim() ? { path: pathInput.value.trim() } : {}),
    ...(tags.length > 0 ? { tags } : {}),
  })
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent class="max-h-[85dvh] overflow-y-auto sm:max-w-lg">
      <DialogHeader>
        <DialogTitle class="flex items-center gap-2">
          <Globe class="size-4" />
          Clip web page
        </DialogTitle>
        <DialogDescription>
          Fetch a public web page and save it as an indexed Markdown note with YAML frontmatter.
        </DialogDescription>
      </DialogHeader>

      <form class="grid gap-3.5 py-1" @submit.prevent="submit">
        <div class="grid gap-1.5">
          <label :for="`${fieldId}-url`" class="text-sm font-medium">Page URL</label>
          <Input
            :id="`${fieldId}-url`"
            v-model="urlInput"
            data-clip-url-input
            type="url"
            required
            placeholder="https://example.com/docs/guide"
          />
        </div>

        <div class="grid gap-1.5">
          <label :for="`${fieldId}-title`" class="text-sm font-medium">Title (optional)</label>
          <Input
            :id="`${fieldId}-title`"
            v-model="titleInput"
            data-clip-title-input
            maxlength="200"
            placeholder="Derived from the page if left blank"
          />
        </div>

        <div class="grid gap-1.5">
          <label :for="`${fieldId}-path`" class="text-sm font-medium">Path (optional)</label>
          <Input
            :id="`${fieldId}-path`"
            v-model="pathInput"
            data-clip-path-input
            class="font-mono text-xs"
            maxlength="300"
            placeholder="clips/guide.md"
          />
        </div>

        <div class="grid gap-1.5">
          <label :for="`${fieldId}-tags`" class="text-sm font-medium">Tags (optional, comma-separated)</label>
          <Input
            :id="`${fieldId}-tags`"
            v-model="tagsInput"
            data-clip-tags-input
            placeholder="docs, reference"
          />
        </div>

        <p v-if="error" data-clip-error role="alert" class="text-sm font-medium text-destructive">{{ error }}</p>

        <DialogFooter>
          <Button type="button" variant="outline" @click="emit('update:open', false)">Cancel</Button>
          <Button type="submit" data-clip-submit :disabled="clipping || !canSubmit">
            {{ clipping ? 'Clipping…' : 'Clip page' }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
