<script setup lang="ts">
import { ArrowUp, AudioLines, FileText, Mic, Music, Paperclip, PhoneOff, Smile, Square, X } from '@lucide/vue'
import { refAutoReset } from '@vueuse/core'
import { computed, defineAsyncComponent, nextTick, ref, toRef, useId, useTemplateRef } from 'vue'
import type { VoiceSttKind } from '@/features/voice/voiceApi'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { Textarea } from '@/shared/ui/textarea'
import { formatAttachmentSize, useComposerAttachments } from '../composables/useComposerAttachments'
import { useComposerAutocomplete, type Mentionable } from '../composables/useComposerAutocomplete'
import { useComposerVoice } from '../composables/useComposerVoice'
import type { ComposerAttachment, GifItem, ReasoningEffort, ReasoningEffortChoice } from '../types'
import EmojiShortcodeMenu from './EmojiShortcodeMenu.vue'
import MentionMenu from './MentionMenu.vue'
import ReasoningEffortPill from './ReasoningEffortPill.vue'
import SlashCommandMenu, { type SlashCommand } from './SlashCommandMenu.vue'

const EmojiPicker = defineAsyncComponent(() => import('./EmojiPicker.vue'))
const GifPicker = defineAsyncComponent(() => import('./GifPicker.vue'))

const MAX = 64_000
const DEFAULT_MAX_ATTACHMENTS = 5
const DEFAULT_MAX_FILE_BYTES = 10 * 1024 * 1024
const ACCEPT =
  'image/png,image/jpeg,image/gif,image/webp,audio/mpeg,audio/mp3,audio/wav,audio/ogg,audio/webm,audio/mp4,audio/flac,application/pdf,text/plain,text/markdown,text/csv,application/json,.txt,.md,.csv,.json,.pdf'

const props = withDefaults(
  defineProps<{
    threadId?: string | null
    disabled?: boolean
    busy?: boolean
    placeholder?: string
    agents?: Mentionable[]
    people?: Mentionable[]
    commands?: SlashCommand[]
    maxAttachments?: number
    maxFileBytes?: number
    sttEnabled?: boolean
    sttKind?: VoiceSttKind
    voiceCallEnabled?: boolean
    voiceCallActive?: boolean
    gifsEnabled?: boolean
    showReasoningEffort?: boolean
  }>(),
  {
    maxAttachments: DEFAULT_MAX_ATTACHMENTS,
    maxFileBytes: DEFAULT_MAX_FILE_BYTES,
    sttEnabled: false,
    sttKind: 'provider',
    voiceCallEnabled: false,
    voiceCallActive: false,
    gifsEnabled: false,
    showReasoningEffort: false,
  },
)

const emit = defineEmits<{ send: [text: string, attachments?: ComposerAttachment[], reasoningEffort?: ReasoningEffort]; toggleVoiceCall: [] }>()
/** The draft. A parent may bind it (a starter prompt fills it); unbound, the composer keeps its own. */
const text = defineModel<string>({ default: '' })
const reasoningEffort = defineModel<ReasoningEffortChoice>('reasoningEffort', { default: 'Auto' })

const composerId = useId()
const form = useTemplateRef<HTMLFormElement>('formEl')
const fileInput = useTemplateRef<HTMLInputElement>('fileInputEl')
/** True for a moment after a send, while the arrow takes off. */
const launched = refAutoReset(false, 450)
const gifPickerOpen = ref(false)
const emojiPickerOpen = ref(false)

const {
  attachments,
  dragging,
  readyAttachments,
  hasUploading,
  hasError,
  removeAttachment,
  takeAttachmentsForSend,
  commitSentAttachments,
  restoreAttachments,
  openFilePicker,
  onFileSelect,
  onPaste,
  onDragOver,
  onDragLeave,
  onDrop,
} = useComposerAttachments({
  threadId: toRef(props, 'threadId'),
  disabled: toRef(props, 'disabled'),
  maxAttachments: toRef(props, 'maxAttachments'),
  maxFileBytes: toRef(props, 'maxFileBytes'),
  fileInput,
})

const { recording, transcribing, toggleRecording } = useComposerVoice({
  text,
  disabled: toRef(props, 'disabled'),
  sttKind: toRef(props, 'sttKind'),
})

/** Puts the caret at the end of the draft, ready to send or carry on typing. */
async function focus() {
  await nextTick()
  const box = form.value?.querySelector('textarea')
  if (!box) return
  box.focus()
  box.setSelectionRange(box.value.length, box.value.length)
  caret.value = box.value.length
}
defineExpose({ focus, restoreAttachments, commitSentAttachments })

const {
  caret,
  active,
  suggestions,
  commandSuggestions,
  emojiSuggestions,
  activeMenu,
  track,
  pickCommand,
  pick,
  pickEmoji,
  handleAutocompleteKeydown,
} = useComposerAutocomplete({
  text,
  agents: toRef(props, 'agents'),
  people: toRef(props, 'people'),
  commands: toRef(props, 'commands'),
  onRunCommand: (command) => emit('send', command),
  onFocusComposer: focus,
})

function toggleGifPicker() {
  gifPickerOpen.value = !gifPickerOpen.value
  if (gifPickerOpen.value) emojiPickerOpen.value = false
}

function toggleEmojiPicker() {
  emojiPickerOpen.value = !emojiPickerOpen.value
  if (emojiPickerOpen.value) gifPickerOpen.value = false
}

function onSelectEmoji(emoji: string) {
  emojiPickerOpen.value = false
  const box = form.value?.querySelector('textarea') ?? null
  const pos = box?.selectionStart ?? caret.value ?? text.value.length
  const next = text.value.slice(0, pos) + emoji + text.value.slice(pos)
  text.value = next
  const nextCaret = pos + emoji.length
  caret.value = nextCaret
  void nextTick(() => {
    const el = form.value?.querySelector('textarea')
    if (!el) return
    el.focus()
    el.setSelectionRange(nextCaret, nextCaret)
  })
}

function onSelectGif(gif: GifItem) {
  gifPickerOpen.value = false
  const alt = gif.title.replace(/[[\]]/g, '').trim() || 'GIF'
  const gifMarkdown = `![${alt}](${gif.url})`
  const prefix = text.value.trim()
  const payload = prefix ? `${prefix}\n\n${gifMarkdown}` : gifMarkdown
  text.value = ''
  const staged = takeAttachmentsForSend()
  const effort = !props.showReasoningEffort || reasoningEffort.value === 'Auto' ? undefined : reasoningEffort.value
  if (effort) emit('send', payload, staged.length > 0 ? staged : undefined, effort)
  else if (staged.length > 0) emit('send', payload, staged)
  else emit('send', payload)
}

const remaining = computed(() => MAX - text.value.length)
const canSend = computed(
  () =>
    !props.disabled &&
    !hasUploading.value &&
    !hasError.value &&
    (text.value.trim().length > 0 || readyAttachments.value.length > 0) &&
    remaining.value >= 0,
)

function submit() {
  if (!canSend.value) return
  const staged = takeAttachmentsForSend()
  const payload = text.value
  text.value = ''
  const effort = !props.showReasoningEffort || reasoningEffort.value === 'Auto' ? undefined : reasoningEffort.value
  if (effort) emit('send', payload, staged.length > 0 ? staged : undefined, effort)
  else if (staged.length > 0) emit('send', payload, staged)
  else emit('send', payload)
  launched.value = true
}

/** On a phone the keyboard opens over the page: once it has, make sure the box being typed in is in view. */
function onFocus(e: FocusEvent) {
  if (!window.matchMedia?.('(max-width: 1023px)').matches) return
  const box = e.target as HTMLTextAreaElement
  requestAnimationFrame(() => box.scrollIntoView({ block: 'end' }))
}

/** Enter sends; Shift+Enter is a new line; never send mid-composition (IME). */
function onKeydown(e: KeyboardEvent) {
  const box = e.target as HTMLTextAreaElement | null
  if (handleAutocompleteKeydown(e, box)) return
  if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
    e.preventDefault()
    submit()
  }
}
</script>

<template>
  <form
    ref="formEl"
    class="flex flex-col gap-1.5"
    @submit.prevent="submit"
    @dragover="onDragOver"
    @dragleave="onDragLeave"
    @drop="onDrop"
  >
    <div
      class="relative flex flex-col gap-1 rounded-composer border border-input bg-card p-2 shadow-soft transition-[border-color,box-shadow] focus-within:border-ring focus-within:ring-3 focus-within:ring-ring/25 has-[textarea:disabled]:opacity-60"
      :class="{ 'border-primary ring-3 ring-primary/25': dragging }"
    >
      <SlashCommandMenu v-if="activeMenu === 'command'" :items="commandSuggestions" :active="active" @pick="(i) => pickCommand(i, true)" />
      <MentionMenu v-else-if="activeMenu === 'mention'" :items="suggestions" :active="active" @pick="(i) => pick(i)" />
      <EmojiShortcodeMenu v-else-if="activeMenu === 'emoji'" :items="emojiSuggestions" :active="active" @pick="(i) => pickEmoji(i)" />
      <EmojiPicker
        v-if="emojiPickerOpen && !disabled"
        class="mb-1"
        @select="onSelectEmoji"
        @close="emojiPickerOpen = false"
      />
      <GifPicker
        v-if="gifPickerOpen && gifsEnabled && !disabled"
        class="mb-1"
        @select="onSelectGif"
        @close="gifPickerOpen = false"
      />
      <div v-if="attachments.length" data-composer-attachments class="flex flex-wrap gap-2 px-1.5 pt-1">
        <div
          v-for="item in attachments"
          :key="item.key"
          data-composer-attachment
          class="group relative flex max-w-52 items-center gap-2 rounded-xl border bg-muted/40 p-1.5 pr-7 text-xs pointer-coarse:pr-12"
          :class="{ 'border-destructive/60 bg-destructive/10': item.error }"
        >
          <img
            v-if="item.kind === 'Image' && item.previewUrl"
            :src="item.previewUrl"
            :alt="item.fileName"
            class="size-9 shrink-0 rounded-lg object-cover"
          />
          <span
            v-else
            class="grid size-9 shrink-0 place-items-center rounded-lg bg-muted text-muted-foreground"
            aria-hidden="true"
          >
            <Music v-if="item.kind === 'Audio'" class="size-4" />
            <FileText v-else class="size-4" />
          </span>
          <div class="flex min-w-0 flex-col">
            <span class="truncate font-medium text-foreground" :title="item.fileName">{{ item.fileName }}</span>
            <span v-if="item.uploading" class="flex items-center gap-1 text-muted-foreground">
              <Spinner class="size-3" /> Uploading…
            </span>
            <span v-else-if="item.error" class="truncate text-destructive" :title="item.error">{{ item.error }}</span>
            <span v-else class="text-muted-foreground tabular-nums">{{ formatAttachmentSize(item.size) }}</span>
          </div>
          <button
            type="button"
            class="absolute top-1 right-1 grid size-5 place-items-center rounded-full text-muted-foreground hover:bg-background hover:text-foreground pointer-coarse:top-1/2 pointer-coarse:right-0.5 pointer-coarse:min-h-11 pointer-coarse:min-w-11 pointer-coarse:-translate-y-1/2"
            :aria-label="`Remove ${item.fileName}`"
            @click="removeAttachment(item.key)"
          >
            <X class="size-3" />
          </button>
        </div>
      </div>
      <div class="w-full">
        <label :for="composerId" class="sr-only">Message</label>
        <Textarea
          :id="composerId"
          v-model="text"
          class="w-full max-h-[40dvh] min-h-9 resize-none rounded-lg border-0 bg-transparent px-1.5 py-1.5 shadow-none focus-visible:ring-0 disabled:bg-transparent dark:bg-transparent dark:disabled:bg-transparent"
          :placeholder="placeholder ?? 'Write a message'"
          :disabled="disabled"
          rows="1"
          :aria-expanded="activeMenu !== null"
          @keydown="onKeydown"
          @focus="onFocus"
          @input="track"
          @click="track"
          @keyup="track"
          @paste="onPaste"
        />
      </div>
      <div class="flex flex-wrap items-center justify-between gap-2 pt-0.5">
        <div class="flex items-center gap-0.5" data-composer-toolbar>
          <input
            ref="fileInputEl"
            type="file"
            multiple
            :accept="ACCEPT"
            class="sr-only"
            aria-label="Choose attachments"
            @change="onFileSelect"
          />
          <Button
            type="button"
            variant="ghost"
            size="icon-sm"
            class="shrink-0 rounded-pill text-muted-foreground hover:text-foreground pointer-coarse:min-h-11 pointer-coarse:min-w-10"
            :disabled="disabled || attachments.length >= maxAttachments"
            aria-label="Attach files"
            title="Attach files"
            @click="openFilePicker"
          >
            <Paperclip class="size-4" />
          </Button>
          <Button
            type="button"
            variant="ghost"
            size="icon-sm"
            data-emoji-button
            :class="[
              'shrink-0 rounded-pill text-muted-foreground hover:text-foreground pointer-coarse:min-h-11 pointer-coarse:min-w-10',
              emojiPickerOpen && 'bg-muted text-foreground',
            ]"
            :disabled="disabled"
            aria-label="Insert emoji"
            title="Insert emoji"
            @click="toggleEmojiPicker"
          >
            <Smile class="size-4" />
          </Button>
          <Button
            v-if="gifsEnabled"
            type="button"
            variant="ghost"
            size="icon-sm"
            :class="[
              'shrink-0 rounded-pill text-muted-foreground hover:text-foreground pointer-coarse:min-h-11 pointer-coarse:min-w-10',
              gifPickerOpen && 'bg-muted text-foreground',
            ]"
            :disabled="disabled"
            aria-label="Insert GIF"
            title="Insert GIF"
            @click="toggleGifPicker"
          >
            <span class="text-[11px] font-semibold tracking-tight">GIF</span>
          </Button>
          <Button
            v-if="sttEnabled"
            type="button"
            variant="ghost"
            size="icon-sm"
            data-voice-mic
            :class="[
              'shrink-0 rounded-pill pointer-coarse:min-h-11 pointer-coarse:min-w-10',
              recording ? 'text-destructive hover:text-destructive' : 'text-muted-foreground hover:text-foreground',
            ]"
            :disabled="disabled || transcribing"
            :aria-label="recording ? 'Stop recording' : 'Record voice message'"
            :title="recording ? 'Stop recording' : 'Record voice message'"
            @click="toggleRecording"
          >
            <Spinner v-if="transcribing" class="size-4" />
            <Square v-else-if="recording" class="size-4 fill-current" />
            <Mic v-else class="size-4" />
          </Button>
          <Button
            v-if="voiceCallEnabled"
            type="button"
            variant="ghost"
            size="icon-sm"
            data-voice-call-toggle
            :class="[
              'shrink-0 rounded-pill pointer-coarse:min-h-11 pointer-coarse:min-w-10',
              voiceCallActive ? 'text-destructive hover:text-destructive' : 'text-muted-foreground hover:text-foreground',
            ]"
            :disabled="disabled"
            :aria-label="voiceCallActive ? 'End voice conversation' : 'Start voice conversation'"
            :title="voiceCallActive ? 'End voice conversation' : 'Start voice conversation'"
            @click="emit('toggleVoiceCall')"
          >
            <PhoneOff v-if="voiceCallActive" class="size-4" />
            <AudioLines v-else class="size-4" />
          </Button>
        </div>
        <div class="flex items-center gap-1.5">
          <ReasoningEffortPill
            v-if="showReasoningEffort"
            v-model="reasoningEffort"
            :disabled="disabled"
          />
          <Button type="submit" size="icon-sm" class="send rounded-pill pointer-coarse:min-h-11 pointer-coarse:min-w-11" :class="{ 'is-launched': launched }" :disabled="!canSend" aria-label="Send">
            <Spinner v-if="busy" />
            <ArrowUp v-else class="send-arrow" />
          </Button>
        </div>
      </div>
    </div>
    <p v-if="remaining < 2000" class="px-3 text-xs text-muted-foreground" :class="{ 'text-destructive': remaining < 0 }">
      {{ remaining < 0 ? `${-remaining} characters over the limit` : `${remaining} characters left` }}
    </p>
  </form>
</template>

<style scoped>
/* The send button wakes when there is something to send, dips when pressed, and its arrow takes off on send. */
.send {
  overflow: hidden;
  transition:
    scale var(--motion-base) var(--ease-nudge),
    opacity var(--motion-base) ease,
    background-color var(--motion-quick) ease;
}
.send:disabled { scale: 0.9; }
.send:not(:disabled):hover .send-arrow { translate: 0 -1px; }
.send:not(:disabled):active { scale: 0.92; transition-duration: var(--motion-quick); }
.send-arrow { transition: translate var(--motion-quick) ease; }
.send.is-launched .send-arrow { animation: send-launch 0.45s var(--ease-settle); }
@keyframes send-launch {
  0% { translate: 0 0; opacity: 1; }
  45% { translate: 0 -1.6rem; opacity: 0; }
  46% { translate: 0 1.6rem; opacity: 0; }
  100% { translate: 0 0; opacity: 1; }
}
</style>
