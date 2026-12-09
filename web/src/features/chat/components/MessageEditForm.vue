<script setup lang="ts">
import { nextTick, onMounted, ref, useTemplateRef } from 'vue'
import { Button } from '@/shared/ui/button'
import { Textarea } from '@/shared/ui/textarea'

const props = defineProps<{
  initialText: string
}>()

const emit = defineEmits<{
  save: [text: string]
  cancel: []
}>()

const editText = ref(props.initialText)
const editBox = useTemplateRef<HTMLElement>('editBoxEl')

onMounted(async () => {
  await nextTick()
  editBox.value?.querySelector('textarea')?.focus()
})

function save() {
  const trimmed = editText.value.trim()
  if (!trimmed) return
  emit('save', trimmed)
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
      @keydown.escape.prevent="emit('cancel')"
    />
    <div class="flex items-center justify-between gap-2">
      <span class="text-[11px] text-muted-foreground">Enter to save · Esc to cancel</span>
      <div class="flex items-center gap-1.5">
        <Button type="button" variant="ghost" size="sm" class="h-7 px-2.5 text-xs" @click="emit('cancel')">
          Cancel
        </Button>
        <Button type="button" size="sm" class="h-7 px-2.5 text-xs" :disabled="!editText.trim()" @click="save">
          Save
        </Button>
      </div>
    </div>
  </div>
</template>
