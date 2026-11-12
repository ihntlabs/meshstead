<script setup lang="ts">
import { ArrowLeft } from '@lucide/vue'
import { useMediaQuery } from '@vueuse/core'
import { computed, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import AppShell from '@/app/AppShell.vue'
import { plainTitle } from '@/shared/lib/plainTitle'
import { Button } from '@/shared/ui/button'
import { Empty, EmptyDescription, EmptyHeader, EmptyTitle } from '@/shared/ui/empty'
import Conversation from '../components/Conversation.vue'
import ThreadList from '../components/ThreadList.vue'
import { useChat } from '../store'

const route = useRoute()
const router = useRouter()
const chat = useChat()
const wide = useMediaQuery('(min-width: 1024px)')

const roomId = computed(() => (route.params.roomId as string | undefined) ?? null)
const threadId = computed(() => (route.params.threadId as string | undefined) ?? null)
const composingNew = computed(() => route.name === 'new-thread')
/** Phone layout shows one level at a time: rooms → conversations → one conversation. */
const depth = computed(() => (threadId.value || composingNew.value ? 2 : roomId.value ? 1 : 0))

watch(
  [roomId, threadId],
  async ([room, thread]) => {
    try {
      await chat.openRoom(room)
      await chat.openThread(thread)
      // On a wide screen, opening a room continues its latest conversation.
      if (room && !thread && !composingNew.value && wide.value && chat.threads.length)
        await router.replace(`/rooms/${room}/threads/${chat.threads[0]!.id}`)
    } catch {
      toast.error("That room isn't available. It may have been removed, or you're no longer in it.")
      await router.replace('/')
    }
  },
  { immediate: true },
)

async function send(text: string) {
  try {
    const id = await chat.send(text)
    if (id !== threadId.value) await router.replace(`/rooms/${roomId.value}/threads/${id}`)
  } catch (e) {
    toast.error(`Your message wasn't sent: ${e instanceof Error ? e.message : 'unknown error'}.`)
  }
}

const title = computed(() =>
  composingNew.value ? 'New conversation' : chat.currentThread ? plainTitle(chat.currentThread.title) : (chat.currentRoom?.name ?? ''),
)
</script>

<template>
  <AppShell :sidebar-only="depth === 0 && !wide" :answering="chat.answering">
    <div v-if="!roomId" class="hidden flex-1 items-center justify-center p-8 lg:flex">
      <Empty>
        <EmptyHeader>
          <EmptyTitle class="font-serif text-2xl">Pick a room</EmptyTitle>
          <EmptyDescription>Choose someone to talk with on the left. A private chat is just you and them.</EmptyDescription>
        </EmptyHeader>
      </Empty>
    </div>

    <div v-else class="flex min-h-0 flex-1">
      <!-- Conversations in this room -->
      <section
        v-if="wide || depth === 1"
        class="flex w-full flex-col border-r bg-background lg:w-72 lg:shrink-0"
        aria-label="Conversations"
      >
        <header class="flex min-h-16 items-center gap-2 px-4 pt-[max(1rem,env(safe-area-inset-top))] pb-3">
          <Button v-if="!wide" variant="ghost" size="icon" class="rounded-pill" aria-label="Back to rooms" @click="router.push('/')"><ArrowLeft /></Button>
          <h1 class="truncate font-serif text-xl font-semibold">{{ chat.currentRoom?.name }}</h1>
        </header>
        <div class="min-h-0 flex-1 overflow-y-auto px-2 pb-4">
          <ThreadList
            @open-thread="(id) => router.push(`/rooms/${roomId}/threads/${id}`)"
            @new-thread="router.push(`/rooms/${roomId}/new`)"
          />
        </div>
      </section>

      <!-- The conversation -->
      <section v-if="wide || depth === 2" class="flex min-w-0 flex-1 flex-col" aria-label="Conversation">
        <header class="flex min-h-16 items-center gap-2 border-b bg-background/90 px-3 py-2.5 backdrop-blur sm:px-6">
          <Button v-if="!wide" variant="ghost" size="icon" class="rounded-pill" aria-label="Back to conversations" @click="router.push(`/rooms/${roomId}`)"><ArrowLeft /></Button>
          <div class="flex min-w-0 flex-col">
            <h2 class="truncate font-serif text-lg leading-tight font-semibold">{{ title }}</h2>
            <p v-if="chat.currentRoom" class="truncate text-sm text-muted-foreground">
              {{ chat.currentRoom.kind === 'Private' ? `Just you and ${chat.currentRoom.name}` : chat.currentRoom.people.map(chat.personName).join(', ') }}
            </p>
          </div>
        </header>
        <Conversation @send="send" />
      </section>
    </div>
  </AppShell>
</template>
