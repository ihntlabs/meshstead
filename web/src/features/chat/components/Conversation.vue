<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import { Skeleton } from '@/shared/ui/skeleton'
import { useChat } from '../store'
import Composer from './Composer.vue'
import ListeningChips from './ListeningChips.vue'
import ApprovalCard from './ApprovalCard.vue'
import FailedTurn from './FailedTurn.vue'
import MessageView from './MessageView.vue'
import TypingBubble from './TypingBubble.vue'

const emit = defineEmits<{ send: [text: string] }>()
const chat = useChat()
const scroller = ref<HTMLElement | null>(null)

/** Agents that can be @mentioned here: the room's agents, in group rooms only. */
const mentionable = computed(() => {
  const room = chat.currentRoom
  return room?.kind === 'Group' ? chat.agents.filter((a) => room.agents.includes(a.id)) : []
})

/** Follow the conversation only when the reader is already near the bottom. */
function nearBottom() {
  const el = scroller.value
  return !el || el.scrollHeight - el.scrollTop - el.clientHeight < 160
}

watch(
  () => [chat.timeline.length, chat.timeline.at(-1)?.kind === 'typing' ? (chat.timeline.at(-1) as { text: string }).text.length : 0, chat.currentThreadId],
  async (_, old) => {
    const threadChanged = old && old[2] !== chat.currentThreadId
    const follow = threadChanged || nearBottom()
    await nextTick()
    if (follow && scroller.value) scroller.value.scrollTo({ top: scroller.value.scrollHeight, behavior: threadChanged ? 'auto' : 'smooth' })
  },
)
</script>

<template>
  <div class="flex min-h-0 flex-1 flex-col">
    <div ref="scroller" class="min-h-0 flex-1 overflow-y-auto overscroll-contain">
      <div class="mx-auto flex w-full max-w-[44rem] flex-col gap-7 px-4 py-8 sm:px-8">
        <template v-if="chat.loadingThread">
          <div v-for="n in 3" :key="n" class="flex flex-col gap-2">
            <Skeleton class="h-4 w-24" />
            <Skeleton class="h-16 w-full" />
          </div>
        </template>
        <template v-else>
          <p v-if="!chat.timeline.length" class="font-serif text-lg text-muted-foreground">
            {{ chat.currentThreadId ? 'Nothing here yet. Say hello.' : 'Start a new conversation below.' }}
          </p>
          <template v-for="item in chat.timeline" :key="item.key">
            <MessageView v-if="item.kind === 'message'" :message="item.message" />
            <ApprovalCard
              v-else-if="item.kind === 'approval'"
              :approval="item.approval"
              :agent-name="chat.agentName(item.approval.agent)"
              :busy="chat.isPending(item.approval)"
              @grant="chat.approve(item.approval)"
              @deny="chat.deny(item.approval)"
            />
            <TypingBubble v-else-if="item.kind === 'typing'" :agent-name="item.agentName" :text="item.text" :tool="item.tool" />
            <FailedTurn v-else-if="item.kind === 'failed'" :message="item.message" :detail="item.detail" />
          </template>
        </template>
      </div>
    </div>
    <div class="border-t bg-background/95 backdrop-blur supports-[backdrop-filter]:bg-background/80">
      <div class="mx-auto w-full max-w-[44rem] px-4 pt-3 pb-[max(0.75rem,env(safe-area-inset-bottom))] sm:px-8">
        <ListeningChips class="mb-2" />
        <Composer
          :agents="mentionable"
          :disabled="chat.composerDisabled"
          :busy="chat.sending"
          :placeholder="chat.currentRoom ? `Message ${chat.currentRoom.name}` : undefined"
          @send="(text) => emit('send', text)"
        />
      </div>
    </div>
  </div>
</template>
