<script setup lang="ts">
import { Upload } from '@lucide/vue'
import { useMutation } from '@tanstack/vue-query'
import { computed, ref, useTemplateRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import type { AgentSummary } from '@/features/chat/types'
import { ApiError } from '@/shared/api/client'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Textarea } from '@/shared/ui/textarea'
import {
  importMemories,
  type MemoryImportFormat,
  type MemoryImportPreview,
  type MemoryImportStatus,
  previewMemoryImport,
} from '../memoriesApi'

const props = defineProps<{
  open: boolean
  agents: AgentSummary[]
}>()

const emit = defineEmits<{
  'update:open': [value: boolean]
  imported: []
}>()

const step = ref<'input' | 'preview'>('input')
const content = ref('')
const format = ref<MemoryImportFormat>('auto')
const scopeMode = ref<'all' | 'one'>('all')
const agentId = ref('')
const includeLearned = ref(true)
const dragging = ref(false)
const fileError = ref<string | null>(null)
const preview = ref<MemoryImportPreview | null>(null)
const fileInput = useTemplateRef<HTMLInputElement>('fileInput')

watch(
  () => props.open,
  (isOpen) => {
    if (isOpen) {
      step.value = 'input'
      fileError.value = null
      preview.value = null
      includeLearned.value = true
      previewMutation.reset()
      importMutation.reset()
      if (!agentId.value && props.agents.length > 0) {
        agentId.value = props.agents[0].id
      }
    }
  },
)

const canPreview = computed(() => {
  if (!content.value.trim()) return false
  if (scopeMode.value === 'one' && !agentId.value) return false
  return true
})

const previewMutation = useMutation({
  mutationFn: () =>
    previewMemoryImport({
      content: content.value,
      format: format.value,
      allAgents: scopeMode.value === 'all',
      agentId: scopeMode.value === 'one' ? agentId.value : null,
      includeLearned: includeLearned.value,
    }),
  onSuccess: (data) => {
    preview.value = data
    step.value = 'preview'
  },
})

const importMutation = useMutation({
  mutationFn: () =>
    importMemories({
      content: content.value,
      format: format.value,
      allAgents: scopeMode.value === 'all',
      agentId: scopeMode.value === 'one' ? agentId.value : null,
      includeLearned: includeLearned.value,
    }),
  onSuccess: (data) => {
    toast.success(`Imported ${data.addedCount} ${data.addedCount === 1 ? 'memory' : 'memories'}.`)
    emit('imported')
    emit('update:open', false)
  },
})

const errorMessage = computed(() => {
  if (fileError.value) return fileError.value
  const e = previewMutation.error.value ?? importMutation.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Something went wrong. Try again.'
})

const statusLabel = (status: MemoryImportStatus) => {
  switch (status) {
    case 'add':
      return 'Add'
    case 'duplicate':
      return 'Duplicate'
    case 'too_long':
      return 'Too long'
    case 'over_limit':
      return 'Over limit'
  }
}

const statusVariant = (status: MemoryImportStatus) => {
  switch (status) {
    case 'add':
      return 'default'
    case 'duplicate':
      return 'secondary'
    case 'too_long':
    case 'over_limit':
      return 'destructive'
  }
}

async function loadFile(file: File | undefined) {
  fileError.value = null
  if (!file) return
  if (file.size > 512 * 1024) {
    fileError.value = 'File exceeds the 512 KB import limit.'
    return
  }
  const lower = file.name.toLowerCase()
  if (lower.endsWith('.json')) format.value = 'json'
  else if (lower.endsWith('.md') || lower.endsWith('.markdown')) format.value = 'markdown'
  else if (lower.endsWith('.txt')) format.value = 'text'
  else format.value = 'auto'

  content.value = await file.text()
}

function onFileChange(event: Event) {
  const target = event.target as HTMLInputElement
  void loadFile(target.files?.[0])
  target.value = ''
}

function onDrop(event: DragEvent) {
  dragging.value = false
  void loadFile(event.dataTransfer?.files?.[0])
}
</script>

<template>
  <Dialog :open="open" @update:open="(v) => emit('update:open', v)">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-2xl">
      <DialogHeader>
        <DialogTitle>Import memories</DialogTitle>
        <DialogDescription>
          {{ step === 'input'
            ? 'Paste notes or drop a .md, .txt, or .json file, then preview before saving.'
            : 'Review what will be added, skipped as duplicates, or excluded.' }}
        </DialogDescription>
      </DialogHeader>

      <p
        v-if="errorMessage"
        data-import-error
        role="alert"
        class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-medium text-destructive"
      >
        {{ errorMessage }}
      </p>

      <div v-if="step === 'input'" class="flex flex-col gap-4">
        <div
          data-dropzone
          class="flex flex-col items-center justify-center gap-2 rounded-xl border border-dashed p-4 text-center transition-colors"
          :class="dragging ? 'border-primary bg-primary/5' : 'border-border bg-muted/30'"
          @dragover.prevent="dragging = true"
          @dragleave.prevent="dragging = false"
          @drop.prevent="onDrop"
        >
          <Upload class="size-5 text-muted-foreground" />
          <p class="text-sm text-muted-foreground">
            Drag and drop a <code class="text-foreground">.md</code>, <code class="text-foreground">.txt</code>, or
            <code class="text-foreground">.json</code> file here, or
          </p>
          <input
            ref="fileInput"
            type="file"
            accept=".md,.markdown,.txt,.json,text/markdown,text/plain,application/json"
            class="hidden"
            @change="onFileChange"
          />
          <Button type="button" variant="outline" size="sm" @click="fileInput?.click()">Choose file</Button>
        </div>

        <Textarea
          v-model="content"
          data-import-textarea
          rows="7"
          placeholder="- Prefers concise answers&#10;- Uses Podman for local containers"
          aria-label="Memories to import"
        />

        <div class="flex flex-col gap-3 sm:flex-row sm:items-center">
          <div class="flex items-center gap-2">
            <Button
              type="button"
              size="sm"
              :variant="scopeMode === 'all' ? 'default' : 'outline'"
              data-scope-all
              @click="scopeMode = 'all'"
            >
              All my agents
            </Button>
            <Button
              type="button"
              size="sm"
              :variant="scopeMode === 'one' ? 'default' : 'outline'"
              data-scope-one
              @click="scopeMode = 'one'"
            >
              Only one agent
            </Button>
          </div>

          <Select v-if="scopeMode === 'one'" v-model="agentId">
            <SelectTrigger data-import-agent class="sm:w-52" aria-label="Target agent">
              <SelectValue placeholder="Select an agent" />
            </SelectTrigger>
            <SelectContent>
              <SelectGroup>
                <SelectItem v-for="a in agents" :key="a.id" :value="a.id">{{ a.displayName }}</SelectItem>
              </SelectGroup>
            </SelectContent>
          </Select>
        </div>

        <label class="flex min-h-9 cursor-pointer items-center gap-2 text-sm pointer-coarse:min-h-11" data-import-include-learned>
          <Checkbox :model-value="includeLearned" @update:model-value="(v) => { includeLearned = v === true }" />
          Include learned memories from JSON exports
        </label>

        <p class="text-xs text-muted-foreground">
          Tip: For large historical archives, upload documents to a Personal Knowledge Collection instead of pinning every line.
        </p>
      </div>

      <div v-else-if="preview" class="flex flex-col gap-3">
        <div class="flex flex-wrap gap-2 text-sm" data-preview-counts>
          <Badge variant="default">{{ preview.addCount }} to add</Badge>
          <Badge variant="secondary">{{ preview.duplicateCount }} duplicates</Badge>
          <Badge v-if="preview.tooLongCount > 0" variant="destructive">{{ preview.tooLongCount }} too long</Badge>
          <Badge v-if="preview.overLimitCount > 0" variant="destructive">{{ preview.overLimitCount }} over limit</Badge>
          <span class="text-muted-foreground">Capacity left: {{ preview.remainingCapacity }}</span>
        </div>

        <ul class="max-h-64 divide-y overflow-y-auto rounded-xl border bg-card" data-preview-list>
          <li v-for="(item, idx) in preview.items" :key="idx" class="flex items-start justify-between gap-3 px-3 py-2 text-sm">
            <span class="min-w-0 break-words text-foreground">{{ item.text }}</span>
            <Badge :variant="statusVariant(item.status)" class="shrink-0">{{ statusLabel(item.status) }}</Badge>
          </li>
        </ul>

        <p v-if="preview.truncated" class="text-xs text-muted-foreground">
          Showing the first {{ preview.items.length }} of {{ preview.totalCount }} parsed items.
        </p>
      </div>

      <DialogFooter>
        <template v-if="step === 'input'">
          <Button type="button" variant="outline" @click="emit('update:open', false)">Cancel</Button>
          <Button
            type="button"
            data-preview-btn
            :disabled="!canPreview || previewMutation.isPending.value"
            @click="previewMutation.mutate()"
          >
            {{ previewMutation.isPending.value ? 'Previewing…' : 'Preview' }}
          </Button>
        </template>
        <template v-else>
          <Button type="button" variant="outline" data-back-btn @click="step = 'input'">Back</Button>
          <Button
            type="button"
            data-import-btn
            :disabled="!preview || preview.addCount === 0 || importMutation.isPending.value"
            @click="importMutation.mutate()"
          >
            {{
              importMutation.isPending.value
                ? 'Importing…'
                : `Import ${preview?.addCount ?? 0} ${preview?.addCount === 1 ? 'memory' : 'memories'}`
            }}
          </Button>
        </template>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
