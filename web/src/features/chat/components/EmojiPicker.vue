<script setup lang="ts">
import { Search, X } from '@lucide/vue'
import { computed, nextTick, onMounted, ref, shallowRef, useTemplateRef } from 'vue'
import { cn } from '@/shared/lib/utils'
import { Button } from '@/shared/ui/button'
import { Input } from '@/shared/ui/input'
import { useEmojiPrefs } from '../composables/useEmojiPrefs'
import {
  applySkinTone,
  EMOJI_CATEGORIES,
  loadEmojiData,
  searchEmojis,
  type EmojiEntry,
  type SkinTone,
} from '../lib/emojiData'

const emit = defineEmits<{
  select: [emoji: string]
  close: []
}>()

const SKIN_TONE_SWATCHES: { tone: SkinTone; label: string; sample: string }[] = [
  { tone: 0, label: 'Default skin tone', sample: '👋' },
  { tone: 1, label: 'Light skin tone', sample: '👋🏻' },
  { tone: 2, label: 'Medium-light skin tone', sample: '👋🏼' },
  { tone: 3, label: 'Medium skin tone', sample: '👋🏽' },
  { tone: 4, label: 'Medium-dark skin tone', sample: '👋🏾' },
  { tone: 5, label: 'Dark skin tone', sample: '👋🏿' },
]

const { recentEmojis, skinTone, recordRecent, setSkinTone } = useEmojiPrefs()

const query = ref('')
const entries = shallowRef<EmojiEntry[]>([])
const loading = ref(true)
const activeCategory = ref<'recent' | number>(recentEmojis.value.length > 0 ? 'recent' : 0)
const pickerEl = useTemplateRef<HTMLElement>('pickerEl')

const entryByUnicode = computed(() => {
  const map = new Map<string, EmojiEntry>()
  for (const e of entries.value) {
    map.set(e.unicode, e)
    if (e.skins) {
      for (const s of e.skins) map.set(s.unicode, e)
    }
  }
  return map
})

const displayedEmojis = computed(() => {
  const trimmed = query.value.trim()
  if (trimmed) {
    return searchEmojis(entries.value, trimmed, 64).map((e) => ({
      unicode: applySkinTone(e, skinTone.value),
      label: e.label,
    }))
  }
  if (activeCategory.value === 'recent') {
    return recentEmojis.value.map((unicode) => ({
      unicode,
      label: entryByUnicode.value.get(unicode)?.label ?? unicode,
    }))
  }
  return entries.value
    .filter((e) => e.group === activeCategory.value)
    .map((e) => ({
      unicode: applySkinTone(e, skinTone.value),
      label: e.label,
    }))
})

function selectEmoji(unicode: string) {
  recordRecent(unicode)
  emit('select', unicode)
}

onMounted(async () => {
  void loadEmojiData()
    .then((loaded) => {
      entries.value = loaded
    })
    .finally(() => {
      loading.value = false
    })
  await nextTick()
  if (typeof window === 'undefined' || !window.matchMedia || window.matchMedia('(pointer: fine)').matches) {
    pickerEl.value?.querySelector('input')?.focus()
  }
})
</script>

<template>
  <div
    ref="pickerEl"
    data-emoji-picker
    class="w-full rounded-xl border border-border bg-popover p-2.5 text-popover-foreground shadow-lg sm:w-80"
    role="dialog"
    aria-label="Emoji picker"
    @keydown.escape.stop="emit('close')"
  >
    <div class="mb-2 flex items-center gap-1.5">
      <div class="relative flex-1">
        <Search class="pointer-events-none absolute left-2.5 top-1/2 size-3.5 -translate-y-1/2 text-muted-foreground" />
        <Input
          v-model="query"
          type="search"
          placeholder="Search emoji…"
          class="h-8 pl-8 text-sm"
          aria-label="Search emoji"
        />
      </div>
      <Button
        type="button"
        variant="ghost"
        size="icon-sm"
        aria-label="Close emoji picker"
        @click="emit('close')"
      >
        <X class="size-4" />
      </Button>
    </div>

    <div v-if="!query.trim()" class="mb-2 flex items-center gap-1 overflow-x-auto pb-1" role="tablist" aria-label="Emoji categories">
      <button
        v-for="cat in EMOJI_CATEGORIES"
        :key="String(cat.id)"
        type="button"
        role="tab"
        :aria-selected="activeCategory === cat.id"
        :class="cn(
          'shrink-0 rounded-md px-2 py-1 text-[11px] font-medium transition-colors',
          activeCategory === cat.id
            ? 'bg-accent text-accent-foreground'
            : 'text-muted-foreground hover:bg-muted hover:text-foreground',
        )"
        @click="activeCategory = cat.id"
      >
        {{ cat.label }}
      </button>
    </div>

    <div class="max-h-56 overflow-y-auto pr-0.5">
      <p v-if="loading && entries.length === 0" class="py-6 text-center text-xs text-muted-foreground">
        Loading emojis…
      </p>
      <p v-else-if="displayedEmojis.length === 0" class="py-6 text-center text-xs text-muted-foreground">
        {{ activeCategory === 'recent' && !query.trim() ? 'No recent emojis yet.' : 'No emojis found.' }}
      </p>
      <div v-else class="grid grid-cols-8 gap-0.5">
        <button
          v-for="item in displayedEmojis"
          :key="item.unicode"
          type="button"
          class="grid aspect-square place-items-center rounded-md text-xl pointer-coarse:text-2xl leading-none hover:bg-accent focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
          :title="item.label"
          :aria-label="item.label"
          @click="selectEmoji(item.unicode)"
        >
          {{ item.unicode }}
        </button>
      </div>
    </div>

    <div class="mt-2 flex items-center justify-between border-t border-border/60 pt-2">
      <span class="text-[11px] text-muted-foreground">Skin tone</span>
      <div class="flex flex-wrap items-center gap-0.5" role="group" aria-label="Skin tone selector">
        <button
          v-for="swatch in SKIN_TONE_SWATCHES"
          :key="swatch.tone"
          type="button"
          :aria-label="swatch.label"
          :aria-pressed="skinTone === swatch.tone"
          :title="swatch.label"
          :class="cn(
            'grid size-6 place-items-center rounded-md text-sm leading-none transition-colors pointer-coarse:min-h-11 pointer-coarse:min-w-11',
            skinTone === swatch.tone ? 'bg-accent ring-1 ring-ring' : 'hover:bg-muted',
          )"
          @click="setSkinTone(swatch.tone)"
        >
          {{ swatch.sample }}
        </button>
      </div>
    </div>
  </div>
</template>
