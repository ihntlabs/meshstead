<script setup lang="ts">
import { Share2 } from '@lucide/vue'
import { computed, ref } from 'vue'
import { renderMarkdown } from '@/shared/lib/markdown'
import { clockTime } from '@/shared/lib/time'
import { cn } from '@/shared/lib/utils'
import AgentTag from '@/shared/ui/AgentTag.vue'
import { Button } from '@/shared/ui/button'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import type { ChatMessage } from '../types'
import ImageViewer from './ImageViewer.vue'

/**
 * `mine`: written by the person reading, so it sits on the right.
 * `grouped`: it carries on the run above (same author, moments later), so it shows no name or avatar.
 * Presentation only.
 */
const props = defineProps<{ message: ChatMessage; mine?: boolean; grouped?: boolean; canShare?: boolean }>()
const emit = defineEmits<{ share: [messageId: string] }>()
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
/** A scheduled job's message: named by a chip, with no avatar, since no person or agent wrote it. */
const isJob = computed(() => props.message.authorKind === 'Job')
/** The time alone: the day is on the line above the run (see groupTimeline). */
const when = computed(() => clockTime(props.message.at))
</script>

<template>
  <article :class="cn('group/message flex gap-2.5', mine && 'flex-row-reverse')" :aria-label="`${message.authorName} said`" :data-grouped="grouped ? '' : undefined">
    <template v-if="!mine">
      <SpeakerAvatar v-if="!grouped && !isJob" :name="message.authorName" :agent="isAgent" class="mt-0.5 max-sm:hidden" />
      <!-- A run keeps its column: later messages line up under the first one's bubble. -->
      <span v-else class="w-9 shrink-0 max-sm:hidden" aria-hidden="true" />
    </template>
    <div :class="cn('flex min-w-0 flex-col gap-1', mine ? 'max-w-[88%] items-end' : 'flex-1 items-start gap-1.5 sm:gap-1')">
      <header v-if="!grouped" :class="cn('flex items-center gap-2 px-1 text-sm', mine && 'flex-row-reverse')">
        <template v-if="!mine && isJob">
          <span data-scheduled class="rounded-pill border px-2 text-xs leading-5 font-semibold text-muted-foreground">{{ message.authorName }}</span>
        </template>
        <template v-else-if="!mine">
          <SpeakerAvatar :name="message.authorName" :agent="isAgent" size="sm" class="sm:hidden" />
          <span class="font-semibold text-foreground">{{ message.authorName }}</span>
          <AgentTag v-if="isAgent" />
        </template>
        <span v-else class="sr-only">{{ message.authorName }}</span>
        <time class="text-xs text-muted-foreground tabular-nums" :datetime="message.at">{{ when }}</time>
      </header>
      <time v-else class="sr-only" :datetime="message.at">{{ when }}</time>
      <!-- Sanitized: markdown-it with html:false, then DOMPurify. -->
      <div
        :class="cn(
          'message-prose w-fit max-w-full rounded-2xl px-4 py-2.5',
          isAgent && 'bg-bubble-agent text-bubble-agent-foreground',
          !isAgent && mine && 'bg-bubble-mine text-bubble-mine-foreground',
          !isAgent && !mine && 'border bg-bubble-person text-bubble-person-foreground',
          !grouped && (mine ? 'rounded-tr-md' : 'rounded-tl-md'),
        )"
        :title="grouped ? when : undefined"
        @click="onProseClick"
        v-html="html"
      />
      <p v-if="message.fallback" data-fallback class="px-1 text-xs text-muted-foreground">{{ message.fallback }}</p>
      <div v-if="canShare" class="px-1 opacity-0 transition-opacity group-hover/message:opacity-100 focus-within:opacity-100">
        <Button type="button" variant="ghost" size="sm" data-share-message class="h-6 px-2 text-xs text-muted-foreground" @click="emit('share', message.messageId)">
          <Share2 class="size-3" />
          Share to room
        </Button>
      </div>
      <ImageViewer v-if="viewing" v-model:open="viewerOpen" :src="viewing.src" :alt="viewing.alt" />
    </div>
  </article>
</template>
