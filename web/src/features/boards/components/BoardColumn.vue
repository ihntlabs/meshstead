<script setup lang="ts">
import { Plus } from '@lucide/vue'
import { shallowRef } from 'vue'
import { cn } from '@/shared/lib/utils'
import { Button } from '@/shared/ui/button'
import type { CardColumn, WorkCard } from '../types'
import WorkCardItem from './WorkCardItem.vue'

interface Props {
  columnId: CardColumn
  label: string
  description: string
  cards: WorkCard[]
  busy?: boolean
}

interface Emits {
  addCard: [column: CardColumn]
  selectCard: [card: WorkCard]
  dropCard: [cardId: string, column: CardColumn, position?: number]
  moveCard: [cardId: string, column: CardColumn, position?: number, reason?: string | null]
}

const props = withDefaults(defineProps<Props>(), {
  busy: false,
})
const emit = defineEmits<Emits>()

const dragOver = shallowRef(false)
const dropIndex = shallowRef<number | null>(null)

function onColumnDragOver(event: DragEvent) {
  event.preventDefault()
  dragOver.value = true
  if (dropIndex.value === null) {
    dropIndex.value = props.cards.length
  }
}

function onCardDragOver(event: DragEvent, index: number) {
  event.preventDefault()
  event.stopPropagation()
  dragOver.value = true
  const target = event.currentTarget as HTMLElement | null
  if (!target) {
    dropIndex.value = index
    return
  }
  const rect = target.getBoundingClientRect()
  const midpoint = rect.top + rect.height / 2
  dropIndex.value = event.clientY < midpoint ? index : index + 1
}

function onDragLeave(event: DragEvent) {
  const current = event.currentTarget as HTMLElement | null
  const related = event.relatedTarget as Node | null
  if (current && related && current.contains(related)) return
  dragOver.value = false
  dropIndex.value = null
}

function onDrop(event: DragEvent) {
  event.preventDefault()
  const targetIndex = dropIndex.value ?? props.cards.length
  dragOver.value = false
  dropIndex.value = null
  const cardId = event.dataTransfer?.getData('text/plain')
  if (cardId) {
    emit('dropCard', cardId, props.columnId, targetIndex)
  }
}
</script>

<template>
  <section
    :data-board-column="columnId"
    :aria-label="label"
    :class="cn(
      'flex min-h-[18rem] w-[min(19rem,calc(100vw-2rem))] shrink-0 snap-start flex-col rounded-2xl border bg-muted/35 p-3 transition-colors sm:w-72',
      dragOver && 'border-primary bg-primary/5',
    )"
    @dragover="onColumnDragOver"
    @dragleave="onDragLeave"
    @drop="onDrop"
  >
    <header class="mb-2.5 flex items-center justify-between gap-2 px-1">
      <div class="flex min-w-0 items-center gap-2">
        <h2 class="truncate text-sm font-semibold text-foreground" :title="description">{{ label }}</h2>
        <span class="rounded-pill bg-secondary px-2 py-0.5 text-xs font-semibold tabular-nums text-secondary-foreground">
          {{ cards.length }}
        </span>
      </div>
      <Button
        type="button"
        variant="ghost"
        size="icon"
        class="size-7 rounded-lg pointer-coarse:size-11"
        :aria-label="`Add card to ${label}`"
        @click="emit('addCard', columnId)"
      >
        <Plus class="size-4" />
      </Button>
    </header>

    <div class="flex flex-1 flex-col gap-2">
      <template v-for="(card, idx) in cards" :key="card.id">
        <div
          v-if="dragOver && dropIndex === idx"
          data-drop-indicator
          class="h-1 rounded-full bg-primary transition-all"
        />
        <div @dragover="onCardDragOver($event, idx)">
          <WorkCardItem
            :card="card"
            :index="idx"
            :column-count="cards.length"
            :busy="busy"
            @select="emit('selectCard', $event)"
            @move-card="(cardId, column, position, reason) => emit('moveCard', cardId, column, position, reason)"
          />
        </div>
      </template>
      <div
        v-if="dragOver && dropIndex === cards.length && cards.length > 0"
        data-drop-indicator
        class="h-1 rounded-full bg-primary transition-all"
      />
      <p v-if="!cards.length" class="rounded-xl border border-dashed px-3 py-6 text-center text-xs text-muted-foreground">
        No cards
      </p>
    </div>
  </section>
</template>
