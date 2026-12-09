import { computed, ref, shallowRef, type Ref, watch } from 'vue'
import { useEmojiPrefs } from './useEmojiPrefs'
import { applySkinTone, loadEmojiData, searchEmojis, type EmojiEntry } from '../lib/emojiData'
import type { SlashCommand } from '../components/SlashCommandMenu.vue'

export interface Mentionable {
  id: string
  displayName: string
}

export interface UseComposerAutocompleteOptions {
  text: Ref<string>
  agents: Ref<Mentionable[] | undefined>
  people: Ref<Mentionable[] | undefined>
  commands: Ref<SlashCommand[] | undefined>
  onRunCommand: (command: string) => void
  onFocusComposer: () => void | Promise<void>
}

export function useComposerAutocomplete(options: UseComposerAutocompleteOptions) {
  const { text, agents, people, commands, onRunCommand, onFocusComposer } = options

  const { skinTone, recordRecent } = useEmojiPrefs()
  const emojiEntries = shallowRef<EmojiEntry[]>([])
  const caret = ref(0)
  const active = ref(0)
  const dismissed = ref(false)

  /** The "@que" being typed right before the caret, if any (not inside a word or an address). */
  const query = computed(() => /(?:^|[\s(])@([\w-]+(?: [\w-]*)*|)$/.exec(text.value.slice(0, caret.value))?.[1] ?? null)
  const suggestions = computed(() => {
    const q = query.value?.toLowerCase()
    if (q === undefined || q === null || dismissed.value) return []
    const agentItems = (agents.value ?? [])
      .filter((a) => a.id.toLowerCase().startsWith(q) || a.displayName.toLowerCase().startsWith(q))
      .map((a) => ({ ...a, kind: 'agent' as const }))
    const personItems = (people.value ?? [])
      .filter((p) => p.id.toLowerCase().startsWith(q) || p.displayName.toLowerCase().startsWith(q))
      .map((p) => ({ ...p, kind: 'person' as const }))
    return [...agentItems, ...personItems]
  })

  /** A leading "/command" being typed on a single line, if any. */
  const slashQuery = computed(() => /^\/([^\n]*)$/.exec(text.value.trimStart())?.[1] ?? null)
  const commandSuggestions = computed(() => {
    const q = slashQuery.value?.toLowerCase()
    if (q === undefined || q === null || dismissed.value || !commands.value?.length) return []
    return commands.value.filter(
      (c) => c.command.toLowerCase().startsWith(`/${q}`) || (q.length > 0 && c.command.slice(1).toLowerCase().includes(q)),
    )
  })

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

  const activeMenu = computed<'command' | 'mention' | 'emoji' | null>(() =>
    commandSuggestions.value.length
      ? 'command'
      : suggestions.value.length
        ? 'mention'
        : emojiSuggestions.value.length
          ? 'emoji'
          : null,
  )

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
      onRunCommand(cmd.command)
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
      void onFocusComposer()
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

  function handleAutocompleteKeydown(e: KeyboardEvent, box: HTMLTextAreaElement | null): boolean {
    if (!activeMenu.value || e.isComposing) return false
    const count =
      activeMenu.value === 'command'
        ? commandSuggestions.value.length
        : activeMenu.value === 'mention'
          ? suggestions.value.length
          : emojiSuggestions.value.length
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault()
      active.value = (active.value + (e.key === 'ArrowDown' ? 1 : count - 1)) % count
      return true
    }
    if (e.key === 'Enter' || e.key === 'Tab') {
      e.preventDefault()
      if (activeMenu.value === 'command') pickCommand(active.value, e.key === 'Enter', box)
      else if (activeMenu.value === 'mention') pick(active.value, box)
      else pickEmoji(active.value, box)
      return true
    }
    if (e.key === 'Escape') {
      e.preventDefault()
      dismissed.value = true
      return true
    }
    return false
  }

  return {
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
  }
}
