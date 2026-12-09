<script setup lang="ts">
import { ArrowUp, AudioLines, FileText, Mic, Music, Paperclip, PhoneOff, Smile, Square, X } from '@lucide/vue'
import { computed, defineAsyncComponent, markRaw, nextTick, onBeforeUnmount, ref, shallowRef, useTemplateRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { BrowserSpeechSession, isBrowserSpeechRecognitionSupported } from '@/features/voice/browserStt'
import { transcribeAudio, type VoiceSttKind } from '@/features/voice/voiceApi'
import { ApiError } from '@/shared/api/client'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { Textarea } from '@/shared/ui/textarea'
import { deleteAttachment, uploadAttachment } from '../api'
import { useEmojiPrefs } from '../composables/useEmojiPrefs'
import { applySkinTone, loadEmojiData, searchEmojis, type EmojiEntry } from '../lib/emojiData'
import type { AttachmentKind, ComposerAttachment, GifItem } from '../types'
import EmojiShortcodeMenu from './EmojiShortcodeMenu.vue'
import MentionMenu from './MentionMenu.vue'
import SlashCommandMenu, { type SlashCommand } from './SlashCommandMenu.vue'

const EmojiPicker = defineAsyncComponent(() => import('./EmojiPicker.vue'))
const GifPicker = defineAsyncComponent(() => import('./GifPicker.vue'))

const MAX = 64_000
const DEFAULT_MAX_ATTACHMENTS = 5
const DEFAULT_MAX_FILE_BYTES = 10 * 1024 * 1024
const ACCEPT =
  'image/png,image/jpeg,image/gif,image/webp,audio/mpeg,audio/mp3,audio/wav,audio/ogg,audio/webm,audio/mp4,audio/flac,application/pdf,text/plain,text/markdown,text/csv,application/json,.txt,.md,.csv,.json,.pdf'

type Mentionable = { id: string; displayName: string }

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
  }>(),
  {
    maxAttachments: DEFAULT_MAX_ATTACHMENTS,
    maxFileBytes: DEFAULT_MAX_FILE_BYTES,
    sttEnabled: false,
    sttKind: 'provider',
    voiceCallEnabled: false,
    voiceCallActive: false,
    gifsEnabled: false,
  },
)

const emit = defineEmits<{ send: [text: string, attachments?: ComposerAttachment[]]; toggleVoiceCall: [] }>()
/** The draft. A parent may bind it (a starter prompt fills it); unbound, the composer keeps its own. */
const text = defineModel<string>({ default: '' })
const gifPickerOpen = ref(false)
const emojiPickerOpen = ref(false)
const { skinTone, recordRecent } = useEmojiPrefs()
const emojiEntries = shallowRef<EmojiEntry[]>([])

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
  const alt = gif.title.replace(/[\[\]]/g, '').trim() || 'GIF'
  const gifMarkdown = `![${alt}](${gif.url})`
  const prefix = text.value.trim()
  const payload = prefix ? `${prefix}\n\n${gifMarkdown}` : gifMarkdown
  text.value = ''
  const staged = readyAttachments.value
  if (staged.length > 0) {
    emit('send', payload, staged)
    for (const item of attachments.value) revokePreview(item)
    attachments.value = []
  } else {
    emit('send', payload)
  }
}
const form = useTemplateRef<HTMLFormElement>('formEl')
const fileInput = useTemplateRef<HTMLInputElement>('fileInputEl')
/** True for a moment after a send, while the arrow takes off. */
const launched = ref(false)
const caret = ref(0)
const active = ref(0)
const dismissed = ref(false)
const dragging = ref(false)
const attachments = ref<ComposerAttachment[]>([])

function kindForFile(file: File): AttachmentKind {
  const mime = file.type.toLowerCase()
  if (mime.startsWith('image/')) return 'Image'
  if (mime.startsWith('audio/')) return 'Audio'
  const ext = file.name.split('.').pop()?.toLowerCase()
  if (ext && ['png', 'jpg', 'jpeg', 'gif', 'webp'].includes(ext)) return 'Image'
  if (ext && ['mp3', 'wav', 'ogg', 'webm', 'm4a', 'flac'].includes(ext)) return 'Audio'
  return 'File'
}

function formatSize(bytes: number): string {
  if (bytes < 1_024) return `${bytes} B`
  if (bytes < 1_048_576) return `${Math.max(1, Math.floor(bytes / 1_024))} KB`
  return `${(bytes / 1_048_576).toFixed(1)} MB`
}

function revokePreview(item: ComposerAttachment) {
  if (item.previewUrl && typeof URL.revokeObjectURL === 'function') {
    URL.revokeObjectURL(item.previewUrl)
  }
}

function clearAttachments(deleteDrafts = false) {
  const current = attachments.value
  attachments.value = []
  for (const item of current) {
    revokePreview(item)
    if (deleteDrafts && item.attachmentId && props.threadId) {
      void deleteAttachment(props.threadId, item.attachmentId).catch(() => {})
    }
  }
}

watch(
  () => props.threadId,
  (next, prev) => {
    // Switching between existing threads drops unposted drafts; creating a new thread (null -> id) keeps staged files for send.
    if (prev && next !== prev) clearAttachments(false)
  },
)

onBeforeUnmount(() => {
  for (const item of attachments.value) revokePreview(item)
  stopMediaStream()
})

const recording = ref(false)
const startingRecording = ref(false)
const transcribing = ref(false)
let mediaRecorder: MediaRecorder | null = null
let mediaStream: MediaStream | null = null
let recordedChunks: BlobPart[] = []
const browserSpeech = new BrowserSpeechSession()

function extensionForMime(mimeType: string): string {
  const lower = mimeType.toLowerCase()
  if (lower.includes('mp4') || lower.includes('m4a')) return 'm4a'
  if (lower.includes('ogg')) return 'ogg'
  if (lower.includes('wav')) return 'wav'
  return 'webm'
}

function stopMediaStream() {
  browserSpeech.abort()
  if (mediaRecorder) {
    mediaRecorder.ondataavailable = null
    mediaRecorder.onstop = null
    if (mediaRecorder.state !== 'inactive') {
      try {
        mediaRecorder.stop()
      } catch {
        // already stopped
      }
    }
  }
  mediaRecorder = null
  recordedChunks = []
  if (mediaStream) {
    for (const track of mediaStream.getTracks()) track.stop()
    mediaStream = null
  }
}

async function toggleRecording() {
  if (props.disabled || transcribing.value || startingRecording.value) return

  if (props.sttKind === 'browser') {
    if (recording.value) {
      recording.value = false
      browserSpeech.stop()
      return
    }
    if (!isBrowserSpeechRecognitionSupported()) {
      toast.error('Speech recognition is not supported in this browser. Try Chrome, Edge, or Safari.')
      return
    }
    const started = browserSpeech.start({
      continuous: true,
      interimResults: false,
      onFinal: (spoken) => {
        if (!spoken) return
        text.value = text.value.trim() ? `${text.value.trimEnd()} ${spoken}` : spoken
      },
      onEnd: () => {
        recording.value = false
      },
      onError: (msg) => {
        toast.error(msg)
        recording.value = false
      },
    })
    recording.value = started
    return
  }

  if (recording.value) {
    recording.value = false
    if (mediaRecorder && mediaRecorder.state !== 'inactive') {
      mediaRecorder.stop()
    }
    return
  }

  if (typeof navigator === 'undefined' || !navigator.mediaDevices?.getUserMedia || typeof MediaRecorder === 'undefined') {
    toast.error('Voice recording is not supported in this browser.')
    return
  }

  startingRecording.value = true
  try {
    mediaStream = await navigator.mediaDevices.getUserMedia({ audio: true })
    recordedChunks = []
    mediaRecorder = new MediaRecorder(mediaStream)
    mediaRecorder.ondataavailable = (e) => {
      if (e.data && e.data.size > 0) recordedChunks.push(e.data)
    }
    mediaRecorder.onstop = async () => {
      const mimeType = mediaRecorder?.mimeType || 'audio/webm'
      const blob = new Blob(recordedChunks, { type: mimeType })
      recordedChunks = []
      if (mediaStream) {
        for (const track of mediaStream.getTracks()) track.stop()
        mediaStream = null
      }
      mediaRecorder = null
      if (blob.size === 0) return

      transcribing.value = true
      try {
        const ext = extensionForMime(mimeType)
        const res = await transcribeAudio(blob, `recording.${ext}`)
        const spoken = res.text.trim()
        if (spoken) {
          text.value = text.value.trim() ? `${text.value.trimEnd()} ${spoken}` : spoken
        }
      } catch (err) {
        toast.error(err instanceof ApiError ? err.message : 'Could not transcribe recording.')
      } finally {
        transcribing.value = false
      }
    }
    mediaRecorder.start()
    recording.value = true
  } catch {
    stopMediaStream()
    recording.value = false
    toast.error('Microphone access was denied or unavailable.')
  } finally {
    startingRecording.value = false
  }
}

async function addFiles(list: FileList | File[]) {
  if (props.disabled) return
  const incoming = Array.from(list)
  for (const file of incoming) {
    if (attachments.value.length >= props.maxAttachments) {
      toast.error(`You can attach up to ${props.maxAttachments} files per message.`)
      break
    }
    if (file.size <= 0) {
      toast.error(`"${file.name}" is empty and cannot be attached.`)
      continue
    }
    if (file.size > props.maxFileBytes) {
      toast.error(`"${file.name}" exceeds the ${formatSize(props.maxFileBytes)} limit.`)
      continue
    }

    const kind = kindForFile(file)
    const previewUrl =
      kind === 'Image' && typeof URL.createObjectURL === 'function' ? URL.createObjectURL(file) : null
    const key = `${Date.now()}-${Math.random().toString(36).slice(2)}`
    const entry: ComposerAttachment = {
      key,
      file: markRaw(file),
      fileName: file.name || 'attachment',
      mediaType: file.type || 'application/octet-stream',
      kind,
      size: file.size,
      previewUrl,
      uploading: Boolean(props.threadId),
      error: null,
    }
    attachments.value.push(entry)

    if (props.threadId) {
      const targetThread = props.threadId
      void uploadIntoEntry(targetThread, key, file)
    }
  }
}

async function uploadIntoEntry(threadId: string, key: string, file: File) {
  try {
    const uploaded = await uploadAttachment(threadId, file)
    const target = attachments.value.find((a) => a.key === key)
    if (!target) {
      // User removed it while upload was in flight: clean up server draft.
      void deleteAttachment(threadId, uploaded.attachmentId).catch(() => {})
      return
    }
    target.attachmentId = uploaded.attachmentId
    target.fileName = uploaded.fileName
    target.mediaType = uploaded.mediaType
    target.kind = uploaded.kind
    target.size = uploaded.size
    target.uploading = false
  } catch (e) {
    const target = attachments.value.find((a) => a.key === key)
    const msg = e instanceof ApiError ? e.message : 'Upload failed.'
    if (target) {
      target.uploading = false
      target.error = msg
    }
    toast.error(`Could not upload "${file.name}": ${msg}`)
  }
}

function removeAttachment(key: string) {
  const index = attachments.value.findIndex((a) => a.key === key)
  if (index < 0) return
  const [removed] = attachments.value.splice(index, 1)
  if (!removed) return
  revokePreview(removed)
  if (removed.attachmentId && props.threadId) {
    void deleteAttachment(props.threadId, removed.attachmentId).catch(() => {})
  }
}

function openFilePicker() {
  if (props.disabled) return
  fileInput.value?.click()
}

function onFileSelect(e: Event) {
  const input = e.target as HTMLInputElement
  if (input.files?.length) void addFiles(input.files)
  input.value = ''
}

function onPaste(e: ClipboardEvent) {
  const files = e.clipboardData?.files
  if (files && files.length > 0) {
    e.preventDefault()
    void addFiles(files)
  }
}

function onDragOver(e: DragEvent) {
  if (props.disabled) return
  if (e.dataTransfer?.types?.includes('Files')) {
    e.preventDefault()
    dragging.value = true
  }
}

function onDragLeave() {
  dragging.value = false
}

function onDrop(e: DragEvent) {
  dragging.value = false
  if (props.disabled) return
  const files = e.dataTransfer?.files
  if (files && files.length > 0) {
    e.preventDefault()
    void addFiles(files)
  }
}

/** The "@que" being typed right before the caret, if any (not inside a word or an address). */
const query = computed(() => /(?:^|[\s(])@([\w-]+(?: [\w-]*)*|)$/.exec(text.value.slice(0, caret.value))?.[1] ?? null)
const suggestions = computed(() => {
  const q = query.value?.toLowerCase()
  if (q === undefined || q === null || dismissed.value) return []
  const agentItems = (props.agents ?? [])
    .filter((a) => a.id.toLowerCase().startsWith(q) || a.displayName.toLowerCase().startsWith(q))
    .map((a) => ({ ...a, kind: 'agent' as const }))
  const personItems = (props.people ?? [])
    .filter((p) => p.id.toLowerCase().startsWith(q) || p.displayName.toLowerCase().startsWith(q))
    .map((p) => ({ ...p, kind: 'person' as const }))
  return [...agentItems, ...personItems]
})

/** A leading "/command" being typed on a single line, if any. */
const slashQuery = computed(() => /^\/([^\n]*)$/.exec(text.value.trimStart())?.[1] ?? null)
const commandSuggestions = computed(() => {
  const q = slashQuery.value?.toLowerCase()
  if (q === undefined || q === null || dismissed.value || !props.commands?.length) return []
  return props.commands.filter((c) => c.command.toLowerCase().startsWith(`/${q}`) || (q.length > 0 && c.command.slice(1).toLowerCase().includes(q)))
})
const activeMenu = computed<'command' | 'mention' | 'emoji' | null>(() =>
  commandSuggestions.value.length
    ? 'command'
    : suggestions.value.length
      ? 'mention'
      : emojiSuggestions.value.length
        ? 'emoji'
        : null,
)

/** A ":shortcode" being typed right before the caret (at least 2 chars after ":"). */
const emojiQuery = computed(() => /(?:^|[\s(]):([a-z0-9_+-]{2,})$/i.exec(text.value.slice(0, caret.value))?.[1] ?? null)
watch(emojiQuery, (q) => {
  if (q && emojiEntries.value.length === 0) {
    void loadEmojiData().then((loaded) => {
      emojiEntries.value = loaded
    })
  }
})
const emojiSuggestions = computed(() => {
  const q = emojiQuery.value
  if (!q || dismissed.value || !emojiEntries.value.length) return []
  return searchEmojis(emojiEntries.value, q, 8).map((e) => ({
    unicode: applySkinTone(e, skinTone.value),
    label: e.label,
    shortcode: e.shortcodes[0] ?? q,
  }))
})

function track(e: Event) {
  caret.value = (e.target as HTMLTextAreaElement).selectionStart ?? text.value.length
  dismissed.value = false
  const count =
    activeMenu.value === 'command'
      ? commandSuggestions.value.length
      : activeMenu.value === 'mention'
        ? suggestions.value.length
        : emojiSuggestions.value.length
  active.value = Math.min(active.value, Math.max(0, count - 1))
}

function pickCommand(index: number, runNow: boolean, box?: HTMLTextAreaElement | null) {
  const cmd = commandSuggestions.value[index]
  if (!cmd) return
  active.value = 0
  if (runNow && !cmd.needsArgument) {
    dismissed.value = false
    emit('send', cmd.command)
    text.value = ''
    return
  }
  dismissed.value = Boolean(cmd.needsArgument)
  text.value = cmd.command
  caret.value = cmd.command.length
  if (box) {
    box.value = cmd.command
    box.focus()
    box.setSelectionRange(caret.value, caret.value)
  } else {
    void focus()
  }
}

function pick(index: number, box?: HTMLTextAreaElement | null) {
  const target = suggestions.value[index]
  if (!target || query.value === null) return
  const start = caret.value - query.value.length - 1
  const token = target.kind === 'person' ? target.displayName : target.id
  const insert = `@${token} `
  text.value = text.value.slice(0, start) + insert + text.value.slice(caret.value)
  caret.value = start + insert.length
  active.value = 0
  dismissed.value = true
  if (box) {
    box.value = text.value
    box.setSelectionRange(caret.value, caret.value)
  }
}

function pickEmoji(index: number, box?: HTMLTextAreaElement | null) {
  const target = emojiSuggestions.value[index]
  if (!target || emojiQuery.value === null) return
  const start = caret.value - emojiQuery.value.length - 1
  const insert = target.unicode
  text.value = text.value.slice(0, start) + insert + text.value.slice(caret.value)
  caret.value = start + insert.length
  active.value = 0
  dismissed.value = true
  recordRecent(target.unicode)
  if (box) {
    box.value = text.value
    box.setSelectionRange(caret.value, caret.value)
  }
}
const remaining = computed(() => MAX - text.value.length)
const readyAttachments = computed(() => attachments.value.filter((a) => !a.uploading && !a.error))
const hasUploading = computed(() => attachments.value.some((a) => a.uploading))
const hasError = computed(() => attachments.value.some((a) => Boolean(a.error)))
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
  const staged = readyAttachments.value
  if (staged.length > 0) {
    emit('send', text.value, staged)
    for (const item of attachments.value) revokePreview(item)
    attachments.value = []
  } else {
    emit('send', text.value)
  }
  text.value = ''
  launched.value = true
  setTimeout(() => (launched.value = false), 450)
}

/** Puts the caret at the end of the draft, ready to send or carry on typing. */
async function focus() {
  await nextTick()
  const box = form.value?.querySelector('textarea')
  if (!box) return
  box.focus()
  box.setSelectionRange(box.value.length, box.value.length)
  caret.value = box.value.length
}
defineExpose({ focus })

/** On a phone the keyboard opens over the page: once it has, make sure the box being typed in is in view. */
function onFocus(e: FocusEvent) {
  if (!window.matchMedia?.('(max-width: 1023px)').matches) return
  const box = e.target as HTMLTextAreaElement
  requestAnimationFrame(() => box.scrollIntoView({ block: 'end' }))
}

/** Enter sends; Shift+Enter is a new line; never send mid-composition (IME). */
function onKeydown(e: KeyboardEvent) {
  const box = e.target as HTMLTextAreaElement | null
  if (activeMenu.value && !e.isComposing) {
    const count =
      activeMenu.value === 'command'
        ? commandSuggestions.value.length
        : activeMenu.value === 'mention'
          ? suggestions.value.length
          : emojiSuggestions.value.length
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault()
      active.value = (active.value + (e.key === 'ArrowDown' ? 1 : count - 1)) % count
      return
    }
    if (e.key === 'Enter' || e.key === 'Tab') {
      e.preventDefault()
      if (activeMenu.value === 'command') pickCommand(active.value, e.key === 'Enter', box)
      else if (activeMenu.value === 'mention') pick(active.value, box)
      else pickEmoji(active.value, box)
      return
    }
    if (e.key === 'Escape') {
      e.preventDefault()
      dismissed.value = true
      return
    }
  }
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
          class="group relative flex max-w-52 items-center gap-2 rounded-xl border bg-muted/40 p-1.5 pr-7 text-xs"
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
            <span v-else class="text-muted-foreground tabular-nums">{{ formatSize(item.size) }}</span>
          </div>
          <button
            type="button"
            class="absolute top-1 right-1 grid size-5 place-items-center rounded-full text-muted-foreground hover:bg-background hover:text-foreground"
            :aria-label="`Remove ${item.fileName}`"
            @click="removeAttachment(item.key)"
          >
            <X class="size-3" />
          </button>
        </div>
      </div>
      <div class="w-full">
        <label for="composer" class="sr-only">Message</label>
        <Textarea
          id="composer"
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
      <div class="flex items-center justify-between gap-2 pt-0.5">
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
            class="shrink-0 rounded-pill text-muted-foreground hover:text-foreground"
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
              'shrink-0 rounded-pill text-muted-foreground hover:text-foreground',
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
              'shrink-0 rounded-pill text-muted-foreground hover:text-foreground',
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
              'shrink-0 rounded-pill',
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
              'shrink-0 rounded-pill',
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
          <Button type="submit" size="icon-sm" class="send rounded-pill" :class="{ 'is-launched': launched }" :disabled="!canSend" aria-label="Send">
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
