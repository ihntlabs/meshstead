<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { ChevronDown } from '@lucide/vue'
import { computed, ref, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import { deleteThread, threadDownloadUrl, threadLoss } from '@/features/chat/api'
import DeleteDialog from '@/features/chat/components/DeleteDialog.vue'
import { useChat } from '@/features/chat/store'
import type { PersonSummary, Room } from '@/features/chat/types'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { listAdminRoomThreads } from '../api'

/**
 * One room's open chats for an admin, who may not be in the room: when each started, who started it and how many messages it
 * holds. There is no title, because the server sends none; an admin picks a chat to delete without reading it. Read only once
 * the list is opened.
 */
const props = defineProps<{ room: Room; people: PersonSummary[] }>()
const chat = useChat()
const queryClient = useQueryClient()

const open = ref(false)
/** The list this room's toggle shows and hides, and each row's own line, which its Delete button reads out. */
const listId = useId()
const lineId = (chatId: string) => `${listId}-line-${chatId}`
const threads = useQuery({
  queryKey: computed(() => keys.lifecycle.adminThreads(props.room.id)),
  queryFn: () => listAdminRoomThreads(props.room.id),
  enabled: open,
})

const day = new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'long', year: 'numeric' })
const starter = (id: string | null) => (id ? (props.people.find((p) => p.id === id)?.displayName ?? 'Someone') : 'Someone')
const line = (t: { startedAt: string; startedBy: string | null; messages: number }) =>
  `Started ${day.format(new Date(t.startedAt))} by ${starter(t.startedBy)}, ${t.messages} ${t.messages === 1 ? 'message' : 'messages'}`

// The chat whose delete is being asked about. What deleting it would lose is read only while the question is open; a 404 is the
// server declining to count for an admin who is not in the room, which is no counts (null) and not a failed read.
const deleting = ref<string | null>(null)
const loss = useQuery({
  queryKey: computed(() => keys.lifecycle.adminThreadLoss(deleting.value ?? '')),
  queryFn: async () => {
    try {
      return await threadLoss(deleting.value!)
    } catch (e) {
      if (e instanceof ApiError && e.status === 404) return null
      throw e
    }
  },
  enabled: computed(() => deleting.value !== null),
})
watch(
  () => loss.isError.value,
  (failed) => {
    if (failed) toast.error("What deleting this chat removes couldn't be read.")
  },
)
const countsWithheld = computed(() => loss.isSuccess.value && loss.data.value === null)

const remove = useMutation({
  mutationFn: (threadId: string) => {
    // Before the request: the hub may announce the delete before the reply, and the page must know it was asked for.
    chat.beginSelfDelete('thread', threadId)
    return deleteThread(threadId)
  },
  onSuccess: (_result, threadId) => {
    // Gone to everyone at once; if this admin had it open, the store closes it as their own doing (no second toast).
    void chat.onThreadDeleted({ roomId: props.room.id, threadId })
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.root() })
    deleting.value = null
    toast.success('Chat deleted.')
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The chat was not deleted.'),
  onSettled: (_result, _error, threadId) => chat.endSelfDelete('thread', threadId),
})
</script>

<template>
  <div class="flex flex-col gap-2">
    <button
      type="button"
      class="flex min-h-11 items-center gap-2 self-start rounded-xl px-3 text-left text-sm font-semibold text-muted-foreground hover:bg-muted/60"
      :aria-expanded="open"
      :aria-controls="listId"
      @click="open = !open"
    >
      <ChevronDown class="size-4 transition-transform" :class="open ? '' : '-rotate-90'" aria-hidden="true" />
      Chats
    </button>
    <div :id="listId">
      <template v-if="open">
        <p v-if="threads.isError.value" data-chats-error role="alert" class="text-sm text-destructive">
          {{ threads.error.value instanceof ApiError ? threads.error.value.message : 'The chats could not be read.' }}
        </p>
        <p v-else-if="threads.isPending.value" class="text-sm text-muted-foreground">Reading the chats…</p>
        <p v-else-if="!threads.data.value?.length" data-no-chats class="text-sm text-muted-foreground">No chats yet.</p>
        <ul v-else class="flex flex-col gap-2">
          <li v-for="t in threads.data.value" :key="t.id" :data-chat="t.id" class="flex flex-wrap items-center justify-between gap-2 rounded-xl border bg-card px-3.5 py-2">
            <span :id="lineId(t.id)" data-chat-line class="min-w-0 break-words text-sm font-semibold">{{ line(t) }}</span>
            <Button type="button" variant="outline" size="sm" :aria-describedby="lineId(t.id)" @click="deleting = t.id">Delete this chat</Button>
          </li>
        </ul>
      </template>
    </div>
    <DeleteDialog
      v-if="deleting"
      kind="chat"
      name="this chat"
      :loss="loss.data.value ?? null"
      :loss-error="loss.isError.value"
      :counts-withheld="countsWithheld"
      :download-url="(workspace) => threadDownloadUrl(deleting!, workspace)"
      :busy="remove.isPending.value"
      @confirm="remove.mutate(deleting!)"
      @cancel="deleting = null"
    />
  </div>
</template>
