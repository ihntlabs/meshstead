<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { clockTime } from '@/shared/lib/time'
import { useChat } from '../store'
import type { Checkpoint } from '../types'

const props = defineProps<{ checkpoint?: Checkpoint; inline?: boolean }>()

const chat = useChat()
const confirming = ref(false)
const acted = ref(false)

/** The thread's checkpoints are newest first; when used inline, an explicit checkpoint is passed. */
const checkpoint = computed<Checkpoint | null>(() => props.checkpoint ?? chat.checkpoints[0] ?? null)
watch(checkpoint, () => {
  confirming.value = false
  acted.value = false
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
  acted.value = false
  confirming.value = open
}

function runUndo(c: Checkpoint) {
  acted.value = true
  void chat.undo(c)
}

function runRedo(c: Checkpoint) {
  acted.value = true
  void chat.redo(c)
}
</script>

<template>
  <div
    v-if="checkpoint && (undoable(checkpoint) || blocked(checkpoint) || informative(checkpoint) || redone(checkpoint))"
    :class="inline
      ? 'mt-1 w-fit max-w-full rounded-xl border border-border/70 bg-muted/40 px-3 py-1.5 text-xs text-muted-foreground'
      : 'mb-2 rounded-2xl border border-border bg-card px-4 py-3 shadow-soft'"
  >
    <div v-if="undoable(checkpoint)" data-undo>
      <div v-if="!confirming" class="flex items-center justify-between gap-2.5">
        <p :class="inline ? 'min-w-0 break-words text-xs text-muted-foreground' : 'min-w-0 text-[0.9375rem] break-words text-muted-foreground'">{{ chat.agentName(checkpoint.agent) }} {{ didLine(checkpoint) }} here at {{ clockTime(checkpoint.createdAt) }}.</p>
        <Button type="button" :variant="inline ? 'outline' : 'default'" size="sm" :class="inline ? 'h-6 shrink-0 px-2 text-xs' : 'shrink-0'" :disabled="chat.undoBusy" @click="ask(true)">Undo</Button>
      </div>
      <div v-else data-undo-confirm class="flex flex-col gap-2">
        <p :class="inline ? 'text-xs font-semibold break-words text-foreground' : 'text-[0.9375rem] font-semibold break-words'">Revert file changes from this reply?</p>
        <div v-if="checkpoint.alsoUndoes.length" data-also-undoes class="flex flex-col gap-1">
          <p :class="inline ? 'text-xs text-muted-foreground' : 'text-sm text-muted-foreground'">This also undoes later changes:</p>
          <ul :class="inline ? 'flex list-none flex-col gap-0.5 text-xs text-muted-foreground' : 'flex list-none flex-col gap-0.5 text-sm text-muted-foreground'">
            <li v-for="l in checkpoint.alsoUndoes" :key="l.turnId" class="min-w-0 break-words">
              {{ l.person }} with {{ chat.agentName(l.agent) }}, {{ clockTime(l.createdAt) }}
            </li>
          </ul>
        </div>
        <div class="flex flex-wrap justify-end gap-2">
          <Button type="button" variant="outline" :size="inline ? 'sm' : 'default'" :class="inline ? 'h-6 px-2 text-xs' : undefined" :disabled="chat.undoBusy" @click="ask(false)">Cancel</Button>
          <Button type="button" :size="inline ? 'sm' : 'default'" :class="inline ? 'h-6 px-2 text-xs' : undefined" :disabled="chat.undoBusy" @click="runUndo(checkpoint)">
            <Spinner v-if="chat.undoBusy" data-icon="inline-start" />
            {{ chat.undoBusy ? 'Undoing…' : 'Undo changes' }}
          </Button>
        </div>
      </div>
    </div>
    <p v-else-if="blocked(checkpoint)" data-undo-blocked :class="inline ? 'break-words text-xs text-muted-foreground' : 'text-[0.9375rem] break-words text-muted-foreground'">{{ checkpoint.whyNot }}</p>
    <p v-else-if="informative(checkpoint)" data-changed :class="inline ? 'break-words text-xs text-muted-foreground' : 'text-[0.9375rem] break-words text-muted-foreground'">{{ chat.agentName(checkpoint.agent) }} {{ changeSummary(checkpoint) }} here at {{ clockTime(checkpoint.createdAt) }}.</p>
    <div v-else-if="redone(checkpoint)" data-redo class="flex items-center justify-between gap-2.5">
      <p :class="inline ? 'min-w-0 break-words text-xs text-muted-foreground' : 'min-w-0 text-[0.9375rem] break-words text-muted-foreground'">The file changes from {{ clockTime(checkpoint.createdAt) }} were undone.</p>
      <Button type="button" :variant="inline ? 'outline' : 'default'" size="sm" :class="inline ? 'h-6 shrink-0 px-2 text-xs' : 'shrink-0'" :disabled="chat.undoBusy" @click="runRedo(checkpoint)">
        <Spinner v-if="chat.undoBusy" data-icon="inline-start" />
        {{ chat.undoBusy ? 'Redoing…' : 'Redo' }}
      </Button>
    </div>
  </div>
  <p v-if="chat.undoError && (!inline || acted)" data-undo-error role="alert" :class="inline ? 'mt-1 w-fit max-w-full rounded-xl border border-destructive/30 bg-destructive/[0.06] px-3 py-1.5 text-xs break-words text-destructive dark:bg-destructive/10' : 'mb-2 rounded-2xl break-words border border-destructive/30 bg-destructive/[0.06] px-4 py-3 text-[0.9375rem] text-destructive dark:bg-destructive/10'">
    {{ chat.undoError }}
  </p>
</template>
