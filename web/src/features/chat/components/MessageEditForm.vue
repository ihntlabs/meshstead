<script setup lang="ts">
import { computed, nextTick, onMounted, ref, useTemplateRef } from 'vue'
import { Button } from '@/shared/ui/button'
import { Textarea } from '@/shared/ui/textarea'

const props = defineProps<{
  initialText: string
  canResend?: boolean
  willBranchOnResend?: boolean
  busy?: boolean
}>()

const emit = defineEmits<{
  save: [text: string]
  resend: [text: string]
  cancel: []
}>()

const editText = ref(props.initialText)
const editBox = useTemplateRef<HTMLElement>('editBoxEl')

const modEnterLabel =
  typeof navigator !== 'undefined' && /Mac|iPhone|iPad|iPod/i.test(navigator.platform)
    ? '⌘Enter'
    : 'Ctrl+Enter'

const shortcutHint = computed(() =>
  props.canResend
    ? `Enter to save · ${modEnterLabel} to resend · Esc to cancel`
    : 'Enter to save · Esc to cancel',
)

onMounted(async () => {
  await nextTick()
  // Focus on desktop and jsdom (where matchMedia is undefined); skip on coarse touch screens to avoid unexpected keyboard jump.
  if (!window.matchMedia?.('(pointer: coarse)').matches) {
    editBox.value?.querySelector('textarea')?.focus()
  }
})

function save() {
  if (props.busy) return
  const trimmed = editText.value.trim()
  if (!trimmed) return
  emit('save', trimmed)
}

function resend() {
  if (props.busy || !props.canResend) return
  const trimmed = editText.value.trim()
  if (!trimmed) return
  emit('resend', trimmed)
}

function onModEnter() {
  if (props.canResend) resend()
}
</script>

<template>
  <div ref="editBoxEl" class="w-full max-w-xl space-y-2 rounded-2xl border border-border bg-background/80 p-3">
    <Textarea
      v-model="editText"
      rows="2"
      class="min-h-16 resize-y text-sm"
      aria-label="Edit message"
      @keydown.enter.exact.prevent="save"
      @keydown.ctrl.enter.prevent="onModEnter"
      @keydown.meta.enter.prevent="onModEnter"
      @keydown.escape.prevent="emit('cancel')"
    />
    <p v-if="canResend && willBranchOnResend" data-edit-branch-hint class="text-xs text-muted-foreground">
      Resending from here starts a new branch so later messages stay intact.
    </p>
    <div class="flex flex-wrap items-center justify-between gap-2">
      <span class="text-[11px] text-muted-foreground">{{ shortcutHint }}</span>
      <div class="flex flex-wrap items-center gap-1.5">
        <Button type="button" variant="ghost" size="sm" class="h-7 px-2.5 text-xs pointer-coarse:min-h-11" @click="emit('cancel')">
          Cancel
        </Button>
        <Button type="button" variant="outline" size="sm" class="h-7 px-2.5 text-xs pointer-coarse:min-h-11" :disabled="!editText.trim() || busy" @click="save">
          Save
        </Button>
        <Button
          v-if="canResend"
          type="button"
          size="sm"
          data-save-and-resend
          class="h-7 px-2.5 text-xs pointer-coarse:min-h-11"
          :disabled="!editText.trim() || busy"
          @click="resend"
        >
          Save &amp; resend
        </Button>
      </div>
    </div>
  </div>
</template>
