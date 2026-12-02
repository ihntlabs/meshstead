<script setup lang="ts">
import { ArrowUp } from '@lucide/vue'
import { computed, nextTick, ref, useTemplateRef } from 'vue'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { Textarea } from '@/shared/ui/textarea'
import MentionMenu from './MentionMenu.vue'
import SlashCommandMenu, { type SlashCommand } from './SlashCommandMenu.vue'

const MAX = 64_000

type Mentionable = { id: string; displayName: string }

const props = defineProps<{ disabled?: boolean; busy?: boolean; placeholder?: string; agents?: Mentionable[]; commands?: SlashCommand[] }>()
const emit = defineEmits<{ send: [text: string] }>()
/** The draft. A parent may bind it (a starter prompt fills it); unbound, the composer keeps its own. */
const text = defineModel<string>({ default: '' })
const form = useTemplateRef<HTMLFormElement>('formEl')
/** True for a moment after a send, while the arrow takes off. */
const launched = ref(false)
const caret = ref(0)
const active = ref(0)
const dismissed = ref(false)

/** The "@que" being typed right before the caret, if any (not inside a word or an address). */
const query = computed(() => /(?:^|[\s(])@([\w-]*)$/.exec(text.value.slice(0, caret.value))?.[1] ?? null)
const suggestions = computed(() => {
  const q = query.value?.toLowerCase()
  if (q === undefined || q === null || dismissed.value || !props.agents?.length) return []
  return props.agents.filter((a) => a.id.startsWith(q) || a.displayName.toLowerCase().startsWith(q))
})

/** A leading "/command" being typed on a single line, if any. */
const slashQuery = computed(() => /^\/([^\n]*)$/.exec(text.value.trimStart())?.[1] ?? null)
const commandSuggestions = computed(() => {
  const q = slashQuery.value?.toLowerCase()
  if (q === undefined || q === null || dismissed.value || !props.commands?.length) return []
  return props.commands.filter((c) => c.command.toLowerCase().startsWith(`/${q}`) || (q.length > 0 && c.command.slice(1).toLowerCase().includes(q)))
})
const activeMenu = computed<'command' | 'mention' | null>(() =>
  commandSuggestions.value.length ? 'command' : suggestions.value.length ? 'mention' : null,
)

function track(e: Event) {
  caret.value = (e.target as HTMLTextAreaElement).selectionStart ?? text.value.length
  dismissed.value = false
  const count = activeMenu.value === 'command' ? commandSuggestions.value.length : suggestions.value.length
  active.value = Math.min(active.value, Math.max(0, count - 1))
}

function pickCommand(index: number, runNow: boolean, box?: HTMLTextAreaElement | null) {
  const cmd = commandSuggestions.value[index]
  if (!cmd) return
  active.value = 0
  dismissed.value = false
  if (runNow) {
    emit('send', cmd.command)
    text.value = ''
    return
  }
  text.value = cmd.command
  caret.value = cmd.command.length
  if (box) {
    box.value = cmd.command
    box.setSelectionRange(caret.value, caret.value)
  }
}

function pick(index: number, box?: HTMLTextAreaElement | null) {
  const agent = suggestions.value[index]
  if (!agent || query.value === null) return
  const start = caret.value - query.value.length - 1
  const insert = `@${agent.id} `
  text.value = text.value.slice(0, start) + insert + text.value.slice(caret.value)
  caret.value = start + insert.length
  active.value = 0
  if (box) {
    box.value = text.value
    box.setSelectionRange(caret.value, caret.value)
  }
}
const remaining = computed(() => MAX - text.value.length)
const canSend = computed(() => !props.disabled && text.value.trim().length > 0 && remaining.value >= 0)

function submit() {
  if (!canSend.value) return
  emit('send', text.value)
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
    const count = activeMenu.value === 'command' ? commandSuggestions.value.length : suggestions.value.length
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault()
      active.value = (active.value + (e.key === 'ArrowDown' ? 1 : count - 1)) % count
      return
    }
    if (e.key === 'Enter' || e.key === 'Tab') {
      e.preventDefault()
      if (activeMenu.value === 'command') pickCommand(active.value, e.key === 'Enter', box)
      else pick(active.value, box)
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
  <form ref="formEl" class="flex flex-col gap-1.5" @submit.prevent="submit">
    <div class="relative flex items-end gap-1.5 rounded-composer border border-input bg-card p-1.5 shadow-soft transition-[border-color,box-shadow] focus-within:border-ring focus-within:ring-3 focus-within:ring-ring/25 has-[textarea:disabled]:opacity-60">
      <SlashCommandMenu v-if="activeMenu === 'command'" :items="commandSuggestions" :active="active" @pick="(i) => pickCommand(i, true)" />
      <MentionMenu v-else-if="activeMenu === 'mention'" :items="suggestions" :active="active" @pick="(i) => pick(i)" />
      <label for="composer" class="sr-only">Message</label>
      <Textarea
        id="composer"
        v-model="text"
        class="max-h-[40dvh] min-h-11 resize-none rounded-xl border-0 bg-transparent px-3 py-2.5 shadow-none focus-visible:ring-0 disabled:bg-transparent dark:bg-transparent dark:disabled:bg-transparent"
        :placeholder="placeholder ?? 'Write a message'"
        :disabled="disabled"
        rows="1"
        :aria-expanded="activeMenu !== null"
        @keydown="onKeydown"
        @focus="onFocus"
        @input="track"
        @click="track"
        @keyup="track"
      />
      <Button type="submit" size="icon-lg" class="send rounded-pill" :class="{ 'is-launched': launched }" :disabled="!canSend" aria-label="Send">
        <Spinner v-if="busy" />
        <ArrowUp v-else class="send-arrow" />
      </Button>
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
