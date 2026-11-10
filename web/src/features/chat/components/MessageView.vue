<script setup lang="ts">
import { computed } from 'vue'
import { renderMarkdown } from '@/shared/lib/markdown'
import { shortWhen } from '@/shared/lib/time'
import { cn } from '@/shared/lib/utils'
import type { ChatMessage } from '../types'

const props = defineProps<{ message: ChatMessage }>()
const html = computed(() => renderMarkdown(props.message.text))
const isAgent = computed(() => props.message.authorKind === 'Agent')
</script>

<template>
  <article class="flex flex-col gap-1.5" :aria-label="`${message.authorName} said`">
    <header class="flex items-baseline gap-2 text-sm">
      <span class="font-semibold text-foreground">{{ message.authorName }}</span>
      <time class="text-xs text-muted-foreground" :datetime="message.at">{{ shortWhen(message.at) }}</time>
    </header>
    <!-- Sanitized: markdown-it with html:false, then DOMPurify. -->
    <div
      :class="cn('message-prose', isAgent && 'rounded-2xl bg-accent px-4 py-3 text-accent-foreground')"
      v-html="html"
    />
  </article>
</template>
