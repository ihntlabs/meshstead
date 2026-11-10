<script setup lang="ts">
import { ArrowUp } from '@lucide/vue'
import { computed, ref } from 'vue'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { Textarea } from '@/shared/ui/textarea'

const MAX = 64_000

const props = defineProps<{ disabled?: boolean; busy?: boolean; placeholder?: string }>()
const emit = defineEmits<{ send: [text: string] }>()
const text = ref('')
const remaining = computed(() => MAX - text.value.length)
const canSend = computed(() => !props.disabled && text.value.trim().length > 0 && remaining.value >= 0)

function submit() {
  if (!canSend.value) return
  emit('send', text.value)
  text.value = ''
}

/** Enter sends; Shift+Enter is a new line; never send mid-composition (IME). */
function onKeydown(e: KeyboardEvent) {
  if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
    e.preventDefault()
    submit()
  }
}
</script>

<template>
  <form class="flex flex-col gap-1.5" @submit.prevent="submit">
    <div class="flex items-end gap-2">
      <label for="composer" class="sr-only">Message</label>
      <Textarea
        id="composer"
        v-model="text"
        class="max-h-[40dvh] min-h-12 resize-none"
        :placeholder="placeholder ?? 'Write a message'"
        :disabled="disabled"
        rows="1"
        @keydown="onKeydown"
      />
      <Button type="submit" size="icon-lg" class="mb-0.5" :disabled="!canSend" aria-label="Send">
        <Spinner v-if="busy" />
        <ArrowUp v-else />
      </Button>
    </div>
    <p v-if="remaining < 2000" class="text-xs text-muted-foreground" :class="{ 'text-destructive': remaining < 0 }">
      {{ remaining < 0 ? `${-remaining} characters over the limit` : `${remaining} characters left` }}
    </p>
  </form>
</template>
