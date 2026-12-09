<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { listRooms } from '@/features/chat/api'
import type { AgentSummary } from '@/features/chat/types'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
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

const queryClient = useQueryClient()
const importFile = ref<File | null>(null)
const importScope = ref<'agent' | 'room' | 'org'>('agent')
const importRoomId = ref('')
const importAllAgents = ref(true)
const importSharedAgents = ref<string[]>([])
const importPreview = ref<{ kind: 'md' | 'zip'; name?: string; description?: string; body?: string; fileName: string; bytes: number } | null>(null)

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
    importScope.value = props.agent === SHARED_SCOPE ? 'org' : 'agent'
    importRoomId.value = ''
    importAllAgents.value = true
    importSharedAgents.value = []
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

async function onImportFileChange(e: Event) {
  const input = e.target as HTMLInputElement
  const file = input.files?.[0] ?? null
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

function toggleSharedAgent(agentId: string, checked: boolean) {
  if (checked) {
    if (!importSharedAgents.value.includes(agentId)) importSharedAgents.value = [...importSharedAgents.value, agentId]
  } else {
    importSharedAgents.value = importSharedAgents.value.filter((id) => id !== agentId)
  }
}

const importer = useMutation({
  mutationFn: () => {
    if (importScope.value === 'org') {
      return importSharedSkill(importFile.value!, {
        allAgents: importAllAgents.value,
        sharedAgents: importAllAgents.value ? [] : importSharedAgents.value,
      })
    }
    return importSkill(props.agent, importFile.value!, {
      scope: importScope.value,
      ...(importScope.value === 'room' && importRoomId.value ? { roomId: importRoomId.value } : {}),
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
  importScope.value === 'org'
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
        <label class="flex flex-col gap-1.5 text-sm font-semibold">
          Skill file (.md or .zip)
          <input type="file" accept=".md,.zip,text/markdown,application/zip" data-import-file class="text-sm font-normal" @change="onImportFileChange" />
        </label>
        <div v-if="importPreview" data-import-preview class="rounded-xl border bg-secondary/40 p-3 text-sm">
          <p class="font-semibold">{{ importPreview.name ?? importPreview.fileName }}</p>
          <p v-if="importPreview.description" class="text-muted-foreground">{{ importPreview.description }}</p>
          <p class="text-xs text-muted-foreground">{{ importPreview.kind.toUpperCase() }} · {{ importPreview.bytes }} bytes</p>
          <pre v-if="importPreview.body" class="mt-2 max-h-32 overflow-y-auto text-xs break-words whitespace-pre-wrap">{{ importPreview.body }}</pre>
        </div>
        <label class="flex flex-col gap-1.5 text-sm font-semibold">
          Scope
          <select v-model="importScope" data-import-scope class="h-10 rounded-xl border bg-card px-3 text-sm font-normal">
            <template v-if="agent === SHARED_SCOPE">
              <option value="org">Shared across agents (admin only)</option>
            </template>
            <template v-else>
              <option value="agent">All of {{ agentName }}'s chats (admin only)</option>
              <option value="room">A specific conversation</option>
              <option v-if="isAdmin" value="org">Shared across agents (admin only)</option>
            </template>
          </select>
        </label>
        <label v-if="importScope === 'room'" class="flex flex-col gap-1.5 text-sm font-semibold">
          Conversation
          <select v-model="importRoomId" data-import-room class="h-10 rounded-xl border bg-card px-3 text-sm font-normal" required>
            <option value="" disabled>Select a conversation</option>
            <option v-for="r in agentRooms" :key="r.id" :value="r.id">{{ r.name || 'Private chat' }}</option>
          </select>
        </label>
        <div v-if="importScope === 'org'" data-import-org-agents class="flex flex-col gap-2 rounded-xl border bg-secondary/20 p-3 text-sm">
          <label class="flex items-center gap-2 font-semibold">
            <input v-model="importAllAgents" type="checkbox" data-import-all-agents />
            All agents
          </label>
          <div v-if="!importAllAgents" class="flex flex-col gap-1.5 pl-1">
            <p class="text-xs text-muted-foreground">Select agents that can use this shared skill:</p>
            <label v-for="a in agents" :key="a.id" class="flex items-center gap-2 font-normal">
              <input
                type="checkbox"
                :data-import-agent="a.id"
                :checked="importSharedAgents.includes(a.id)"
                @change="toggleSharedAgent(a.id, ($event.target as HTMLInputElement).checked)"
              />
              {{ a.displayName }}
            </label>
          </div>
        </div>
        <p v-if="importer.error.value" data-import-error role="alert" class="text-sm font-semibold text-destructive">{{ message(importer.error.value) }}</p>
        <DialogFooter>
          <Button type="button" variant="outline" @click="closeImport">Cancel</Button>
          <Button
            type="submit"
            data-import-submit
            :disabled="!importFile || (importScope === 'room' && !importRoomId) || (importScope === 'org' && !importAllAgents && importSharedAgents.length === 0) || importer.isPending.value"
          >
            Import
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
