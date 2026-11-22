<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { clockTime } from '@/shared/lib/time'
import { useChat } from '../store'
import type { Checkpoint } from '../types'

const chat = useChat()
const confirming = ref(false)

/** The thread's checkpoints are newest first; the newest is what the reader would undo next. */
const checkpoint = computed<Checkpoint | null>(() => chat.checkpoints[0] ?? null)
watch(checkpoint, () => {
  confirming.value = false
})

const undoable = (c: Checkpoint) => !c.undone && c.canUndo
const blocked = (c: Checkpoint) => !c.undone && !c.canUndo && c.whyNot !== null
const redone = (c: Checkpoint) => c.undone && c.canRedo
/** The informative variant: no undo to offer and no one in the way, but a measured change to name. */
const informative = (c: Checkpoint) => !c.undone && !c.canUndo && c.whyNot === null && c.changeCount > 0

/** "changed 3 files: notes.md, src/a.ts and 1 more" - the first two names, then how many the five do not show. */
const changeSummary = (c: Checkpoint): string => {
  const names = c.changes.map((ch) => ch.path)
  const listed = c.changeCount === 1 ? names[0]!
    : c.changeCount === 2 ? names.join(' and ')
    : `${names.slice(0, 2).join(', ')} and ${c.changeCount - 2} more`
  return `changed ${c.changeCount} ${c.changeCount === 1 ? 'file' : 'files'}: ${listed}`
}

/** What the card's first line says the turn did: the measured changes when they are known, else what has always been said. */
const didLine = (c: Checkpoint): string =>
  c.changeCount > 0 ? changeSummary(c) : c.changedFiles ? 'changed files' : 'ran commands'

/** Opening or closing the question starts afresh: an earlier failure no longer stands over it. */
function ask(open: boolean) {
  chat.clearUndoError()
  confirming.value = open
}
</script>

<template>
  <div v-if="checkpoint && (undoable(checkpoint) || blocked(checkpoint) || informative(checkpoint) || redone(checkpoint))" class="mb-2 rounded-2xl border border-border bg-card px-4 py-3 shadow-soft">
    <div v-if="undoable(checkpoint)" data-undo>
      <div v-if="!confirming" class="flex items-center justify-between gap-3">
        <p class="min-w-0 text-[0.9375rem] break-words text-muted-foreground">{{ chat.agentName(checkpoint.agent) }} {{ didLine(checkpoint) }} here at {{ clockTime(checkpoint.createdAt) }}.</p>
        <Button type="button" size="sm" :disabled="chat.undoBusy" @click="ask(true)">Undo</Button>
      </div>
      <div v-else data-undo-confirm class="flex flex-col gap-2.5">
        <p class="text-[0.9375rem] font-semibold break-words">Put the files back the way they were before that reply?</p>
        <div v-if="checkpoint.alsoUndoes.length" data-also-undoes class="flex flex-col gap-1">
          <p class="text-sm text-muted-foreground">This also undoes later changes:</p>
          <ul class="flex list-none flex-col gap-0.5 text-sm text-muted-foreground">
            <li v-for="l in checkpoint.alsoUndoes" :key="l.turnId" class="min-w-0 break-words">
              {{ l.person }} with {{ chat.agentName(l.agent) }}, {{ clockTime(l.createdAt) }}
            </li>
          </ul>
        </div>
        <div class="flex flex-wrap justify-end gap-2">
          <Button type="button" variant="outline" :disabled="chat.undoBusy" @click="ask(false)">Keep</Button>
          <Button type="button" :disabled="chat.undoBusy" @click="chat.undo(checkpoint)">
            <Spinner v-if="chat.undoBusy" data-icon="inline-start" />
            {{ chat.undoBusy ? 'Undoing…' : 'Undo changes' }}
          </Button>
        </div>
      </div>
    </div>
    <p v-else-if="blocked(checkpoint)" data-undo-blocked class="text-[0.9375rem] break-words text-muted-foreground">{{ checkpoint.whyNot }}</p>
    <p v-else-if="informative(checkpoint)" data-changed class="text-[0.9375rem] break-words text-muted-foreground">{{ chat.agentName(checkpoint.agent) }} {{ changeSummary(checkpoint) }} here at {{ clockTime(checkpoint.createdAt) }}.</p>
    <div v-else-if="redone(checkpoint)" data-redo class="flex items-center justify-between gap-3">
      <p class="min-w-0 text-[0.9375rem] break-words text-muted-foreground">The file changes from {{ clockTime(checkpoint.createdAt) }} were undone.</p>
      <Button type="button" size="sm" :disabled="chat.undoBusy" @click="chat.redo(checkpoint)">
        <Spinner v-if="chat.undoBusy" data-icon="inline-start" />
        {{ chat.undoBusy ? 'Redoing…' : 'Redo' }}
      </Button>
    </div>
  </div>
  <p v-if="chat.undoError" data-undo-error role="alert" class="mb-2 rounded-2xl break-words border border-destructive/30 bg-destructive/[0.06] px-4 py-3 text-[0.9375rem] text-destructive dark:bg-destructive/10">
    {{ chat.undoError }}
  </p>
</template>
