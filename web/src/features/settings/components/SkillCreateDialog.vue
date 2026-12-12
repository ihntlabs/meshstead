<script setup lang="ts">
import { Plus, Trash2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, shallowRef, watch } from 'vue'
import { listRooms } from '@/features/chat/api'
import type { AgentSummary } from '@/features/chat/types'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Textarea } from '@/shared/ui/textarea'
import { createSharedSkill, createSkill, type SkillCreated } from '../skillsApi'

type DraftFile = { id: number; path: string; text: string }

const props = defineProps<{
  open: boolean
  agent: string
  agentName: string
  agents: AgentSummary[]
  isAdmin: boolean
}>()

const emit = defineEmits<{
  'update:open': [value: boolean]
  created: [skill: SkillCreated]
}>()

const SHARED_SCOPE = '__shared__'
const SLUG_RE = /^[a-z0-9]+(?:-[a-z0-9]+)*$/

const queryClient = useQueryClient()
const name = ref('')
const description = ref('')
const body = ref('')
const files = shallowRef<DraftFile[]>([])
const scope = ref<'library' | 'room'>('library')
const roomId = ref('')
const allAgents = ref(true)
const sharedAgents = shallowRef<string[]>([])
let nextFileId = 1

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
    creator.reset()
    name.value = ''
    description.value = ''
    body.value = ''
    files.value = []
    roomId.value = ''
    if (props.agent === SHARED_SCOPE) {
      scope.value = 'library'
      allAgents.value = true
      sharedAgents.value = []
    } else if (props.isAdmin) {
      scope.value = 'library'
      allAgents.value = false
      sharedAgents.value = [props.agent]
    } else {
      scope.value = 'room'
      allAgents.value = false
      sharedAgents.value = []
    }
  },
)

const trimmedName = computed(() => name.value.trim())
const nameValid = computed(() => trimmedName.value.length > 0 && trimmedName.value.length <= 64 && SLUG_RE.test(trimmedName.value))

const canSubmit = computed(() => {
  if (!nameValid.value || !description.value.trim() || !body.value.trim()) return false
  if (scope.value === 'room' && !roomId.value) return false
  if (scope.value === 'library' && !allAgents.value && sharedAgents.value.length === 0) return false
  if (files.value.some((f) => !f.path.trim())) return false
  return true
})

function addFile() {
  files.value = [...files.value, { id: nextFileId++, path: '', text: '' }]
}

function updateFile(id: number, patch: Partial<Pick<DraftFile, 'path' | 'text'>>) {
  files.value = files.value.map((f) => (f.id === id ? { ...f, ...patch } : f))
}

function removeFile(id: number) {
  files.value = files.value.filter((f) => f.id !== id)
}

function toggleSharedAgent(agentId: string, checked: boolean) {
  if (checked) {
    if (!sharedAgents.value.includes(agentId)) sharedAgents.value = [...sharedAgents.value, agentId]
  } else {
    sharedAgents.value = sharedAgents.value.filter((id) => id !== agentId)
  }
}

function close() {
  emit('update:open', false)
}

const creator = useMutation({
  mutationFn: () => {
    const cleanFiles = files.value
      .map((f) => ({ path: f.path.trim(), text: f.text }))
      .filter((f) => f.path.length > 0)

    if (scope.value === 'library') {
      return createSharedSkill({
        name: trimmedName.value,
        description: description.value.trim(),
        body: body.value,
        ...(cleanFiles.length > 0 ? { files: cleanFiles } : {}),
        allAgents: allAgents.value,
        sharedAgents: allAgents.value ? [] : sharedAgents.value,
      })
    }

    return createSkill(props.agent, {
      name: trimmedName.value,
      description: description.value.trim(),
      body: body.value,
      ...(cleanFiles.length > 0 ? { files: cleanFiles } : {}),
      scope: 'room',
      roomId: roomId.value,
    })
  },
  onSuccess: (created) => {
    close()
    void queryClient.invalidateQueries({ queryKey: keys.skills.root() })
    emit('created', created)
  },
})

const errorMessage = computed(() => {
  const e = creator.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Something went wrong. Try again.'
})
</script>

<template>
  <Dialog :open="open" @update:open="(value) => { if (!value) close() }">
    <DialogContent class="max-h-[85dvh] overflow-y-auto sm:max-w-2xl">
      <DialogHeader>
        <DialogTitle>New skill</DialogTitle>
        <DialogDescription>
          Author reusable Markdown instructions and optional support files for your agents.
        </DialogDescription>
      </DialogHeader>

      <form class="flex flex-col gap-4" @submit.prevent="creator.mutate()">
        <label class="flex flex-col gap-1.5 text-sm font-semibold">
          Name (slug)
          <Input
            v-model="name"
            data-create-name
            placeholder="release-checklist"
            maxlength="64"
            required
          />
          <span v-if="trimmedName && !nameValid" class="text-xs font-normal text-destructive">
            Use lowercase letters, numbers, and single hyphens (for example: release-checklist).
          </span>
        </label>

        <label class="flex flex-col gap-1.5 text-sm font-semibold">
          Description
          <Input
            v-model="description"
            data-create-description
            placeholder="Short summary of when the agent should use this skill"
            maxlength="200"
            required
          />
        </label>

        <label class="flex flex-col gap-1.5 text-sm font-semibold">
          Instructions (Markdown)
          <Textarea
            v-model="body"
            data-create-body
            class="min-h-48 font-mono text-sm"
            placeholder="1. Gather context...&#10;2. Verify checks before summarizing."
            required
          />
        </label>

        <div class="flex flex-col gap-2">
          <div class="flex items-center justify-between gap-2">
            <span class="text-sm font-semibold">Support files (optional)</span>
            <Button
              type="button"
              variant="outline"
              size="sm"
              class="min-h-8 pointer-coarse:min-h-11"
              data-create-add-file
              @click="addFile"
            >
              <Plus class="mr-1 size-3.5" />
              Add file
            </Button>
          </div>
          <div
            v-for="file in files"
            :key="file.id"
            data-create-file-row
            class="flex flex-col gap-2 rounded-xl border bg-muted/20 p-3"
          >
            <div class="flex items-center gap-2">
              <Input
                :model-value="file.path"
                data-create-file-path
                class="min-w-0 flex-1 font-mono text-xs"
                placeholder="references/checklist.md"
                aria-label="Support file path"
                required
                @update:model-value="(v) => updateFile(file.id, { path: String(v) })"
              />
              <Button
                type="button"
                variant="outline"
                size="sm"
                class="min-h-8 shrink-0 pointer-coarse:min-h-11"
                aria-label="Remove file"
                @click="removeFile(file.id)"
              >
                <Trash2 class="size-3.5" />
              </Button>
            </div>
            <Textarea
              :model-value="file.text"
              data-create-file-text
              rows="4"
              class="font-mono text-xs"
              placeholder="File content…"
              aria-label="Support file content"
              @update:model-value="(v) => updateFile(file.id, { text: String(v) })"
            />
          </div>
        </div>

        <label class="flex flex-col gap-1.5 text-sm font-semibold">
          Scope
          <select v-model="scope" data-create-scope class="h-10 rounded-xl border bg-card px-3 text-sm font-normal">
            <option v-if="isAdmin" value="library">Shared library (admin only)</option>
            <option v-if="agent !== SHARED_SCOPE" value="room">A specific conversation</option>
          </select>
        </label>

        <label v-if="scope === 'room'" class="flex flex-col gap-1.5 text-sm font-semibold">
          Conversation
          <select v-model="roomId" data-create-room class="h-10 rounded-xl border bg-card px-3 text-sm font-normal" required>
            <option value="" disabled>Select a conversation</option>
            <option v-for="r in agentRooms" :key="r.id" :value="r.id">{{ r.name || 'Private chat' }}</option>
          </select>
        </label>

        <div v-if="scope === 'library'" data-create-library-agents class="flex flex-col gap-2 rounded-xl border bg-secondary/20 p-3 text-sm">
          <label class="flex min-h-8 items-center gap-2 font-semibold pointer-coarse:min-h-11">
            <input v-model="allAgents" type="checkbox" data-create-all-agents />
            All agents
          </label>
          <div v-if="!allAgents" class="flex flex-col gap-1.5 pl-1">
            <p class="text-xs text-muted-foreground">Select agents that can use this shared skill:</p>
            <label v-for="a in agents" :key="a.id" class="flex min-h-8 items-center gap-2 font-normal pointer-coarse:min-h-11">
              <input
                type="checkbox"
                :data-create-agent="a.id"
                :checked="sharedAgents.includes(a.id)"
                @change="toggleSharedAgent(a.id, ($event.target as HTMLInputElement).checked)"
              />
              {{ a.displayName }}
            </label>
          </div>
        </div>

        <p v-if="errorMessage" data-create-error role="alert" class="text-sm font-semibold text-destructive">{{ errorMessage }}</p>

        <DialogFooter>
          <Button type="button" variant="outline" @click="close">Cancel</Button>
          <Button type="submit" data-create-submit :disabled="!canSubmit || creator.isPending.value">
            {{ creator.isPending.value ? 'Creating…' : 'Create skill' }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
