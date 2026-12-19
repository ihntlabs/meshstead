<script setup lang="ts">
import { Upload } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, shallowRef, useId, useTemplateRef, watch } from 'vue'
import { listRooms } from '@/features/chat/api'
import type { AgentSummary } from '@/features/chat/types'
import { ApiError } from '@/shared/api/client'
import CapabilityDisclosurePanel from '@/shared/components/CapabilityDisclosurePanel.vue'
import { keys } from '@/shared/query/keys'
import { hasCriticalVettingSignal, type DryRunState, type SkillVettingView } from '@/shared/types/vetting'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { importSharedSkill, importSkill, vetSharedSkill, vetSkill } from '../skillsApi'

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
const importFile = shallowRef<File | null>(null)
const importScope = ref<'library' | 'room'>('library')
const importRoomId = ref('')
const importAllAgents = ref(true)
const importSharedAgents = ref<string[]>([])
const importPreview = shallowRef<{ kind: 'md' | 'zip'; name?: string; description?: string; body?: string; fileName: string; bytes: number } | null>(null)
const vetResult = shallowRef<SkillVettingView | null>(null)
const vetError = shallowRef<string | null>(null)
const staticVetting = ref(false)
const dryRunRunning = ref(false)
const criticalAck = ref(false)
let vetSeq = 0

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

function resetVetting() {
  vetSeq++
  vetResult.value = null
  vetError.value = null
  staticVetting.value = false
  dryRunRunning.value = false
  criticalAck.value = false
}

watch(
  () => props.open,
  (isOpen) => {
    if (!isOpen) return
    importer.reset()
    importFile.value = null
    importPreview.value = null
    importRoomId.value = ''
    resetVetting()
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
      if (agentRooms.value.length === 1) {
        importRoomId.value = agentRooms.value[0]!.id
      }
    }
  },
)

watch(agentRooms, (list) => {
  if (props.open && importScope.value === 'room' && !importRoomId.value && list.length === 1) {
    importRoomId.value = list[0]!.id
  }
})

watch([importScope, importRoomId], ([scope, roomId], [prevScope, prevRoomId]) => {
  if (!props.open || !importFile.value) return
  if (scope === prevScope && roomId === prevRoomId) return
  if (scope === 'room' && !roomId) {
    resetVetting()
    return
  }
  void runVet(importFile.value, false)
})

function closeImport() {
  emit('update:open', false)
  importFile.value = null
  importPreview.value = null
  resetVetting()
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

async function runVet(file: File, dryRun: boolean) {
  if (importScope.value === 'room' && props.agent !== SHARED_SCOPE && !importRoomId.value) {
    return
  }
  const seq = ++vetSeq
  vetError.value = null
  if (dryRun) {
    dryRunRunning.value = true
  } else {
    staticVetting.value = true
    vetResult.value = null
    criticalAck.value = false
  }
  try {
    const result =
      importScope.value === 'library' || props.agent === SHARED_SCOPE
        ? await vetSharedSkill(file, dryRun)
        : await vetSkill(props.agent, file, {
            dryRun,
            scope: 'room',
            ...(importRoomId.value ? { roomId: importRoomId.value } : {}),
          })
    if (seq !== vetSeq) return
    if (result?.report?.disclosure) {
      vetResult.value = result
      if (hasCriticalVettingSignal(result.report.disclosure, result.report)) {
        criticalAck.value = false
      }
    }
  } catch (err) {
    if (seq !== vetSeq) return
    vetError.value = err instanceof ApiError ? err.message : 'Could not inspect skill pack.'
  } finally {
    if (seq === vetSeq) {
      staticVetting.value = false
      dryRunRunning.value = false
    }
  }
}

async function loadImportFile(file: File | null) {
  importFile.value = file
  importer.reset()
  resetVetting()
  if (!file) {
    importPreview.value = null
    return
  }
  if (file.name.toLowerCase().endsWith('.zip')) {
    importPreview.value = { kind: 'zip', fileName: file.name, bytes: file.size }
  } else {
    const text = await file.text()
    const parsed = parseMarkdownPreview(text)
    importPreview.value = { kind: 'md', fileName: file.name, bytes: file.size, ...parsed }
  }
  void runVet(file, false)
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

const dryRunState = computed<DryRunState>(() => {
  if (dryRunRunning.value) return 'running'
  if (vetResult.value?.report.dryRunExecuted) return 'completed'
  return 'idle'
})

const hasCritical = computed(() =>
  hasCriticalVettingSignal(vetResult.value?.report?.disclosure, vetResult.value?.report),
)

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

const submitDisabled = computed(() =>
  !importFile.value
  || staticVetting.value
  || (importScope.value === 'room' && !importRoomId.value)
  || (importScope.value === 'library' && !importAllAgents.value && importSharedAgents.value.length === 0)
  || (hasCritical.value && !criticalAck.value)
  || importer.isPending.value,
)

const message = (e: unknown) => (e instanceof ApiError ? e.message : 'Something went wrong. Try again.')
const targetDescription = computed(() =>
  importScope.value === 'library'
    ? 'Upload an agentskills.io SKILL.md file or .zip skill pack to the shared library.'
    : `Upload an agentskills.io SKILL.md file or .zip skill pack for ${props.agentName}.`,
)
</script>

<template>
  <Dialog :open="open" @update:open="(value) => { if (!value) closeImport() }">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-xl">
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
            <Button type="button" variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" @click="fileInput?.click()">
              {{ importFile ? 'Choose a different file' : 'Choose file' }}
            </Button>
          </div>
        </div>

        <div v-if="importPreview" data-import-preview class="rounded-xl border bg-secondary/40 p-3 text-sm">
          <p class="font-semibold">{{ vetResult?.name || importPreview.name || importPreview.fileName }}</p>
          <p v-if="vetResult?.description || importPreview.description" class="text-muted-foreground">
            {{ vetResult?.description || importPreview.description }}
          </p>
          <p class="text-xs text-muted-foreground">
            {{ importPreview.kind.toUpperCase() }} · {{ importPreview.bytes }} bytes
            <template v-if="vetResult">
              · {{ vetResult.fileCount }} file{{ vetResult.fileCount === 1 ? '' : 's' }}
            </template>
          </p>
          <pre v-if="importPreview.body" class="mt-2 max-h-32 overflow-y-auto text-xs break-words whitespace-pre-wrap">{{ importPreview.body }}</pre>
        </div>

        <Skeleton v-if="staticVetting" class="h-24 w-full rounded-lg" data-skill-vet-loading />

        <CapabilityDisclosurePanel
          v-else-if="vetResult?.report?.disclosure"
          v-model:acknowledged="criticalAck"
          :disclosure="vetResult.report.disclosure"
          :report="vetResult.report"
          :dry-run-state="dryRunState"
          :dry-run-error="vetError"
          :can-dry-run="vetResult.hasExecutables || vetResult.report.disclosure.hasExecutableFiles"
          @dry-run="importFile && runVet(importFile, true)"
        />

        <p v-else-if="vetError" role="alert" data-skill-vet-error class="text-xs font-medium text-destructive">
          {{ vetError }}
        </p>

        <div class="flex flex-col gap-1.5">
          <Label :for="`${idPrefix}-scope`" class="text-sm font-semibold">Scope</Label>
          <Select v-if="scopeOptions.length > 1" v-model="importScope">
            <SelectTrigger :id="`${idPrefix}-scope`" data-import-scope class="w-full min-h-9 pointer-coarse:min-h-11">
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
            <SelectTrigger :id="`${idPrefix}-room`" data-import-room class="w-full min-h-9 pointer-coarse:min-h-11">
              <SelectValue placeholder="Select a conversation" />
            </SelectTrigger>
            <SelectContent>
              <SelectItem v-for="r in agentRooms" :key="r.id" :value="r.id">{{ r.name || 'Private chat' }}</SelectItem>
            </SelectContent>
          </Select>
        </div>
        <div v-if="importScope === 'library'" data-import-library-agents class="flex flex-col gap-2 rounded-xl border bg-secondary/20 p-3 text-sm">
          <div class="flex min-h-8 items-center gap-2 pointer-coarse:min-h-11">
            <Checkbox :id="`${idPrefix}-all-agents`" :model-value="importAllAgents" data-import-all-agents @update:model-value="(v) => { importAllAgents = v === true }" />
            <Label :for="`${idPrefix}-all-agents`" class="cursor-pointer font-semibold">All agents</Label>
          </div>
          <div v-if="!importAllAgents" class="flex flex-col gap-1.5 pl-1">
            <p class="text-xs text-muted-foreground">Select agents that can use this shared skill:</p>
            <div v-for="a in agents" :key="a.id" class="flex min-h-8 items-center gap-2 pointer-coarse:min-h-11">
              <Checkbox :id="`${idPrefix}-agent-${a.id}`" :data-import-agent="a.id" :model-value="importSharedAgents.includes(a.id)" @update:model-value="(v) => toggleSharedAgent(a.id, v === true)" />
              <Label :for="`${idPrefix}-agent-${a.id}`" class="cursor-pointer font-normal">{{ a.displayName }}</Label>
            </div>
          </div>
        </div>
        <p v-if="importer.error.value" data-import-error role="alert" class="text-sm font-semibold text-destructive">{{ message(importer.error.value) }}</p>
        <DialogFooter class="gap-2">
          <Button type="button" variant="outline" class="min-h-9 pointer-coarse:min-h-11" @click="closeImport">Cancel</Button>
          <Button type="submit" class="min-h-9 pointer-coarse:min-h-11" data-import-submit :disabled="submitDisabled">
            Import
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
