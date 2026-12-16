<script setup lang="ts">
import { Hash, MessageCircle, MessageSquare, Search, Send } from '@lucide/vue'
import { computed, ref, useId, useTemplateRef } from 'vue'
import { Input } from '@/shared/ui/input'

export type ChannelRailItem = {
  id: string
  label: string
  statusLabel: string
  tone: 'active' | 'muted' | 'paused'
  priority?: number
}

const props = withDefaults(defineProps<{
  items: ChannelRailItem[]
  searchThreshold?: number
}>(), {
  searchThreshold: 5,
})

const modelValue = defineModel<string>({ required: true })
const tabIdPrefix = useId()
const tabButtons = useTemplateRef<HTMLButtonElement[]>('tabButtons')
const query = ref('')

const sortedItems = computed(() =>
  props.items.toSorted((a, b) => {
    const pDiff = (b.priority ?? 0) - (a.priority ?? 0)
    if (pDiff !== 0) return pDiff
    return a.label.localeCompare(b.label)
  }),
)

const showSearch = computed(() => props.items.length > props.searchThreshold)

const filteredItems = computed(() => {
  const q = query.value.trim().toLowerCase()
  if (!q) return sortedItems.value
  return sortedItems.value.filter((item) =>
    item.label.toLowerCase().includes(q)
    || item.id.toLowerCase().includes(q)
    || item.statusLabel.toLowerCase().includes(q),
  )
})

const hasActiveItem = computed(() => filteredItems.value.some((item) => item.id === modelValue.value))

function onTabKeydown(event: KeyboardEvent, index: number) {
  const count = filteredItems.value.length
  if (count === 0) return

  let nextIndex: number
  switch (event.key) {
    case 'ArrowRight':
    case 'ArrowDown':
      nextIndex = (index + 1) % count
      break
    case 'ArrowLeft':
    case 'ArrowUp':
      nextIndex = (index - 1 + count) % count
      break
    case 'Home':
      nextIndex = 0
      break
    case 'End':
      nextIndex = count - 1
      break
    default:
      return
  }

  const nextItem = filteredItems.value[nextIndex]
  if (!nextItem) return

  event.preventDefault()
  modelValue.value = nextItem.id
  tabButtons.value?.find((el) => el.dataset.channelTab === nextItem.id)?.focus()
}

function dotClass(tone: ChannelRailItem['tone']) {
  if (tone === 'active') return 'bg-status-success'
  if (tone === 'paused') return 'bg-status-warning'
  return 'bg-muted-foreground/40'
}
</script>

<template>
  <div class="flex flex-col gap-6 md:flex-row md:items-start">
    <aside class="flex w-full flex-col gap-2 md:w-56 md:shrink-0">
      <div v-if="showSearch" class="relative">
        <Search class="pointer-events-none absolute top-1/2 left-2.5 size-3.5 -translate-y-1/2 text-muted-foreground" />
        <Input
          v-model="query"
          data-channel-search
          type="search"
          aria-label="Filter channels"
          placeholder="Filter channels…"
          class="h-8 pl-8 text-sm"
        />
      </div>

      <div
        role="tablist"
        aria-label="Channels"
        class="flex gap-1.5 overflow-x-auto pb-1 md:max-h-[calc(100vh-14rem)] md:flex-col md:overflow-x-visible md:overflow-y-auto md:pb-0"
      >
        <button
          v-for="(item, index) in filteredItems"
          :id="`${tabIdPrefix}-${item.id}`"
          :key="item.id"
          ref="tabButtons"
          role="tab"
          type="button"
          :aria-selected="item.id === modelValue ? 'true' : 'false'"
          :tabindex="item.id === modelValue || (!hasActiveItem && index === 0) ? 0 : -1"
          :data-channel-tab="item.id"
          class="flex shrink-0 items-center gap-2.5 rounded-xl px-3 py-2 text-left text-sm transition-colors outline-none focus-visible:ring-3 focus-visible:ring-ring/50 md:w-full"
          :class="item.id === modelValue
            ? 'bg-secondary font-medium text-foreground shadow-xs'
            : 'text-muted-foreground hover:bg-secondary/50 hover:text-foreground'"
          @click="modelValue = item.id"
          @keydown="onTabKeydown($event, index)"
        >
          <Send v-if="item.id === 'telegram'" class="size-4 shrink-0" />
          <MessageCircle v-else-if="item.id === 'discord'" class="size-4 shrink-0" />
          <Hash v-else-if="item.id === 'slack'" class="size-4 shrink-0" />
          <MessageSquare v-else class="size-4 shrink-0" />
          <div class="min-w-0 flex-1">
            <div class="truncate leading-tight">{{ item.label }}</div>
            <div class="mt-0.5 flex items-center gap-1.5 text-[11px] leading-tight text-muted-foreground">
              <span class="size-1.5 shrink-0 rounded-full" :class="dotClass(item.tone)" />
              <span class="truncate">{{ item.statusLabel }}</span>
            </div>
          </div>
        </button>

        <p
          v-if="showSearch && filteredItems.length === 0"
          data-channel-search-empty
          class="px-3 py-2 text-xs text-muted-foreground"
        >
          No matching channels.
        </p>
      </div>
    </aside>

    <div
      role="tabpanel"
      :aria-labelledby="`${tabIdPrefix}-${modelValue}`"
      class="min-w-0 flex-1"
    >
      <slot />
    </div>
  </div>
</template>
