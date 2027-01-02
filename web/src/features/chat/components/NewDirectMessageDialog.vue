<script setup lang="ts">
import { computed, ref, watch } from 'vue'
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
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import { useChat } from '../store'
import type { PersonSummary } from '../types'

const props = defineProps<{ people: PersonSummary[] }>()
const emit = defineEmits<{ select: [personId: string] }>()
const open = defineModel<boolean>('open', { default: false })

const chat = useChat()
const personQuery = ref('')

watch(open, (isOpen) => {
  if (isOpen) personQuery.value = ''
})

const presenceLabel = (status: 'online' | 'away' | 'offline') =>
  status === 'online' ? 'Online' : status === 'away' ? 'Away' : ''

const filteredPeople = computed(() => {
  const q = personQuery.value.trim().toLowerCase()
  if (!q) return props.people
  return props.people.filter((p) => p.displayName.toLowerCase().includes(q))
})

function pick(personId: string) {
  open.value = false
  emit('select', personId)
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-md" :show-close-button="false">
      <DialogHeader>
        <DialogTitle>New message</DialogTitle>
        <DialogDescription>Start a direct message with a member of your organization.</DialogDescription>
      </DialogHeader>
      <Input
        v-if="people.length > 5"
        v-model="personQuery"
        type="search"
        placeholder="Search members…"
        autocomplete="off"
        class="pointer-coarse:min-h-11"
      />
      <div class="grid max-h-[50dvh] gap-1.5 overflow-y-auto">
        <button
          v-for="person in filteredPeople"
          :key="person.id"
          type="button"
          class="flex min-h-12 w-full items-center gap-3 rounded-xl border bg-card px-3.5 py-2 text-left font-semibold transition-colors hover:bg-muted/60"
          @click="pick(person.id)"
        >
          <SpeakerAvatar :name="person.displayName" :presence="chat.presenceOf(person.id)" />
          <span class="min-w-0 flex-1 truncate">{{ person.displayName }}</span>
          <span v-if="chat.presenceOf(person.id) !== 'offline'" class="text-xs font-normal text-muted-foreground">
            {{ presenceLabel(chat.presenceOf(person.id)) }}
          </span>
        </button>
        <p v-if="!filteredPeople.length" class="px-2 py-4 text-center text-sm text-muted-foreground">
          No matching members.
        </p>
      </div>
      <DialogFooter>
        <Button type="button" variant="outline" @click="open = false">Cancel</Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
