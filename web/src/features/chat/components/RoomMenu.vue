<script setup lang="ts">
import { Ellipsis } from '@lucide/vue'
import { computed, shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuSeparator, DropdownMenuSub, DropdownMenuSubContent, DropdownMenuSubTrigger, DropdownMenuTrigger } from '@/shared/ui/dropdown-menu'
import { Input } from '@/shared/ui/input'
import { roomDownloadUrl } from '../api'
import type { Room } from '../types'
import DeleteDialog from './DeleteDialog.vue'
import HandOnDialog from './HandOnDialog.vue'
import RoomAgentsDialog from './RoomAgentsDialog.vue'
import RoomFolderMoveDialog from './RoomFolderMoveDialog.vue'
import RoomNotices from './RoomNotices.vue'
import RoomPeopleDialog from './RoomPeopleDialog.vue'
import RoomRetentionDialog from './RoomRetentionDialog.vue'
import { useRoomMenuActions } from './useRoomMenuActions'

/**
 * The actions on one room, each only for someone allowed it: every member can configure notifications, pin/unpin,
 * and organize folders; whoever looks after a shared room (`canManage`) may rename it, change its people, hand it on,
 * reset its computer, archive or restore it and delete it; every member may leave.
 */
const props = defineProps<{ room: Room }>()
const roomRef = computed(() => props.room)

const {
  chat,
  isMember,
  archived,
  asking,
  close,
  name,
  rename,
  peopleToPick,
  changePeople,
  changeAgents,
  toggleOpenToOrg,
  toggleAllowMemberYolo,
  archive,
  restore,
  reset,
  candidates,
  handOver,
  leave,
  handOnAndLeave,
  startLeaving,
  loss,
  countsWithheld,
  remove,
  archiveInstead,
  notificationLabel,
  mute,
} = useRoomMenuActions(roomRef)
const retentionOpen = shallowRef(false)
const canEditRetention = computed(() => !archived.value && (props.room.kind === 'Shared' ? props.room.canManage : isMember.value))

const pinning = shallowRef(false)
const clearingFolder = shallowRef(false)
const movingFolder = shallowRef(false)

async function togglePin() {
  if (pinning.value) return
  pinning.value = true
  const next = !props.room.pinnedAt
  try {
    await chat.setRoomPinned(props.room.id, next)
    toast.success(next ? 'Room pinned.' : 'Room unpinned.')
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : next ? 'Could not pin room.' : 'Could not unpin room.')
  } finally {
    pinning.value = false
  }
}

async function clearFolder() {
  if (clearingFolder.value) return
  clearingFolder.value = true
  try {
    await chat.assignRoomFolder(props.room.id, null)
    toast.success('Removed from folder.')
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not remove room from folder.')
  } finally {
    clearingFolder.value = false
  }
}
</script>

<template>
  <DropdownMenu :modal="false">
    <DropdownMenuTrigger as-child>
      <Button type="button" variant="ghost" size="icon-sm" class="pointer-coarse:min-h-11 pointer-coarse:min-w-11" :aria-label="`Actions for ${room.name}`">
        <Ellipsis />
      </Button>
    </DropdownMenuTrigger>
    <DropdownMenuContent align="end" class="w-auto min-w-48 max-w-72">
      <DropdownMenuSub>
        <DropdownMenuSubTrigger :disabled="mute.isPending.value">Notifications ({{ notificationLabel }})</DropdownMenuSubTrigger>
        <DropdownMenuSubContent class="w-48">
          <DropdownMenuItem @select="mute.mutate({ level: 'All', durationMinutes: null })">All messages</DropdownMenuItem>
          <DropdownMenuItem @select="mute.mutate({ level: 'MentionsOnly', durationMinutes: null })">Mentions only</DropdownMenuItem>
          <DropdownMenuSeparator />
          <DropdownMenuItem @select="mute.mutate({ level: 'Muted', durationMinutes: 60 })">Mute for 1 hour</DropdownMenuItem>
          <DropdownMenuItem @select="mute.mutate({ level: 'Muted', durationMinutes: 480 })">Mute for 8 hours</DropdownMenuItem>
          <DropdownMenuItem @select="mute.mutate({ level: 'Muted', durationMinutes: null })">Mute until unmuted</DropdownMenuItem>
        </DropdownMenuSubContent>
      </DropdownMenuSub>
      <template v-if="isMember && (!archived || room.pinnedAt || room.folderId)">
        <DropdownMenuSeparator />
        <DropdownMenuItem v-if="!archived || room.pinnedAt" class="pointer-coarse:min-h-11" :disabled="pinning" @select="togglePin">
          {{ room.pinnedAt ? 'Unpin room' : 'Pin room' }}
        </DropdownMenuItem>
        <DropdownMenuItem v-if="!archived" class="pointer-coarse:min-h-11" @select="movingFolder = true">Move to folder…</DropdownMenuItem>
        <DropdownMenuItem v-else-if="room.folderId" class="pointer-coarse:min-h-11" :disabled="clearingFolder" @select="clearFolder">
          Remove from folder
        </DropdownMenuItem>
      </template>
      <template v-if="room.kind === 'Shared'">
        <DropdownMenuSeparator />
        <template v-if="room.canManage">
          <DropdownMenuItem @select="asking = 'rename'">Rename</DropdownMenuItem>
          <DropdownMenuItem v-if="!room.openToOrg" @select="asking = 'people'">Manage members</DropdownMenuItem>
          <DropdownMenuItem @select="asking = 'agents'">Manage agents</DropdownMenuItem>
          <DropdownMenuItem :disabled="toggleOpenToOrg.isPending.value" @select="toggleOpenToOrg.mutate(!room.openToOrg)">
            {{ room.openToOrg ? 'Make invite-only' : 'Open to everyone in organization' }}
          </DropdownMenuItem>
          <DropdownMenuItem
            v-if="!archived"
            data-toggle-allow-member-yolo
            :disabled="toggleAllowMemberYolo.isPending.value"
            @select="toggleAllowMemberYolo.mutate(room.allowMemberYolo === false)"
          >
            {{ room.allowMemberYolo === false ? 'Allow auto-approve in this room' : 'Disable auto-approve in this room' }}
          </DropdownMenuItem>
          <DropdownMenuItem v-if="!archived" data-room-retention-menu-item @select="retentionOpen = true">Chat retention…</DropdownMenuItem>
          <DropdownMenuItem @select="asking = 'hand'">Transfer ownership…</DropdownMenuItem>
          <DropdownMenuItem @select="asking = 'reset'">Reset workspace</DropdownMenuItem>
          <DropdownMenuItem v-if="archived" :disabled="restore.isPending.value" @select="restore.mutate()">Restore</DropdownMenuItem>
          <DropdownMenuItem v-else :disabled="archive.isPending.value" @select="archive.mutate()">Archive</DropdownMenuItem>
        </template>
        <DropdownMenuItem v-if="isMember && !room.openToOrg" :disabled="leave.isPending.value" @select="startLeaving">Leave</DropdownMenuItem>
        <DropdownMenuItem v-if="room.canManage" variant="destructive" @select="asking = 'delete'">Delete</DropdownMenuItem>
        <template v-if="isMember">
          <DropdownMenuSeparator />
          <RoomNotices :room-id="room.id" mode="all" />
        </template>
      </template>
      <template v-else>
        <template v-if="canEditRetention">
          <DropdownMenuSeparator />
          <DropdownMenuItem data-room-retention-menu-item @select="retentionOpen = true">Chat retention…</DropdownMenuItem>
        </template>
        <template v-if="isMember && room.kind === 'Direct'">
          <DropdownMenuSeparator />
          <RoomNotices :room-id="room.id" mode="all" />
        </template>
      </template>
    </DropdownMenuContent>
  </DropdownMenu>

  <Dialog v-if="asking === 'rename'" :open="true" @update:open="(open) => { if (!open) close() }">
    <DialogContent class="sm:max-w-md" :show-close-button="false">
      <form class="grid gap-4" @submit.prevent="name.trim() && rename.mutate()">
        <DialogHeader>
          <DialogTitle>Rename this room</DialogTitle>
          <DialogDescription class="sr-only">The new name is shown to everyone in the room.</DialogDescription>
        </DialogHeader>
        <label class="flex flex-col gap-1.5 text-sm font-semibold">
          Name
          <Input v-model="name" type="text" maxlength="100" autocomplete="off" />
        </label>
        <DialogFooter>
          <Button type="button" variant="outline" @click="close">Cancel</Button>
          <Button type="submit" :disabled="!name.trim() || rename.isPending.value">Save</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>

  <RoomPeopleDialog
    v-if="asking === 'people'"
    :room="room"
    :people="peopleToPick"
    :presence="chat.presence"
    :busy="changePeople.isPending.value"
    @save="(people) => changePeople.mutate(people)"
    @cancel="close"
  />

  <RoomAgentsDialog
    v-if="asking === 'agents'"
    :room="room"
    :agents="chat.agents"
    :busy="changeAgents.isPending.value"
    @save="(agents) => changeAgents.mutate(agents)"
    @cancel="close"
  />

  <Dialog v-if="asking === 'reset'" :open="true" @update:open="(open) => { if (!open) close() }">
    <DialogContent class="sm:max-w-md" :show-close-button="false">
      <DialogHeader>
        <DialogTitle>Reset workspace?</DialogTitle>
        <DialogDescription>Running processes stop and installed packages are cleared. Files in /workspace are kept.</DialogDescription>
      </DialogHeader>
      <DialogFooter>
        <Button type="button" variant="outline" @click="close">Cancel</Button>
        <Button type="button" :disabled="reset.isPending.value" @click="reset.mutate()">Reset</Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>

  <HandOnDialog
    v-if="asking === 'hand' || asking === 'leave'"
    :room-name="room.name"
    :candidates="candidates"
    :leaving="asking === 'leave'"
    :busy="handOver.isPending.value || handOnAndLeave.isPending.value"
    @confirm="(personId) => (asking === 'leave' ? handOnAndLeave.mutate(personId) : handOver.mutate(personId))"
    @cancel="close"
  />

  <DeleteDialog
    v-if="asking === 'delete'"
    kind="room"
    :name="room.name"
    :loss="loss.data.value ?? null"
    :loss-error="loss.isError.value"
    :counts-withheld="countsWithheld"
    :download-url="(workspace) => roomDownloadUrl(room.id, workspace)"
    :can-archive="!archived"
    :busy="remove.isPending.value || archive.isPending.value"
    @confirm="() => remove.mutate()"
    @archive="archiveInstead"
    @cancel="close"
  />

  <RoomFolderMoveDialog v-if="movingFolder" v-model:open="movingFolder" :room="room" />
  <RoomRetentionDialog v-model:open="retentionOpen" :room="room" />
</template>
