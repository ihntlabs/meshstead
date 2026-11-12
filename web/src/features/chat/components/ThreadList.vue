<script setup lang="ts">
import { Plus } from '@lucide/vue'
import { plainTitle } from '@/shared/lib/plainTitle'
import { shortWhen } from '@/shared/lib/time'
import { cn } from '@/shared/lib/utils'
import { Button } from '@/shared/ui/button'
import { Skeleton } from '@/shared/ui/skeleton'
import { useChat } from '../store'
import type { Thread } from '../types'

/** `loading`: this room's conversations are being fetched, so the list shows its skeleton. */
defineProps<{ loading?: boolean }>()
const emit = defineEmits<{ openThread: [threadId: string]; newThread: [] }>()
const chat = useChat()

/** Agents listening in a conversation right now: the open one from the live store, the rest from when the list was read. */
function listeners(thread: Thread): string {
  const list = thread.id === chat.currentThreadId ? chat.listening : (thread.listening ?? []).filter((l) => Date.parse(l.expiresAt) > Date.now())
  return list.map((l) => chat.agentName(l.agent)).join(', ')
}
const answering = (thread: Thread) => chat.answering && thread.id === chat.currentThreadId
</script>

<template>
  <div class="flex flex-col gap-3">
    <Button variant="outline" class="justify-start bg-card" @click="emit('newThread')">
      <Plus data-icon="inline-start" />
      New conversation
    </Button>
    <div v-if="loading && !chat.threads.length" class="flex flex-col gap-1" aria-busy="true" aria-label="Loading conversations">
      <div v-for="n in 4" :key="n" class="flex flex-col gap-2 px-3 py-2.5">
        <Skeleton class="h-4" :style="{ width: `${92 - n * 12}%` }" />
        <Skeleton class="h-3 w-16" />
      </div>
    </div>
    <template v-else>
      <ul class="flex flex-col gap-1" aria-label="Conversations">
        <li v-for="thread in chat.threads" :key="thread.id">
          <button
            :class="cn(
              'flex min-h-12 w-full flex-col items-start gap-0.5 rounded-xl px-3 py-2.5 text-left transition-[background-color,box-shadow]',
              thread.id === chat.currentThreadId ? 'bg-card shadow-[inset_3px_0_0_var(--primary),var(--shadow-soft)]' : 'hover:bg-card/70',
            )"
            :aria-current="thread.id === chat.currentThreadId ? 'page' : undefined"
            @click="emit('openThread', thread.id)"
          >
            <span class="line-clamp-2 text-[0.95rem] font-semibold text-foreground">{{ plainTitle(thread.title) }}</span>
            <span class="flex w-full items-center gap-2 text-xs text-muted-foreground">
              <time class="tabular-nums" :datetime="thread.startedAt">{{ shortWhen(thread.startedAt) }}</time>
              <span v-if="answering(thread)" class="flex min-w-0 items-center gap-1.5"><i class="ember-inline" aria-hidden="true" /><span class="truncate">answering</span></span>
              <span v-else-if="listeners(thread)" class="flex min-w-0 items-center gap-1.5"><i class="size-1.5 shrink-0 rounded-full bg-primary" aria-hidden="true" /><span class="truncate">{{ listeners(thread) }} listening</span></span>
            </span>
          </button>
        </li>
      </ul>
      <p v-if="!chat.threads.length" class="px-3 text-sm text-muted-foreground">No conversations here yet. Start one below or with the button above.</p>
    </template>
  </div>
</template>
