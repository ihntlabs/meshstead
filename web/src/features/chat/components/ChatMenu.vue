<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { Ellipsis } from '@lucide/vue'
import { computed, ref, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { plainTitle } from '@/shared/lib/plainTitle'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuSeparator, DropdownMenuSub, DropdownMenuSubContent, DropdownMenuSubTrigger, DropdownMenuTrigger } from '@/shared/ui/dropdown-menu'
import { Input } from '@/shared/ui/input'
import { continueThread, deleteThread, hideThread, renameThread, setRecording, setThreadMute, setThreadYolo, threadDownloadUrl, threadLoss } from '../api'
import { useChat } from '../store'
import type { NotificationLevel, Thread } from '../types'
import DeleteDialog from './DeleteDialog.vue'
import RoomRetentionDialog from './RoomRetentionDialog.vue'
import YoloConfirmDialog from './YoloConfirmDialog.vue'

/** The actions on one chat in the list: anyone in the room can hide a chat from their own list; whoever may delete it deletes it for everyone. */
const props = defineProps<{ thread: Thread; wide?: boolean }>()
/** This chat was hidden from the person's own list. */
const emit = defineEmits<{ hidden: [threadId: string] }>()
const chat = useChat()
const session = useSession()
const queryClient = useQueryClient()

const confirming = ref(false)
const confirmingYolo = ref(false)
const retentionOpen = ref(false)
const renaming = ref(false)
const canEditRetention = computed(() => {
  const room = chat.currentRoom
  if (!room || room.archivedAt !== null || room.kind !== 'Private') return false
  const me = session.me?.personId ?? null
  return me !== null && room.people.includes(me)
})
const pinning = shallowRef(false)
const titleInput = ref('')
const clearWorkspace = ref(false)

async function togglePin() {
  if (pinning.value) return
  pinning.value = true
  const next = !props.thread.pinnedAt
  try {
    await chat.setThreadPinned(props.thread.id, next)
    toast.success(next ? 'Thread pinned.' : 'Thread unpinned.')
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : next ? 'Could not pin thread.' : 'Could not unpin thread.')
  } finally {
    pinning.value = false
  }
}

watch(renaming, (open) => {
  if (open) titleInput.value = plainTitle(props.thread.title)
})

const rename = useMutation({
  mutationFn: () => renameThread(props.thread.id, titleInput.value.trim()),
  onSuccess: () => {
    chat.setThreadTitle(props.thread.id, titleInput.value.trim())
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.root() })
    renaming.value = false
    toast.success('Thread renamed.')
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not rename thread.'),
})

const continueInNew = useMutation({
  mutationFn: async () => {
    const originRoomId = chat.currentRoomId
    const originThreadId = chat.currentThreadId
    const res = await continueThread(props.thread.id)
    return { res, originRoomId, originThreadId }
  },
  onSuccess: async ({ res, originRoomId, originThreadId }) => {
    if (chat.currentRoomId === originRoomId) {
      await chat.refreshListening()
      if (chat.currentRoomId === originRoomId && chat.currentThreadId === originThreadId) {
        await chat.selectThread(res.threadId)
      }
    }
    toast.success(res.carriedSummary ? 'Continued in a fresh thread with summary.' : 'Continued in a fresh thread.')
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not continue thread.'),
})
/** Only a chat in a private room runs in a workspace that is the chat's own to clear. */
const canClearWorkspace = computed(() => chat.currentRoom?.kind === 'Private')

// What deleting would lose is asked only once the question is open, and again when the workspace box is ticked. There is
// no placeholder: the answer to the unticked question says nothing about the workspace, so until the ticked one arrives
// the dialog has no counts and (for a chat) holds Delete.
const loss = useQuery({
  queryKey: computed(() => keys.lifecycle.threadLoss(props.thread.id, clearWorkspace.value)),
  queryFn: () => threadLoss(props.thread.id, clearWorkspace.value),
  enabled: confirming,
})
watch(
  () => loss.isError.value,
  (failed) => {
    if (failed) toast.error('Could not load deletion summary.')
  },
)

function close() {
  confirming.value = false
  clearWorkspace.value = false
}

const remove = useMutation({
  mutationFn: (withWorkspace: boolean) => {
    // Before the request: the hub may announce the delete before the reply, and the page must know it was asked for.
    chat.beginSelfDelete('thread', props.thread.id)
    return deleteThread(props.thread.id, withWorkspace)
  },
  onSuccess: () => {
    // Gone to everyone at once: leave it now rather than when the erase finishes (the hub's later event finds nothing to do).
    void chat.onThreadDeleted({ roomId: chat.currentRoomId ?? '', threadId: props.thread.id })
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.root() })
    close()
    toast.success('Thread deleted.')
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not delete thread.'),
  onSettled: () => chat.endSelfDelete('thread', props.thread.id),
})

const hide = useMutation({
  mutationFn: () => hideThread(props.thread.id),
  onSuccess: () => {
    chat.removeThread(props.thread.id)
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.root() })
    emit('hidden', props.thread.id)
    toast.success('Thread hidden.')
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not hide thread.'),
})

const record = useMutation({
  mutationFn: (offRecord: boolean) => setRecording(props.thread.id, offRecord),
  onSuccess: (_, offRecord) => chat.setThreadOffRecord(props.thread.id, offRecord),
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not update recording setting.'),
})

const myYolo = computed(() =>
  (props.thread.yolo ?? []).some((y) => y.personId === session.me?.personId && Date.parse(y.until) > chat.now),
)
const roomAllowsYolo = computed(() => !(chat.currentRoom?.kind === 'Shared' && chat.currentRoom.allowMemberYolo === false))
const yolo = useMutation({
  mutationFn: (input: { enabled: boolean; durationMinutes?: number }) => setThreadYolo(props.thread.id, input.enabled, input.durationMinutes),
  onSuccess: (res) => {
    if (session.me?.personId) chat.setThreadYoloState(props.thread.id, session.me.personId, res.active, res.until)
    confirmingYolo.value = false
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not update auto-approve.'),
})

const notificationLabel = computed(() => {
  if (chat.isMuted(props.thread)) return 'Muted'
  if (props.thread.notificationLevel === 'MentionsOnly') return 'Mentions only'
  return 'All'
})

const mute = useMutation({
  mutationFn: (input: { level: NotificationLevel; durationMinutes?: number | null }) => setThreadMute(props.thread.id, input),
  onSuccess: (_, input) => {
    const mutedUntil =
      input.level === 'Muted' && input.durationMinutes
        ? new Date(Date.now() + input.durationMinutes * 60_000).toISOString()
        : null
    chat.setThreadMuteState(props.thread.id, input.level, mutedUntil)
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Notification setting could not be updated.'),
})
</script>

<template>
  <DropdownMenu :modal="false">
    <DropdownMenuTrigger as-child>
      <Button type="button" variant="ghost" size="icon-sm" :aria-label="`Actions for ${plainTitle(thread.title)}`">
        <Ellipsis />
      </Button>
    </DropdownMenuTrigger>
    <DropdownMenuContent align="end" class="w-auto">
      <DropdownMenuItem
        v-if="!thread.isMain && (!chat.currentRoom?.archivedAt || Boolean(thread.pinnedAt))"
        class="pointer-coarse:min-h-11"
        :disabled="pinning"
        @select="togglePin"
      >{{ thread.pinnedAt ? 'Unpin thread' : 'Pin thread' }}</DropdownMenuItem>
      <DropdownMenuItem :disabled="hide.isPending.value" @select="hide.mutate()">Hide thread</DropdownMenuItem>
      <DropdownMenuItem
        v-if="!chat.currentRoom?.archivedAt && !thread.isMain"
        @select="renaming = true"
      >Rename thread</DropdownMenuItem>
      <DropdownMenuItem
        v-if="!chat.currentRoom?.archivedAt && !thread.isMain"
        data-continue-thread
        :disabled="continueInNew.isPending.value"
        @select="continueInNew.mutate()"
      >Continue in new thread</DropdownMenuItem>
      <DropdownMenuItem
        v-if="!chat.currentRoom?.archivedAt"
        :disabled="record.isPending.value"
        @select="record.mutate(!thread.offRecord)"
      >{{ thread.offRecord ? 'Resume memory' : 'Off the record' }}</DropdownMenuItem>
      <DropdownMenuItem
        v-if="!chat.currentRoom?.archivedAt && (myYolo || roomAllowsYolo)"
        :disabled="yolo.isPending.value"
        @select="myYolo ? yolo.mutate({ enabled: false }) : (confirmingYolo = true)"
      >{{ myYolo ? 'Disable auto-approve' : 'Enable auto-approve' }}</DropdownMenuItem>
      <DropdownMenuSub>
        <DropdownMenuSubTrigger :disabled="mute.isPending.value">Notifications ({{ notificationLabel }})</DropdownMenuSubTrigger>
        <DropdownMenuSubContent class="w-48">
          <DropdownMenuItem @select="mute.mutate({ level: 'All', durationMinutes: null })">All messages</DropdownMenuItem>
          <DropdownMenuItem @select="mute.mutate({ level: 'MentionsOnly', durationMinutes: null })">Mentions only</DropdownMenuItem>
          <DropdownMenuSeparator />
          <DropdownMenuItem @select="mute.mutate({ level: 'Muted', durationMinutes: 60 })">Mute for 1 hour</DropdownMenuItem>
          <DropdownMenuItem @select="mute.mutate({ level: 'Muted', durationMinutes: 480 })">Mute for 8 hours</DropdownMenuItem>
          <DropdownMenuItem @select="mute.mutate({ level: 'Muted', durationMinutes: null })">Mute until unmuted</DropdownMenuItem>
        </DropdownMenuSubContent>
      </DropdownMenuSub>
      <DropdownMenuItem
        v-if="props.wide === false && canEditRetention"
        data-chat-retention-menu-item
        @select="retentionOpen = true"
      >Chat retention…</DropdownMenuItem>
      <template v-if="thread.canDelete">
        <DropdownMenuSeparator />
        <DropdownMenuItem variant="destructive" @select="confirming = true">Delete thread</DropdownMenuItem>
      </template>
    </DropdownMenuContent>
  </DropdownMenu>
  <DeleteDialog
    v-if="confirming"
    kind="chat"
    :name="plainTitle(thread.title)"
    :loss="loss.data.value ?? null"
    :loss-error="loss.isError.value"
    :download-url="(workspace) => threadDownloadUrl(thread.id, workspace)"
    :can-clear-workspace="canClearWorkspace"
    :busy="remove.isPending.value"
    @update:clear-workspace="(v) => (clearWorkspace = v)"
    @confirm="(withWorkspace) => remove.mutate(withWorkspace)"
    @cancel="close"
  />
  <YoloConfirmDialog
    :open="confirmingYolo"
    :busy="yolo.isPending.value"
    :shared="chat.currentRoom?.kind === 'Shared'"
    @confirm="(mins) => yolo.mutate({ enabled: true, durationMinutes: mins })"
    @cancel="confirmingYolo = false"
  />
  <Dialog v-if="renaming" :open="true" @update:open="(open) => { if (!open) renaming = false }">
    <DialogContent class="sm:max-w-md" :show-close-button="false">
      <form class="grid gap-4" @submit.prevent="titleInput.trim() && rename.mutate()">
        <DialogHeader>
          <DialogTitle>Rename thread</DialogTitle>
          <DialogDescription class="sr-only">The new title is shown to everyone in the room.</DialogDescription>
        </DialogHeader>
        <label class="flex flex-col gap-1.5 text-sm font-semibold">
          Title
          <Input v-model="titleInput" type="text" maxlength="200" autocomplete="off" />
        </label>
        <DialogFooter>
          <Button type="button" variant="outline" @click="renaming = false">Cancel</Button>
          <Button type="submit" :disabled="!titleInput.trim() || rename.isPending.value">Save</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
  <RoomRetentionDialog
    v-if="chat.currentRoom && props.wide === false && canEditRetention"
    v-model:open="retentionOpen"
    :room="chat.currentRoom"
  />
</template>
