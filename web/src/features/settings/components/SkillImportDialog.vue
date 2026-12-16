<script setup lang="ts">
import { Upload } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, useId, useTemplateRef, watch } from 'vue'
import { listRooms } from '@/features/chat/api'
import type { AgentSummary } from '@/features/chat/types'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { importSharedSkill, importSkill } from '../skillsApi'

const SHARED_SCOPE = '__shared__'

const props = defineProps<{
  open: boolean
  agent: string
  agentName: string
  agents: AgentSummary[]
  isAdmin: boolean
}>()

const emit = defineEmits<{
  'update:open': [value: boolean]
  imported: []
}>()

const idPrefix = useId()
const fileInput = useTemplateRef<HTMLInputElement>('fileInput')
const dragging = ref(false)
const queryClient = useQueryClient()
const importFile = ref<File | null>(null)
const importScope = ref<'library' | 'room'>('library')
const importRoomId = ref('')
const importAllAgents = ref(true)
const importSharedAgents = ref<string[]>([])
const importPreview = ref<{ kind: 'md' | 'zip'; name?: string; description?: string; body?: string; fileName: string; bytes: number } | null>(null)

const scopeOptions = computed(() => [
  ...(props.isAdmin ? [{ value: 'library' as const, label: 'Shared library (admin only)' }] : []),
  ...(props.agent !== SHARED_SCOPE ? [{ value: 'room' as const, label: 'A specific conversation' }] : []),
])

const rooms = useQuery({
  queryKey: keys.rooms.all(),
  queryFn: listRooms,
  enabled: computed(() => props.open && props.agent !== SHARED_SCOPE),
})
const agentRooms = computed(() => (rooms.data.value ?? []).filter((r) => !r.archivedAt && r.agents.includes(props.agent)))

watch(
  () => props.open,
  (isOpen) => {
    if (!isOpen) return
    importer.reset()
    importFile.value = null
    importPreview.value = null
    importRoomId.value = ''
    if (props.agent === SHARED_SCOPE) {
      importScope.value = 'library'
      importAllAgents.value = true
      importSharedAgents.value = []
    } else if (props.isAdmin) {
      importScope.value = 'library'
      importAllAgents.value = false
      importSharedAgents.value = [props.agent]
    } else {
      importScope.value = 'room'
      importAllAgents.value = false
      importSharedAgents.value = []
    }
  },
)

function closeImport() {
  emit('update:open', false)
  importFile.value = null
  importPreview.value = null
}

function parseMarkdownPreview(text: string) {
  const normalized = text.replace(/^\uFEFF/, '').replace(/\r\n/g, '\n')
  if (!normalized.startsWith('---\n')) return {}
  const end = normalized.indexOf('\n---\n', 4)
  if (end < 0) return {}
  const fm = normalized.slice(4, end)
  const name = fm.match(/^name:\s*(.+)$/m)?.[1]?.trim().replace(/^['"]|['"]$/g, '')
  const description = fm.match(/^description:\s*(.+)$/m)?.[1]?.trim().replace(/^['"]|['"]$/g, '')
  const body = normalized.slice(end + 5).trim()
  return { name, description, body }
}

async function loadImportFile(file: File | null) {
  importFile.value = file
  importer.reset()
  if (!file) {
    importPreview.value = null
    return
  }
  if (file.name.toLowerCase().endsWith('.zip')) {
    importPreview.value = { kind: 'zip', fileName: file.name, bytes: file.size }
    return
  }
  const text = await file.text()
  const parsed = parseMarkdownPreview(text)
  importPreview.value = { kind: 'md', fileName: file.name, bytes: file.size, ...parsed }
}

async function onImportFileChange(e: Event) {
  const input = e.target as HTMLInputElement
  await loadImportFile(input.files?.[0] ?? null)
}

function onDrop(e: DragEvent) {
  dragging.value = false
  void loadImportFile(e.dataTransfer?.files?.[0] ?? null)
}

function toggleSharedAgent(agentId: string, checked: boolean) {
  if (checked) {
    if (!importSharedAgents.value.includes(agentId)) importSharedAgents.value = [...importSharedAgents.value, agentId]
  } else {
    importSharedAgents.value = importSharedAgents.value.filter((id) => id !== agentId)
  }
}

const importer = useMutation({
  mutationFn: () => {
    if (importScope.value === 'library') {
      return importSharedSkill(importFile.value!, {
        allAgents: importAllAgents.value,
        sharedAgents: importAllAgents.value ? [] : importSharedAgents.value,
      })
    }
    return importSkill(props.agent, importFile.value!, {
      scope: 'room',
      ...(importRoomId.value ? { roomId: importRoomId.value } : {}),
    })
  },
  onSuccess: () => {
    closeImport()
    void queryClient.invalidateQueries({ queryKey: keys.skills.root() })
    emit('imported')
  },
})

const message = (e: unknown) => (e instanceof ApiError ? e.message : 'Something went wrong. Try again.')
const targetDescription = computed(() =>
  importScope.value === 'library'
    ? 'Upload an agentskills.io SKILL.md file or .zip skill pack to the shared library.'
    : `Upload an agentskills.io SKILL.md file or .zip skill pack for ${props.agentName}.`,
)
</script>

<template>
  <Dialog :open="open" @update:open="(value) => { if (!value) closeImport() }">
    <DialogContent class="max-h-[85dvh] overflow-y-auto sm:max-w-lg">
      <DialogHeader>
        <DialogTitle>Import skill pack</DialogTitle>
        <DialogDescription>{{ targetDescription }}</DialogDescription>
      </DialogHeader>
      <form class="flex flex-col gap-4" @submit.prevent="importer.mutate()">
        <div class="flex flex-col gap-1.5">
          <Label :for="`${idPrefix}-file`" class="text-sm font-semibold">Skill file (.md or .zip)</Label>
          <div
            data-dropzone
            class="flex flex-col items-center justify-center gap-2 rounded-xl border border-dashed p-4 text-center transition-colors"
            :class="dragging ? 'border-primary bg-primary/5' : 'border-border bg-muted/30'"
            @dragover.prevent="dragging = true"
            @dragleave.prevent="dragging = false"
            @drop.prevent="onDrop"
          >
            <Upload class="size-5 text-muted-foreground" aria-hidden="true" />
            <p class="text-sm text-muted-foreground">
              Drag and drop a <code class="text-foreground">.md</code> or <code class="text-foreground">.zip</code> skill file here, or
            </p>
            <input
              :id="`${idPrefix}-file`"
              ref="fileInput"
              type="file"
              accept=".md,.zip,text/markdown,application/zip"
              data-import-file
              class="sr-only"
              @change="onImportFileChange"
            />
            <Button type="button" variant="outline" size="sm" @click="fileInput?.click()">
              {{ importFile ? 'Choose a different file' : 'Choose file' }}
            </Button>
          </div>
        </div>
        <div v-if="importPreview" data-import-preview class="rounded-xl border bg-secondary/40 p-3 text-sm">
          <p class="font-semibold">{{ importPreview.name ?? importPreview.fileName }}</p>
          <p v-if="importPreview.description" class="text-muted-foreground">{{ importPreview.description }}</p>
          <p class="text-xs text-muted-foreground">{{ importPreview.kind.toUpperCase() }} · {{ importPreview.bytes }} bytes</p>
          <pre v-if="importPreview.body" class="mt-2 max-h-32 overflow-y-auto text-xs break-words whitespace-pre-wrap">{{ importPreview.body }}</pre>
        </div>
        <div class="flex flex-col gap-1.5">
          <Label :for="`${idPrefix}-scope`" class="text-sm font-semibold">Scope</Label>
          <Select v-if="scopeOptions.length > 1" v-model="importScope">
            <SelectTrigger :id="`${idPrefix}-scope`" data-import-scope class="w-full">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem v-for="opt in scopeOptions" :key="opt.value" :value="opt.value">{{ opt.label }}</SelectItem>
            </SelectContent>
          </Select>
          <div v-else-if="scopeOptions.length === 1" class="flex items-center">
            <Badge variant="secondary" data-import-scope-badge>{{ scopeOptions[0]!.label }}</Badge>
          </div>
        </div>
        <div v-if="importScope === 'room'" class="flex flex-col gap-1.5">
          <Label :for="`${idPrefix}-room`" class="text-sm font-semibold">Conversation</Label>
          <Select v-model="importRoomId" :disabled="agentRooms.length === 0">
            <SelectTrigger :id="`${idPrefix}-room`" data-import-room class="w-full">
              <SelectValue placeholder="Select a conversation" />
            </SelectTrigger>
            <SelectContent>
              <SelectItem v-for="r in agentRooms" :key="r.id" :value="r.id">{{ r.name || 'Private chat' }}</SelectItem>
            </SelectContent>
          </Select>
        </div>
        <div v-if="importScope === 'library'" data-import-library-agents class="flex flex-col gap-2 rounded-xl border bg-secondary/20 p-3 text-sm">
          <div class="flex min-h-8 items-center gap-2 pointer-coarse:min-h-11">
            <Checkbox
              :id="`${idPrefix}-all-agents`"
              :model-value="importAllAgents"
              data-import-all-agents
              @update:model-value="(v) => { importAllAgents = v === true }"
            />
            <Label :for="`${idPrefix}-all-agents`" class="cursor-pointer font-semibold">All agents</Label>
          </div>
          <div v-if="!importAllAgents" class="flex flex-col gap-1.5 pl-1">
            <p class="text-xs text-muted-foreground">Select agents that can use this shared skill:</p>
            <div v-for="a in agents" :key="a.id" class="flex min-h-8 items-center gap-2 pointer-coarse:min-h-11">
              <Checkbox
                :id="`${idPrefix}-agent-${a.id}`"
                :data-import-agent="a.id"
                :model-value="importSharedAgents.includes(a.id)"
                @update:model-value="(v) => toggleSharedAgent(a.id, v === true)"
              />
              <Label :for="`${idPrefix}-agent-${a.id}`" class="cursor-pointer font-normal">{{ a.displayName }}</Label>
            </div>
          </div>
        </div>
        <p v-if="importer.error.value" data-import-error role="alert" class="text-sm font-semibold text-destructive">{{ message(importer.error.value) }}</p>
        <DialogFooter>
          <Button type="button" variant="outline" @click="closeImport">Cancel</Button>
          <Button
            type="submit"
            data-import-submit
            :disabled="!importFile || (importScope === 'room' && !importRoomId) || (importScope === 'library' && !importAllAgents && importSharedAgents.length === 0) || importer.isPending.value"
          >
            Import
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
