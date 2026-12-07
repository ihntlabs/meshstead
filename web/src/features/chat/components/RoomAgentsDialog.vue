<script setup lang="ts">
import { ref } from 'vue'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import type { AgentSummary, Room } from '../types'

/** Which agents are in a shared room: everyone in the directory, the room's own agents ticked. Saved as the whole list. */
const props = defineProps<{ room: Room; agents: AgentSummary[]; busy?: boolean }>()
const emit = defineEmits<{ save: [agents: string[]]; cancel: [] }>()
const checked = ref([...props.room.agents])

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
          <DialogTitle class="break-words">Agents in {{ room.name }}</DialogTitle>
          <DialogDescription>Choose which agents can participate in this room.</DialogDescription>
        </DialogHeader>
        <div v-if="agents.length" class="grid max-h-[50dvh] gap-2 overflow-y-auto">
          <label
            v-for="a in agents"
            :key="a.id"
            class="flex min-h-12 cursor-pointer items-center gap-3 rounded-xl border bg-card px-3.5 py-2.5 font-semibold transition-colors hover:bg-muted/60 has-[[data-state=checked]]:border-primary/40 has-[[data-state=checked]]:bg-primary/[0.06]"
          >
            <Checkbox :model-value="checked.includes(a.id)" @update:model-value="(v) => toggle(a.id, v)" />
            <span class="min-w-0 break-words">{{ a.displayName }}</span>
          </label>
        </div>
        <p v-else class="text-sm text-muted-foreground">No agents available yet.</p>
        <DialogFooter>
          <Button type="button" variant="outline" @click="emit('cancel')">Cancel</Button>
          <Button type="submit" :disabled="busy">Save</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
