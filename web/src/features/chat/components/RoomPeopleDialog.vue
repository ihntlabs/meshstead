<script setup lang="ts">
import { computed, ref } from 'vue'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import type { PersonSummary, PresenceStatus, Room } from '../types'

/** Who is in a shared room: everyone in the directory, the room's own people ticked. Saved as the whole list. */
const props = defineProps<{ room: Room; people: PersonSummary[]; presence?: Record<string, Exclude<PresenceStatus, 'offline'>>; busy?: boolean }>()
const emit = defineEmits<{ save: [people: string[]]; cancel: [] }>()
const checked = ref([...props.room.people])
const visiblePeople = computed(() =>
  props.people.filter((p) => (!p.disabledAt && !p.erasedAt) || checked.value.includes(p.id)),
)

function toggle(id: string, on: boolean | 'indeterminate') {
  const i = checked.value.indexOf(id)
  if (on === true && i < 0) checked.value.push(id)
  if (on !== true && i >= 0) checked.value.splice(i, 1)
}
</script>

<template>
  <Dialog :open="true" @update:open="(open) => { if (!open) emit('cancel') }">
    <DialogContent class="sm:max-w-md" :show-close-button="false">
      <form class="grid gap-4" @submit.prevent="emit('save', [...checked])">
        <DialogHeader>
          <DialogTitle class="break-words">Members in {{ room.name }}</DialogTitle>
          <DialogDescription>Removing a member revokes their access to this room's history immediately.</DialogDescription>
        </DialogHeader>
        <div class="grid max-h-[50dvh] gap-2 overflow-y-auto">
          <label v-for="p in visiblePeople" :key="p.id" class="flex min-h-12 cursor-pointer items-center gap-3 rounded-xl border bg-card px-3.5 py-2.5 font-semibold transition-colors hover:bg-muted/60 has-[[data-state=checked]]:border-primary/40 has-[[data-state=checked]]:bg-primary/[0.06]">
            <Checkbox :model-value="checked.includes(p.id)" @update:model-value="(v) => toggle(p.id, v)" />
            <SpeakerAvatar :name="p.displayName" size="sm" :presence="presence?.[p.id] ?? 'offline'" />
            <span class="min-w-0 flex-1 break-words">{{ p.displayName }}</span>
            <span v-if="presence?.[p.id]" class="text-xs font-normal text-muted-foreground">{{ presence[p.id] === 'online' ? 'Online' : 'Away' }}</span>
          </label>
        </div>
        <DialogFooter>
          <Button type="button" variant="outline" @click="emit('cancel')">Cancel</Button>
          <Button type="submit" :disabled="busy">Save</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
