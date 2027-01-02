<script setup lang="ts">
import { ChevronDown, Ellipsis, Folder } from '@lucide/vue'
import { computed, useId } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/shared/ui/dropdown-menu'
import type { ChatFolder, Room } from '../types'
import RoomListItem from './RoomListItem.vue'

const props = defineProps<{ folder: ChatFolder; rooms: Room[]; collapsed: boolean }>()
const emit = defineEmits<{
  toggle: []
  openRoom: [roomId: string]
  rename: [folder: ChatFolder]
  delete: [folder: ChatFolder]
  newFolderForRoom: [roomId: string]
}>()

const sectionId = useId()
const folderUnread = computed(() => props.rooms.reduce((sum, r) => sum + (r.unreadCount ?? 0), 0))
</script>

<template>
  <section class="flex flex-col gap-1" :aria-label="folder.name" :data-folder-section="folder.id">
    <div class="group flex items-center gap-0.5">
      <button
        type="button"
        :data-section-toggle="`folder:${folder.id}`"
        class="flex min-h-9 min-w-0 flex-1 items-center gap-1.5 rounded-xl px-2.5 text-left text-[0.8125rem] font-semibold text-muted-foreground transition-colors hover:bg-sidebar-accent/70 hover:text-sidebar-foreground pointer-coarse:min-h-11"
        :aria-expanded="!collapsed"
        :aria-controls="sectionId"
        @click="emit('toggle')"
      >
        <ChevronDown
          class="size-3.5 shrink-0 transition-transform"
          :class="collapsed ? '-rotate-90' : ''"
          aria-hidden="true"
        />
        <Folder class="size-3.5 shrink-0" aria-hidden="true" />
        <span class="min-w-0 flex-1 truncate">{{ folder.name }}</span>
        <Badge
          v-if="collapsed && folderUnread > 0"
          variant="default"
          class="shrink-0 tabular-nums"
          data-section-unread
        >
          {{ folderUnread }}
        </Badge>
      </button>

      <DropdownMenu :modal="false">
        <DropdownMenuTrigger as-child>
          <Button
            type="button"
            variant="ghost"
            size="icon-sm"
            data-folder-actions
            :aria-label="`Actions for folder ${folder.name}`"
            class="shrink-0 opacity-70 hover:opacity-100 data-[state=open]:opacity-100 pointer-coarse:opacity-100"
          >
            <Ellipsis />
          </Button>
        </DropdownMenuTrigger>
        <DropdownMenuContent align="end" class="w-48 max-w-[calc(100vw-2rem)]">
          <DropdownMenuItem class="pointer-coarse:min-h-11" @select="emit('rename', folder)">
            Rename folder…
          </DropdownMenuItem>
          <DropdownMenuSeparator />
          <DropdownMenuItem
            variant="destructive"
            class="pointer-coarse:min-h-11"
            @select="emit('delete', folder)"
          >
            Delete folder…
          </DropdownMenuItem>
        </DropdownMenuContent>
      </DropdownMenu>
    </div>

    <div v-if="!collapsed" :id="sectionId" class="flex flex-col gap-1">
      <RoomListItem
        v-for="room in rooms"
        :key="room.id"
        :room="room"
        @open-room="(roomId) => emit('openRoom', roomId)"
        @new-folder="(roomId) => emit('newFolderForRoom', roomId)"
      />
      <p
        v-if="!rooms.length"
        class="px-3 py-1 text-xs text-muted-foreground"
        data-empty-folder
      >
        No rooms in this folder.
      </p>
    </div>
  </section>
</template>
