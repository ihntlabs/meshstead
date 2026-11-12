<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Button } from '@/shared/ui/button'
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
</script>

<template>
  <div v-if="checkpoint && (undoable(checkpoint) || blocked(checkpoint) || redone(checkpoint))" class="workspace-undo mb-2 rounded-2xl border border-border bg-card px-4 py-3 shadow-soft">
    <div v-if="undoable(checkpoint)" data-undo>
      <div v-if="!confirming" class="flex items-center justify-between gap-3">
        <p class="text-[0.9375rem] text-muted-foreground">{{ chat.agentName(checkpoint.agent) }} changed files here at {{ clockTime(checkpoint.createdAt) }}.</p>
        <Button type="button" size="sm" @click="confirming = true">Undo</Button>
      </div>
      <div v-else data-undo-confirm class="flex flex-col gap-2.5">
        <p class="text-[0.9375rem] font-semibold">Put the files back the way they were before that reply?</p>
        <div v-if="checkpoint.alsoUndoes.length" data-also-undoes class="flex flex-col gap-1">
          <p class="text-sm text-muted-foreground">This also undoes later changes:</p>
          <ul class="flex list-none flex-col gap-0.5 text-sm text-muted-foreground">
            <li v-for="l in checkpoint.alsoUndoes" :key="l.turnId">
              {{ l.person }} with {{ chat.agentName(l.agent) }}, {{ clockTime(l.createdAt) }}
            </li>
          </ul>
        </div>
        <div class="flex flex-wrap justify-end gap-2">
          <Button type="button" variant="outline" @click="confirming = false">Keep</Button>
          <Button type="button" @click="chat.undo(checkpoint)">Undo changes</Button>
        </div>
      </div>
    </div>
    <p v-else-if="blocked(checkpoint)" data-undo-blocked class="text-[0.9375rem] text-muted-foreground">{{ checkpoint.whyNot }}</p>
    <div v-else-if="redone(checkpoint)" data-redo class="flex items-center justify-between gap-3">
      <p class="text-[0.9375rem] text-muted-foreground">The file changes from {{ clockTime(checkpoint.createdAt) }} were undone.</p>
      <Button type="button" size="sm" @click="chat.redo(checkpoint)">Redo</Button>
    </div>
  </div>
  <p v-if="chat.undoError" data-undo-error class="mb-2 rounded-2xl border border-destructive/30 bg-destructive/[0.06] px-4 py-3 text-[0.9375rem] text-destructive dark:bg-destructive/10">
    {{ chat.undoError }}
  </p>
</template>
