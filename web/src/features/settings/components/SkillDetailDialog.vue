<script setup lang="ts">
import { Download } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import type { AgentSummary } from '@/features/chat/types'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Textarea } from '@/shared/ui/textarea'
import {
  deleteSkill,
  editSkill,
  exportSkillUrl,
  getSkill,
  getSkillVersion,
  listSharedSkills,
  shareSkill,
  type SkillChange,
  type SkillRow,
  type SkillVersion,
  undoSkillChange,
  updateSkillSharing,
} from '../skillsApi'

type Step = 'read' | 'share' | 'share-org' | 'delete' | 'edit' | 'manage-sharing'

const props = withDefaults(
  defineProps<{
    openId: string | null
    initialStep?: Step
    groupRows: SkillRow[]
    agentName: string
    agents: AgentSummary[]
  }>(),
  {
    initialStep: 'read',
  },
)

const emit = defineEmits<{
  'select-id': [id: string]
  close: []
}>()

const queryClient = useQueryClient()
const step = ref<Step>('read')
const draft = ref<{ id: string; was: SkillVersion; now: SkillVersion } | null>(null)

// Share-to-org state
const shareAllAgents = ref(true)
const shareSelectedAgents = ref<string[]>([])
const shareOrgInitialized = ref(false)

// Manage-sharing state
const manageAllAgents = ref(true)
const manageSharedAgents = ref<string[]>([])

const open = useQuery({
  queryKey: computed(() => keys.skills.one(props.openId ?? '')),
  queryFn: () => getSkill(props.openId!),
  enabled: computed(() => props.openId !== null),
})
const shown = computed(() => (props.openId ? open.data.value : undefined))

// Full version preview for room->agent or agent->org share
const sharing = useQuery({
  queryKey: computed(() => keys.skills.version(props.openId ?? '', shown.value?.row.version ?? 0)),
  queryFn: () => getSkillVersion(props.openId!, shown.value!.row.version),
  enabled: computed(() => (step.value === 'share' || step.value === 'share-org') && shown.value !== undefined),
})

// Shared library lookup for expectedTargetVersion during agent->org publish
const sharedLibrary = useQuery({
  queryKey: keys.skills.of('__shared__'),
  queryFn: listSharedSkills,
  enabled: computed(() => step.value === 'share-org' && shown.value !== undefined),
})

const existingOrgSkill = computed(() => {
  const name = shown.value?.row.name
  if (!name) return undefined
  return sharedLibrary.data.value?.skills.find((s) => s.reach === 'org' && s.name === name)
})

watch(existingOrgSkill, (existing) => {
  if (step.value === 'share-org' && !shareOrgInitialized.value && sharedLibrary.data.value) {
    shareAllAgents.value = existing ? (existing.allAgents ?? false) : true
    shareSelectedAgents.value = existing ? [...(existing.sharedAgents ?? [])] : []
    shareOrgInitialized.value = true
  }
})

const opening = useMutation({
  mutationFn: async ({ id, version }: { id: string; version: number }) => ({ id, was: await getSkillVersion(id, version) }),
  onSuccess: ({ id, was }) => {
    if (props.openId !== id || step.value !== 'read') return
    draft.value = { id, was, now: { ...was, files: was.files.map((f) => ({ ...f })) } }
    step.value = 'edit'
  },
})

const act = useMutation({
  mutationFn: ({ run }: { run: () => Promise<unknown>; closes?: boolean; saves?: unknown }) => run(),
  onSuccess: (_data, { closes, saves }) => {
    if (closes) {
      emit('close')
    } else if (draft.value === null || draft.value === saves) {
      step.value = 'read'
      draft.value = null
    }
  },
  onSettled: () => queryClient.invalidateQueries({ queryKey: keys.skills.root() }),
})

watch(open.error, (e) => {
  if (e instanceof ApiError && (e.status === 403 || e.status === 404)) emit('close')
})

watch(
  () => props.openId,
  (id) => {
    act.reset()
    opening.reset()
    draft.value = null
    shareOrgInitialized.value = false
    step.value = id ? props.initialStep : 'read'
  },
)

function edited({ was, now }: { was: SkillVersion; now: SkillVersion }) {
  const files = now.files.filter((f, i) => f.text !== was.files[i]!.text)
  return {
    version: was.number,
    ...(now.description !== was.description && { description: now.description }),
    ...(now.body !== was.body && { body: now.body }),
    ...(files.length > 0 && { files }),
  }
}

type Draft = NonNullable<typeof draft.value>
function save(d: Draft) {
  const edit = edited(d)
  act.mutate({ run: () => editSkill(d.id, edit), saves: d })
}

function openShareOrg() {
  act.reset()
  shareOrgInitialized.value = false
  const existing = existingOrgSkill.value
  shareAllAgents.value = existing ? (existing.allAgents ?? false) : true
  shareSelectedAgents.value = existing ? [...(existing.sharedAgents ?? [])] : []
  if (sharedLibrary.data.value) shareOrgInitialized.value = true
  step.value = 'share-org'
}

function openManageSharing() {
  act.reset()
  const row = shown.value?.row
  if (!row) return
  manageAllAgents.value = row.allAgents ?? false
  manageSharedAgents.value = [...(row.sharedAgents ?? [])]
  step.value = 'manage-sharing'
}

function toggleAgentSelection(list: string[], agentId: string, checked: boolean): string[] {
  if (checked) return list.includes(agentId) ? list : [...list, agentId]
  return list.filter((id) => id !== agentId)
}

const allChats = computed(() => `all ${props.agentName} threads`)

const widerCopy = computed(() => {
  const row = shown.value?.row
  if (!row || row.reach !== 'room') return undefined
  return props.groupRows.find((r) => r.reach === 'agent') ?? props.groupRows.find((r) => r.reach === 'org')
})

const widerLabel = computed(() => {
  if (!widerCopy.value) return ''
  return widerCopy.value.reach === 'agent' ? allChats.value : 'the shared library'
})

const agentDisplayName = (id: string) => props.agents.find((a) => a.id === id)?.displayName ?? id

const orgSummary = (row: SkillRow) => {
  if (row.allAgents) return 'Assigned to all agents'
  const shared = row.sharedAgents ?? []
  if (!shared.length) return 'Assigned to 0 agents'
  return `Assigned to: ${shared.map(agentDisplayName).join(', ')}`
}

const scopeButtonLabel = (r: SkillRow) => {
  const shared = r.sharedAgents ?? []
  if (r.reach === 'org') return r.allAgents ? 'Shared · All agents' : `Shared · ${shared.length} ${shared.length === 1 ? 'agent' : 'agents'}`
  if (r.reach === 'agent') return `All ${props.agentName} threads`
  return r.private ? 'Private thread' : (r.roomName ?? 'Room')
}

const shareOrgSelectedNames = computed(() => shareSelectedAgents.value.map(agentDisplayName).join(', '))

const title = computed(() => {
  switch (step.value) {
    case 'share':
      return `Use it in ${allChats.value}?`
    case 'share-org':
      return 'Share across agents?'
    case 'manage-sharing':
      return 'Manage agents'
    case 'delete':
      if (shown.value?.row.reach === 'room' && widerCopy.value) return 'Remove thread copy?'
      if (shown.value?.row.reach === 'org') return 'Delete shared skill?'
      return 'Delete this skill?'
    case 'edit':
      return `Edit ${draft.value?.was.name}`
    default:
      return shown.value?.row.name ?? 'Skill'
  }
})

const describes = computed(() => {
  switch (step.value) {
    case 'share':
      return `Makes this skill available to everyone using ${props.agentName} across private threads and rooms (other agents do not receive it). Replaces any existing shared copy:`
    case 'share-org':
      return 'Publishes a copy to the cross-agent shared library. The agent-level skill remains intact.'
    case 'manage-sharing':
      return 'Choose which agents can use this shared skill and who can see it.'
    case 'delete':
      if (shown.value?.row.reach === 'room' && widerCopy.value) {
        return `Removes this thread copy. ${props.agentName} will fall back to ${widerLabel.value}.${shown.value.row.matchesWiderCopy ? ' This copy is identical to the wider copy.' : ''}`
      }
      if (shown.value?.row.reach === 'agent') {
        return `Removes this skill and its history from ${allChats.value}. Thread-specific copies are kept.`
      }
      if (shown.value?.row.reach === 'org') {
        return 'Removes this shared skill and its history from all assigned agents. This cannot be undone.'
      }
      return 'Removes this skill and its history. This cannot be undone.'
    case 'edit':
      return 'Changes take effect the next time the agent reads this skill. You can undo edits.'
    default:
      return shown.value?.row.description
  }
})

const undoable = (c: SkillChange, all: SkillChange[]) =>
  c.canUndo && !c.undone && c.kind !== 'Deleted' && (c.number === 1 || all.some((o) => o.number === c.number - 1))

const who = (c: SkillChange) => c.personName ?? (c.by === 'Person' ? 'Someone' : c.by === 'Reviewer' ? 'the reviewer' : c.by)
const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')
const message = (e: unknown) => (e instanceof ApiError ? e.message : 'Something went wrong. Try again.')
</script>

<template>
  <Dialog :open="openId !== null" @update:open="(value) => { if (!value) emit('close') }">
    <DialogContent class="max-h-[85dvh] overflow-y-auto sm:max-w-2xl" @interact-outside="(e) => { if (step === 'edit') e.preventDefault() }">
      <DialogHeader>
        <DialogTitle>{{ title }}</DialogTitle>
        <DialogDescription>{{ describes }}</DialogDescription>
      </DialogHeader>
      <p v-if="act.error.value" data-act-error role="alert" class="text-sm font-semibold text-destructive">{{ message(act.error.value) }}</p>

      <template v-if="shown && step === 'read'">
        <div v-if="groupRows.length > 1" data-scope-switcher class="flex flex-wrap gap-1.5">
          <Button
            v-for="r in groupRows"
            :key="r.id"
            size="sm"
            :variant="r.id === openId ? 'default' : 'outline'"
            :data-scope-switch="r.id"
            :aria-pressed="r.id === openId"
            @click="emit('select-id', r.id)"
          >
            {{ scopeButtonLabel(r) }}
          </Button>
        </div>

        <div v-if="shown.row.reach === 'room' && widerCopy" data-wider-notice class="flex flex-wrap items-center justify-between gap-2 rounded-xl border bg-secondary/30 px-3 py-2 text-sm">
          <span class="min-w-0 break-words">
            <strong v-if="shown.row.matchesWiderCopy" data-matches-wider class="font-semibold text-foreground">Identical to wider copy · </strong>
            Removing this thread copy will fall back to {{ widerLabel }}.
          </span>
          <div class="flex flex-wrap gap-2">
            <Button variant="outline" size="sm" data-view-copy @click="emit('select-id', widerCopy.id)">View wider copy</Button>
            <Button v-if="shown.row.canDelete" variant="outline" size="sm" data-remove-thread-copy :disabled="act.isPending.value" @click="step = 'delete'">Remove thread copy</Button>
          </div>
        </div>

        <p v-if="shown.row.reach === 'org'" data-org-sharing-summary class="text-sm text-muted-foreground">{{ orgSummary(shown.row) }}</p>

        <pre data-body class="rounded-xl border bg-secondary/40 p-3 text-sm break-words whitespace-pre-wrap">{{ shown.body }}</pre>
        <p v-if="opening.error.value" role="alert" class="text-sm font-semibold text-destructive">{{ message(opening.error.value) }}</p>
        <ul v-if="shown.files.length" class="text-sm text-muted-foreground">
          <li v-for="file in shown.files" :key="file.path">{{ file.path }} · {{ file.bytes }} bytes</li>
        </ul>
        <ul class="flex flex-col gap-2">
          <li v-for="c in shown.history" :key="c.changeId" data-change class="flex items-center justify-between gap-3 text-sm">
            <span>{{ c.kind }} by {{ who(c) }} · {{ date(c.at) }}{{ c.undone ? ' · undone' : '' }}</span>
            <Button v-if="undoable(c, shown.history)" variant="outline" size="sm" data-undo :disabled="act.isPending.value" @click="act.mutate({ run: () => undoSkillChange(c.changeId) })">Undo</Button>
          </li>
        </ul>
        <DialogFooter class="flex-wrap gap-2">
          <Button as="a" :href="exportSkillUrl(shown.row.id, 'md')" download variant="outline" data-export-md>
            <Download class="mr-1.5 size-4" />
            Export .md
          </Button>
          <Button as="a" :href="exportSkillUrl(shown.row.id, 'zip')" download variant="outline" data-export-zip>
            <Download class="mr-1.5 size-4" />
            Export .zip
          </Button>
          <Button v-if="shown.row.canDelete" variant="outline" data-delete :disabled="act.isPending.value" @click="step = 'delete'">
            {{ shown.row.reach === 'room' && widerCopy ? 'Remove thread copy' : shown.row.reach === 'agent' ? 'Delete agent copy' : shown.row.reach === 'org' ? 'Delete shared skill' : 'Delete' }}
          </Button>
          <Button v-if="shown.row.canEdit" variant="outline" data-edit :disabled="act.isPending.value || opening.isPending.value" @click="act.reset(); opening.mutate({ id: shown.row.id, version: shown.row.version })">Edit</Button>
          <Button v-if="shown.row.canManageSharing" variant="outline" data-manage-sharing :disabled="act.isPending.value" @click="openManageSharing">Manage agents</Button>
          <Button v-if="shown.row.canShare" data-share :disabled="act.isPending.value" @click="step = 'share'">Use in {{ allChats }}</Button>
          <Button v-if="shown.row.canShareOrg" data-share-org :disabled="act.isPending.value" @click="openShareOrg">Share across agents</Button>
        </DialogFooter>
      </template>

      <form v-else-if="shown && step === 'edit' && draft" class="flex flex-col gap-4" @submit.prevent="save(draft)">
        <fieldset data-edit-fields class="flex min-w-0 flex-col gap-4" :disabled="act.isPending.value">
          <label class="flex flex-col gap-1.5 text-sm font-semibold">Description
            <Input v-model="draft.now.description" data-edit-description maxlength="200" required />
          </label>
          <label class="flex flex-col gap-1.5 text-sm font-semibold">Steps
            <Textarea v-model="draft.now.body" data-edit-body class="min-h-60 font-mono text-sm" required />
          </label>
          <label v-for="file in draft.now.files" :key="file.path" class="flex flex-col gap-1.5 text-sm font-semibold">{{ file.path }}
            <Textarea v-model="file.text" :data-edit-file="file.path" class="min-h-32 font-mono text-sm" />
          </label>
        </fieldset>
        <DialogFooter>
          <Button type="button" variant="outline" data-edit-cancel @click="step = 'read'; draft = null; act.reset()">Cancel</Button>
          <Button type="submit" data-edit-save :disabled="act.isPending.value || !draft.now.body.trim() || !draft.now.description.trim()">Save</Button>
        </DialogFooter>
      </form>

      <template v-else-if="shown && step === 'share'">
        <template v-if="sharing.data.value">
          <p class="text-sm font-semibold break-words">{{ sharing.data.value.name }}</p>
          <p class="text-sm break-words">{{ sharing.data.value.description }}</p>
          <pre class="rounded-xl border bg-secondary/40 p-3 text-sm break-words whitespace-pre-wrap">{{ sharing.data.value.body }}</pre>
          <div v-for="file in sharing.data.value.files" :key="file.path" data-share-file>
            <p class="text-sm font-semibold">{{ file.path }}</p>
            <pre class="rounded-xl border bg-secondary/40 p-3 text-sm break-words whitespace-pre-wrap">{{ file.text }}</pre>
          </div>
        </template>
        <p v-if="sharing.error.value" role="alert" class="text-sm font-semibold text-destructive">{{ message(sharing.error.value) }}</p>
        <DialogFooter>
          <Button variant="outline" @click="step = 'read'">Back</Button>
          <Button data-share-confirm :disabled="!sharing.data.value || act.isPending.value" @click="sharing.data.value && act.mutate({ run: () => shareSkill(openId!, sharing.data.value!.number) })">Use in {{ allChats }}</Button>
        </DialogFooter>
      </template>

      <template v-else-if="shown && step === 'share-org'">
        <div class="flex flex-col gap-2 rounded-xl border bg-secondary/20 p-3 text-sm">
          <label class="flex items-center gap-2 font-semibold">
            <input v-model="shareAllAgents" type="checkbox" data-share-all-agents />
            All agents
          </label>
          <div v-if="!shareAllAgents" class="flex flex-col gap-1.5 pl-1">
            <p class="text-xs text-muted-foreground">Select agents that will receive this skill:</p>
            <label v-for="a in agents" :key="a.id" class="flex items-center gap-2 font-normal">
              <input
                type="checkbox"
                :data-share-agent="a.id"
                :checked="shareSelectedAgents.includes(a.id)"
                @change="shareSelectedAgents = toggleAgentSelection(shareSelectedAgents, a.id, ($event.target as HTMLInputElement).checked)"
              />
              {{ a.displayName }}
            </label>
          </div>
        </div>

        <div data-share-org-preview class="flex flex-col gap-1 rounded-xl border bg-secondary/30 p-3 text-sm">
          <p>
            <strong>Visibility:</strong>
            {{ shareAllAgents ? 'Visible to all organization members.' : `Visible to admins and members with access to: ${shareOrgSelectedNames || 'none'}.` }}
          </p>
          <p>
            <strong>Recipients:</strong>
            {{ shareAllAgents ? `All agents (${agents.length})` : (shareOrgSelectedNames || 'No agents selected') }}
          </p>
          <p>
            <strong>Target:</strong>
            {{ existingOrgSkill ? `Replaces existing shared skill (v${existingOrgSkill.version}).` : 'Creates a new shared skill.' }}
          </p>
        </div>

        <template v-if="sharing.data.value">
          <p class="text-sm font-semibold break-words">{{ sharing.data.value.name }}</p>
          <p class="text-sm break-words">{{ sharing.data.value.description }}</p>
          <pre class="rounded-xl border bg-secondary/40 p-3 text-sm break-words whitespace-pre-wrap">{{ sharing.data.value.body }}</pre>
        </template>
        <p v-if="sharing.error.value" role="alert" class="text-sm font-semibold text-destructive">{{ message(sharing.error.value) }}</p>
        <DialogFooter>
          <Button variant="outline" @click="step = 'read'">Back</Button>
          <Button
            data-share-org-confirm
            :disabled="!sharing.data.value || sharedLibrary.isLoading.value || act.isPending.value || (!shareAllAgents && shareSelectedAgents.length === 0)"
            @click="sharing.data.value && act.mutate({
              run: () => shareSkill(openId!, {
                version: sharing.data.value!.number,
                target: 'org',
                expectedTargetVersion: existingOrgSkill?.version ?? null,
                allAgents: shareAllAgents,
                sharedAgents: shareAllAgents ? [] : shareSelectedAgents,
              }),
            })"
          >
            Share across agents
          </Button>
        </DialogFooter>
      </template>

      <template v-else-if="shown && step === 'manage-sharing'">
        <div class="flex flex-col gap-2 rounded-xl border bg-secondary/20 p-3 text-sm">
          <label class="flex items-center gap-2 font-semibold">
            <input v-model="manageAllAgents" type="checkbox" data-manage-all-agents />
            All agents
          </label>
          <div v-if="!manageAllAgents" class="flex flex-col gap-1.5 pl-1">
            <p class="text-xs text-muted-foreground">Select agents that can use this shared skill:</p>
            <label v-for="a in agents" :key="a.id" class="flex items-center gap-2 font-normal">
              <input
                type="checkbox"
                :data-manage-agent="a.id"
                :checked="manageSharedAgents.includes(a.id)"
                @change="manageSharedAgents = toggleAgentSelection(manageSharedAgents, a.id, ($event.target as HTMLInputElement).checked)"
              />
              {{ a.displayName }}
            </label>
          </div>
        </div>
        <DialogFooter>
          <Button variant="outline" @click="step = 'read'">Cancel</Button>
          <Button
            data-manage-save
            :disabled="act.isPending.value || (!manageAllAgents && manageSharedAgents.length === 0)"
            @click="act.mutate({
              run: () => updateSkillSharing(openId!, {
                sharingRevision: shown!.row.sharingRevision ?? 0,
                allAgents: manageAllAgents,
                sharedAgents: manageAllAgents ? [] : manageSharedAgents,
              }),
            })"
          >
            Save
          </Button>
        </DialogFooter>
      </template>

      <DialogFooter v-else-if="shown">
        <Button variant="outline" @click="step = 'read'">Cancel</Button>
        <Button variant="destructive" data-delete-confirm :disabled="act.isPending.value" @click="act.mutate({ run: () => deleteSkill(openId!), closes: true })">
          {{ shown.row.reach === 'room' && widerCopy ? 'Remove thread copy' : 'Delete' }}
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
