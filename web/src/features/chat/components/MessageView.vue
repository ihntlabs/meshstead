<script setup lang="ts">
import { FileText, Music, Pencil, Plus, Share2, SmilePlus, Square, Trash2, Volume2 } from '@lucide/vue'
import { computed, defineAsyncComponent, nextTick, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { prepareSpokenText } from '@/features/voice/spokenText'
import { synthesizeSpeech } from '@/features/voice/voiceApi'
import { ApiError } from '@/shared/api/client'
import { renderMarkdown } from '@/shared/lib/markdown'
import { clockTime } from '@/shared/lib/time'
import { cn } from '@/shared/lib/utils'
import AgentTag from '@/shared/ui/AgentTag.vue'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import { Textarea } from '@/shared/ui/textarea'
import { attachmentUrl } from '../api'
import { isJumboEmojiOnly, QUICK_REACT_EMOJIS } from '../lib/emojiData'
import type { ChatMessage, Checkpoint, MessageAttachment, PresenceStatus } from '../types'
import ImageViewer from './ImageViewer.vue'
import MessageReactions from './MessageReactions.vue'
import WorkspaceUndo from './WorkspaceUndo.vue'

const EmojiPicker = defineAsyncComponent(() => import('./EmojiPicker.vue'))

/**
 * `mine`: written by the person reading, so it sits on the right.
 * `grouped`: it carries on the run above (same author, moments later), so it shows no name or avatar.
 * Presentation only.
 */
const props = defineProps<{ message: ChatMessage; mine?: boolean; grouped?: boolean; canShare?: boolean; canEdit?: boolean; canDelete?: boolean; canReact?: boolean; myPersonId?: string | null; ttsEnabled?: boolean; mentionNames?: string[]; replyToAgentName?: string; authorPresence?: PresenceStatus; checkpoint?: Checkpoint }>()
const emit = defineEmits<{ share: [messageId: string]; edit: [messageId: string, text: string]; delete: [messageId: string]; toggleReaction: [messageId: string, emoji: string] }>()
/** Remote images the reader tapped to load; every other one stays a card (see renderMarkdown). */
const loadedImages = shallowRef<ReadonlySet<string>>(new Set())
const hasText = computed(() => props.message.text.trim().length > 0)
const attachments = computed(() => props.message.attachments ?? [])
const isJumboEmoji = computed(() => !attachments.value.length && isJumboEmojiOnly(props.message.text))
const html = computed(() =>
  renderMarkdown(props.message.text, loadedImages.value, props.mentionNames, props.message.authorKind === 'Person'),
)

const editing = ref(false)
const editText = ref('')
const editBoxEl = ref<HTMLElement | null>(null)
const confirmingDelete = ref(false)

function confirmDelete() {
  confirmingDelete.value = false
  emit('delete', props.message.messageId)
}

async function startEdit() {
  editText.value = props.message.text
  editing.value = true
  await nextTick()
  editBoxEl.value?.querySelector('textarea')?.focus()
}

function cancelEdit() {
  editing.value = false
  editText.value = ''
}

function saveEdit() {
  const trimmed = editText.value.trim()
  if (!trimmed) return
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
/** A scheduled job, background process, or subagent notice: named by a chip, with no avatar, since no person or chat agent wrote it. */
const isJob = computed(() => props.message.authorKind === 'Job')
const isSystemPost = computed(() => props.message.authorKind === 'Job' || props.message.authorKind === 'Process' || props.message.authorKind === 'Subagent')
/** The time alone: the day is on the line above the run (see groupTimeline). */
const when = computed(() => clockTime(props.message.at))

const canListen = computed(() => isAgent.value && hasText.value && !!props.ttsEnabled)
const ttsLoading = ref(false)
const ttsPlaying = ref(false)
let activeAudio: HTMLAudioElement | null = null
let activeAudioUrl: string | null = null
let ttsAbort: AbortController | null = null
let unmounted = false

function stopPlayback() {
  if (ttsAbort) {
    ttsAbort.abort()
    ttsAbort = null
  }
  if (activeAudio) {
    activeAudio.pause()
    activeAudio.src = ''
    activeAudio = null
  }
  if (activeAudioUrl && typeof URL.revokeObjectURL === 'function') {
    URL.revokeObjectURL(activeAudioUrl)
    activeAudioUrl = null
  }
  ttsPlaying.value = false
}

async function toggleListen() {
  if (ttsLoading.value) return
  if (ttsPlaying.value) {
    stopPlayback()
    return
  }

  ttsLoading.value = true
  const abort = new AbortController()
  ttsAbort = abort
  try {
    const spokenText = prepareSpokenText(props.message.text) || props.message.text
    const blob = await synthesizeSpeech(spokenText, abort.signal, { agentId: props.message.authorId })
    if (unmounted || abort.signal.aborted) return
    const url = URL.createObjectURL(blob)
    activeAudioUrl = url
    const audio = new Audio(url)
    activeAudio = audio
    audio.onended = () => stopPlayback()
    audio.onerror = () => {
      stopPlayback()
      toast.error('Could not play audio.')
    }
    ttsPlaying.value = true
    await audio.play()
  } catch (err) {
    if (err instanceof DOMException && err.name === 'AbortError') return
    stopPlayback()
    toast.error(err instanceof ApiError ? err.message : 'Could not generate speech.')
  } finally {
    if (ttsAbort === abort) ttsAbort = null
    ttsLoading.value = false
  }
}

const reactionMenuOpen = ref(false)
const reactionPickerOpen = ref(false)
const reactionContainerEl = ref<HTMLElement | null>(null)

function toggleReactionMenu() {
  reactionMenuOpen.value = !reactionMenuOpen.value
  if (reactionMenuOpen.value) reactionPickerOpen.value = false
}

function openReactionPicker() {
  reactionMenuOpen.value = false
  reactionPickerOpen.value = true
}

function selectReaction(emoji: string) {
  reactionMenuOpen.value = false
  reactionPickerOpen.value = false
  emit('toggleReaction', props.message.messageId, emoji)
}

function closeReactionMenus() {
  reactionMenuOpen.value = false
  reactionPickerOpen.value = false
}

function onDocPointerDown(e: PointerEvent) {
  const el = reactionContainerEl.value
  if (el && e.target instanceof Node && !el.contains(e.target)) {
    closeReactionMenus()
  }
}

function onDocKeyDown(e: KeyboardEvent) {
  if (e.key === 'Escape') closeReactionMenus()
}

watch(
  () => reactionMenuOpen.value || reactionPickerOpen.value,
  (open) => {
    if (typeof document === 'undefined') return
    if (open) {
      document.addEventListener('pointerdown', onDocPointerDown)
      document.addEventListener('keydown', onDocKeyDown)
    } else {
      document.removeEventListener('pointerdown', onDocPointerDown)
      document.removeEventListener('keydown', onDocKeyDown)
    }
  },
)

let longPressTimer: ReturnType<typeof setTimeout> | null = null
let longPressStart: { x: number; y: number } | null = null

function clearLongPress() {
  if (longPressTimer !== null) {
    clearTimeout(longPressTimer)
    longPressTimer = null
  }
  longPressStart = null
}

function onBubblePointerDown(e: PointerEvent) {
  if (e.pointerType !== 'touch' || !props.canReact || editing.value) return
  clearLongPress()
  longPressStart = { x: e.clientX, y: e.clientY }
  longPressTimer = setTimeout(() => {
    longPressTimer = null
    longPressStart = null
    reactionPickerOpen.value = false
    reactionMenuOpen.value = true
  }, 450)
}

function onBubblePointerMove(e: PointerEvent) {
  if (!longPressStart) return
  if (Math.hypot(e.clientX - longPressStart.x, e.clientY - longPressStart.y) > 10) {
    clearLongPress()
  }
}

onBeforeUnmount(() => {
  unmounted = true
  stopPlayback()
  clearLongPress()
  if (typeof document !== 'undefined') {
    document.removeEventListener('pointerdown', onDocPointerDown)
    document.removeEventListener('keydown', onDocKeyDown)
  }
})
</script>

<template>
  <article :class="cn('group/message flex gap-2.5', mine && 'flex-row-reverse')" :aria-label="`${message.authorName} said`" :data-grouped="grouped ? '' : undefined">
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
      <div v-if="editing" ref="editBoxEl" class="w-full max-w-xl space-y-2 rounded-2xl border border-border bg-background/80 p-3">
        <Textarea
          v-model="editText"
          rows="2"
          class="min-h-16 resize-y text-sm"
          aria-label="Edit message"
          @keydown.enter.exact.prevent="saveEdit"
          @keydown.escape.prevent="cancelEdit"
        />
        <div class="flex items-center justify-between gap-2">
          <span class="text-[11px] text-muted-foreground">Enter to save · Esc to cancel</span>
          <div class="flex items-center gap-1.5">
            <Button type="button" variant="ghost" size="sm" class="h-7 px-2.5 text-xs" @click="cancelEdit">
              Cancel
            </Button>
            <Button type="button" size="sm" class="h-7 px-2.5 text-xs" :disabled="!editText.trim()" @click="saveEdit">
              Save
            </Button>
          </div>
        </div>
      </div>
      <div
        v-else-if="isJumboEmoji"
        data-jumbo-emoji
        class="px-1 py-0.5 text-4xl leading-snug tracking-wide"
        :title="grouped ? when : undefined"
        @pointerdown="onBubblePointerDown"
        @pointermove="onBubblePointerMove"
        @pointerup="clearLongPress"
        @pointercancel="clearLongPress"
      >
        {{ message.text.trim() }}
      </div>
      <div
        v-else-if="hasText || !attachments.length"
        :class="cn(
          'message-prose w-fit max-w-full rounded-2xl px-4 py-2.5',
          isAgent && 'bg-bubble-agent text-bubble-agent-foreground',
          !isAgent && mine && 'bg-bubble-mine text-bubble-mine-foreground',
          !isAgent && !mine && 'border bg-bubble-person text-bubble-person-foreground',
          !grouped && (mine ? 'rounded-tr-md' : 'rounded-tl-md'),
        )"
        :title="grouped ? when : undefined"
        @click="onProseClick"
        @pointerdown="onBubblePointerDown"
        @pointermove="onBubblePointerMove"
        @pointerup="clearLongPress"
        @pointercancel="clearLongPress"
        v-html="html"
      />
      <span v-if="!editing && grouped && message.editedAt" class="px-1 text-[11px] text-muted-foreground" data-edited>(edited)</span>
      <p v-if="message.fallback" data-fallback class="px-1 text-xs text-muted-foreground">{{ message.fallback }}</p>
      <WorkspaceUndo v-if="checkpoint" :checkpoint="checkpoint" inline />
      <MessageReactions
        :reactions="message.reactions"
        :my-person-id="myPersonId"
        :can-react="canReact"
        :mine="mine"
        @toggle="(emoji) => emit('toggleReaction', message.messageId, emoji)"
        @open-picker="openReactionPicker"
      />
      <div
        v-if="!editing && (canReact || canEdit || canDelete || canShare || canListen)"
        ref="reactionContainerEl"
        :class="cn('relative flex flex-wrap items-center gap-1 px-1 transition-opacity', mine && 'justify-end', (confirmingDelete || ttsPlaying || ttsLoading || reactionMenuOpen || reactionPickerOpen) ? 'opacity-100' : 'opacity-0 group-hover/message:opacity-100 focus-within:opacity-100 pointer-coarse:opacity-100')"
      >
        <Button
          v-if="canReact && !confirmingDelete"
          type="button"
          variant="ghost"
          size="sm"
          data-react-button
          class="h-6 pointer-coarse:h-8 px-2 text-xs text-muted-foreground"
          aria-label="Add reaction"
          :aria-expanded="reactionMenuOpen || reactionPickerOpen"
          @click="toggleReactionMenu"
        >
          <SmilePlus class="size-3" />
          React
        </Button>
        <div
          v-if="reactionMenuOpen && canReact"
          data-quick-react-bar
          :class="cn('absolute bottom-full z-20 mb-1 flex max-w-[calc(100vw-2rem)] items-center gap-0.5 rounded-xl border border-border bg-popover p-1 text-popover-foreground shadow-lg', mine ? 'right-0' : 'left-0')"
          role="toolbar"
          aria-label="Quick reactions"
        >
          <button
            v-for="emoji in QUICK_REACT_EMOJIS"
            :key="emoji"
            type="button"
            class="grid size-7 pointer-coarse:size-9 place-items-center rounded-lg text-base pointer-coarse:text-xl leading-none hover:bg-accent"
            :aria-label="`React with ${emoji}`"
            @click="selectReaction(emoji)"
          >
            {{ emoji }}
          </button>
          <button
            type="button"
            data-open-reaction-picker
            class="grid size-7 pointer-coarse:size-9 place-items-center rounded-lg text-muted-foreground hover:bg-accent hover:text-foreground"
            aria-label="More emojis"
            title="More emojis"
            @click="openReactionPicker"
          >
            <Plus class="size-3.5" />
          </button>
        </div>
        <div
          v-if="reactionPickerOpen && canReact"
          class="fixed inset-0 z-40 bg-overlay/40 sm:hidden"
          aria-hidden="true"
          @click="reactionPickerOpen = false"
        />
        <EmojiPicker
          v-if="reactionPickerOpen && canReact"
          :class="cn('fixed inset-x-2 bottom-2 z-50 mx-auto max-w-md sm:absolute sm:inset-auto sm:bottom-full sm:mb-1 sm:w-80', mine ? 'sm:right-0' : 'sm:left-0')"
          @select="selectReaction"
          @close="reactionPickerOpen = false"
        />
        <Button v-if="canEdit && !confirmingDelete" type="button" variant="ghost" size="sm" data-edit-message class="h-6 pointer-coarse:h-8 px-2 text-xs text-muted-foreground" @click="startEdit">
          <Pencil class="size-3" />
          Edit
        </Button>
        <Button v-if="canDelete && !confirmingDelete" type="button" variant="ghost" size="sm" data-delete-message class="h-6 pointer-coarse:h-8 px-2 text-xs text-muted-foreground hover:text-destructive" @click="confirmingDelete = true">
          <Trash2 class="size-3" />
          Delete
        </Button>
        <template v-if="canDelete && confirmingDelete">
          <span class="px-1 text-xs text-muted-foreground">Delete?</span>
          <Button type="button" variant="destructive" size="sm" data-confirm-delete class="h-6 px-2 text-xs" @click="confirmDelete">
            Confirm
          </Button>
          <Button type="button" variant="ghost" size="sm" data-cancel-delete class="h-6 px-2 text-xs text-muted-foreground" @click="confirmingDelete = false">
            Cancel
          </Button>
        </template>
        <Button v-if="canListen" type="button" variant="ghost" size="sm" data-listen-message class="h-6 px-2 text-xs text-muted-foreground" :disabled="ttsLoading" @click="toggleListen">
          <Spinner v-if="ttsLoading" class="size-3" />
          <Square v-else-if="ttsPlaying" class="size-3 fill-current" />
          <Volume2 v-else class="size-3" />
          {{ ttsPlaying ? 'Stop' : 'Listen' }}
        </Button>
        <Button v-if="canShare" type="button" variant="ghost" size="sm" data-share-message class="h-6 px-2 text-xs text-muted-foreground" @click="emit('share', message.messageId)">
          <Share2 class="size-3" />
          Share to room
        </Button>
      </div>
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
