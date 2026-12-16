<script setup lang="ts">
import { AlertCircle, Download, GitCompare } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, defineAsyncComponent, ref, useId, watch } from 'vue'
import type { AgentSummary } from '@/features/chat/types'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Alert, AlertDescription, AlertTitle } from '@/shared/ui/alert'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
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
const SkillVersionDiff = defineAsyncComponent(() => import('./SkillVersionDiff.vue'))

type Step = 'read' | 'share' | 'delete' | 'edit' | 'manage-sharing' | 'diff'

const props = withDefaults(
  defineProps<{
    openId: string | null
    initialStep?: Step
    groupRows: SkillRow[]
    agentId?: string
    agentName: string
    agents: AgentSummary[]
    isAdmin?: boolean
  }>(),
  {
    initialStep: 'read',
    agentId: '',
    isAdmin: false,
  },
)

const emit = defineEmits<{
  'select-id': [id: string]
  close: []
}>()

const idPrefix = useId()
const queryClient = useQueryClient()
const step = ref<Step>('read')
const draft = ref<{ id: string; was: SkillVersion; now: SkillVersion } | null>(null)

// Share-to-library state
const shareAllAgents = ref(false)
const shareSelectedAgents = ref<string[]>([])
const shareInitialized = ref(false)

// Manage-sharing state
const manageAllAgents = ref(true)
const manageSharedAgents = ref<string[]>([])
const manageSharingRevision = ref(0)

// Version diff state
const diffBase = ref(1)
const diffCompare = ref(2)

const open = useQuery({
  queryKey: computed(() => keys.skills.one(props.openId ?? '')),
  queryFn: () => getSkill(props.openId!),
  enabled: computed(() => props.openId !== null),
})
const shown = computed(() => (props.openId ? open.data.value : undefined))

// Full version preview for room->library share
const sharing = useQuery({
  queryKey: computed(() => keys.skills.version(props.openId ?? '', shown.value?.row.version ?? 0)),
  queryFn: () => getSkillVersion(props.openId!, shown.value!.row.version),
  enabled: computed(() => step.value === 'share' && shown.value !== undefined),
})

// Shared library lookup for expectedTargetVersion during room->library publish
const sharedLibrary = useQuery({
  queryKey: keys.skills.of('__shared__'),
  queryFn: listSharedSkills,
  enabled: computed(() => step.value === 'share' && shown.value !== undefined),
})

const existingLibrarySkill = computed(() => {
  const name = shown.value?.row.name
  if (!name) return undefined
  return sharedLibrary.data.value?.skills.find((s) => s.reach === 'library' && s.name === name)
})

function initShareDefaults() {
  const existing = existingLibrarySkill.value
  const currentAgent = props.agentId && props.agentId !== '__shared__' ? props.agentId : ''
  if (existing) {
    shareAllAgents.value = existing.allAgents ?? false
    const list = [...(existing.sharedAgents ?? [])]
    if (!shareAllAgents.value && currentAgent && !list.includes(currentAgent)) list.push(currentAgent)
    shareSelectedAgents.value = list
  } else {
    shareAllAgents.value = false
    shareSelectedAgents.value = currentAgent ? [currentAgent] : []
  }
}

watch(
  [() => step.value, () => sharedLibrary.data.value, existingLibrarySkill],
  ([currentStep, libData]) => {
    if (currentStep === 'share' && !shareInitialized.value && libData) {
      initShareDefaults()
      shareInitialized.value = true
    }
  },
  { immediate: true },
)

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
    shareInitialized.value = false
    step.value = id ? props.initialStep : 'read'
    if (id && props.initialStep === 'share' && sharedLibrary.data.value) {
      initShareDefaults()
      shareInitialized.value = true
    }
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

function openShare() {
  act.reset()
  shareInitialized.value = false
  initShareDefaults()
  if (sharedLibrary.data.value) shareInitialized.value = true
  step.value = 'share'
}

const availableVersions = computed<number[]>(() => {
  const s = shown.value
  if (!s) return []
  const set = new Set<number>()
  for (const c of s.history) {
    if (c.kind !== 'Deleted' && c.number > 0) set.add(c.number)
  }
  if (s.row.version > 0) set.add(s.row.version)
  return [...set].sort((a, b) => a - b)
})

function openDiff(targetVersion?: number) {
  const versions = availableVersions.value
  if (versions.length < 2) return
  const chosen = targetVersion && versions.includes(targetVersion) ? targetVersion : versions[versions.length - 1]!
  const idx = versions.indexOf(chosen)
  if (idx > 0) {
    diffBase.value = versions[idx - 1]!
    diffCompare.value = chosen
  } else {
    diffBase.value = versions[0]!
    diffCompare.value = versions[versions.length - 1]!
  }
  act.reset()
  step.value = 'diff'
}
function openManageSharing() {
  act.reset()
  const row = shown.value?.row
  if (!row) return
  manageAllAgents.value = row.allAgents ?? false
  manageSharedAgents.value = [...(row.sharedAgents ?? [])]
  manageSharingRevision.value = row.sharingRevision ?? 0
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
  return props.groupRows.find((r) => r.reach === 'library')
})

const widerLabel = computed(() => (widerCopy.value ? 'the shared library' : ''))

const agentDisplayName = (id: string) => props.agents.find((a) => a.id === id)?.displayName ?? id

const librarySummary = (row: SkillRow) => {
  if (row.allAgents) return 'Assigned to all agents'
  const shared = row.sharedAgents ?? []
  if (!shared.length) return 'Assigned to 0 agents'
  return `Assigned to: ${shared.map(agentDisplayName).join(', ')}`
}

const scopeButtonLabel = (r: SkillRow) => {
  const shared = r.sharedAgents ?? []
  if (r.reach === 'library') {
    if (r.allAgents) return 'Shared · All agents'
    if (shared.length === 1) return `Shared · ${agentDisplayName(shared[0]!)}`
    return `Shared · ${shared.length} agents`
  }
  return r.private ? 'Private thread' : (r.roomName ?? 'Room')
}

const shareSelectedNames = computed(() => shareSelectedAgents.value.map(agentDisplayName).join(', '))

const title = computed(() => {
  switch (step.value) {
    case 'share':
      return props.isAdmin ? 'Share to library?' : `Use it in ${allChats.value}?`
    case 'manage-sharing':
      return 'Manage agents'
    case 'delete':
      if (shown.value?.row.reach === 'room' && widerCopy.value) return 'Remove thread copy?'
      if (shown.value?.row.reach === 'library') return 'Delete shared skill?'
      return 'Delete this skill?'
    case 'edit':
      return `Edit ${draft.value?.was.name}`
    case 'diff':
      return `Compare versions of ${shown.value?.row.name ?? 'skill'}`
    default:
      return shown.value?.row.name ?? 'Skill'
  }
})

const describes = computed(() => {
  switch (step.value) {
    case 'share':
      return props.isAdmin
        ? 'Publishes this skill to the shared library and assigns it to the selected agents.'
        : `Makes this skill available to everyone using ${props.agentName} across private threads and rooms (other agents do not receive it). Replaces any existing shared copy:`
    case 'manage-sharing':
      return 'Choose which agents can use this shared skill and who can see it.'
    case 'delete':
      if (shown.value?.row.reach === 'room' && widerCopy.value) {
        return `Removes this thread copy. ${props.agentName} will fall back to ${widerLabel.value}.${shown.value.row.matchesWiderCopy ? ' This copy is identical to the wider copy.' : ''}`
      }
      if (shown.value?.row.reach === 'library') {
        return 'Removes this shared skill and its history from all assigned agents. This cannot be undone.'
      }
      return 'Removes this skill and its history. This cannot be undone.'
    case 'edit':
      return 'Changes take effect the next time the agent reads this skill. You can undo edits.'
    case 'diff':
      return 'Inspect changes across description, instructions, and attached files between saved versions.'
    default:
      return shown.value?.row.description
  }
})

const undoable = (c: SkillChange, all: SkillChange[]) =>
  c.canUndo && !c.undone && c.kind !== 'Deleted' && (c.number === 1 || all.some((o) => o.number === c.number - 1))

const who = (c: SkillChange) => c.personName ?? (c.by === 'Person' ? 'Someone' : c.by === 'Reviewer' ? 'the reviewer' : c.by)
const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')
const isHighFriction = (row: SkillRow) => (row.frictionUseCount ?? 0) >= 2 && (row.frictionUseCount ?? 0) * 2 >= (row.useCount ?? 1)
const message = (e: unknown) => (e instanceof ApiError ? e.message : 'Something went wrong. Try again.')
const loadError = computed(() => {
  const e = open.error.value
  if (!e) return null
  if (e instanceof ApiError && (e.status === 403 || e.status === 404)) return null
  return message(e)
})
</script>

<template>
  <Dialog :open="openId !== null" @update:open="(value) => { if (!value) emit('close') }">
    <DialogContent class="max-h-[85dvh] overflow-y-auto sm:max-w-2xl" @interact-outside="(e) => { if (step === 'edit') e.preventDefault() }">
      <DialogHeader>
        <DialogTitle>{{ title }}</DialogTitle>
        <DialogDescription>{{ describes }}</DialogDescription>
      </DialogHeader>
      <p v-if="act.error.value" data-act-error role="alert" class="text-sm font-semibold text-destructive">{{ message(act.error.value) }}</p>

      <div
        v-if="!shown && open.isPending.value"
        data-skill-loading
        class="flex flex-col gap-3 py-2"
        aria-busy="true"
        aria-label="Loading skill details"
      >
        <Skeleton class="h-4 w-2/3" />
        <Skeleton class="h-32 w-full rounded-xl" />
        <Skeleton class="h-4 w-1/2" />
      </div>

      <template v-else-if="!shown && loadError">
        <Alert variant="destructive" data-skill-load-error>
          <AlertCircle class="size-4" />
          <AlertTitle>Could not load skill</AlertTitle>
          <AlertDescription>{{ loadError }}</AlertDescription>
        </Alert>
        <DialogFooter>
          <Button type="button" variant="outline" @click="emit('close')">Close</Button>
          <Button type="button" data-skill-retry @click="open.refetch()">Try again</Button>
        </DialogFooter>
      </template>

      <template v-else-if="shown && step === 'read'">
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

        <p v-if="shown.row.reach === 'library'" data-library-sharing-summary class="text-sm text-muted-foreground">{{ librarySummary(shown.row) }}</p>

        <div v-if="(shown.row.useCount ?? 0) > 0" data-skill-usage-summary class="flex flex-wrap items-center gap-2 text-sm text-muted-foreground">
          <span>Used {{ shown.row.useCount }}×<template v-if="shown.row.lastUsedAt"> · last used {{ date(shown.row.lastUsedAt) }}</template></span>
          <Badge
            v-if="isHighFriction(shown.row)"
            data-detail-friction-badge
            variant="outline"
            class="border-status-warning/40 bg-status-warning/10 text-status-warning"
          >
            Needs review · {{ shown.row.frictionUseCount }}/{{ shown.row.useCount }} friction
          </Badge>
        </div>

        <pre data-body class="rounded-xl border bg-secondary/40 p-3 text-sm break-words whitespace-pre-wrap">{{ shown.body }}</pre>
        <p v-if="opening.error.value" role="alert" class="text-sm font-semibold text-destructive">{{ message(opening.error.value) }}</p>
        <ul v-if="shown.files.length" class="text-sm text-muted-foreground">
          <li v-for="file in shown.files" :key="file.path">{{ file.path }} · {{ file.bytes }} bytes</li>
        </ul>
        <ul class="flex flex-col gap-2">
          <li v-for="c in shown.history" :key="c.changeId" data-change class="flex flex-wrap items-center justify-between gap-2 text-sm">
            <span class="min-w-0 break-words">v{{ c.number }} · {{ c.kind }} by {{ who(c) }} · {{ date(c.at) }}{{ c.undone ? ' · undone' : '' }}</span>
            <div class="flex shrink-0 items-center gap-1.5">
              <Button
                v-if="availableVersions.length >= 2 && c.kind !== 'Deleted'"
                variant="outline"
                size="sm"
                class="min-h-8 pointer-coarse:min-h-11"
                data-compare-version
                @click="openDiff(c.number)"
              >
                <GitCompare class="mr-1 size-3.5" />
                Compare
              </Button>
              <Button v-if="undoable(c, shown.history)" variant="outline" size="sm" class="min-h-8 pointer-coarse:min-h-11" data-undo :disabled="act.isPending.value" @click="act.mutate({ run: () => undoSkillChange(c.changeId) })">Undo</Button>
            </div>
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
            {{ shown.row.reach === 'room' && widerCopy ? 'Remove thread copy' : shown.row.reach === 'library' ? 'Delete shared skill' : 'Delete' }}
          </Button>
          <Button v-if="shown.row.canEdit" variant="outline" data-edit :disabled="act.isPending.value || opening.isPending.value" @click="act.reset(); opening.mutate({ id: shown.row.id, version: shown.row.version })">Edit</Button>
          <Button v-if="shown.row.canManageSharing" variant="outline" data-manage-sharing :disabled="act.isPending.value" @click="openManageSharing">Manage agents</Button>
          <Button v-if="shown.row.canShare" data-share :disabled="act.isPending.value" @click="openShare">Use in {{ allChats }}</Button>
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
        <template v-if="isAdmin">
          <div class="flex flex-col gap-2 rounded-xl border bg-secondary/20 p-3 text-sm">
            <div class="flex min-h-8 items-center gap-2 pointer-coarse:min-h-11">
              <Checkbox
                :id="`${idPrefix}-share-all-agents`"
                :model-value="shareAllAgents"
                data-share-all-agents
                @update:model-value="(v) => { shareAllAgents = v === true }"
              />
              <Label :for="`${idPrefix}-share-all-agents`" class="cursor-pointer font-semibold">All agents</Label>
            </div>
            <div v-if="!shareAllAgents" class="flex flex-col gap-1.5 pl-1">
              <p class="text-xs text-muted-foreground">Select agents that will receive this skill:</p>
              <div v-for="a in agents" :key="a.id" class="flex min-h-8 items-center gap-2 pointer-coarse:min-h-11">
                <Checkbox
                  :id="`${idPrefix}-share-agent-${a.id}`"
                  :data-share-agent="a.id"
                  :model-value="shareSelectedAgents.includes(a.id)"
                  @update:model-value="(v) => { shareSelectedAgents = toggleAgentSelection(shareSelectedAgents, a.id, v === true) }"
                />
                <Label :for="`${idPrefix}-share-agent-${a.id}`" class="cursor-pointer font-normal">{{ a.displayName }}</Label>
              </div>
            </div>
          </div>

          <div data-share-preview class="flex flex-col gap-1 rounded-xl border bg-secondary/30 p-3 text-sm">
            <p>
              <strong>Visibility:</strong>
              {{ shareAllAgents ? 'Visible to all organization members.' : `Visible to admins and members with access to: ${shareSelectedNames || 'none'}.` }}
            </p>
            <p>
              <strong>Recipients:</strong>
              {{ shareAllAgents ? `All agents (${agents.length})` : (shareSelectedNames || 'No agents selected') }}
            </p>
            <p>
              <strong>Target:</strong>
              {{ existingLibrarySkill ? `Replaces existing shared skill (v${existingLibrarySkill.version}).` : 'Creates a new shared skill.' }}
            </p>
          </div>
        </template>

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
          <Button
            data-share-confirm
            :disabled="!sharing.data.value || sharedLibrary.isLoading.value || act.isPending.value || (isAdmin && !shareAllAgents && shareSelectedAgents.length === 0)"
            @click="sharing.data.value && act.mutate({
              run: () => shareSkill(openId!, isAdmin
                ? {
                  version: sharing.data.value!.number,
                  expectedTargetVersion: existingLibrarySkill?.version ?? null,
                  allAgents: shareAllAgents,
                  sharedAgents: shareAllAgents ? [] : shareSelectedAgents,
                }
                : {
                  version: sharing.data.value!.number,
                  expectedTargetVersion: existingLibrarySkill?.version ?? null,
                }),
            })"
          >
            {{ isAdmin ? 'Share to library' : `Use in ${allChats}` }}
          </Button>
        </DialogFooter>
      </template>

      <template v-else-if="shown && step === 'manage-sharing'">
        <div class="flex flex-col gap-2 rounded-xl border bg-secondary/20 p-3 text-sm">
          <div class="flex min-h-8 items-center gap-2 pointer-coarse:min-h-11">
            <Checkbox
              :id="`${idPrefix}-manage-all-agents`"
              :model-value="manageAllAgents"
              data-manage-all-agents
              @update:model-value="(v) => { manageAllAgents = v === true }"
            />
            <Label :for="`${idPrefix}-manage-all-agents`" class="cursor-pointer font-semibold">All agents</Label>
          </div>
          <div v-if="!manageAllAgents" class="flex flex-col gap-1.5 pl-1">
            <p class="text-xs text-muted-foreground">Select agents that can use this shared skill:</p>
            <div v-for="a in agents" :key="a.id" class="flex min-h-8 items-center gap-2 pointer-coarse:min-h-11">
              <Checkbox
                :id="`${idPrefix}-manage-agent-${a.id}`"
                :data-manage-agent="a.id"
                :model-value="manageSharedAgents.includes(a.id)"
                @update:model-value="(v) => { manageSharedAgents = toggleAgentSelection(manageSharedAgents, a.id, v === true) }"
              />
              <Label :for="`${idPrefix}-manage-agent-${a.id}`" class="cursor-pointer font-normal">{{ a.displayName }}</Label>
            </div>
          </div>
        </div>
        <DialogFooter>
          <Button variant="outline" @click="step = 'read'">Cancel</Button>
          <Button
            data-manage-save
            :disabled="act.isPending.value || (!manageAllAgents && manageSharedAgents.length === 0)"
            @click="act.mutate({
              run: () => updateSkillSharing(openId!, {
                sharingRevision: manageSharingRevision,
                allAgents: manageAllAgents,
                sharedAgents: manageAllAgents ? [] : manageSharedAgents,
              }),
            })"
          >
            Save
          </Button>
        </DialogFooter>
      </template>

      <template v-else-if="shown && step === 'diff'">
        <SkillVersionDiff
          :skill-id="shown.row.id"
          :versions="availableVersions"
          :initial-base="diffBase"
          :initial-compare="diffCompare"
        />
        <DialogFooter>
          <Button type="button" variant="outline" data-diff-back @click="step = 'read'">Back</Button>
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
