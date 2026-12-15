<script setup lang="ts">
import { FolderOpen, ListChecks, Monitor, PanelRight, Users } from '@lucide/vue'
import { Button } from '@/shared/ui/button'
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/shared/ui/dropdown-menu'

defineProps<{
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
  openLists: []
  toggleMembers: []
  toggleScreen: []
  toggleFiles: []
}>()
</script>

<template>
  <DropdownMenu v-if="showLists || showMembers || showScreen || showFiles" :modal="false">
    <DropdownMenuTrigger as-child>
      <Button
        type="button"
        variant="ghost"
        size="icon"
        class="rounded-pill md:hidden"
        aria-label="Room tools"
        data-mobile-room-tools
      >
        <PanelRight />
      </Button>
    </DropdownMenuTrigger>
    <DropdownMenuContent align="end" class="w-48">
      <DropdownMenuItem v-if="showMembers" data-mobile-tool-members @select="emit('toggleMembers')">
        <Users class="mr-2 size-4" aria-hidden="true" />
        {{ membersOpen ? 'Hide members' : `Members (${memberCount})` }}
      </DropdownMenuItem>
      <DropdownMenuItem v-if="showLists" data-mobile-tool-lists @select="emit('openLists')">
        <ListChecks class="mr-2 size-4" aria-hidden="true" />
        Lists
      </DropdownMenuItem>
      <DropdownMenuItem v-if="showScreen" data-mobile-tool-screen @select="emit('toggleScreen')">
        <Monitor class="mr-2 size-4" aria-hidden="true" />
        {{ screenOpen ? 'Hide agent screen' : 'Agent screen' }}
      </DropdownMenuItem>
      <DropdownMenuItem v-if="showFiles" data-mobile-tool-files @select="emit('toggleFiles')">
        <FolderOpen class="mr-2 size-4" aria-hidden="true" />
        {{ filesOpen ? 'Hide files' : 'Files' }}
      </DropdownMenuItem>
    </DropdownMenuContent>
  </DropdownMenu>
</template>
