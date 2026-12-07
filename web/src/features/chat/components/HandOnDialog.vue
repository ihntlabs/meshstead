<script setup lang="ts">
import { ref } from 'vue'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import type { PersonSummary } from '../types'

/**
 * Who should look after a room: one of its people. Nothing happens until one is picked and confirmed.
 * `leaving` is the owner's way out (they hand the room on, then leave); without it the room is only handed over.
 */
const props = defineProps<{ roomName: string; candidates: PersonSummary[]; leaving: boolean; busy?: boolean }>()
const emit = defineEmits<{ confirm: [personId: string]; cancel: [] }>()
const picked = ref<string | null>(null)

function submit() {
  if (picked.value && !props.busy) emit('confirm', picked.value)
}
</script>

<template>
  <Dialog :open="true" @update:open="(open) => { if (!open) emit('cancel') }">
    <DialogContent class="sm:max-w-md" :show-close-button="false">
      <form class="grid gap-4" @submit.prevent="submit">
        <DialogHeader>
          <DialogTitle class="break-words">{{ leaving ? `Transfer ${roomName} before leaving` : `Transfer ${roomName} ownership` }}</DialogTitle>
          <DialogDescription>The new owner can rename the room, manage members, archive it, or delete it.</DialogDescription>
        </DialogHeader>

        <ul v-if="candidates.length" class="flex flex-col gap-2" aria-label="Eligible room owners">
          <li v-for="p in candidates" :key="p.id">
            <Button type="button" variant="outline" class="h-auto pointer-coarse:h-auto min-h-12 w-full justify-start whitespace-normal break-words" :aria-pressed="picked === p.id" :class="picked === p.id ? 'border-primary bg-primary/[0.06]' : ''" @click="picked = p.id">
              {{ p.displayName }}
            </Button>
          </li>
        </ul>
        <p v-else class="text-sm text-muted-foreground">No other members in this room can take ownership. Add a member first, or delete the room.</p>

        <DialogFooter>
          <Button type="button" variant="outline" @click="emit('cancel')">Cancel</Button>
          <Button type="submit" :disabled="!picked || busy">{{ leaving ? 'Transfer and leave' : 'Transfer ownership' }}</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
