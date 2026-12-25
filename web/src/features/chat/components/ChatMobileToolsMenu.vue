<script setup lang="ts">
import { FolderOpen, ListChecks, MessageSquareText, Monitor, PanelRight, Search, Users } from '@lucide/vue'
import { Button } from '@/shared/ui/button'
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuSeparator, DropdownMenuTrigger } from '@/shared/ui/dropdown-menu'

defineProps<{
  showThreads?: boolean
  threadCount?: number
  showSearch?: boolean
  showLists: boolean
  showMembers: boolean
  memberCount: number
  membersOpen: boolean
  showScreen: boolean
  screenOpen: boolean
  showFiles: boolean
  filesOpen: boolean
}>()

const emit = defineEmits<{
  openThreads: []
  openSearch: []
  openLists: []
  toggleMembers: []
  toggleScreen: []
  toggleFiles: []
}>()
</script>

<template>
  <DropdownMenu v-if="showThreads || showSearch || showLists || showMembers || showScreen || showFiles" :modal="false">
    <DropdownMenuTrigger as-child>
      <Button
        type="button"
        variant="ghost"
        size="icon"
        class="relative shrink-0 rounded-pill @[38rem]:hidden pointer-coarse:min-h-11 pointer-coarse:min-w-10"
        aria-label="Room tools"
        data-mobile-room-tools
      >
        <PanelRight />
        <span
          v-if="showThreads && (threadCount ?? 0) > 0"
          class="absolute top-1.5 right-1.5 size-2 rounded-full bg-primary sm:hidden"
          aria-hidden="true"
        />
      </Button>
    </DropdownMenuTrigger>
    <DropdownMenuContent align="end" class="w-52">
      <DropdownMenuItem v-if="showThreads" data-mobile-tool-threads class="sm:hidden pointer-coarse:min-h-11" @select="emit('openThreads')">
        <MessageSquareText class="mr-2 size-4" aria-hidden="true" />
        <span class="flex-1">Threads</span>
        <span v-if="(threadCount ?? 0) > 0" class="ml-2 rounded-full bg-secondary px-1.5 py-0.5 text-xs font-medium text-secondary-foreground tabular-nums">
          {{ threadCount }}
        </span>
      </DropdownMenuItem>
      <DropdownMenuItem v-if="showSearch" data-mobile-tool-search class="sm:hidden pointer-coarse:min-h-11" @select="emit('openSearch')">
        <Search class="mr-2 size-4" aria-hidden="true" />
        Search messages
      </DropdownMenuItem>
      <DropdownMenuSeparator v-if="(showThreads || showSearch) && (showMembers || showLists || showScreen || showFiles)" class="sm:hidden" />
      <DropdownMenuItem v-if="showMembers" data-mobile-tool-members class="pointer-coarse:min-h-11" @select="emit('toggleMembers')">
        <Users class="mr-2 size-4" aria-hidden="true" />
        {{ membersOpen ? 'Hide members' : `Members (${memberCount})` }}
      </DropdownMenuItem>
      <DropdownMenuItem v-if="showLists" data-mobile-tool-lists class="pointer-coarse:min-h-11" @select="emit('openLists')">
        <ListChecks class="mr-2 size-4" aria-hidden="true" />
        Lists
      </DropdownMenuItem>
      <DropdownMenuItem v-if="showScreen" data-mobile-tool-screen class="pointer-coarse:min-h-11" @select="emit('toggleScreen')">
        <Monitor class="mr-2 size-4" aria-hidden="true" />
        {{ screenOpen ? 'Hide agent screen' : 'Agent screen' }}
      </DropdownMenuItem>
      <DropdownMenuItem v-if="showFiles" data-mobile-tool-files class="pointer-coarse:min-h-11" @select="emit('toggleFiles')">
        <FolderOpen class="mr-2 size-4" aria-hidden="true" />
        {{ filesOpen ? 'Hide files' : 'Files' }}
      </DropdownMenuItem>
    </DropdownMenuContent>
  </DropdownMenu>
</template>
