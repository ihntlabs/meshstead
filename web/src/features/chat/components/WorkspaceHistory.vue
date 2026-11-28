<script setup lang="ts">
/**
 * The files panel's History: this chat's undo points for the workspace the panel shows (T13), newest first, each with its own
 * Undo or Redo. The bar above the composer offers only the newest; this is where an older turn is undone (with every later one,
 * which the question names first). Read by the workspace's group, so another workspace's newer points never push these out.
 */
import { ref, shallowRef, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { clockTime, shortWhen } from '@/shared/lib/time'
import * as chatApi from '../api'
import { useChat } from '../store'
import type { Checkpoint } from '../types'

const props = defineProps<{ threadId: string; group: string; refreshKey?: number }>()

const chat = useChat()
const points = shallowRef<Checkpoint[] | null>(null)
const failed = shallowRef(false)
const confirming = ref<string | null>(null)
let request = 0

async function load() {
  const mine = ++request
  const { threadId, group } = props
  failed.value = false
  try {
    const list = await chatApi.listCheckpoints(threadId, group)
    if (mine !== request || threadId !== props.threadId || group !== props.group) return
    points.value = list
  } catch {
    if (mine !== request) return
    failed.value = true
  }
}

watch(() => [props.threadId, props.group, props.refreshKey], () => {
  confirming.value = null
  points.value = null
  void load()
}, { immediate: true })

const files = (c: Checkpoint) => (c.changeCount > 0 ? `${c.changeCount} ${c.changeCount === 1 ? 'file' : 'files'}` : c.changedFiles ? 'changed files' : 'ran commands')

function ask(turnId: string | null) {
  chat.clearUndoError()
  confirming.value = turnId
}

async function act(c: Checkpoint, redo: boolean) {
  confirming.value = null
  await (redo ? chat.redo(c) : chat.undo(c))
  await load()
}
</script>

<template>
  <section data-history class="flex flex-col gap-2">
    <h3 class="text-sm font-semibold">History</h3>
    <p v-if="failed" class="text-sm text-muted-foreground">The history could not be read.</p>
    <p v-else-if="points && points.length === 0" data-history-empty class="text-sm text-muted-foreground">
      No undo points yet. One is kept before an agent first changes files in a turn (the newest 10, for 7 days).
    </p>
    <ul v-else-if="points" class="flex list-none flex-col gap-1.5">
      <li v-for="c in points" :key="c.turnId" :data-history-entry="c.turnId" class="rounded-xl border px-3 py-2">
        <div class="flex items-center justify-between gap-2">
          <p class="min-w-0 break-words text-sm">
            <span class="font-medium">{{ chat.agentName(c.agent) }}</span>
            <span class="text-muted-foreground"> · {{ shortWhen(c.createdAt) }} · {{ files(c) }}</span>
            <span v-if="c.undone" class="text-muted-foreground"> · Undone</span>
          </p>
          <Button v-if="!c.undone && c.canUndo" data-history-undo type="button" size="sm" variant="outline" :disabled="chat.undoBusy" @click="ask(c.turnId)">Undo</Button>
          <Button v-else-if="c.undone && c.canRedo" data-history-redo type="button" size="sm" variant="outline" :disabled="chat.undoBusy" @click="act(c, true)">
            <Spinner v-if="chat.undoBusy" data-icon="inline-start" />Redo
          </Button>
        </div>
        <p v-if="!c.undone && !c.canUndo && c.whyNot" class="mt-1 break-words text-xs text-muted-foreground">{{ c.whyNot }}</p>
        <div v-if="confirming === c.turnId" data-history-confirm class="mt-2 flex flex-col gap-2">
          <p class="text-sm font-semibold break-words">Put the files back the way they were before that reply?</p>
          <div v-if="c.alsoUndoes.length || (c.otherChanges ?? 0) > 0" class="flex flex-col gap-1 text-sm text-muted-foreground">
            <p>This also undoes later changes:</p>
            <ul class="flex list-none flex-col gap-0.5">
              <li v-for="l in c.alsoUndoes" :key="l.turnId" class="min-w-0 break-words">{{ l.person }} with {{ chat.agentName(l.agent) }}, {{ clockTime(l.createdAt) }}</li>
              <li v-if="(c.otherChanges ?? 0) > 0">and {{ c.otherChanges }} more you can't see</li>
            </ul>
          </div>
          <div class="flex flex-wrap justify-end gap-2">
            <Button type="button" size="sm" variant="outline" :disabled="chat.undoBusy" @click="ask(null)">Keep</Button>
            <Button data-history-confirm-yes type="button" size="sm" :disabled="chat.undoBusy" @click="act(c, false)">
              <Spinner v-if="chat.undoBusy" data-icon="inline-start" />{{ chat.undoBusy ? 'Undoing…' : 'Undo changes' }}
            </Button>
          </div>
        </div>
      </li>
    </ul>
    <p v-if="chat.undoError" data-history-error role="alert" class="break-words text-sm text-destructive">{{ chat.undoError }}</p>
  </section>
</template>
