<script setup lang="ts">
import { computed, ref } from 'vue'
import { renderMarkdown } from '@/shared/lib/markdown'
import { shortWhen } from '@/shared/lib/time'
import { cn } from '@/shared/lib/utils'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import type { ChatMessage } from '../types'
import ImageViewer from './ImageViewer.vue'

/** `mine`: written by the person reading, so it sits on the right. Presentation only. */
const props = defineProps<{ message: ChatMessage; mine?: boolean }>()
/** Remote images the reader tapped to load; every other one stays a card (see renderMarkdown). */
const loadedImages = ref<ReadonlySet<string>>(new Set())
const html = computed(() => renderMarkdown(props.message.text, loadedImages.value))
const viewing = ref<{ src: string; alt: string } | null>(null)
const viewerOpen = ref(false)

/** The rendered markdown is plain HTML, so its image buttons are handled here by delegation. */
function onProseClick(e: MouseEvent) {
  const target = e.target as HTMLElement | null
  const load = target?.closest<HTMLElement>('[data-load-image]')
  if (load?.dataset.src) {
    loadedImages.value = new Set(loadedImages.value).add(load.dataset.src)
    return
  }
  const view = target?.closest<HTMLElement>('[data-view-image]')
  if (view?.dataset.src) {
    viewing.value = { src: view.dataset.src, alt: view.dataset.alt ?? '' }
    viewerOpen.value = true
  }
}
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
        @click="onProseClick"
        v-html="html"
      />
      <ImageViewer v-if="viewing" v-model:open="viewerOpen" :src="viewing.src" :alt="viewing.alt" />
    </div>
  </article>
</template>
