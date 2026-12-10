<script setup lang="ts">
import { computed, shallowRef, useId, watch } from 'vue'
import type { Room } from '@/features/chat/types'
import { ApiError } from '@/shared/api/client'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'

const props = defineProps<{
  rooms: Room[]
  defaultRoomId?: string | null
  busy: boolean
  error: unknown
}>()

const emit = defineEmits<{
  create: [payload: { name: string; scope: 'person' | 'room'; roomId?: string | null }]
}>()

const open = defineModel<boolean>('open', { default: false })

const nameId = useId()
const scopeId = useId()
const roomSelectId = useId()

const name = shallowRef('')
const scope = shallowRef<'person' | 'room'>('person')
const roomId = shallowRef('')

watch(open, (isOpen) => {
  if (!isOpen) return
  name.value = ''
  if (props.defaultRoomId && props.rooms.some((r) => r.id === props.defaultRoomId)) {
    scope.value = 'room'
    roomId.value = props.defaultRoomId
  } else {
    scope.value = 'person'
    roomId.value = props.rooms[0]?.id ?? ''
  }
})

const errorMessage = computed(() => {
  if (!props.error) return null
  return props.error instanceof ApiError ? props.error.message : 'Could not create list.'
})

function submit() {
  const trimmed = name.value.trim()
  if (!trimmed) return
  emit('create', {
    name: trimmed,
    scope: scope.value,
    roomId: scope.value === 'room' ? roomId.value : null,
  })
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="sm:max-w-md">
      <DialogHeader>
        <DialogTitle>New list</DialogTitle>
        <DialogDescription>
          Create a personal checklist or a shared list for a room. Agents in that scope can read and update it too.
        </DialogDescription>
      </DialogHeader>
      <form class="flex flex-col gap-4" @submit.prevent="submit">
        <div class="flex flex-col gap-1.5">
          <Label :for="nameId">List name</Label>
          <Input :id="nameId" v-model="name" maxlength="100" placeholder="Shopping, Packing, Weekend chores…" required />
        </div>
        <div class="flex flex-col gap-1.5">
          <Label :for="scopeId">Who can see it</Label>
          <div :id="scopeId" class="grid grid-cols-2 gap-2">
            <Button
              type="button"
              :variant="scope === 'person' ? 'default' : 'outline'"
              class="min-h-10"
              @click="scope = 'person'"
            >
              Just me
            </Button>
            <Button
              type="button"
              :variant="scope === 'room' ? 'default' : 'outline'"
              class="min-h-10"
              :disabled="rooms.length === 0"
              @click="scope = 'room'"
            >
              Shared room
            </Button>
          </div>
        </div>
        <div v-if="scope === 'room'" class="flex flex-col gap-1.5">
          <Label :for="roomSelectId">Room</Label>
          <select
            :id="roomSelectId"
            v-model="roomId"
            class="flex h-10 w-full rounded-md border border-input bg-background px-3 py-2 text-sm text-foreground ring-offset-background focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
          >
            <option v-for="r in rooms" :key="r.id" :value="r.id">{{ r.name }}</option>
          </select>
        </div>
        <p v-if="errorMessage" class="text-sm text-destructive" role="alert">{{ errorMessage }}</p>
        <DialogFooter class="gap-2">
          <Button type="button" variant="outline" :disabled="busy" @click="open = false">Cancel</Button>
          <Button type="submit" :disabled="busy || !name.trim() || (scope === 'room' && !roomId)">
            {{ busy ? 'Creating…' : 'Create list' }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
