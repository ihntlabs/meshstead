<script setup lang="ts">
import { ExternalLink, Globe, Monitor, Play, Plus, Trash2 } from '@lucide/vue'
import { computed, ref, shallowRef, useId, watch } from 'vue'
import { RouterLink } from 'vue-router'
import { toast } from 'vue-sonner'
import { listThreadPreviews, openPreview } from '@/features/chat/api'
import type { PreviewPartData } from '@/features/chat/types'
import { ApiError } from '@/shared/api/client'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Textarea } from '@/shared/ui/textarea'
import {
  CARD_COLUMNS,
  CARD_PRIORITIES,
  type AcceptanceCriterionInput,
  type AssignCardInput,
  type AssigneeOption,
  type CardColumn,
  type CardPriority,
  type MoveCardInput,
  type UpdateCardInput,
  type WorkCard,
} from '../types'

interface Props {
  card: WorkCard | null
  assignees: AssigneeOption[]
  busy: boolean
}

interface Emits {
  close: []
  update: [cardId: string, payload: UpdateCardInput]
  move: [cardId: string, payload: MoveCardInput]
  assign: [cardId: string, payload: AssignCardInput]
  comment: [cardId: string, body: string, notifyAssignee: boolean]
  dispatch: [cardId: string]
  delete: [cardId: string]
}

const props = defineProps<Props>()
const emit = defineEmits<Emits>()

const UNASSIGNED = '__unassigned__'
const uid = useId()
const reversedAuditTrail = computed(() => (props.card ? props.card.auditTrail.toReversed() : []))

const canDispatch = computed(() => {
  const c = props.card
  if (!c) return false
  return c.column !== 'Done'
    && c.assignee?.kind === 'Agent'
    && c.dispatchStatus !== 'WaitingSubagents'
    && !(c.dispatchStatus === 'Running' && c.activeDispatchTurnId)
})

const dispatchStatusLabel: Record<string, string> = {
  Queued: 'Queued',
  Running: 'Running',
  WaitingApproval: 'Waiting approval',
  WaitingSubagents: 'Waiting on subagents',
  Failed: 'Failed',
}

const title = shallowRef('')
const description = shallowRef('')
const priority = shallowRef<CardPriority>('Medium')
const labelsText = shallowRef('')
const column = shallowRef<CardColumn>('Backlog')
const blockedReason = shallowRef('')
const selectedAssignee = shallowRef('')
const assigneeSelectValue = computed({
  get: () => selectedAssignee.value || UNASSIGNED,
  set: (v: string) => {
    selectedAssignee.value = v === UNASSIGNED ? '' : v
    onAssigneeChange()
  },
})
const criteria = ref<AcceptanceCriterionInput[]>([])
const newCriterionText = shallowRef('')
const commentBody = shallowRef('')
const notifyAssignee = shallowRef(true)
const activeTab = shallowRef<'comments' | 'audit'>('comments')
const threadPreviews = ref<PreviewPartData[]>([])
const openingPreviewKey = shallowRef<string | null>(null)
const loadedCardId = shallowRef<string | null>(null)
const loadedLinkedThreadId = shallowRef<string | null>(null)
const confirmingDeleteCard = shallowRef(false)

interface CardSyncedSnapshot {
  title: string
  description: string
  priority: CardPriority
  labelsText: string
  blockedReason: string
  criteriaKey: string
  notifyAssignee: boolean
}

let lastSynced: CardSyncedSnapshot | null = null

function serializeCriteriaContent(items: readonly AcceptanceCriterionInput[]): string {
  return JSON.stringify(items.map((c) => ({ text: c.text, checked: c.checked })))
}

const pinnedWorkspaceAgent = computed(() => {
  const key = props.card?.workspaceKey
  if (!key) return null
  const idx = key.lastIndexOf('-')
  return idx >= 0 && idx < key.length - 1 ? key.slice(idx + 1) : key
})

watch(
  () => props.card,
  (card) => {
    if (!card) {
      loadedCardId.value = null
      loadedLinkedThreadId.value = null
      lastSynced = null
      threadPreviews.value = []
      confirmingDeleteCard.value = false
      return
    }

    const serverLabelsText = card.labels.join(', ')
    const serverBlockedReason = card.blockedReason ?? ''
    const serverSelectedAssignee = card.assignee ? `${card.assignee.kind}:${card.assignee.id}` : ''
    const serverCriteria = card.acceptanceCriteria.map((c) => ({ id: c.id, text: c.text, checked: c.checked }))
    const serverCriteriaKey = serializeCriteriaContent(serverCriteria)
    const serverNotifyAssignee = card.column !== 'Done' && card.assignee?.kind === 'Agent'
    const nextLinkedThreadId = card.linkedThreadId ?? null

    if (card.id !== loadedCardId.value) {
      loadedCardId.value = card.id
      title.value = card.title
      description.value = card.description
      priority.value = card.priority
      labelsText.value = serverLabelsText
      column.value = card.column
      blockedReason.value = serverBlockedReason
      selectedAssignee.value = serverSelectedAssignee
      criteria.value = serverCriteria
      newCriterionText.value = ''
      commentBody.value = ''
      notifyAssignee.value = serverNotifyAssignee
      lastSynced = {
        title: card.title,
        description: card.description,
        priority: card.priority,
        labelsText: serverLabelsText,
        blockedReason: serverBlockedReason,
        criteriaKey: serverCriteriaKey,
        notifyAssignee: serverNotifyAssignee,
      }
      loadedLinkedThreadId.value = nextLinkedThreadId
      if (nextLinkedThreadId) {
        void loadCardPreviews(nextLinkedThreadId)
      } else {
        threadPreviews.value = []
      }
      return
    }

    // Same card refreshed via 15s poll or SignalR: preserve unsaved local edits and in-progress comment/criterion drafts.
    // Column, priority, and assignee always follow the server so rejected changes snap back immediately.
    column.value = card.column
    priority.value = card.priority
    selectedAssignee.value = serverSelectedAssignee

    const prev = lastSynced
    if (!prev || title.value === prev.title || title.value === card.title) title.value = card.title
    if (!prev || description.value === prev.description || description.value === card.description) description.value = card.description
    if (!prev || labelsText.value === prev.labelsText || labelsText.value === serverLabelsText) labelsText.value = serverLabelsText
    if (!prev || blockedReason.value === prev.blockedReason || blockedReason.value === serverBlockedReason) blockedReason.value = serverBlockedReason
    if (!prev || notifyAssignee.value === prev.notifyAssignee || notifyAssignee.value === serverNotifyAssignee) notifyAssignee.value = serverNotifyAssignee
    const localCriteriaKey = serializeCriteriaContent(criteria.value)
    if (!prev || localCriteriaKey === prev.criteriaKey || localCriteriaKey === serverCriteriaKey) criteria.value = serverCriteria

    lastSynced = {
      title: card.title,
      description: card.description,
      priority: card.priority,
      labelsText: serverLabelsText,
      blockedReason: serverBlockedReason,
      criteriaKey: serverCriteriaKey,
      notifyAssignee: serverNotifyAssignee,
    }

    if (nextLinkedThreadId !== loadedLinkedThreadId.value) {
      loadedLinkedThreadId.value = nextLinkedThreadId
      if (nextLinkedThreadId) {
        void loadCardPreviews(nextLinkedThreadId)
      } else {
        threadPreviews.value = []
      }
    }
  },
  { immediate: true },
)

watch(
  () => props.busy,
  (now, prev) => {
    if (prev && !now && props.card) {
      column.value = props.card.column
      priority.value = props.card.priority
      selectedAssignee.value = props.card.assignee ? `${props.card.assignee.kind}:${props.card.assignee.id}` : ''
    }
  },
)

async function loadCardPreviews(threadId: string) {
  try {
    const parts = await listThreadPreviews(threadId)
    if (props.card?.linkedThreadId !== threadId) return
    const deduped = new Map<string, PreviewPartData>()
    for (const item of parts) {
      const data = item.part?.data as Partial<PreviewPartData> | undefined
      if (!data || typeof data.port !== 'number' || typeof data.path !== 'string' || typeof data.agent !== 'string') continue
      deduped.set(`${data.port}:${data.path}`, {
        agent: data.agent,
        port: data.port,
        path: data.path,
        title: typeof data.title === 'string' && data.title ? data.title : `Port ${data.port}`,
      })
    }
    threadPreviews.value = [...deduped.values()]
  } catch {
    threadPreviews.value = []
  }
}

async function launchPreview(preview: PreviewPartData) {
  if (!props.card?.linkedThreadId) return
  const key = `${preview.port}:${preview.path}`
  openingPreviewKey.value = key
  try {
    const res = await openPreview(props.card.linkedThreadId, {
      agent: preview.agent,
      port: preview.port,
      path: preview.path,
    })
    window.open(res.url, '_blank', 'noopener')
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Preview server is unavailable.')
  } finally {
    openingPreviewKey.value = null
  }
}

function saveDetails() {
  if (!props.card || !title.value.trim()) return
  const trimmedTitle = title.value.trim()
  const trimmedDescription = description.value.trim()
  const labels = labelsText.value
    .split(',')
    .map((s) => s.trim())
    .filter(Boolean)
  title.value = trimmedTitle
  description.value = trimmedDescription
  labelsText.value = labels.join(', ')
  emit('update', props.card.id, {
    title: trimmedTitle,
    description: trimmedDescription,
    priority: priority.value,
    labels,
    criteria: criteria.value,
  })
}

function addCriterion() {
  const text = newCriterionText.value.trim()
  if (!text) return
  criteria.value.push({ text, checked: false })
  newCriterionText.value = ''
  saveDetails()
}

function toggleCriterion(index: number) {
  const item = criteria.value[index]
  if (!item) return
  item.checked = !item.checked
  saveDetails()
}

function removeCriterion(index: number) {
  criteria.value.splice(index, 1)
  saveDetails()
}

function onMoveColumn() {
  if (!props.card) return
  emit('move', props.card.id, {
    column: column.value,
    reason: column.value === 'Blocked' ? blockedReason.value.trim() || null : null,
  })
}

function onPriorityChange() {
  if (!props.card) return
  emit('update', props.card.id, { priority: priority.value })
}

function onAssigneeChange() {
  if (!props.card) return
  if (!selectedAssignee.value) {
    emit('assign', props.card.id, { assigneeId: null, assigneeKind: null })
    return
  }
  const [kind, ...rest] = selectedAssignee.value.split(':')
  emit('assign', props.card.id, {
    assigneeKind: kind === 'Person' ? 'Person' : 'Agent',
    assigneeId: rest.join(':'),
  })
}

function submitComment() {
  if (!props.card || !commentBody.value.trim()) return
  emit('comment', props.card.id, commentBody.value.trim(), notifyAssignee.value)
  commentBody.value = ''
}
</script>

<template>
  <Dialog :open="card !== null" @update:open="(open) => { if (!open) emit('close') }">
    <DialogContent v-if="card" class="max-h-[90dvh] overflow-y-auto sm:max-w-2xl">
      <DialogHeader>
        <DialogTitle class="flex min-w-0 items-center gap-2">
          <span class="shrink-0 font-mono text-sm text-muted-foreground">#{{ card.number }}</span>
          <span class="min-w-0 truncate">{{ card.title }}</span>
        </DialogTitle>
        <DialogDescription>
          Created by {{ card.createdByName }} ({{ card.createdByKind }})
        </DialogDescription>
      </DialogHeader>

      <div class="flex min-w-0 flex-col gap-4">
        <div
          v-if="card.dispatchStatus !== 'Idle' || card.lastDispatchSummary || (card.linkedRoomId && card.linkedThreadId) || card.assignee?.kind === 'Agent'"
          class="flex flex-wrap items-center justify-between gap-2 rounded-xl border bg-muted/25 px-3 py-2 text-xs"
        >
          <div class="flex min-w-0 flex-wrap items-center gap-2">
            <Badge
              v-if="card.dispatchStatus !== 'Idle'"
              :variant="card.dispatchStatus === 'Failed' ? 'destructive' : 'secondary'"
              data-detail-dispatch-status
            >
              {{ dispatchStatusLabel[card.dispatchStatus] ?? card.dispatchStatus }}
            </Badge>
            <Badge v-if="pinnedWorkspaceAgent" variant="outline" class="font-mono text-[0.6875rem]">
              Workspace: {{ pinnedWorkspaceAgent }}
            </Badge>
            <span v-if="card.lastDispatchSummary" class="break-words text-muted-foreground">{{ card.lastDispatchSummary }}</span>
          </div>
          <div class="flex flex-wrap items-center gap-2">
            <Button
              v-for="preview in threadPreviews"
              :key="`${preview.port}:${preview.path}`"
              type="button"
              size="sm"
              variant="outline"
              class="h-7 px-2.5 text-xs pointer-coarse:min-h-11"
              data-card-preview-button
              :disabled="openingPreviewKey === `${preview.port}:${preview.path}`"
              @click="launchPreview(preview)"
            >
              <Monitor v-if="preview.port === 6080" class="mr-1 size-3.5" />
              <Globe v-else class="mr-1 size-3.5" />
              {{ preview.port === 6080 ? 'Agent screen' : `${preview.title} :${preview.port}` }}
            </Button>
            <RouterLink
              v-if="card.linkedRoomId && card.linkedThreadId"
              :to="`/rooms/${card.linkedRoomId}/threads/${card.linkedThreadId}`"
              data-open-card-thread
              class="inline-flex h-7 items-center gap-1 rounded-md border bg-background px-2.5 text-xs font-medium hover:bg-accent pointer-coarse:min-h-11"
            >
              <ExternalLink class="size-3.5" />
              Open thread
            </RouterLink>
            <Button
              v-if="card.assignee?.kind === 'Agent'"
              type="button"
              size="sm"
              variant="secondary"
              class="h-7 px-2.5 text-xs pointer-coarse:min-h-11"
              data-dispatch-card
              :disabled="busy || !canDispatch"
              @click="emit('dispatch', card.id)"
            >
              <Play class="mr-1 size-3.5" />
              Dispatch now
            </Button>
          </div>
        </div>

        <div class="grid grid-cols-1 gap-3 rounded-xl border bg-muted/25 p-3 sm:grid-cols-3">
          <div class="flex flex-col gap-1">
            <Label for="detail-column">Column</Label>
            <Select
              :model-value="column"
              @update:model-value="(v) => { column = String(v) as CardColumn; onMoveColumn() }"
            >
              <SelectTrigger id="detail-column" data-detail-column class="h-9 w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem v-for="col in CARD_COLUMNS" :key="col.id" :value="col.id">{{ col.label }}</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div class="flex flex-col gap-1">
            <Label for="detail-priority">Priority</Label>
            <Select
              :model-value="priority"
              @update:model-value="(v) => { priority = String(v) as CardPriority; onPriorityChange() }"
            >
              <SelectTrigger id="detail-priority" data-detail-priority class="h-9 w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem v-for="p in CARD_PRIORITIES" :key="p" :value="p">{{ p }}</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div class="flex flex-col gap-1">
            <Label for="detail-assignee">Assignee</Label>
            <Select v-model="assigneeSelectValue">
              <SelectTrigger id="detail-assignee" data-detail-assignee class="h-9 w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem :value="UNASSIGNED">Unassigned</SelectItem>
                <SelectItem v-for="a in assignees" :key="`${a.kind}:${a.id}`" :value="`${a.kind}:${a.id}`">
                  {{ a.displayName }} ({{ a.kind }})
                </SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div v-if="column === 'Blocked'" class="flex flex-col gap-1 sm:col-span-3">
            <Label for="detail-blocked-reason">Blocked reason</Label>
            <div class="flex gap-2">
              <Input id="detail-blocked-reason" v-model="blockedReason" placeholder="Why is this card blocked?" />
              <Button type="button" variant="outline" size="sm" :disabled="busy" @click="onMoveColumn">Update</Button>
            </div>
          </div>
        </div>

        <div class="flex min-w-0 flex-col gap-2">
          <Label for="detail-title">Title</Label>
          <Input id="detail-title" v-model="title" maxlength="200" />
          <Label for="detail-desc">Description</Label>
          <Textarea id="detail-desc" v-model="description" rows="3" class="max-h-56 resize-y" />
          <Label for="detail-labels">Labels (comma-separated)</Label>
          <Input id="detail-labels" v-model="labelsText" />
          <div class="flex justify-end">
            <Button type="button" size="sm" data-save-card-details :disabled="busy || !title.trim()" @click="saveDetails">
              Save details
            </Button>
          </div>
        </div>

        <section class="flex flex-col gap-2 border-t pt-3">
          <h3 class="text-sm font-semibold">Acceptance criteria</h3>
          <ul class="flex flex-col gap-1.5">
            <li v-for="(item, index) in criteria" :key="item.id ?? index" class="flex min-w-0 items-center gap-2 rounded-lg border px-2.5 py-1.5 text-sm">
              <Checkbox
                :model-value="item.checked"
                :aria-label="`Toggle criterion: ${item.text}`"
                data-criterion-checkbox
                class="size-4 shrink-0"
                @update:model-value="() => toggleCriterion(index)"
              />
              <span :class="item.checked ? 'min-w-0 flex-1 break-words line-through text-muted-foreground' : 'min-w-0 flex-1 break-words'">{{ item.text }}</span>
              <Button
                type="button"
                variant="ghost"
                size="icon"
                class="size-6 pointer-coarse:min-h-11 pointer-coarse:min-w-11"
                aria-label="Remove criterion"
                @click="removeCriterion(index)"
              >
                <Trash2 class="size-3.5" />
              </Button>
            </li>
          </ul>
          <form class="flex gap-2" @submit.prevent="addCriterion">
            <Input v-model="newCriterionText" placeholder="Add acceptance criterion..." />
            <Button type="submit" variant="outline" size="sm" :disabled="busy || !newCriterionText.trim()">
              <Plus class="mr-1 size-3.5" />
              Add
            </Button>
          </form>
        </section>

        <section class="flex flex-col gap-3 border-t pt-3">
          <div class="flex items-center gap-2">
            <Button
              type="button"
              size="sm"
              :variant="activeTab === 'comments' ? 'secondary' : 'ghost'"
              @click="activeTab = 'comments'"
            >
              Comments ({{ card.comments.length }})
            </Button>
            <Button
              type="button"
              size="sm"
              data-audit-tab
              :variant="activeTab === 'audit' ? 'secondary' : 'ghost'"
              @click="activeTab = 'audit'"
            >
              Audit trail ({{ card.auditTrail.length }})
            </Button>
          </div>

          <div v-if="activeTab === 'comments'" class="flex min-w-0 flex-col gap-2.5">
            <div v-for="c in card.comments" :key="c.id" class="min-w-0 rounded-xl border bg-card p-3 text-sm">
              <div class="mb-1 flex items-center justify-between gap-2 text-xs text-muted-foreground">
                <span class="font-semibold text-foreground">{{ c.authorName }} ({{ c.authorKind }})</span>
                <time>{{ new Date(c.createdAt).toLocaleString() }}</time>
              </div>
              <p class="whitespace-pre-wrap break-words">{{ c.body }}</p>
            </div>
            <p v-if="!card.comments.length" class="text-xs text-muted-foreground">No comments yet.</p>

            <form class="flex min-w-0 flex-col gap-2" @submit.prevent="submitComment">
              <Textarea v-model="commentBody" data-comment-input rows="2" class="max-h-40 resize-y" placeholder="Add a comment, review note, or QA result..." />
              <div class="flex items-center justify-between gap-2">
                <label
                  v-if="card.column !== 'Done' && card.assignee?.kind === 'Agent'"
                  :for="`${uid}-comment-notify`"
                  class="flex cursor-pointer items-center gap-2 text-xs text-muted-foreground"
                >
                  <Checkbox
                    :id="`${uid}-comment-notify`"
                    :model-value="notifyAssignee"
                    data-comment-notify
                    class="size-4"
                    @update:model-value="(v) => { notifyAssignee = v === true }"
                  />
                  Notify assignee ({{ card.assignee.displayName }})
                </label>
                <span v-else />
                <Button type="submit" size="sm" data-comment-submit :disabled="busy || !commentBody.trim()">Post comment</Button>
              </div>
            </form>
          </div>

          <div v-else class="flex min-w-0 flex-col gap-1.5" data-audit-list>
            <div v-for="entry in reversedAuditTrail" :key="entry.id" class="flex min-w-0 items-baseline justify-between gap-3 rounded-lg border px-3 py-2 text-xs">
              <span class="min-w-0 break-words">
                <span class="font-semibold">{{ entry.actorName }}</span>
                <span class="text-muted-foreground"> · {{ entry.summary }}</span>
              </span>
              <time class="shrink-0 text-muted-foreground tabular-nums">{{ new Date(entry.at).toLocaleString() }}</time>
            </div>
          </div>
        </section>
      </div>

      <DialogFooter class="flex items-center justify-between border-t pt-3 sm:justify-between">
        <Button type="button" variant="destructive" size="sm" data-delete-card :disabled="busy" @click="confirmingDeleteCard = true">
          Delete card
        </Button>
        <Button type="button" variant="outline" @click="emit('close')">Close</Button>
      </DialogFooter>

      <ConfirmDialog
        :open="confirmingDeleteCard"
        :title="`Delete #${card.number} ${card.title}?`"
        description="This permanently deletes the card and its comments and audit trail."
        confirm-label="Delete card"
        confirming-label="Deleting…"
        confirm-test-id="confirm-delete-card"
        :busy="busy"
        @update:open="(open) => { if (!open) confirmingDeleteCard = false }"
        @confirm="emit('delete', card.id)"
      />
    </DialogContent>
  </Dialog>
</template>
