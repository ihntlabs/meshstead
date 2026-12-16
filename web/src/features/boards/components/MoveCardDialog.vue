<script setup lang="ts">
import { ArrowDown, ArrowRight, ArrowUp } from '@lucide/vue'
import { computed, shallowRef, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { CARD_COLUMNS, type CardColumn, type WorkCard } from '../types'

interface Props {
  card: WorkCard | null
  index: number
  columnCount: number
  busy?: boolean
}

interface Emits {
  close: []
  moveCard: [cardId: string, column: CardColumn, position?: number, reason?: string | null]
}

const props = withDefaults(defineProps<Props>(), {
  busy: false,
})
const emit = defineEmits<Emits>()

const choosingBlockedReason = shallowRef(false)
const blockedReasonDraft = shallowRef('')

watch(
  () => props.card,
  (card) => {
    choosingBlockedReason.value = false
    blockedReasonDraft.value = card?.blockedReason ?? ''
  },
  { immediate: true },
)

const canMoveUp = computed(() => props.index > 0)
const canMoveDown = computed(() => props.index < props.columnCount - 1)
const otherColumns = computed(() => (props.card ? CARD_COLUMNS.filter((c) => c.id !== props.card!.column) : []))

function moveUp() {
  if (!props.card || !canMoveUp.value) return
  emit('moveCard', props.card.id, props.card.column, props.index - 1)
}

function moveDown() {
  if (!props.card || !canMoveDown.value) return
  emit('moveCard', props.card.id, props.card.column, props.index + 1)
}

function moveToColumn(target: CardColumn) {
  if (!props.card) return
  if (target === 'Blocked') {
    choosingBlockedReason.value = true
    return
  }
  emit('moveCard', props.card.id, target)
}

function confirmMoveToBlocked() {
  if (!props.card) return
  choosingBlockedReason.value = false
  emit('moveCard', props.card.id, 'Blocked', undefined, blockedReasonDraft.value.trim() || null)
}
</script>

<template>
  <Dialog :open="card !== null" @update:open="(open) => { if (!open) emit('close') }">
    <DialogContent
      v-if="card"
      data-card-move-menu
      class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-sm"
    >
      <DialogHeader>
        <DialogTitle>Move #{{ card.number }}</DialogTitle>
        <DialogDescription class="truncate">{{ card.title }}</DialogDescription>
      </DialogHeader>

      <div v-if="!choosingBlockedReason" class="flex flex-col gap-3">
        <div class="grid grid-cols-2 gap-2">
          <Button
            type="button"
            variant="outline"
            data-move-up
            class="min-h-10 justify-center gap-1.5 pointer-coarse:min-h-11"
            :disabled="!canMoveUp || busy"
            @click="moveUp"
          >
            <ArrowUp class="size-4" />
            Move up
          </Button>
          <Button
            type="button"
            variant="outline"
            data-move-down
            class="min-h-10 justify-center gap-1.5 pointer-coarse:min-h-11"
            :disabled="!canMoveDown || busy"
            @click="moveDown"
          >
            <ArrowDown class="size-4" />
            Move down
          </Button>
        </div>

        <div class="flex flex-col gap-1.5">
          <p class="text-xs font-semibold uppercase tracking-wide text-muted-foreground">Move to column</p>
          <Button
            v-for="col in otherColumns"
            :key="col.id"
            type="button"
            variant="secondary"
            :data-move-to-column="col.id"
            class="min-h-10 justify-between pointer-coarse:min-h-11"
            :disabled="busy"
            @click="moveToColumn(col.id)"
          >
            <span>{{ col.label }}</span>
            <ArrowRight class="size-4 text-muted-foreground" />
          </Button>
        </div>
      </div>

      <form v-else class="flex flex-col gap-3" @submit.prevent="confirmMoveToBlocked">
        <label class="flex flex-col gap-1.5 text-sm font-medium">
          <span>Blocker reason (optional)</span>
          <Input
            v-model="blockedReasonDraft"
            data-move-blocked-reason
            placeholder="What is blocking this card?"
            maxlength="500"
          />
        </label>
        <div class="flex justify-end gap-2">
          <Button type="button" variant="ghost" class="min-h-10 pointer-coarse:min-h-11" @click="choosingBlockedReason = false">
            Back
          </Button>
          <Button type="submit" data-confirm-move-blocked class="min-h-10 pointer-coarse:min-h-11" :disabled="busy">
            Move to Blocked
          </Button>
        </div>
      </form>
    </DialogContent>
  </Dialog>
</template>
