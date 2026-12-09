import { markRaw, onScopeDispose, ref, computed, type Ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { deleteAttachment, uploadAttachment } from '../api'
import type { AttachmentKind, ComposerAttachment } from '../types'

export interface UseComposerAttachmentsOptions {
  threadId: Ref<string | null | undefined>
  disabled: Ref<boolean | undefined>
  maxAttachments: Ref<number>
  maxFileBytes: Ref<number>
  fileInput: Readonly<Ref<HTMLInputElement | null>>
}

function kindForFile(file: File): AttachmentKind {
  const mime = file.type.toLowerCase()
  if (mime.startsWith('image/')) return 'Image'
  if (mime.startsWith('audio/')) return 'Audio'
  const ext = file.name.split('.').pop()?.toLowerCase()
  if (ext && ['png', 'jpg', 'jpeg', 'gif', 'webp'].includes(ext)) return 'Image'
  if (ext && ['mp3', 'wav', 'ogg', 'webm', 'm4a', 'flac'].includes(ext)) return 'Audio'
  return 'File'
}

export function formatAttachmentSize(bytes: number): string {
  if (bytes < 1_024) return `${bytes} B`
  if (bytes < 1_048_576) return `${Math.max(1, Math.floor(bytes / 1_024))} KB`
  return `${(bytes / 1_048_576).toFixed(1)} MB`
}

function revokePreview(item: ComposerAttachment) {
  if (item.previewUrl && typeof URL.revokeObjectURL === 'function') {
    URL.revokeObjectURL(item.previewUrl)
  }
}

export function useComposerAttachments(options: UseComposerAttachmentsOptions) {
  const { threadId, disabled, maxAttachments, maxFileBytes, fileInput } = options

  const dragging = ref(false)
  const attachments = ref<ComposerAttachment[]>([])

  const readyAttachments = computed(() => attachments.value.filter((a) => !a.uploading && !a.error))
  const hasUploading = computed(() => attachments.value.some((a) => a.uploading))
  const hasError = computed(() => attachments.value.some((a) => Boolean(a.error)))

  function clearAttachments(deleteDrafts = false) {
    const current = attachments.value
    attachments.value = []
    for (const item of current) {
      revokePreview(item)
      if (deleteDrafts && item.attachmentId && threadId.value) {
        void deleteAttachment(threadId.value, item.attachmentId).catch(() => {})
      }
    }
  }

  function takeAttachmentsForSend(): ComposerAttachment[] {
    const staged = [...readyAttachments.value]
    if (staged.length > 0) {
      const stagedKeys = new Set(staged.map((a) => a.key))
      for (const item of attachments.value) {
        if (!stagedKeys.has(item.key)) revokePreview(item)
      }
      attachments.value = []
    }
    return staged
  }

  function commitSentAttachments(staged: ComposerAttachment[]) {
    for (const item of staged) revokePreview(item)
  }

  function restoreAttachments(staged: ComposerAttachment[]) {
    if (!staged.length) return
    const existingKeys = new Set(attachments.value.map((a) => a.key))
    const next = [...attachments.value]
    for (const item of staged) {
      if (next.length >= maxAttachments.value) {
        revokePreview(item)
        continue
      }
      if (!existingKeys.has(item.key)) {
        existingKeys.add(item.key)
        next.push(item)
      }
    }
    attachments.value = next
  }

  watch(threadId, (next, prev) => {
    // Switching between existing threads drops unposted drafts; creating a new thread (null -> id) keeps staged files for send.
    if (prev && next !== prev) clearAttachments(false)
  })

  onScopeDispose(() => {
    for (const item of attachments.value) revokePreview(item)
  })

  async function uploadIntoEntry(targetThreadId: string, key: string, file: File) {
    try {
      const uploaded = await uploadAttachment(targetThreadId, file)
      const target = attachments.value.find((a) => a.key === key)
      if (!target) {
        // User removed it while upload was in flight: clean up server draft.
        void deleteAttachment(targetThreadId, uploaded.attachmentId).catch(() => {})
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

  async function addFiles(list: FileList | File[]) {
    if (disabled.value) return
    const incoming = Array.from(list)
    for (const file of incoming) {
      if (attachments.value.length >= maxAttachments.value) {
        toast.error(`You can attach up to ${maxAttachments.value} files per message.`)
        break
      }
      if (file.size <= 0) {
        toast.error(`"${file.name}" is empty and cannot be attached.`)
        continue
      }
      if (file.size > maxFileBytes.value) {
        toast.error(`"${file.name}" exceeds the ${formatAttachmentSize(maxFileBytes.value)} limit.`)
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
        uploading: Boolean(threadId.value),
        error: null,
      }
      attachments.value.push(entry)

      if (threadId.value) {
        void uploadIntoEntry(threadId.value, key, file)
      }
    }
  }

  function removeAttachment(key: string) {
    const index = attachments.value.findIndex((a) => a.key === key)
    if (index < 0) return
    const [removed] = attachments.value.splice(index, 1)
    if (!removed) return
    revokePreview(removed)
    if (removed.attachmentId && threadId.value) {
      void deleteAttachment(threadId.value, removed.attachmentId).catch(() => {})
    }
  }

  function openFilePicker() {
    if (disabled.value) return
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
    if (disabled.value) return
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
    if (disabled.value) return
    const files = e.dataTransfer?.files
    if (files && files.length > 0) {
      e.preventDefault()
      void addFiles(files)
    }
  }

  return {
    attachments,
    dragging,
    readyAttachments,
    hasUploading,
    hasError,
    addFiles,
    removeAttachment,
    clearAttachments,
    takeAttachmentsForSend,
    commitSentAttachments,
    restoreAttachments,
    openFilePicker,
    onFileSelect,
    onPaste,
    onDragOver,
    onDragLeave,
    onDrop,
  }
}
