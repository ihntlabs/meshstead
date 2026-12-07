<script setup lang="ts">
import { computed } from 'vue'
import { Button } from '@/shared/ui/button'
import { useArchiveRestore } from '../lib/roomActions'
import { useChat } from '../store'
import type { Room } from '../types'

/** Above the conversation of an archived room: who archived it and when, and (for someone who looks after it) the way back. */
const props = defineProps<{ room: Room }>()
const chat = useChat()
const { restore } = useArchiveRestore(() => props.room.id)

const day = new Intl.DateTimeFormat(undefined, { day: 'numeric', month: 'long' })
const sentence = computed(() => {
  const by = props.room.archivedBy ? chat.personName(props.room.archivedBy) : 'Someone'
  const on = props.room.archivedAt ? ` on ${day.format(new Date(props.room.archivedAt))}` : ''
  return `Archived by ${by}${on}. Read-only.`
})
</script>

<template>
  <div class="flex flex-wrap items-center gap-x-3 gap-y-2 border-b bg-muted/60 px-4 py-2.5 text-sm sm:px-6" role="status" data-archived-banner>
    <p class="min-w-0 flex-1 break-words">{{ sentence }}</p>
    <Button v-if="room.canManage" type="button" size="sm" variant="outline" :disabled="restore.isPending.value" @click="restore.mutate()">Restore</Button>
  </div>
</template>
