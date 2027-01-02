<script setup lang="ts">
import { Check, Folder, FolderPlus } from '@lucide/vue'
import { computed, shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { Button } from '@/shared/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/shared/ui/dialog'
import { useChat } from '../store'
import type { ChatFolder, Room } from '../types'
import RoomFolderDialog from './RoomFolderDialog.vue'

const props = defineProps<{ room: Room }>()
const open = defineModel<boolean>('open', { default: false })

const chat = useChat()
const busy = shallowRef(false)
const creatingFolder = shallowRef(false)

const knownFolder = computed(() =>
  Boolean(props.room.folderId && chat.sortedFolders.some((f) => f.id === props.room.folderId)),
)

async function pickFolder(folder: ChatFolder | null) {
  if (busy.value) return
  const targetId = folder?.id ?? null
  const currentId = knownFolder.value ? (props.room.folderId ?? null) : null
  if (targetId === currentId) {
    open.value = false
    return
  }

  busy.value = true
  try {
    await chat.assignRoomFolder(props.room.id, targetId)
    toast.success(folder ? `Moved to ${folder.name}.` : 'Removed from folder.')
    open.value = false
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not update folder.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-md">
      <DialogHeader>
        <DialogTitle>Move to folder</DialogTitle>
        <DialogDescription>Choose a personal sidebar folder for {{ room.name }}.</DialogDescription>
      </DialogHeader>

      <div class="grid max-h-[50dvh] gap-1.5 overflow-y-auto" role="group" aria-label="Folders">
        <button
          type="button"
          class="flex min-h-11 w-full items-center gap-3 rounded-xl border bg-card px-3.5 py-2 text-left text-sm font-semibold transition-colors hover:bg-muted/60 disabled:opacity-50"
          :disabled="busy"
          :aria-pressed="!knownFolder"
          @click="pickFolder(null)"
        >
          <span class="min-w-0 flex-1 truncate">No folder</span>
          <Check v-if="!knownFolder" class="size-4 shrink-0 text-primary" aria-hidden="true" />
        </button>

        <button
          v-for="folder in chat.sortedFolders"
          :key="folder.id"
          type="button"
          class="flex min-h-11 w-full items-center gap-3 rounded-xl border bg-card px-3.5 py-2 text-left text-sm font-semibold transition-colors hover:bg-muted/60 disabled:opacity-50"
          :disabled="busy"
          :aria-pressed="room.folderId === folder.id"
          @click="pickFolder(folder)"
        >
          <Folder class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
          <span class="min-w-0 flex-1 truncate">{{ folder.name }}</span>
          <Check v-if="room.folderId === folder.id" class="size-4 shrink-0 text-primary" aria-hidden="true" />
        </button>
      </div>

      <DialogFooter class="flex-col-reverse gap-2 sm:flex-row sm:justify-between">
        <Button
          type="button"
          variant="outline"
          class="min-h-11"
          :disabled="busy"
          @click="creatingFolder = true"
        >
          <FolderPlus data-icon="inline-start" />
          New folder…
        </Button>
        <Button type="button" variant="outline" class="min-h-11" :disabled="busy" @click="open = false">
          Cancel
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>

  <RoomFolderDialog
    v-if="creatingFolder"
    v-model:open="creatingFolder"
    :folder="null"
    :assign-room-id="room.id"
    @saved="open = false"
  />
</template>
