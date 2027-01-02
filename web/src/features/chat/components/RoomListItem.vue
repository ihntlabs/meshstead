<script setup lang="ts">
import { BellOff, Check, Ellipsis, Folder, Users } from '@lucide/vue'
import { computed, shallowRef, useId } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { cn } from '@/shared/lib/utils'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/shared/ui/dropdown-menu'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import { useChat } from '../store'
import type { ChatFolder, Room } from '../types'

const props = defineProps<{ room: Room; showFolderHint?: boolean }>()
const emit = defineEmits<{ openRoom: [roomId: string]; newFolder: [roomId: string] }>()

const chat = useChat()
const session = useSession()
const statusId = useId()
const busy = shallowRef(false)

const active = computed(() => props.room.id === chat.currentRoomId)
const isWorking = computed(() => chat.answering && props.room.id === chat.currentRoomId)
const directPeerId = computed(() => props.room.people.find((id) => id !== session.me?.personId))
const peerPresence = computed(() => chat.presenceOf(directPeerId.value))
const presenceLabel = (status: 'online' | 'away' | 'offline') =>
  status === 'online' ? 'Online' : status === 'away' ? 'Away' : ''

const inKnownFolder = computed(() =>
  Boolean(props.room.folderId && chat.sortedFolders.some((f) => f.id === props.room.folderId)),
)
const showHint = computed(() => Boolean(props.showFolderHint && props.room.folderName && inKnownFolder.value))

function roomSummary(room: Room): string {
  const p = room.people.length
  const a = room.agents.length
  const parts: string[] = []
  if (room.openToOrg) parts.push(`Everyone (${p})`)
  else if (p > 0) parts.push(`${p} ${p === 1 ? 'person' : 'people'}`)
  if (a > 0) parts.push(`${a} ${a === 1 ? 'agent' : 'agents'}`)
  return parts.join(' · ')
}

const describedBy = computed(() => {
  if (props.room.kind === 'Shared') return statusId
  if (props.room.kind === 'Private' && isWorking.value) return statusId
  return undefined
})

const itemClass = (isActive: boolean) =>
  cn(
    'room-item flex min-h-12 min-w-0 flex-1 items-center gap-3 rounded-xl px-2.5 py-1.5 text-left text-[0.95rem] transition-[background-color,box-shadow]',
    isActive
      ? 'bg-sidebar-accent font-semibold text-sidebar-accent-foreground shadow-soft'
      : 'text-sidebar-foreground hover:bg-sidebar-accent/70',
  )

async function togglePin() {
  if (busy.value) return
  busy.value = true
  const next = !props.room.pinnedAt
  try {
    await chat.setRoomPinned(props.room.id, next)
    toast.success(next ? 'Room pinned.' : 'Room unpinned.')
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : next ? 'Could not pin room.' : 'Could not unpin room.')
  } finally {
    busy.value = false
  }
}

async function moveToFolder(folder: ChatFolder) {
  if (busy.value || props.room.folderId === folder.id) return
  busy.value = true
  try {
    await chat.assignRoomFolder(props.room.id, folder.id)
    toast.success(`Moved to ${folder.name}.`)
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not move room to folder.')
  } finally {
    busy.value = false
  }
}

async function clearFolder() {
  if (busy.value) return
  busy.value = true
  try {
    await chat.assignRoomFolder(props.room.id, null)
    toast.success('Removed from folder.')
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not remove room from folder.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div class="group relative flex items-center gap-0.5">
    <button
      type="button"
      :class="itemClass(active)"
      :aria-current="active ? 'page' : undefined"
      :aria-describedby="describedBy"
      @click="emit('openRoom', room.id)"
    >
      <template v-if="room.kind === 'Private'">
        <SpeakerAvatar :name="room.name" agent :working="isWorking" />
        <span class="min-w-0 flex-1 truncate">{{ room.name }}</span>
        <span
          v-if="showHint"
          data-room-folder-hint
          class="inline-flex max-w-24 shrink-0 items-center gap-1 truncate text-xs font-normal text-muted-foreground"
        >
          <Folder class="size-3 shrink-0" aria-hidden="true" />
          <span class="truncate">{{ room.folderName }}</span>
        </span>
        <span v-if="isWorking" class="text-xs font-normal text-muted-foreground" aria-hidden="true">responding</span>
      </template>

      <template v-else-if="room.kind === 'Direct'">
        <SpeakerAvatar :name="room.name" :presence="peerPresence" />
        <span class="min-w-0 flex-1 truncate">{{ room.name }}</span>
        <span
          v-if="showHint"
          data-room-folder-hint
          class="inline-flex max-w-24 shrink-0 items-center gap-1 truncate text-xs font-normal text-muted-foreground"
        >
          <Folder class="size-3 shrink-0" aria-hidden="true" />
          <span class="truncate">{{ room.folderName }}</span>
        </span>
        <span v-if="peerPresence !== 'offline'" class="sr-only">{{ presenceLabel(peerPresence) }}</span>
      </template>

      <template v-else>
        <span class="relative grid size-9 shrink-0 place-items-center rounded-person bg-secondary text-secondary-foreground" aria-hidden="true">
          <Users class="size-[1.125rem]" />
          <Transition name="ember"><span v-if="isWorking" class="ember" /></Transition>
        </span>
        <span class="flex min-w-0 flex-1 flex-col">
          <span class="truncate">{{ room.name }}</span>
          <span class="truncate text-xs font-normal text-muted-foreground" aria-hidden="true">
            {{ isWorking ? 'An agent is responding' : roomSummary(room) }}
          </span>
        </span>
        <span
          v-if="showHint"
          data-room-folder-hint
          class="inline-flex max-w-24 shrink-0 items-center gap-1 truncate text-xs font-normal text-muted-foreground"
        >
          <Folder class="size-3 shrink-0" aria-hidden="true" />
          <span class="truncate">{{ room.folderName }}</span>
        </span>
      </template>

      <BellOff v-if="chat.isMuted(room)" class="size-3.5 shrink-0 text-muted-foreground" aria-label="Muted" data-muted-indicator />
      <Badge v-if="(room.unreadCount ?? 0) > 0" :variant="chat.isMuted(room) ? 'secondary' : 'default'" class="shrink-0 tabular-nums" data-unread-badge>{{ room.unreadCount }}</Badge>
    </button>

    <span v-if="room.kind === 'Private' && isWorking" :id="statusId" class="sr-only">Responding now</span>
    <span v-else-if="room.kind === 'Shared'" :id="statusId" class="sr-only">
      {{ isWorking ? 'An agent is responding now. ' : '' }}{{ roomSummary(room) }}
    </span>

    <DropdownMenu :modal="false">
      <DropdownMenuTrigger as-child>
        <Button
          type="button"
          variant="ghost"
          size="icon-sm"
          data-room-organize-trigger
          :aria-label="`Organize ${room.name}`"
          class="shrink-0 opacity-0 group-hover:opacity-100 focus-visible:opacity-100 data-[state=open]:opacity-100 pointer-coarse:opacity-100"
        >
          <Ellipsis />
        </Button>
      </DropdownMenuTrigger>
      <DropdownMenuContent align="end" class="w-56 max-w-[calc(100vw-2rem)]">
        <DropdownMenuItem class="pointer-coarse:min-h-11" :disabled="busy" @select="togglePin">
          {{ room.pinnedAt ? 'Unpin room' : 'Pin room' }}
        </DropdownMenuItem>
        <DropdownMenuSeparator />
        <template v-if="chat.sortedFolders.length > 0">
          <DropdownMenuLabel class="text-xs text-muted-foreground">Folder</DropdownMenuLabel>
          <div class="max-h-48 overflow-y-auto">
            <DropdownMenuItem
              v-for="folder in chat.sortedFolders"
              :key="folder.id"
              class="flex items-center gap-2 pointer-coarse:min-h-11"
              :disabled="busy"
              @select="moveToFolder(folder)"
            >
              <Folder class="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
              <span class="min-w-0 flex-1 truncate">{{ folder.name }}</span>
              <Check v-if="room.folderId === folder.id" class="size-3.5 shrink-0 text-primary" aria-hidden="true" />
            </DropdownMenuItem>
          </div>
          <DropdownMenuItem
            v-if="inKnownFolder"
            class="pointer-coarse:min-h-11"
            :disabled="busy"
            @select="clearFolder"
          >
            Remove from folder
          </DropdownMenuItem>
          <DropdownMenuSeparator />
        </template>
        <DropdownMenuItem class="pointer-coarse:min-h-11" @select="emit('newFolder', room.id)">
          New folder…
        </DropdownMenuItem>
      </DropdownMenuContent>
    </DropdownMenu>
  </div>
</template>
