<script setup lang="ts">
import { computed, nextTick, shallowRef, useId, useTemplateRef, watch } from 'vue'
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
import { Input } from '@/shared/ui/input'
import { useChat } from '../store'
import type { ChatFolder } from '../types'

const props = defineProps<{ folder: ChatFolder | null; assignRoomId?: string | null }>()
const emit = defineEmits<{ saved: [folder: ChatFolder] }>()
const open = defineModel<boolean>('open', { default: false })

const chat = useChat()
const inputId = useId()
const nameInputEl = useTemplateRef<HTMLInputElement | { $el?: HTMLElement }>('nameInputEl')
const nameInput = shallowRef('')
const error = shallowRef<string | null>(null)
const busy = shallowRef(false)
const createdFolder = shallowRef<ChatFolder | null>(null)

const isRename = computed(() => props.folder !== null)
const trimmedName = computed(() => nameInput.value.trim())

function focusIfFinePointer() {
  if (typeof window === 'undefined') return
  if (typeof window.matchMedia === 'function' && !window.matchMedia('(pointer: fine)').matches) return
  const target = nameInputEl.value
  const el = target instanceof HTMLInputElement ? target : target?.$el instanceof HTMLInputElement ? target.$el : null
  el?.focus()
}

function resetState() {
  nameInput.value = props.folder?.name ?? ''
  error.value = null
  createdFolder.value = null
}

watch(
  [open, () => props.folder],
  ([isOpen]) => {
    if (!isOpen) return
    resetState()
    void nextTick(focusIfFinePointer)
  },
  { immediate: true },
)

watch(nameInput, (val) => {
  error.value = null
  if (createdFolder.value && val.trim() !== createdFolder.value.name) {
    createdFolder.value = null
  }
})

const dialogOpen = computed({
  get: () => open.value,
  set: (value: boolean) => {
    if (!value && busy.value) return
    open.value = value
  },
})

async function submit() {
  const trimmed = trimmedName.value
  if (!trimmed || busy.value) return

  busy.value = true
  error.value = null

  try {
    let saved: ChatFolder
    if (props.folder) {
      saved = await chat.renameFolder(props.folder.id, trimmed)
      toast.success('Folder renamed.')
    } else {
      if (!createdFolder.value || createdFolder.value.name !== trimmed) {
        createdFolder.value = await chat.createFolder(trimmed)
      }
      saved = createdFolder.value
      if (props.assignRoomId) {
        try {
          await chat.assignRoomFolder(props.assignRoomId, saved.id)
        } catch (e) {
          error.value = e instanceof ApiError ? e.message : 'Folder was created, but moving the room failed. Try again.'
          return
        }
      }
      toast.success(`Folder "${saved.name}" created.`)
    }
    emit('saved', saved)
    open.value = false
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : isRename.value ? 'Could not rename folder.' : 'Could not create folder.'
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <Dialog v-model:open="dialogOpen">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-md">
      <form class="grid gap-4" @submit.prevent="submit">
        <DialogHeader>
          <DialogTitle>{{ isRename ? 'Rename folder' : 'New folder' }}</DialogTitle>
          <DialogDescription>
            {{ isRename ? 'Update this personal sidebar folder name.' : 'Group rooms together in your own sidebar.' }}
          </DialogDescription>
        </DialogHeader>

        <div class="flex flex-col gap-1.5">
          <label :for="inputId" class="text-sm font-semibold">Folder name</label>
          <Input
            :id="inputId"
            ref="nameInputEl"
            v-model="nameInput"
            type="text"
            maxlength="40"
            autocomplete="off"
            placeholder="Household, Work, Projects…"
            class="pointer-coarse:min-h-11"
            :aria-invalid="error ? 'true' : undefined"
          />
          <p v-if="error" role="alert" data-folder-error class="text-sm text-destructive">
            {{ error }}
          </p>
        </div>

        <DialogFooter>
          <Button type="button" variant="outline" :disabled="busy" @click="dialogOpen = false">
            Cancel
          </Button>
          <Button type="submit" :disabled="!trimmedName || busy">
            {{ busy ? (isRename ? 'Saving…' : 'Creating…') : (isRename ? 'Save' : (createdFolder && assignRoomId ? 'Retry move' : 'Create folder')) }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
