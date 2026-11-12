<script setup lang="ts">
import { computed } from 'vue'
import { renderMarkdown } from '@/shared/lib/markdown'
import { shortWhen } from '@/shared/lib/time'
import { cn } from '@/shared/lib/utils'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import type { ChatMessage } from '../types'

/** `mine`: written by the person reading, so it sits on the right. Presentation only. */
const props = defineProps<{ message: ChatMessage; mine?: boolean }>()
const html = computed(() => renderMarkdown(props.message.text))
const isAgent = computed(() => props.message.authorKind === 'Agent')
</script>

<template>
  <article :class="cn('flex gap-2.5', mine && 'flex-row-reverse')" :aria-label="`${message.authorName} said`">
    <SpeakerAvatar v-if="!mine" :name="message.authorName" :agent="isAgent" class="mt-0.5 max-sm:hidden" />
    <div :class="cn('flex min-w-0 flex-col gap-1', mine ? 'max-w-[88%] items-end' : 'flex-1 items-start gap-1.5 sm:gap-1')">
      <header :class="cn('flex items-baseline gap-2 px-1 text-sm', mine && 'flex-row-reverse')">
        <SpeakerAvatar v-if="!mine" :name="message.authorName" :agent="isAgent" size="sm" class="self-center sm:hidden" />
        <span class="font-semibold text-foreground">{{ message.authorName }}</span>
        <time class="text-xs text-muted-foreground" :datetime="message.at">{{ shortWhen(message.at) }}</time>
      </header>
      <!-- Sanitized: markdown-it with html:false, then DOMPurify. -->
      <div
        :class="cn(
          'message-prose w-fit max-w-full rounded-2xl px-4 py-2.5',
          isAgent && 'rounded-tl-md bg-bubble-agent text-bubble-agent-foreground',
          !isAgent && mine && 'rounded-tr-md bg-bubble-mine text-bubble-mine-foreground',
          !isAgent && !mine && 'rounded-tl-md border bg-bubble-person text-bubble-person-foreground',
        )"
        v-html="html"
      />
    </div>
  </article>
</template>
