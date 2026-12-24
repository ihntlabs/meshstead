<script setup lang="ts">
import { ArrowLeft, Check, Pencil, Plus, Trash2, X } from '@lucide/vue'
import { computed, shallowRef, watch } from 'vue'
import { ApiError } from '@/shared/api/client'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Input } from '@/shared/ui/input'
import type { SharedListDetail, SharedListItem } from '../api'

const props = defineProps<{
  list: SharedListDetail
  busy?: boolean
  error?: unknown
}>()

const emit = defineEmits<{
  back: []
  rename: [name: string]
  deleteList: []
  addItem: [text: string]
  toggleItem: [item: SharedListItem]
  editItem: [item: SharedListItem, text: string]
  deleteItem: [item: SharedListItem]
  clearCompleted: []
}>()

const newItemText = shallowRef('')
const renaming = shallowRef(false)
const renameDraft = shallowRef('')
const editingItemId = shallowRef<string | null>(null)
const editingItemText = shallowRef('')
const confirmDeleteOpen = shallowRef(false)

watch(
  () => props.list.id,
  () => {
    newItemText.value = ''
    renaming.value = false
    editingItemId.value = null
    confirmDeleteOpen.value = false
  },
)

const doneCount = computed(() => props.list.items.filter((i) => i.done).length)
const activeCount = computed(() => props.list.items.length - doneCount.value)
const atCapacity = computed(() => props.list.items.length >= 200)
const readOnly = computed(() => props.list.roomArchived)

const errorMessage = computed(() => {
  if (!props.error) return null
  return props.error instanceof ApiError ? props.error.message : 'Action failed.'
})

function submitNewItem() {
  const text = newItemText.value.trim()
  if (!text || readOnly.value || atCapacity.value) return
  newItemText.value = ''
  emit('addItem', text)
}

function startRename() {
  if (readOnly.value) return
  renameDraft.value = props.list.name
  renaming.value = true
}

function saveRename() {
  const trimmed = renameDraft.value.trim()
  if (!trimmed || trimmed === props.list.name) {
    renaming.value = false
    return
  }
  renaming.value = false
  emit('rename', trimmed)
}

function startEditItem(item: SharedListItem) {
  if (readOnly.value) return
  editingItemId.value = item.id
  editingItemText.value = item.text
}

function saveEditItem(item: SharedListItem) {
  const trimmed = editingItemText.value.trim()
  editingItemId.value = null
  if (!trimmed || trimmed === item.text) return
  emit('editItem', item, trimmed)
}
</script>

<template>
  <div class="flex min-h-0 flex-1 flex-col gap-4">
    <header class="flex flex-col gap-3 border-b border-border pb-3 sm:flex-row sm:items-start sm:justify-between">
      <div class="flex min-w-0 items-start gap-2 sm:flex-1">
        <Button
          type="button"
          variant="ghost"
          size="icon"
          class="min-h-10 min-w-10 shrink-0 md:hidden pointer-coarse:min-h-11 pointer-coarse:min-w-11"
          aria-label="Back to lists"
          @click="emit('back')"
        >
          <ArrowLeft class="size-4" />
        </Button>
        <div class="min-w-0 flex-1">
          <form v-if="renaming" class="flex items-center gap-2" @submit.prevent="saveRename">
            <Input v-model="renameDraft" maxlength="100" class="h-9 max-w-sm" aria-label="List name" />
            <Button type="submit" size="sm" variant="default" class="pointer-coarse:min-h-11">Save</Button>
            <Button type="button" size="sm" variant="ghost" class="pointer-coarse:min-h-11" @click="renaming = false">Cancel</Button>
          </form>
          <div v-else class="flex flex-wrap items-center gap-2">
            <h2 class="min-w-0 break-words text-lg leading-snug font-semibold sm:truncate">{{ list.name }}</h2>
            <Badge variant="secondary">{{ list.scopeKind === 'room' ? list.roomName ?? 'Room' : 'Personal' }}</Badge>
            <Badge v-if="list.roomArchived" variant="outline">Archived</Badge>
            <Button
              v-if="!readOnly"
              type="button"
              variant="ghost"
              size="icon"
              class="size-8 shrink-0 pointer-coarse:min-h-11 pointer-coarse:min-w-11"
              aria-label="Rename list"
              @click="startRename"
            >
              <Pencil class="size-3.5" />
            </Button>
          </div>
          <p class="mt-0.5 text-xs text-muted-foreground tabular-nums">
            {{ activeCount }} active · {{ doneCount }} done
          </p>
        </div>
      </div>

      <div v-if="!readOnly" class="flex flex-wrap items-center gap-2 sm:shrink-0">
        <Button
          v-if="doneCount > 0"
          type="button"
          variant="outline"
          size="sm"
          class="min-h-9 pointer-coarse:min-h-11"
          :disabled="busy"
          @click="emit('clearCompleted')"
        >
          Clear completed
        </Button>
        <Button
          type="button"
          variant="outline"
          size="sm"
          class="min-h-9 text-destructive hover:text-destructive pointer-coarse:min-h-11"
          :disabled="busy"
          @click="confirmDeleteOpen = true"
        >
          <Trash2 class="mr-1.5 size-3.5" />
          Delete list
        </Button>
      </div>
    </header>

    <p v-if="errorMessage" class="rounded-lg border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm text-destructive" role="alert">
      {{ errorMessage }}
    </p>

    <form v-if="!readOnly" class="flex items-center gap-2" @submit.prevent="submitNewItem">
      <Input
        v-model="newItemText"
        maxlength="500"
        :disabled="busy || atCapacity"
        :placeholder="atCapacity ? 'List is full (200 items max)' : 'Add an item…'"
        aria-label="New list item"
      />
      <Button type="submit" :disabled="busy || atCapacity || !newItemText.trim()" class="min-h-10 shrink-0 pointer-coarse:min-h-11">
        <Plus class="mr-1 size-4" />
        Add
      </Button>
    </form>

    <div v-if="list.items.length === 0" class="rounded-xl border border-dashed border-border p-8 text-center text-sm text-muted-foreground">
      No items yet. Add one above or ask an agent to add items to "{{ list.name }}".
    </div>

    <ul v-else class="flex flex-col divide-y divide-border overflow-y-auto rounded-xl border border-border bg-card">
      <li
        v-for="item in list.items"
        :key="item.id"
        class="group flex min-h-12 items-center gap-2 px-2 py-1.5 sm:gap-3 sm:px-3 sm:py-2"
      >
        <button
          type="button"
          role="checkbox"
          :aria-checked="item.done"
          :aria-label="item.done ? `Mark ${item.text} not done` : `Mark ${item.text} done`"
          :disabled="readOnly"
          class="inline-flex size-9 shrink-0 items-center justify-center rounded-lg outline-none focus-visible:ring-3 focus-visible:ring-ring/50 disabled:cursor-not-allowed disabled:opacity-50 pointer-coarse:min-h-11 pointer-coarse:min-w-11"
          @click="!readOnly && emit('toggleItem', item)"
        >
          <span
            class="flex size-5 items-center justify-center rounded-sm border transition-colors"
            :class="item.done ? 'border-primary bg-primary text-primary-foreground' : 'border-input bg-card dark:bg-input/30'"
            aria-hidden="true"
          >
            <Check v-if="item.done" class="size-4" />
          </span>
        </button>

        <form v-if="editingItemId === item.id" class="flex min-w-0 flex-1 items-center gap-2" @submit.prevent="saveEditItem(item)">
          <Input v-model="editingItemText" maxlength="500" class="h-8 flex-1" aria-label="Edit item text" />
          <Button type="submit" size="sm" variant="default">Save</Button>
          <Button type="button" size="icon" variant="ghost" class="size-8" aria-label="Cancel edit" @click="editingItemId = null">
            <X class="size-4" />
          </Button>
        </form>
        <div v-else class="min-w-0 flex-1">
          <p class="text-sm break-words" :class="item.done ? 'text-muted-foreground line-through' : 'text-card-foreground'">
            {{ item.text }}
          </p>
          <p class="text-[0.7rem] text-muted-foreground">Added by {{ item.addedByName }}</p>
        </div>

        <div
          v-if="!readOnly && editingItemId !== item.id"
          class="flex shrink-0 items-center gap-1 opacity-100 transition-opacity pointer-coarse:opacity-100 sm:opacity-0 sm:group-hover:opacity-100 sm:group-focus-within:opacity-100"
        >
          <Button
            type="button"
            variant="ghost"
            size="icon"
            class="size-9 pointer-coarse:min-h-11 pointer-coarse:min-w-11"
            :aria-label="`Edit ${item.text}`"
            @click="startEditItem(item)"
          >
            <Pencil class="size-3.5" />
          </Button>
          <Button
            type="button"
            variant="ghost"
            size="icon"
            class="size-9 text-destructive hover:text-destructive pointer-coarse:min-h-11 pointer-coarse:min-w-11"
            :aria-label="`Delete ${item.text}`"
            @click="emit('deleteItem', item)"
          >
            <Trash2 class="size-3.5" />
          </Button>
        </div>
      </li>
    </ul>

    <ConfirmDialog
      v-model:open="confirmDeleteOpen"
      :title="`Delete '${list.name}'?`"
      description="This permanently deletes the list and all of its items."
      confirm-label="Delete list"
      confirming-label="Deleting…"
      variant="destructive"
      :busy="busy"
      @confirm="emit('deleteList')"
    />
  </div>
</template>
