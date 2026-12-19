<script setup lang="ts">
import { ArrowUpRight, Check, Copy, Pencil, Plus, Share2, SmilePlus, Square, Trash2, Volume2 } from '@lucide/vue'
import { onClickOutside, onKeyStroke, useClipboard } from '@vueuse/core'
import { defineAsyncComponent, ref, useTemplateRef } from 'vue'
import { cn } from '@/shared/lib/utils'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { QUICK_REACT_EMOJIS } from '../lib/emojiData'

const EmojiPicker = defineAsyncComponent(() => import('./EmojiPicker.vue'))

const props = defineProps<{
  mine?: boolean
  canReact?: boolean
  canEdit?: boolean
  canDelete?: boolean
  canShare?: boolean
  canListen?: boolean
  canEscalate?: boolean
  escalationLabel?: string | null
  escalating?: boolean
  ttsLoading?: boolean
  ttsPlaying?: boolean
  copyText?: string
}>()

const emit = defineEmits<{
  toggleReaction: [emoji: string]
  startEdit: []
  delete: []
  share: []
  toggleListen: []
  escalate: []
}>()

const menuOpen = defineModel<boolean>('menuOpen', { default: false })
const pickerOpen = defineModel<boolean>('pickerOpen', { default: false })
const confirmingDelete = ref(false)
const container = useTemplateRef<HTMLElement>('reactionContainerEl')
const { copy, copied } = useClipboard({ copiedDuring: 1500, legacy: true })

function copyMessage() {
  if (!props.copyText) return
  void copy(props.copyText)
}

function closeReactionMenus() {
  menuOpen.value = false
  pickerOpen.value = false
}

function toggleReactionMenu() {
  menuOpen.value = !menuOpen.value
  if (menuOpen.value) pickerOpen.value = false
}

function openReactionPicker() {
  menuOpen.value = false
  pickerOpen.value = true
}

function selectReaction(emoji: string) {
  closeReactionMenus()
  emit('toggleReaction', emoji)
}

function confirmDelete() {
  confirmingDelete.value = false
  emit('delete')
}

onClickOutside(container, () => {
  if (menuOpen.value || pickerOpen.value) closeReactionMenus()
})

onKeyStroke('Escape', () => {
  if (menuOpen.value || pickerOpen.value) closeReactionMenus()
})
</script>

<template>
  <div
    ref="reactionContainerEl"
    :class="cn('relative flex flex-wrap items-center gap-1 px-1 transition-opacity', mine && 'justify-end', (confirmingDelete || ttsPlaying || ttsLoading || escalating || menuOpen || pickerOpen || copied) ? 'opacity-100' : 'opacity-0 group-hover/message:opacity-100 focus-within:opacity-100 pointer-coarse:opacity-100')"
  >
    <Button
      v-if="canReact && !confirmingDelete"
      type="button"
      variant="ghost"
      size="sm"
      data-react-button
      class="h-6 px-2 text-xs text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:px-3"
      aria-label="Add reaction"
      :aria-expanded="menuOpen || pickerOpen"
      @click="toggleReactionMenu"
    >
      <SmilePlus class="size-3" />
      React
    </Button>
    <div
      v-if="menuOpen && canReact"
      data-quick-react-bar
      :class="cn('absolute bottom-full z-20 mb-1 flex max-w-[calc(100vw-2rem)] items-center gap-0.5 rounded-xl border border-border bg-popover p-1 text-popover-foreground shadow-lg', mine ? 'right-0' : 'left-0')"
      role="toolbar"
      aria-label="Quick reactions"
    >
      <button
        v-for="emoji in QUICK_REACT_EMOJIS"
        :key="emoji"
        type="button"
        class="grid size-7 place-items-center rounded-lg text-base leading-none hover:bg-accent pointer-coarse:min-h-11 pointer-coarse:min-w-11 pointer-coarse:text-xl"
        :aria-label="`React with ${emoji}`"
        @click="selectReaction(emoji)"
      >
        {{ emoji }}
      </button>
      <button
        type="button"
        data-open-reaction-picker
        class="grid size-7 place-items-center rounded-lg text-muted-foreground hover:bg-accent hover:text-foreground pointer-coarse:min-h-11 pointer-coarse:min-w-11"
        aria-label="More emojis"
        title="More emojis"
        @click="openReactionPicker"
      >
        <Plus class="size-3.5" />
      </button>
    </div>
    <div
      v-if="pickerOpen && canReact"
      class="fixed inset-0 z-40 bg-overlay/40 sm:hidden"
      aria-hidden="true"
      @click="pickerOpen = false"
    />
    <EmojiPicker
      v-if="pickerOpen && canReact"
      :class="cn('fixed inset-x-2 bottom-2 z-50 mx-auto max-w-md sm:absolute sm:inset-auto sm:bottom-full sm:mb-1 sm:w-80', mine ? 'sm:right-0' : 'sm:left-0')"
      @select="selectReaction"
      @close="pickerOpen = false"
    />
    <Button
      v-if="copyText && !confirmingDelete"
      type="button"
      variant="ghost"
      size="sm"
      data-copy-message
      class="h-6 px-2 text-xs text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:px-3"
      aria-label="Copy message"
      @click="copyMessage"
    >
      <Check v-if="copied" class="size-3" />
      <Copy v-else class="size-3" />
      {{ copied ? 'Copied' : 'Copy' }}
    </Button>
    <Button v-if="canEdit && !confirmingDelete" type="button" variant="ghost" size="sm" data-edit-message class="h-6 px-2 text-xs text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:px-3" @click="emit('startEdit')">
      <Pencil class="size-3" />
      Edit
    </Button>
    <Button v-if="canDelete && !confirmingDelete" type="button" variant="ghost" size="sm" data-delete-message class="h-6 px-2 text-xs text-muted-foreground hover:text-destructive pointer-coarse:min-h-11 pointer-coarse:px-3" @click="confirmingDelete = true">
      <Trash2 class="size-3" />
      Delete
    </Button>
    <template v-if="canDelete && confirmingDelete">
      <span class="px-1 text-xs text-muted-foreground">Delete?</span>
      <Button type="button" variant="destructive" size="sm" data-confirm-delete class="h-6 px-2 text-xs pointer-coarse:min-h-11 pointer-coarse:px-3" @click="confirmDelete">
        Confirm
      </Button>
      <Button type="button" variant="ghost" size="sm" data-cancel-delete class="h-6 px-2 text-xs text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:px-3" @click="confirmingDelete = false">
        Cancel
      </Button>
    </template>
    <Button v-if="canListen" type="button" variant="ghost" size="sm" data-listen-message class="h-6 px-2 text-xs text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:px-3" :disabled="ttsLoading" @click="emit('toggleListen')">
      <Spinner v-if="ttsLoading" class="size-3" />
      <Square v-else-if="ttsPlaying" class="size-3 fill-current" />
      <Volume2 v-else class="size-3" />
      {{ ttsPlaying ? 'Stop' : 'Listen' }}
    </Button>
    <Button v-if="canEscalate && !confirmingDelete" type="button" variant="ghost" size="sm" data-escalate-turn class="h-6 px-2 text-xs text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:px-3" :disabled="escalating" @click="emit('escalate')">
      <Spinner v-if="escalating" class="size-3" />
      <ArrowUpRight v-else class="size-3" />
      {{ escalating ? 'Retrying…' : `Retry with ${escalationLabel || 'stronger model'}` }}
    </Button>
    <Button v-if="canShare" type="button" variant="ghost" size="sm" data-share-message class="h-6 px-2 text-xs text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:px-3" @click="emit('share')">
      <Share2 class="size-3" />
      Share to room
    </Button>
  </div>
</template>
