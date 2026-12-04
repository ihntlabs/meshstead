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
}

interface Emits {
  addCard: [column: CardColumn]
  selectCard: [card: WorkCard]
  dropCard: [cardId: string, column: CardColumn]
}

const props = defineProps<Props>()
const emit = defineEmits<Emits>()

const dragOver = shallowRef(false)

function onDragOver(event: DragEvent) {
  event.preventDefault()
  dragOver.value = true
}

function onDragLeave() {
  dragOver.value = false
}

function onDrop(event: DragEvent) {
  event.preventDefault()
  dragOver.value = false
  const cardId = event.dataTransfer?.getData('text/plain')
  if (cardId) {
    emit('dropCard', cardId, props.columnId)
  }
}
</script>

<template>
  <section
    :data-board-column="columnId"
    :aria-label="label"
    :class="cn(
      'flex min-h-[18rem] w-72 shrink-0 flex-col rounded-2xl border bg-muted/35 p-3 transition-colors',
      dragOver && 'border-primary bg-primary/5',
    )"
    @dragover="onDragOver"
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
        class="size-7 rounded-lg"
        :aria-label="`Add card to ${label}`"
        @click="emit('addCard', columnId)"
      >
        <Plus class="size-4" />
      </Button>
    </header>

    <div class="flex flex-1 flex-col gap-2">
      <WorkCardItem v-for="card in cards" :key="card.id" :card="card" @select="emit('selectCard', $event)" />
      <p v-if="!cards.length" class="rounded-xl border border-dashed px-3 py-6 text-center text-xs text-muted-foreground">
        No cards
      </p>
    </div>
  </section>
</template>
