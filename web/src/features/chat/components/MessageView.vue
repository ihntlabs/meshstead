<script setup lang="ts">
import { FileText, Music } from '@lucide/vue'
import { onLongPress, useClipboard } from '@vueuse/core'
import { computed, inject, onBeforeUnmount, ref, shallowRef, useTemplateRef } from 'vue'
import { routerKey } from 'vue-router'
import { isInternalSpaPath, renderMarkdown } from '@/shared/lib/markdown'
import { clockTime } from '@/shared/lib/time'
import { cn } from '@/shared/lib/utils'
import AgentTag from '@/shared/ui/AgentTag.vue'
import { Button } from '@/shared/ui/button'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import { attachmentUrl } from '../api'
import { useMessageTts } from '../composables/useMessageTts'
import { isJumboEmojiOnly } from '../lib/emojiData'
import type { ChatMessage, Checkpoint, MessageAttachment, PresenceStatus } from '../types'
import ImageViewer from './ImageViewer.vue'
import MessageEditForm from './MessageEditForm.vue'
import MessageReactionBar from './MessageReactionBar.vue'
import MessageReactions from './MessageReactions.vue'
import WorkspaceUndo from './WorkspaceUndo.vue'

/**
 * `mine`: written by the person reading, so it sits on the right.
 * `grouped`: it carries on the run above (same author, moments later), so it shows no name or avatar.
 * Presentation only.
 */
const props = defineProps<{ message: ChatMessage; mine?: boolean; grouped?: boolean; canShare?: boolean; canEdit?: boolean; canDelete?: boolean; canReact?: boolean; canEscalate?: boolean; escalationLabel?: string | null; escalating?: boolean; myPersonId?: string | null; ttsEnabled?: boolean; mentionNames?: string[]; replyToAgentName?: string; authorPresence?: PresenceStatus; checkpoint?: Checkpoint }>()
const emit = defineEmits<{ share: [messageId: string]; edit: [messageId: string, text: string]; delete: [messageId: string]; toggleReaction: [messageId: string, emoji: string]; escalate: [turnId: string] }>()

const router = inject(routerKey, null)

/** Remote images the reader tapped to load; every other one stays a card (see renderMarkdown). */
const loadedImages = shallowRef<ReadonlySet<string>>(new Set())
const hasText = computed(() => props.message.text.trim().length > 0)
const attachments = computed(() => props.message.attachments ?? [])
const isJumboEmoji = computed(() => !attachments.value.length && isJumboEmojiOnly(props.message.text))
const html = computed(() =>
  renderMarkdown(props.message.text, loadedImages.value, props.mentionNames, props.message.authorKind === 'Person', { codeCopy: true }),
)

const editing = ref(false)
function startEdit() {
  editing.value = true
}
function cancelEdit() {
  editing.value = false
}
function saveEdit(trimmed: string) {
  editing.value = false
  if (trimmed !== props.message.text) emit('edit', props.message.messageId, trimmed)
}

const viewing = ref<{ src: string; alt: string; title?: string; label?: string; downloadUrl?: string } | null>(null)
const viewerOpen = ref(false)

function formatSize(bytes: number): string {
  if (bytes < 1_024) return `${bytes} B`
  if (bytes < 1_048_576) return `${Math.max(1, Math.floor(bytes / 1_024))} KB`
  return `${(bytes / 1_048_576).toFixed(1)} MB`
}

function openAttachmentImage(att: MessageAttachment) {
  const src = attachmentUrl(props.message.threadId, att.attachmentId)
  viewing.value = {
    src,
    alt: att.fileName,
    title: att.fileName,
    label: formatSize(att.size),
    downloadUrl: src,
  }
  viewerOpen.value = true
}

const { copy: copyCode } = useClipboard({ legacy: true })
const codeCopyTimers = new Map<HTMLElement, ReturnType<typeof setTimeout>>()

onBeforeUnmount(() => {
  for (const timer of codeCopyTimers.values()) clearTimeout(timer)
  codeCopyTimers.clear()
})

/** The rendered markdown is plain HTML, so its links, image, and code-copy buttons are handled here by delegation. */
function onProseClick(e: MouseEvent) {
  const target = e.target as HTMLElement | null
  const internalLink = target?.closest<HTMLAnchorElement>('a[data-internal-href]')
  if (
    internalLink
    && e.button === 0
    && !e.metaKey
    && !e.ctrlKey
    && !e.shiftKey
    && !e.altKey
  ) {
    const href = internalLink.dataset.internalHref
    if (href && isInternalSpaPath(href)) {
      e.preventDefault()
      void router?.push(href)
      return
    }
  }
  const copyBtn = target?.closest<HTMLButtonElement>('[data-copy-code]')
  if (copyBtn) {
    const codeText = copyBtn.closest('.md-code-wrap')?.querySelector('pre code')?.textContent ?? ''
    void copyCode(codeText)
    const existing = codeCopyTimers.get(copyBtn)
    if (existing) clearTimeout(existing)
    copyBtn.textContent = 'Copied'
    codeCopyTimers.set(
      copyBtn,
      setTimeout(() => {
        copyBtn.textContent = 'Copy'
        codeCopyTimers.delete(copyBtn)
      }, 1500),
    )
    return
  }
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
/** A scheduled job, background process, or subagent notice: named by a chip, with no avatar, since no person or chat agent wrote it. */
const isJob = computed(() => props.message.authorKind === 'Job')
const isSystemPost = computed(() => props.message.authorKind === 'Job' || props.message.authorKind === 'Process' || props.message.authorKind === 'Subagent')
/** The time alone: the day is on the line above the run (see groupTimeline). */
const when = computed(() => clockTime(props.message.at))

const canListen = computed(() => isAgent.value && hasText.value && !!props.ttsEnabled)
const { loading: ttsLoading, playing: ttsPlaying, toggleListen } = useMessageTts(
  () => props.message.text,
  () => props.message.authorId,
)

const reactionMenuOpen = ref(false)
const reactionPickerOpen = ref(false)
const bubbleEl = useTemplateRef<HTMLElement>('bubbleEl')

function openReactionPicker() {
  reactionMenuOpen.value = false
  reactionPickerOpen.value = true
}

onLongPress(
  bubbleEl,
  (e: PointerEvent) => {
    if (e.pointerType !== 'touch' || !props.canReact || editing.value) return
    reactionPickerOpen.value = false
    reactionMenuOpen.value = true
  },
  { delay: 450, distanceThreshold: 10 },
)
</script>

<template>
  <article :class="cn('group/message flex gap-2.5', mine && 'flex-row-reverse')" :aria-label="`${message.authorName} said`" :data-grouped="grouped ? '' : undefined" :data-message-id="message.messageId">
    <template v-if="!mine">
      <SpeakerAvatar v-if="!grouped && !isSystemPost" :name="message.authorName" :agent="isAgent" :presence="!isAgent ? authorPresence : undefined" class="mt-0.5 max-sm:hidden" />
      <!-- A run keeps its column: later messages line up under the first one's bubble. -->
      <span v-else class="w-9 shrink-0 max-sm:hidden" aria-hidden="true" />
    </template>
    <div :class="cn('flex min-w-0 flex-col gap-1', mine ? 'max-w-[88%] items-end' : 'flex-1 items-start gap-1.5 sm:gap-1')">
      <header v-if="!grouped" :class="cn('flex items-center gap-2 px-1 text-sm', mine && 'flex-row-reverse')">
        <template v-if="!mine && isSystemPost">
          <span :data-scheduled="isJob ? '' : undefined" class="rounded-pill border px-2 text-xs leading-5 font-semibold text-muted-foreground">{{ message.authorName }}</span>
        </template>
        <template v-else-if="!mine">
          <SpeakerAvatar :name="message.authorName" :agent="isAgent" :presence="!isAgent ? authorPresence : undefined" size="sm" class="sm:hidden" />
          <span class="font-semibold text-foreground">{{ message.authorName }}</span>
          <AgentTag v-if="isAgent" />
          <span v-if="isAgent && replyToAgentName !== undefined" data-agent-handoff class="rounded-pill border border-border/70 bg-muted/60 px-1.5 text-[0.6875rem] leading-[1.15rem] text-muted-foreground">
            {{ replyToAgentName ? `replied to ${replyToAgentName}` : 'agent handoff' }}
          </span>
        </template>
        <span v-else class="sr-only">{{ message.authorName }}</span>
        <time class="text-xs text-muted-foreground tabular-nums" :datetime="message.at">{{ when }}</time>
        <span v-if="message.editedAt" class="text-[11px] text-muted-foreground" data-edited>(edited)</span>
      </header>
      <time v-else class="sr-only" :datetime="message.at">{{ when }}</time>
      <div v-if="attachments.length" data-message-attachments :class="cn('flex flex-col gap-2', mine ? 'items-end' : 'items-start')">
        <template v-for="att in attachments" :key="att.attachmentId">
          <Button
            v-if="att.kind === 'Image'"
            variant="ghost"
            size="sm"
            class="h-auto pointer-coarse:h-auto w-fit max-w-full p-0"
            :aria-label="`View ${att.fileName}`"
            @click="openAttachmentImage(att)"
          >
            <img
              :src="attachmentUrl(message.threadId, att.attachmentId)"
              :alt="att.fileName"
              referrerpolicy="no-referrer"
              loading="lazy"
              class="block max-h-72 max-w-full rounded-xl border"
            />
          </Button>
          <div
            v-else-if="att.kind === 'Audio'"
            class="flex flex-col gap-1.5 rounded-xl border bg-card px-3 py-2 text-card-foreground"
          >
            <div class="flex items-center gap-2 text-xs">
              <Music class="size-3.5 shrink-0 text-muted-foreground" />
              <span class="font-medium break-words">{{ att.fileName }}</span>
              <span class="text-muted-foreground tabular-nums">{{ formatSize(att.size) }}</span>
              <a :href="attachmentUrl(message.threadId, att.attachmentId)" :download="att.fileName" class="ml-auto font-medium underline underline-offset-2">Download</a>
            </div>
            <audio controls preload="metadata" :src="attachmentUrl(message.threadId, att.attachmentId)" class="h-8 max-w-full" />
          </div>
          <div
            v-else
            class="flex flex-wrap items-center gap-x-2 gap-y-0.5 rounded-xl border bg-card px-3 py-2 text-card-foreground"
          >
            <FileText class="size-4 shrink-0 text-muted-foreground" />
            <span class="text-sm font-medium break-words">{{ att.fileName }}</span>
            <span class="text-xs text-muted-foreground tabular-nums">{{ formatSize(att.size) }}</span>
            <a :href="attachmentUrl(message.threadId, att.attachmentId)" :download="att.fileName" class="text-sm font-medium underline underline-offset-2">Download</a>
          </div>
        </template>
      </div>
      <!-- Sanitized: markdown-it with html:false, then DOMPurify. -->
      <MessageEditForm
        v-if="editing"
        :initial-text="message.text"
        @save="saveEdit"
        @cancel="cancelEdit"
      />
      <div
        v-else-if="isJumboEmoji"
        ref="bubbleEl"
        data-jumbo-emoji
        class="px-1 py-0.5 text-4xl leading-snug tracking-wide"
        :title="grouped ? when : undefined"
      >
        {{ message.text.trim() }}
      </div>
      <div
        v-else-if="hasText || !attachments.length"
        ref="bubbleEl"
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
      <span v-if="!editing && grouped && message.editedAt" class="px-1 text-[11px] text-muted-foreground" data-edited>(edited)</span>
      <p v-if="message.fallback" data-fallback class="px-1 text-xs text-muted-foreground">{{ message.fallback }}</p>
      <p v-if="message.routingNote" data-routing-note class="px-1 text-xs text-muted-foreground">{{ message.routingNote }}</p>
      <WorkspaceUndo v-if="checkpoint" :checkpoint="checkpoint" inline />
      <MessageReactions
        :reactions="message.reactions"
        :my-person-id="myPersonId"
        :can-react="canReact"
        :mine="mine"
        @toggle="(emoji) => emit('toggleReaction', message.messageId, emoji)"
        @open-picker="openReactionPicker"
      />
      <MessageReactionBar
        v-if="!editing && (hasText || canReact || canEdit || canDelete || canShare || canListen || canEscalate)"
        v-model:menu-open="reactionMenuOpen"
        v-model:picker-open="reactionPickerOpen"
        :mine="mine"
        :can-react="canReact"
        :can-edit="canEdit"
        :can-delete="canDelete"
        :can-share="canShare"
        :can-listen="canListen"
        :can-escalate="canEscalate"
        :escalation-label="escalationLabel"
        :escalating="escalating"
        :tts-loading="ttsLoading"
        :tts-playing="ttsPlaying"
        :copy-text="message.text"
        @toggle-reaction="(emoji) => emit('toggleReaction', message.messageId, emoji)"
        @start-edit="startEdit"
        @delete="emit('delete', message.messageId)"
        @share="emit('share', message.messageId)"
        @toggle-listen="toggleListen"
        @escalate="message.turnId && emit('escalate', message.turnId)"
      />
      <ImageViewer
        v-if="viewing"
        v-model:open="viewerOpen"
        :src="viewing.src"
        :alt="viewing.alt"
        :title="viewing.title"
        :label="viewing.label"
        :download-url="viewing.downloadUrl"
      />
    </div>
  </article>
</template>
