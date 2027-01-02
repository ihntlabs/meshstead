<script setup lang="ts">
import { ChevronDown, FolderPlus, Pin, Plus, Search, Users } from '@lucide/vue'
import { useLocalStorage } from '@vueuse/core'
import { computed, ref, shallowRef, useId } from 'vue'
import { toast } from 'vue-sonner'
import { useQuickJump } from '@/app/useQuickJump'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { cn } from '@/shared/lib/utils'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Skeleton } from '@/shared/ui/skeleton'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import { useChat } from '../store'
import type { ChatFolder, Room } from '../types'
import { compareRoomsByActivity } from '../useChatDirectory'
import NewDirectMessageDialog from './NewDirectMessageDialog.vue'
import NewRoomDialog from './NewRoomDialog.vue'
import RoomFolderDialog from './RoomFolderDialog.vue'
import RoomFolderSection from './RoomFolderSection.vue'
import RoomListItem from './RoomListItem.vue'

/** `loading`: the directory is being fetched for the first time, so the list shows its skeleton. */
defineProps<{ loading?: boolean }>()
const emit = defineEmits<{ openRoom: [roomId: string]; openAgent: [agentId: string]; openPerson: [personId: string] }>()
const chat = useChat()
const session = useSession()

const COLLAPSED_STORAGE_KEY = 'meshstead.sidebar.collapsed'
// Keep the exact 3-key default so existing collapsed-state snapshots remain stable.
const collapsed = useLocalStorage<Record<string, boolean>>(COLLAPSED_STORAGE_KEY, {
  agents: false,
  people: false,
  shared: false,
})
const isCollapsed = (key: string) => Boolean(collapsed.value[key])
function toggleSection(key: string) {
  collapsed.value = { ...collapsed.value, [key]: !collapsed.value[key] }
}

const pinnedSectionId = useId()
const agentsSectionId = useId()
const peopleSectionId = useId()
const sharedSectionId = useId()
const archivedId = useId()

const knownFolderIds = computed(() => new Set(chat.sortedFolders.map((f) => f.id)))
const allPrivateRooms = computed(() => chat.activeRooms.filter((r) => r.kind === 'Private'))
const allDirectRooms = computed(() => chat.activeRooms.filter((r) => r.kind === 'Direct'))
const isDefaultSectionRoom = (r: Room) => !r.pinnedAt && (!r.folderId || !knownFolderIds.value.has(r.folderId))

const pinnedRooms = computed(() =>
  chat.activeRooms
    .filter((r) => Boolean(r.pinnedAt))
    .toSorted((a, b) => Date.parse(a.pinnedAt!) - Date.parse(b.pinnedAt!) || compareRoomsByActivity(a, b)),
)
const roomsForFolder = (folderId: string) =>
  chat.activeRooms.filter((r) => !r.pinnedAt && r.folderId === folderId)

const defaultPrivateRooms = computed(() => allPrivateRooms.value.filter(isDefaultSectionRoom))
const defaultDirectRooms = computed(() => allDirectRooms.value.filter(isDefaultSectionRoom))
const defaultSharedRooms = computed(() => chat.activeRooms.filter((r) => r.kind === 'Shared' && isDefaultSectionRoom(r)))
/** Archived rooms are quiet: they sit behind a toggle at the bottom instead of among the rooms in use. */
const archivedRooms = computed(() => chat.archivedRooms.filter((r) => r.kind === 'Shared'))
const showArchived = ref(false)
/** Anyone signed in may start a shared room. */
const canStartRoom = computed(() => session.me !== null)
const starting = ref(false)
function opened(roomId: string) {
  starting.value = false
  emit('openRoom', roomId)
}
const pickingPerson = ref(false)
function startDirectMessage(personId: string) {
  pickingPerson.value = false
  emit('openPerson', personId)
}

const folderDialogOpen = shallowRef(false)
const editingFolder = shallowRef<ChatFolder | null>(null)
const assignRoomId = shallowRef<string | null>(null)
function openNewFolder(roomId: string | null = null) {
  editingFolder.value = null
  assignRoomId.value = roomId
  folderDialogOpen.value = true
}
function openRenameFolder(folder: ChatFolder) {
  editingFolder.value = folder
  assignRoomId.value = null
  folderDialogOpen.value = true
}

const deleteConfirmOpen = shallowRef(false)
const deletingTarget = shallowRef<ChatFolder | null>(null)
const deletingFolder = shallowRef(false)
const deleteFolderDescription = computed(
  () => `Delete "${deletingTarget.value?.name ?? ''}"? Rooms in this folder will not be deleted and will return to their default sections.`,
)
function askDeleteFolder(folder: ChatFolder) {
  deletingTarget.value = folder
  deleteConfirmOpen.value = true
}
async function handleDeleteFolder() {
  const target = deletingTarget.value
  if (!target || deletingFolder.value) return
  deletingFolder.value = true
  try {
    await chat.deleteFolder(target.id)
    const { [`folder:${target.id}`]: _, ...rest } = collapsed.value
    collapsed.value = rest
    deleteConfirmOpen.value = false
    deletingTarget.value = null
    toast.success('Folder deleted.')
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not delete folder.')
  } finally {
    deletingFolder.value = false
  }
}

const { openQuickJump } = useQuickJump()

/** Agents you haven't talked with privately yet: one tap opens that room. Shared-room-only WorkspaceHost ACP agents are excluded. */
const newAgents = computed(() =>
  chat.agents.filter(
    (a) => !(a.runtime === 'ExternalAcp' && !a.isPersonalExternal) && !allPrivateRooms.value.some((r) => r.agents.includes(a.id)),
  ),
)
/** People in the org you don't have a direct room with yet: picked via the New message dialog. */
const newPeople = computed(() =>
  chat.people.filter((p) => p.id !== session.me?.personId && !allDirectRooms.value.some((r) => r.people.includes(p.id))),
)

const totalUnread = (rooms: Room[]) => rooms.reduce((sum, r) => sum + (r.unreadCount ?? 0), 0)
const pinnedUnread = computed(() => totalUnread(pinnedRooms.value))
const agentsUnread = computed(() => totalUnread(defaultPrivateRooms.value))
const peopleUnread = computed(() => totalUnread(defaultDirectRooms.value))
const sharedUnread = computed(() => totalUnread(defaultSharedRooms.value))

const itemClass = (active: boolean) =>
  cn(
    'room-item flex min-h-12 w-full items-center gap-3 rounded-xl px-2.5 py-1.5 text-left text-[0.95rem] transition-[background-color,box-shadow]',
    active ? 'bg-sidebar-accent font-semibold text-sidebar-accent-foreground shadow-soft' : 'text-sidebar-foreground hover:bg-sidebar-accent/70',
  )

const sectionHeaderClass =
  'flex min-h-9 w-full items-center gap-1.5 rounded-xl px-2.5 text-left text-[0.8125rem] font-semibold text-muted-foreground transition-colors hover:bg-sidebar-accent/70 hover:text-sidebar-foreground pointer-coarse:min-h-11'
</script>

<template>
  <div v-if="loading && !chat.rooms.length && !chat.agents.length" class="flex flex-col gap-3 px-2.5 pt-1" aria-busy="true" aria-label="Loading rooms">
    <Skeleton class="h-3 w-20" />
    <div v-for="n in 3" :key="n" class="flex items-center gap-3 py-1">
      <Skeleton class="size-9 rounded-agent" />
      <Skeleton class="h-4" :style="{ width: `${7 + n * 2}rem` }" />
    </div>
  </div>
  <nav v-else class="flex flex-col gap-5" aria-label="Rooms">
    <div class="flex items-center gap-1.5">
      <button
        type="button"
        data-quick-jump
        class="flex min-h-9 min-w-0 flex-1 items-center gap-2 rounded-xl border bg-background/60 px-3 text-sm text-muted-foreground transition-colors hover:bg-sidebar-accent/70 hover:text-sidebar-foreground pointer-coarse:min-h-11"
        @click="openQuickJump"
      >
        <Search class="size-3.5 shrink-0" aria-hidden="true" />
        <span class="flex-1 truncate text-left">Quick jump</span>
        <kbd class="rounded border bg-muted px-1.5 py-0.5 font-mono text-[0.6875rem] text-muted-foreground">⌘K</kbd>
      </button>
      <Button
        type="button"
        variant="outline"
        size="icon"
        data-new-folder
        aria-label="New folder"
        title="New folder"
        class="shrink-0 rounded-xl bg-background/60 text-muted-foreground hover:bg-sidebar-accent/70 hover:text-sidebar-foreground"
        @click="openNewFolder(null)"
      >
        <FolderPlus />
      </Button>
    </div>

    <section v-if="pinnedRooms.length" class="flex flex-col gap-1" aria-label="Pinned" data-pinned-rooms-section>
      <button
        type="button"
        data-section-toggle="pinned"
        :class="sectionHeaderClass"
        :aria-expanded="!isCollapsed('pinned')"
        :aria-controls="pinnedSectionId"
        @click="toggleSection('pinned')"
      >
        <ChevronDown class="size-3.5 shrink-0 transition-transform" :class="isCollapsed('pinned') ? '-rotate-90' : ''" aria-hidden="true" />
        <Pin class="size-3.5 shrink-0" aria-hidden="true" />
        <span class="min-w-0 flex-1 truncate">Pinned</span>
        <Badge v-if="isCollapsed('pinned') && pinnedUnread > 0" variant="default" class="shrink-0 tabular-nums" data-section-unread>{{ pinnedUnread }}</Badge>
      </button>
      <div v-if="!isCollapsed('pinned')" :id="pinnedSectionId" class="flex flex-col gap-1">
        <RoomListItem
          v-for="room in pinnedRooms"
          :key="room.id"
          :room="room"
          show-folder-hint
          @open-room="(roomId) => emit('openRoom', roomId)"
          @new-folder="openNewFolder"
        />
      </div>
    </section>

    <RoomFolderSection
      v-for="folder in chat.sortedFolders"
      :key="folder.id"
      :folder="folder"
      :rooms="roomsForFolder(folder.id)"
      :collapsed="isCollapsed(`folder:${folder.id}`)"
      @toggle="toggleSection(`folder:${folder.id}`)"
      @open-room="(roomId) => emit('openRoom', roomId)"
      @rename="openRenameFolder"
      @delete="askDeleteFolder"
      @new-folder-for-room="openNewFolder"
    />

    <section v-if="defaultPrivateRooms.length || newAgents.length || !allPrivateRooms.length" class="flex flex-col gap-1" aria-label="Agents">
      <button
        type="button"
        data-section-toggle="agents"
        :class="sectionHeaderClass"
        :aria-expanded="!isCollapsed('agents')"
        :aria-controls="agentsSectionId"
        @click="toggleSection('agents')"
      >
        <ChevronDown class="size-3.5 shrink-0 transition-transform" :class="isCollapsed('agents') ? '-rotate-90' : ''" aria-hidden="true" />
        <span class="min-w-0 flex-1 truncate">Agents</span>
        <Badge v-if="isCollapsed('agents') && agentsUnread > 0" variant="default" class="shrink-0 tabular-nums" data-section-unread>{{ agentsUnread }}</Badge>
      </button>
      <div v-if="!isCollapsed('agents')" :id="agentsSectionId" class="flex flex-col gap-1">
        <RoomListItem
          v-for="room in defaultPrivateRooms"
          :key="room.id"
          :room="room"
          @open-room="(roomId) => emit('openRoom', roomId)"
          @new-folder="openNewFolder"
        />
        <button v-for="agent in newAgents" :key="agent.id" :class="itemClass(false)" @click="emit('openAgent', agent.id)">
          <SpeakerAvatar :name="agent.displayName" agent />
          <span class="min-w-0 flex-1 truncate">{{ agent.displayName }}</span>
        </button>
        <p v-if="!allPrivateRooms.length && !newAgents.length" class="px-3 text-sm text-muted-foreground">No agents yet.</p>
      </div>
    </section>

    <section v-if="defaultDirectRooms.length || newPeople.length" class="flex flex-col gap-1" aria-label="Direct messages">
      <button
        type="button"
        data-section-toggle="people"
        :class="sectionHeaderClass"
        :aria-expanded="!isCollapsed('people')"
        :aria-controls="peopleSectionId"
        @click="toggleSection('people')"
      >
        <ChevronDown class="size-3.5 shrink-0 transition-transform" :class="isCollapsed('people') ? '-rotate-90' : ''" aria-hidden="true" />
        <span class="min-w-0 flex-1 truncate">Direct messages</span>
        <Badge v-if="isCollapsed('people') && peopleUnread > 0" variant="default" class="shrink-0 tabular-nums" data-section-unread>{{ peopleUnread }}</Badge>
      </button>
      <div v-if="!isCollapsed('people')" :id="peopleSectionId" class="flex flex-col gap-1">
        <RoomListItem
          v-for="room in defaultDirectRooms"
          :key="room.id"
          :room="room"
          @open-room="(roomId) => emit('openRoom', roomId)"
          @new-folder="openNewFolder"
        />
        <button v-if="newPeople.length" type="button" data-new-dm :class="itemClass(false)" @click="pickingPerson = true">
          <span class="grid size-9 shrink-0 place-items-center rounded-person border border-dashed text-muted-foreground" aria-hidden="true"><Plus class="size-[1.125rem]" /></span>
          <span class="min-w-0 flex-1 truncate">New message</span>
        </button>
      </div>
    </section>

    <section v-if="defaultSharedRooms.length || canStartRoom" class="flex flex-col gap-1" aria-label="Rooms">
      <button
        type="button"
        data-section-toggle="shared"
        :class="sectionHeaderClass"
        :aria-expanded="!isCollapsed('shared')"
        :aria-controls="sharedSectionId"
        @click="toggleSection('shared')"
      >
        <ChevronDown class="size-3.5 shrink-0 transition-transform" :class="isCollapsed('shared') ? '-rotate-90' : ''" aria-hidden="true" />
        <span class="min-w-0 flex-1 truncate">Rooms</span>
        <Badge v-if="isCollapsed('shared') && sharedUnread > 0" variant="default" class="shrink-0 tabular-nums" data-section-unread>{{ sharedUnread }}</Badge>
      </button>
      <div v-if="!isCollapsed('shared')" :id="sharedSectionId" class="flex flex-col gap-1">
        <RoomListItem
          v-for="room in defaultSharedRooms"
          :key="room.id"
          :room="room"
          @open-room="(roomId) => emit('openRoom', roomId)"
          @new-folder="openNewFolder"
        />
        <button v-if="canStartRoom" type="button" :class="itemClass(false)" @click="starting = true">
          <span class="grid size-9 shrink-0 place-items-center rounded-person border border-dashed text-muted-foreground" aria-hidden="true"><Plus class="size-[1.125rem]" /></span>
          <span class="min-w-0 flex-1 truncate">New room</span>
        </button>
      </div>
    </section>

    <section v-if="archivedRooms.length" class="flex flex-col gap-1" :aria-label="showArchived ? 'Archived' : undefined">
      <button
        type="button"
        class="flex min-h-11 items-center gap-2 rounded-xl px-3 text-left text-[0.8125rem] font-semibold text-muted-foreground hover:bg-sidebar-accent/70"
        :aria-expanded="showArchived"
        :aria-controls="archivedId"
        @click="showArchived = !showArchived"
      >
        <ChevronDown class="size-4 transition-transform" :class="showArchived ? '' : '-rotate-90'" aria-hidden="true" />
        Archived
      </button>
      <div :id="archivedId" class="flex flex-col gap-1">
        <template v-if="showArchived">
          <button v-for="room in archivedRooms" :key="room.id" :class="itemClass(room.id === chat.currentRoomId)" :aria-current="room.id === chat.currentRoomId ? 'page' : undefined" @click="emit('openRoom', room.id)">
            <span class="grid size-9 shrink-0 place-items-center rounded-person bg-secondary text-secondary-foreground opacity-70" aria-hidden="true"><Users class="size-[1.125rem]" /></span>
            <span class="min-w-0 flex-1 truncate text-muted-foreground">{{ room.name }}</span>
          </button>
        </template>
      </div>
    </section>

    <NewDirectMessageDialog v-model:open="pickingPerson" :people="newPeople" @select="startDirectMessage" />
    <NewRoomDialog v-if="starting" @created="opened" @cancel="starting = false" />
    <RoomFolderDialog v-model:open="folderDialogOpen" :folder="editingFolder" :assign-room-id="assignRoomId" />
    <ConfirmDialog
      v-model:open="deleteConfirmOpen"
      variant="destructive"
      :busy="deletingFolder"
      title="Delete folder?"
      :description="deleteFolderDescription"
      confirm-label="Delete folder"
      confirming-label="Deleting..."
      confirm-test-id="confirm-delete-folder"
      @confirm="handleDeleteFolder"
    />
  </nav>
</template>
