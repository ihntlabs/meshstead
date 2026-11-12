<script setup lang="ts">
import { Plus } from '@lucide/vue'
import { plainTitle } from '@/shared/lib/plainTitle'
import { shortWhen } from '@/shared/lib/time'
import { cn } from '@/shared/lib/utils'
import { Button } from '@/shared/ui/button'
import { useChat } from '../store'

const emit = defineEmits<{ openThread: [threadId: string]; newThread: [] }>()
const chat = useChat()
</script>

<template>
  <div class="flex flex-col gap-3">
    <Button variant="outline" class="justify-start bg-card" @click="emit('newThread')">
      <Plus data-icon="inline-start" />
      New conversation
    </Button>
    <ul class="flex flex-col gap-1" aria-label="Conversations">
      <li v-for="thread in chat.threads" :key="thread.id">
        <button
          :class="cn(
            'flex min-h-12 w-full flex-col items-start gap-0.5 rounded-xl px-3 py-2.5 text-left transition-colors',
            thread.id === chat.currentThreadId ? 'bg-card shadow-[inset_3px_0_0_var(--primary),var(--shadow-soft)]' : 'hover:bg-card/70',
          )"
          :aria-current="thread.id === chat.currentThreadId ? 'page' : undefined"
          @click="emit('openThread', thread.id)"
        >
          <span class="line-clamp-2 text-[0.95rem] font-semibold text-foreground">{{ plainTitle(thread.title) }}</span>
          <time class="text-xs text-muted-foreground" :datetime="thread.startedAt">{{ shortWhen(thread.startedAt) }}</time>
        </button>
      </li>
    </ul>
    <p v-if="!chat.threads.length" class="px-3 text-sm text-muted-foreground">No conversations here yet. Start one below or with the button above.</p>
  </div>
</template>
