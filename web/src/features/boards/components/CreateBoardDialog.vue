<script setup lang="ts">
import { computed, shallowRef, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Textarea } from '@/shared/ui/textarea'
import type { BoardRoomOption, CreateBoardInput } from '../types'

interface Props {
  open: boolean
  sharedRooms: BoardRoomOption[]
  busy: boolean
}

interface Emits {
  'update:open': [value: boolean]
  submit: [payload: CreateBoardInput]
}

const props = defineProps<Props>()
const emit = defineEmits<Emits>()

const ORG_SENTINEL = '__org__'
const name = shallowRef('')
const description = shallowRef('')
const roomId = shallowRef('')

const roomSelectValue = computed({
  get: () => roomId.value || ORG_SENTINEL,
  set: (v: string) => {
    roomId.value = v === ORG_SENTINEL ? '' : v
  },
})

watch(
  () => props.open,
  (isOpen) => {
    if (isOpen) {
      name.value = ''
      description.value = ''
      roomId.value = ''
    }
  },
)

function onSubmit() {
  if (!name.value.trim()) return
  emit('submit', {
    name: name.value.trim(),
    description: description.value.trim() || undefined,
    roomId: roomId.value || null,
  })
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-md">
      <DialogHeader>
        <DialogTitle>New work board</DialogTitle>
        <DialogDescription>Track tasks across board columns from Backlog to Done.</DialogDescription>
      </DialogHeader>
      <form class="flex flex-col gap-4" @submit.prevent="onSubmit">
        <div class="flex flex-col gap-1.5">
          <Label for="board-name">Name</Label>
          <Input id="board-name" v-model="name" data-board-name-input maxlength="100" placeholder="Engineering" required />
        </div>
        <div class="flex flex-col gap-1.5">
          <Label for="board-description">Description</Label>
          <Textarea id="board-description" v-model="description" maxlength="1000" rows="2" class="max-h-40 resize-y" placeholder="Optional scope or workflow notes" />
        </div>
        <div v-if="sharedRooms.length" class="flex flex-col gap-1.5">
          <Label for="board-scope">Visibility</Label>
          <Select v-model="roomSelectValue">
            <SelectTrigger id="board-scope" class="w-full">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem :value="ORG_SENTINEL">Everyone in organization</SelectItem>
              <SelectItem v-for="room in sharedRooms" :key="room.id" :value="room.id">Room: {{ room.name }}</SelectItem>
            </SelectContent>
          </Select>
        </div>
        <DialogFooter>
          <Button type="button" variant="outline" @click="emit('update:open', false)">Cancel</Button>
          <Button type="submit" data-create-board-submit :disabled="busy || !name.trim()">Create board</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
