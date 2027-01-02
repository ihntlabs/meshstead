<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { BellOff, GitBranch, Hash, Pin, Plus } from '@lucide/vue'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { plainTitle } from '@/shared/lib/plainTitle'
import { shortWhen } from '@/shared/lib/time'
import { cn } from '@/shared/lib/utils'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Skeleton } from '@/shared/ui/skeleton'
import { listHiddenThreads, unhideThread } from '../api'
import { useChat } from '../store'
import type { Thread } from '../types'
import { compareThreadsByActivity } from '../useChatDirectory'
import ChatMenu from './ChatMenu.vue'

/** `loading`: this room's conversations are being fetched, so the list shows its skeleton. */
const props = defineProps<{ loading?: boolean; composingNew?: boolean }>()
/** `leaveThread`: the open chat was hidden, so the page should come back to its room. */
const emit = defineEmits<{ openThread: [threadId: string]; openMain: []; newThread: []; leaveThread: [threadId: string] }>()
const chat = useChat()

const isShared = computed(() => chat.currentRoom?.kind === 'Shared')
const mainThread = computed(() => {
  const room = chat.currentRoom
  if (!room || room.kind !== 'Shared') return null
  return chat.threads.find((t) => t.isMain || (room.mainThreadId != null && t.id === room.mainThreadId)) ?? null
})
const sideThreads = computed(() => {
  const mainId = mainThread.value?.id ?? chat.currentRoom?.mainThreadId
  return isShared.value && mainId ? chat.threads.filter((t) => t.id !== mainId) : chat.threads
})
const pinnedSideThreads = computed(() =>
  sideThreads.value
    .filter((t) => Boolean(t.pinnedAt))
    .toSorted((a, b) => Date.parse(a.pinnedAt!) - Date.parse(b.pinnedAt!) || compareThreadsByActivity(a, b)),
)
const unpinnedSideThreads = computed(() => sideThreads.value.filter((t) => !t.pinnedAt))
const threadGroups = computed(() => {
  if (pinnedSideThreads.value.length === 0) {
    return [{ key: 'all', heading: null as string | null, pinnedIcon: false, ariaLabel: 'Threads', threads: unpinnedSideThreads.value }]
  }
  return [
    { key: 'pinned', heading: 'Pinned' as string | null, pinnedIcon: true, ariaLabel: 'Pinned threads', threads: pinnedSideThreads.value },
    ...(unpinnedSideThreads.value.length
      ? [{ key: 'recent', heading: 'Recent' as string | null, pinnedIcon: false, ariaLabel: 'Threads', threads: unpinnedSideThreads.value }]
      : []),
  ]
})
const isMainActive = computed(() =>
  isShared.value && !props.composingNew && (chat.currentThreadId === null || (mainThread.value != null && chat.currentThreadId === mainThread.value.id)),
)

/** Agents listening in a conversation right now: the open one from the live store, the rest from when the list was read. */
function listeners(thread: Thread): string {
  const list = thread.id === chat.currentThreadId ? chat.listening : (thread.listening ?? []).filter((l) => Date.parse(l.expiresAt) > Date.now())
  return list.map((l) => chat.agentName(l.agent)).join(', ')
}
const answering = (thread: Thread) => chat.answering && thread.id === chat.currentThreadId

const queryClient = useQueryClient()
/** `Hidden` lists the chats this person has hidden from their own list, each with a way to bring it back. */
const showHidden = ref(false)
watch(() => chat.currentRoomId, () => { showHidden.value = false })
const hiddenQuery = useQuery({
  queryKey: computed(() => keys.lifecycle.hiddenThreads(chat.currentRoomId ?? '')),
  queryFn: () => listHiddenThreads(chat.currentRoomId!),
  enabled: computed(() => showHidden.value && chat.currentRoomId !== null),
})
const hidden = computed(() => hiddenQuery.data.value ?? [])

const unhide = useMutation({
  mutationFn: (thread: Thread) => unhideThread(thread.id),
  onSuccess: async () => {
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.root() })
    // Through the store, which keeps the list to the room still open and remembers who is listening. The chat is back
    // by now: a list that can't be re-read is its own, separate notice, not "not unhidden".
    if (!(await chat.refreshListening())) toast.error("The chat was unhidden, but your list of conversations couldn't be refreshed.")
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The chat was not unhidden.'),
})
</script>

<template>
  <div class="flex flex-col gap-3">
    <Button
      :variant="composingNew ? 'secondary' : 'outline'"
      class="justify-start bg-card"
      :aria-current="composingNew ? 'page' : undefined"
      data-new-thread-btn
      @click="emit('newThread')"
    >
      <Plus data-icon="inline-start" />
      New thread
    </Button>
    <div class="flex gap-1" role="group" aria-label="Thread filter">
      <Button type="button" size="sm" :variant="showHidden ? 'ghost' : 'secondary'" :aria-pressed="!showHidden" @click="showHidden = false">Threads</Button>
      <Button type="button" size="sm" :variant="showHidden ? 'secondary' : 'ghost'" :aria-pressed="showHidden" @click="showHidden = true">Hidden</Button>
    </div>
    <div v-if="loading && !chat.threads.length" class="flex flex-col gap-1" aria-busy="true" aria-label="Loading threads">
      <div v-for="n in 4" :key="n" class="flex flex-col gap-2 px-3 py-2.5">
        <Skeleton class="h-4" :style="{ width: `${92 - n * 12}%` }" />
        <Skeleton class="h-3 w-16" />
      </div>
    </div>
    <template v-else-if="showHidden">
      <ul class="flex flex-col gap-1" aria-label="Hidden threads">
        <li v-for="thread in hidden" :key="thread.id" class="flex min-h-12 items-center gap-2 rounded-xl px-3 py-2.5">
          <span class="line-clamp-2 min-w-0 flex-1 text-[0.95rem] font-semibold text-foreground">{{ plainTitle(thread.title) }}</span>
          <Button type="button" size="sm" variant="outline" :disabled="unhide.isPending.value" @click="unhide.mutate(thread)">Unhide</Button>
        </li>
      </ul>
      <p v-if="hiddenQuery.isError.value" role="alert" data-hidden-error class="px-3 text-sm text-destructive">Could not load hidden threads.</p>
      <p v-else-if="hiddenQuery.isSuccess.value && !hidden.length" class="px-3 text-sm text-muted-foreground">No hidden threads.</p>
    </template>
    <template v-else>
      <button
        v-if="isShared && chat.currentRoom"
        type="button"
        data-main-channel-btn
        :class="cn(
          'flex min-h-12 w-full items-center gap-2.5 rounded-xl px-3 py-2 text-left transition-[background-color,box-shadow]',
          isMainActive ? 'bg-card shadow-[inset_3px_0_0_var(--primary),var(--shadow-soft)]' : 'hover:bg-card/70',
        )"
        :aria-current="isMainActive ? 'page' : undefined"
        @click="emit('openMain')"
      >
        <Hash class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
        <span class="min-w-0 flex-1 truncate text-[0.95rem] font-semibold text-foreground">{{ chat.currentRoom.name }}</span>
        <span v-if="mainThread?.hasUnread" class="size-2 shrink-0 rounded-full bg-primary" aria-label="Unread" data-unread-dot />
      </button>
      <div v-for="group in threadGroups" :key="group.key" class="flex flex-col gap-1">
        <div
          v-if="group.heading"
          class="flex items-center gap-1.5 px-3 pt-1 text-[0.75rem] font-semibold text-muted-foreground"
          :data-thread-group-heading="group.key"
        >
          <Pin v-if="group.pinnedIcon" class="size-3 shrink-0" aria-hidden="true" />
          <span>{{ group.heading }}</span>
        </div>
        <ul class="flex flex-col gap-1" :aria-label="group.ariaLabel">
          <li v-for="thread in group.threads" :key="thread.id" class="relative">
            <button
              :class="cn(
                'flex min-h-12 w-full flex-col items-start gap-0.5 rounded-xl py-2.5 pr-12 pl-3 text-left transition-[background-color,box-shadow]',
                thread.id === chat.currentThreadId ? 'bg-card shadow-[inset_3px_0_0_var(--primary),var(--shadow-soft)]' : 'hover:bg-card/70',
              )"
              :aria-current="thread.id === chat.currentThreadId ? 'page' : undefined"
              @click="emit('openThread', thread.id)"
            >
              <span class="flex w-full items-center gap-1.5">
                <span v-if="thread.hasUnread" class="size-2 shrink-0 rounded-full bg-primary" aria-label="Unread" data-unread-dot />
                <GitBranch v-if="thread.branchedFromThreadId && !thread.isMain" class="size-3.5 shrink-0 text-muted-foreground" aria-label="Branched thread" data-thread-branched-icon />
                <span class="line-clamp-2 min-w-0 flex-1 text-[0.95rem] font-semibold text-foreground">{{ plainTitle(thread.title) }}</span>
                <BellOff v-if="chat.isMuted(thread)" class="size-3.5 shrink-0 text-muted-foreground" aria-label="Muted" data-muted-icon />
              </span>
              <span class="flex w-full items-center gap-2 text-xs text-muted-foreground">
                <time class="tabular-nums" :datetime="thread.lastMessageAt ?? thread.startedAt">{{ shortWhen(thread.lastMessageAt ?? thread.startedAt) }}</time>
                <span v-if="answering(thread)" class="flex min-w-0 items-center gap-1.5"><i class="ember-inline" aria-hidden="true" /><span class="truncate">responding</span></span>
                <span v-else-if="listeners(thread)" class="flex min-w-0 items-center gap-1.5"><i class="size-1.5 shrink-0 rounded-full bg-primary" aria-hidden="true" /><span class="truncate">{{ listeners(thread) }} active</span></span>
              </span>
            </button>
            <div class="absolute top-1.5 right-1.5"><ChatMenu :thread="thread" @hidden="(id) => { if (id === chat.currentThreadId) emit('leaveThread', id) }" /></div>
          </li>
        </ul>
      </div>
      <p v-if="!isShared && !chat.threads.length" class="px-3 text-sm text-muted-foreground">No threads yet.</p>
      <p v-else-if="isShared && !sideThreads.length" class="px-3 text-xs text-muted-foreground">No threads yet.</p>
    </template>
  </div>
</template>
