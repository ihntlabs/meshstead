<script setup lang="ts">
import { ArrowRight } from '@lucide/vue'
import { computed, ref, useId, watch } from 'vue'
import type { AgentSummary } from '@/features/chat/types'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/shared/ui/dialog'
import { Label } from '@/shared/ui/label'
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from '@/shared/ui/select'
import { Textarea } from '@/shared/ui/textarea'
import { APP_EDIT_QUICK_CHIPS } from '../lib/builderPrompt'
import type { AppDetailView } from '../types'

const props = defineProps<{
  app: AppDetailView | null
  agents: AgentSummary[]
  busy?: boolean
}>()

const emit = defineEmits<{
  submit: [payload: { changeNote: string; agentId: string }]
}>()

const open = defineModel<boolean>('open', { default: false })

const noteId = useId()
const agentFieldId = useId()

const changeNote = ref('')
const selectedAgentId = ref('')

const singleAgent = computed(() => (props.agents.length === 1 ? props.agents[0]! : null))
const canSubmit = computed(() => !props.busy && Boolean(selectedAgentId.value))

watch(
  [open, () => props.app?.sourceAgentId, () => props.agents],
  ([isOpen, sourceAgentId, list]) => {
    if (!isOpen) return
    changeNote.value = ''
    if (sourceAgentId && list.some((a) => a.id === sourceAgentId)) {
      selectedAgentId.value = sourceAgentId
    } else if (!selectedAgentId.value || !list.some((a) => a.id === selectedAgentId.value)) {
      selectedAgentId.value = list[0]?.id ?? ''
    }
  },
  { immediate: true },
)

function applyChip(text: string) {
  changeNote.value = text
}

function handleSubmit() {
  if (!canSubmit.value) return
  emit('submit', {
    changeNote: changeNote.value.trim(),
    agentId: selectedAgentId.value,
  })
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-lg" data-app-edit-dialog>
      <DialogHeader>
        <DialogTitle>Edit {{ app?.name ?? 'app' }} with agent</DialogTitle>
        <DialogDescription>
          What would you like to change in {{ app?.name ?? 'this app' }}?
        </DialogDescription>
      </DialogHeader>

      <form class="flex flex-col gap-4" @submit.prevent="handleSubmit">
        <div class="flex flex-wrap gap-2">
          <button
            v-for="chip in APP_EDIT_QUICK_CHIPS"
            :key="chip"
            type="button"
            class="inline-flex min-h-9 items-center rounded-full border px-3 py-1.5 text-xs font-medium transition-colors pointer-coarse:min-h-11 sm:text-sm"
            :class="changeNote === chip
              ? 'border-primary/50 bg-primary/10 text-primary'
              : 'border-border bg-background text-foreground hover:bg-muted'"
            :data-edit-chip="chip"
            @click="applyChip(chip)"
          >
            {{ chip }}
          </button>
        </div>

        <div class="flex flex-col gap-2">
          <Label :for="noteId" class="text-sm font-medium">Requested change (optional)</Label>
          <Textarea
            :id="noteId"
            v-model="changeNote"
            rows="3"
            placeholder="Leave blank to inspect the app first and talk through changes in chat."
            class="min-h-24 resize-y"
            data-edit-change-note
          />
        </div>

        <div class="flex flex-col gap-2">
          <Label :for="singleAgent ? undefined : agentFieldId" class="text-sm font-medium">Agent</Label>
          <div v-if="singleAgent" class="flex min-h-10 items-center">
            <Badge variant="secondary" class="px-3 py-1.5 text-sm font-medium">{{ singleAgent.displayName }}</Badge>
          </div>
          <p v-else-if="agents.length === 0" class="text-sm text-muted-foreground">
            No agents are available yet. Ask an admin to configure one first.
          </p>
          <Select v-else v-model="selectedAgentId">
            <SelectTrigger :id="agentFieldId" class="min-h-10 w-full pointer-coarse:min-h-11" data-edit-agent-select>
              <SelectValue placeholder="Choose an agent" />
            </SelectTrigger>
            <SelectContent>
              <SelectItem v-for="agent in agents" :key="agent.id" :value="agent.id">
                {{ agent.displayName }}
              </SelectItem>
            </SelectContent>
          </Select>
        </div>

        <DialogFooter class="gap-2">
          <Button type="button" variant="outline" class="min-h-10 pointer-coarse:min-h-11" @click="open = false">
            Cancel
          </Button>
          <Button type="submit" class="min-h-10 pointer-coarse:min-h-11" :disabled="!canSubmit" data-edit-submit>
            <span>{{ busy ? 'Opening chat…' : 'Open in chat' }}</span>
            <ArrowRight class="ml-1.5 size-4" aria-hidden="true" />
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
