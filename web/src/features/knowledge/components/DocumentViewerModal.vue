<script setup lang="ts">
import { Layers } from '@lucide/vue'
import { computed, defineAsyncComponent, ref, shallowRef, watch } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Textarea } from '@/shared/ui/textarea'
import type { KnowledgeDocumentDetail } from '../types'
const DocumentChunksPanel = defineAsyncComponent(() => import('./DocumentChunksPanel.vue'))

const props = defineProps<{
  open: boolean
  collectionId?: string | null
  document: KnowledgeDocumentDetail | null
  isNew?: boolean
  canManage: boolean
  embeddingsEnabled?: boolean
  saving?: boolean
  error?: string | null
}>()

const emit = defineEmits<{
  'update:open': [value: boolean]
  save: [payload: { path: string; title?: string; content: string }]
  delete: [path: string]
  navigateWikilink: [target: string]
  filterTag: [tag: string]
}>()

const activeTab = ref<'content' | 'chunks'>('content')
const editing = ref(false)
const pathInput = ref('')
const titleInput = ref('')
const contentInput = ref('')
const confirmingDeleteDoc = shallowRef(false)

watch(
  () => [props.open, props.document?.path ?? null, props.isNew] as const,
  ([open, , isNew]) => {
    if (!open) {
      confirmingDeleteDoc.value = false
      activeTab.value = 'content'
      return
    }
    if (isNew) {
      activeTab.value = 'content'
      editing.value = true
      pathInput.value = ''
      titleInput.value = ''
      contentInput.value = ''
    } else if (props.document) {
      activeTab.value = 'content'
      editing.value = false
      pathInput.value = props.document.path
      titleInput.value = props.document.title
      contentInput.value = props.document.content
    }
  },
  { immediate: true },
)

watch(
  () => props.document,
  (doc) => {
    if (doc && !editing.value) {
      pathInput.value = doc.path
      titleInput.value = doc.title
      contentInput.value = doc.content
    }
  },
)

const effectiveCollectionId = computed(() => props.collectionId || props.document?.collectionId || '')

type ContentSegment = { kind: 'text'; value: string } | { kind: 'wikilink'; raw: string; target: string; label: string }

const segments = computed<ContentSegment[]>(() => {
  const text = props.document?.content ?? ''
  const out: ContentSegment[] = []
  const re = /!?\[\[([^\[\]\r\n]+?)\]\]/g
  let last = 0
  let match: RegExpExecArray | null
  while ((match = re.exec(text)) !== null) {
    if (match.index > last) out.push({ kind: 'text', value: text.slice(last, match.index) })
    const inner = match[1]
    const pipe = inner.indexOf('|')
    const targetPart = (pipe >= 0 ? inner.slice(0, pipe) : inner).split('#')[0].trim()
    const label = (pipe >= 0 ? inner.slice(pipe + 1) : inner).trim()
    out.push({ kind: 'wikilink', raw: match[0], target: targetPart, label })
    last = match.index + match[0].length
  }
  if (last < text.length) out.push({ kind: 'text', value: text.slice(last) })
  return out
})

function submit() {
  emit('save', {
    path: pathInput.value.trim(),
    title: titleInput.value.trim() || undefined,
    content: contentInput.value,
  })
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-3xl">
      <DialogHeader>
        <DialogTitle>{{ isNew ? 'New document' : document?.title || 'Document' }}</DialogTitle>
        <DialogDescription v-if="!isNew && document">
          <span class="font-mono text-xs">{{ document.path }}</span>
          · {{ document.chunkCount }} chunks · {{ document.byteCount }} bytes
        </DialogDescription>
      </DialogHeader>

      <div v-if="!isNew && document && !editing" class="grid gap-3 py-1">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <div class="flex items-center gap-1 rounded-xl border bg-muted/40 p-1" role="tablist" aria-label="Document view">
            <Button
              type="button"
              size="sm"
              role="tab"
              :aria-selected="activeTab === 'content'"
              :variant="activeTab === 'content' ? 'default' : 'ghost'"
              class="min-h-8 pointer-coarse:min-h-11"
              data-doc-content-tab
              @click="activeTab = 'content'"
            >
              Content
            </Button>
            <Button
              type="button"
              size="sm"
              role="tab"
              :aria-selected="activeTab === 'chunks'"
              :variant="activeTab === 'chunks' ? 'default' : 'ghost'"
              class="min-h-8 pointer-coarse:min-h-11"
              data-doc-chunks-tab
              @click="activeTab = 'chunks'"
            >
              <Layers class="mr-1.5 size-3.5" />
              Chunks &amp; Embeddings
            </Button>
          </div>

          <a
            v-if="document.sourceUrl"
            :href="document.sourceUrl"
            target="_blank"
            rel="noopener noreferrer"
            class="max-w-full truncate text-xs text-muted-foreground underline hover:text-foreground"
          >
            {{ document.sourceUrl }}
          </a>
        </div>

        <template v-if="activeTab === 'content'">
          <div v-if="document.tags.length > 0 || document.aliases.length > 0" class="flex flex-wrap items-center gap-1.5">
            <button
              v-for="tag in document.tags"
              :key="tag"
              type="button"
              class="cursor-pointer"
              @click="emit('filterTag', tag)"
            >
              <Badge variant="secondary">#{{ tag }}</Badge>
            </button>
            <span v-if="document.aliases.length > 0" class="text-xs text-muted-foreground">
              Aliases: {{ document.aliases.join(', ') }}
            </span>
          </div>

          <div class="max-h-[55vh] overflow-y-auto rounded-lg border bg-muted/20 p-4 font-mono text-xs leading-relaxed whitespace-pre-wrap">
            <template v-for="(seg, idx) in segments" :key="idx">
              <template v-if="seg.kind === 'text'">{{ seg.value }}</template>
              <button
                v-else
                type="button"
                class="inline cursor-pointer rounded bg-primary/10 px-1 font-medium text-primary underline decoration-dotted hover:bg-primary/20"
                @click="emit('navigateWikilink', seg.target)"
              >
                [[{{ seg.label }}]]
              </button>
            </template>
          </div>

          <div v-if="document.links.length > 0" class="flex flex-wrap items-center gap-1.5 text-xs text-muted-foreground">
            <span>Wikilinks:</span>
            <button
              v-for="link in document.links"
              :key="link"
              type="button"
              class="cursor-pointer rounded border px-1.5 py-0.5 hover:bg-muted"
              @click="emit('navigateWikilink', link)"
            >
              [[{{ link }}]]
            </button>
          </div>
        </template>

        <DocumentChunksPanel
          v-else-if="effectiveCollectionId"
          :collection-id="effectiveCollectionId"
          :path="document.path"
          :can-manage="canManage"
          :embeddings-enabled="embeddingsEnabled"
        />
      </div>

      <form v-else class="grid gap-3 py-1" @submit.prevent="submit">
        <div class="grid gap-1.5">
          <label for="doc-path" class="text-sm font-medium">Path</label>
          <Input id="doc-path" v-model="pathInput" :disabled="!isNew" required placeholder="notes/architecture.md" />
        </div>
        <div class="grid gap-1.5">
          <label for="doc-title" class="text-sm font-medium">Title (optional)</label>
          <Input id="doc-title" v-model="titleInput" placeholder="Extracted from frontmatter or # heading if blank" />
        </div>
        <div class="grid gap-1.5">
          <label for="doc-content" class="text-sm font-medium">Content</label>
          <Textarea id="doc-content" v-model="contentInput" rows="14" class="font-mono text-xs" required />
        </div>
        <p v-if="error" class="text-sm text-destructive">{{ error }}</p>
        <DialogFooter>
          <Button type="button" variant="outline" @click="isNew ? emit('update:open', false) : (editing = false)">
            Cancel
          </Button>
          <Button type="submit" :disabled="saving || !pathInput.trim()">
            {{ saving ? 'Saving…' : 'Save document' }}
          </Button>
        </DialogFooter>
      </form>

      <DialogFooter
        v-if="!isNew && document && !editing"
        :class="canManage ? 'justify-between sm:justify-between' : ''"
      >
        <Button v-if="canManage" type="button" variant="destructive" size="sm" data-delete-document @click="confirmingDeleteDoc = true">
          Delete
        </Button>
        <div class="flex gap-2">
          <Button type="button" variant="outline" data-close-document @click="emit('update:open', false)">Close</Button>
          <Button v-if="canManage" type="button" @click="editing = true">Edit</Button>
        </div>
      </DialogFooter>

      <ConfirmDialog
        v-if="document"
        :open="confirmingDeleteDoc"
        :title="`Delete ${document.title || document.path}?`"
        description="This permanently deletes the document from the knowledge collection."
        confirm-label="Delete document"
        confirming-label="Deleting…"
        confirm-test-id="confirm-delete-document"
        :busy="saving"
        @update:open="(open) => { if (!open) confirmingDeleteDoc = false }"
        @confirm="emit('delete', document.path)"
      />
    </DialogContent>
  </Dialog>
</template>
