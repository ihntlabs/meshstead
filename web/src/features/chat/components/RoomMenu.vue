<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { Ellipsis } from '@lucide/vue'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuSeparator, DropdownMenuSub, DropdownMenuSubContent, DropdownMenuSubTrigger, DropdownMenuTrigger } from '@/shared/ui/dropdown-menu'
import { Input } from '@/shared/ui/input'
import { deleteRoom, leaveRoom, renameRoom, resetRoomMachine, roomDownloadUrl, roomLoss, setRoomAgents, setRoomAllowMemberYolo, setRoomMute, setRoomOpenToOrg, setRoomPeople, transferRoom } from '../api'
import { useArchiveRestore } from '../lib/roomActions'
import { useChat } from '../store'
import type { NotificationLevel, Room } from '../types'
import DeleteDialog from './DeleteDialog.vue'
import HandOnDialog from './HandOnDialog.vue'
import RoomAgentsDialog from './RoomAgentsDialog.vue'
import RoomNotices from './RoomNotices.vue'
import RoomPeopleDialog from './RoomPeopleDialog.vue'
import RoomRetentionDialog from './RoomRetentionDialog.vue'

/**
 * The actions on one shared room, each only for someone allowed it: whoever looks after the room (`canManage`) may rename it,
 * change its people, hand it on, reset its computer, archive or restore it and delete it; every member may leave. The owner's Leave asks who
 * should look after the room first. Leaving tells the store, which sends the page
 * home even when the hub has already taken this menu off the page.
 */
const props = defineProps<{ room: Room }>()
const chat = useChat()
const session = useSession()
const queryClient = useQueryClient()

const me = computed(() => session.me?.personId ?? null)
const isMember = computed(() => me.value !== null && props.room.people.includes(me.value))
const isOwner = computed(() => me.value !== null && props.room.owner === me.value)
const archived = computed(() => props.room.archivedAt !== null)
const retentionOpen = ref(false)
const canEditRetention = computed(() => !archived.value && (props.room.kind === 'Shared' ? props.room.canManage : isMember.value))
/** Who the room could be handed to: someone in it, other than the person asking and whoever already looks after it. */
const candidates = computed(() => chat.people.filter((p) => props.room.people.includes(p.id) && p.id !== me.value && p.id !== props.room.owner))

const message = (e: unknown, fallback: string) => (e instanceof ApiError ? e.message : fallback)
/** The room, the directory, what the room menus read and the admin list of rooms are all read again after a change. */
function refresh() {
  void queryClient.invalidateQueries({ queryKey: keys.lifecycle.root() })
  void queryClient.invalidateQueries({ queryKey: keys.rooms.all() })
  void chat.loadDirectory().catch(() => {}) // a failed read is corrected by the next event; it is not an error to show
}

type Asking = 'rename' | 'people' | 'agents' | 'hand' | 'reset' | 'leave' | 'delete' | null
const asking = ref<Asking>(null)
const close = () => (asking.value = null)

const { archive, restore } = useArchiveRestore(() => props.room.id)

// --- rename -----------------------------------------------------------------------------------
const name = ref('')
watch(asking, (now) => {
  if (now === 'rename') name.value = props.room.name
})
const rename = useMutation({
  mutationFn: () => renameRoom(props.room.id, name.value.trim()),
  onSuccess: () => {
    refresh()
    close()
    toast.success('Room renamed.')
  },
  onError: (e) => toast.error(message(e, 'The room was not renamed.')),
})

// --- people -----------------------------------------------------------------------------------
// The person looking is left out of the list (as the creator is in the new-room dialog): taking oneself out is Leave, which
// hands the room on first when it is theirs, and would otherwise read as someone else removing them. A member stays in.
const peopleToPick = computed(() => (isMember.value ? chat.people.filter((p) => p.id !== me.value) : chat.people))
const withMe = (picked: string[]) => (isMember.value && me.value && !picked.includes(me.value) ? [...picked, me.value] : picked)
const changePeople = useMutation({
  mutationFn: (people: string[]) => setRoomPeople(props.room.id, withMe(people)),
  onSuccess: () => {
    refresh()
    close()
    toast.success('People updated. Anyone removed can no longer see this room.')
  },
  onError: (e) => toast.error(message(e, 'The people were not updated.')),
})

const changeAgents = useMutation({
  mutationFn: (agents: string[]) => setRoomAgents(props.room.id, agents),
  onSuccess: () => {
    refresh()
    close()
    toast.success('Agents updated.')
  },
  onError: (e) => toast.error(message(e, 'The agents were not updated.')),
})

const toggleOpenToOrg = useMutation({
  mutationFn: (openToOrg: boolean) => setRoomOpenToOrg(props.room.id, openToOrg),
  onSuccess: (_data, openToOrg) => {
    refresh()
    toast.success(openToOrg ? 'Opened to everyone in the organization.' : 'Room is now invite-only.')
  },
  onError: (e) => toast.error(message(e, 'Could not update room visibility.')),
})

const toggleAllowMemberYolo = useMutation({
  mutationFn: (allowMemberYolo: boolean) => setRoomAllowMemberYolo(props.room.id, allowMemberYolo),
  onSuccess: (_data, allowMemberYolo) => {
    refresh()
    toast.success(allowMemberYolo ? 'Members can now use auto-approve in this room.' : 'Auto-approve is now disabled in this room.')
  },
  onError: (e) => toast.error(message(e, 'Could not update room auto-approve setting.')),
})

// --- workspace ----------------------------------------------------------------------------------
const reset = useMutation({
  mutationFn: () => resetRoomMachine(props.room.id),
  onSuccess: () => {
    refresh()
    close()
    toast.success('Workspace reset.')
  },
  onError: (e) => toast.error(message(e, 'Could not reset workspace.')),
})

// --- transfer ownership & leave ----------------------------------------------------------------
const handOver = useMutation({
  mutationFn: (personId: string) => transferRoom(props.room.id, personId),
  onSuccess: () => {
    refresh()
    close()
    toast.success('Ownership transferred.')
  },
  onError: (e) => toast.error(message(e, 'Could not transfer ownership.')),
})

function afterLeaving() {
  refresh()
  close()
  toast.success(`You left ${props.room.name}.`)
  void chat.onRoomLeft(props.room.id)
}
/** A member who is not the owner just leaves. */
const leave = useMutation({
  mutationFn: () => {
    // Before the request: the hub's room change can take the room off this person's list before the reply.
    chat.beginSelfDelete('leave', props.room.id)
    return leaveRoom(props.room.id)
  },
  onSuccess: afterLeaving,
  onError: (e) => toast.error(message(e, 'Could not leave the room.')),
  onSettled: () => chat.endSelfDelete('leave', props.room.id),
})
/**
 * The owner hands the room on first; leaving is only tried once someone has been handed it. When the hand-over went
 * through and the leave did not, the person is a plain member now: the dialog closes (it would hand on a second time and
 * be refused) and Leave is the plain leave.
 */
let handedOn = false
const handOnAndLeave = useMutation({
  mutationFn: async (personId: string) => {
    handedOn = false
    await transferRoom(props.room.id, personId)
    handedOn = true
    chat.beginSelfDelete('leave', props.room.id)
    await leaveRoom(props.room.id)
  },
  onSuccess: afterLeaving,
  onError: (e) => {
    if (handedOn) {
      close()
      toast.error('Ownership transferred, but leaving failed. Try Leave again.')
    } else toast.error(message(e, 'Could not leave the room.'))
    // The hand-over may have happened even though leaving did not.
    refresh()
  },
  onSettled: () => chat.endSelfDelete('leave', props.room.id),
})
function startLeaving() {
  if (isOwner.value) asking.value = 'leave'
  else leave.mutate()
}

// --- delete -----------------------------------------------------------------------------------
// What deleting would lose is asked only once the question is open. A 404 is the server declining to count for someone who
// looks after the room without being in it: that is no counts (null), not a failed read. Anything else is a failed read.
const loss = useQuery({
  queryKey: computed(() => keys.lifecycle.roomLoss(props.room.id)),
  queryFn: async () => {
    try {
      return await roomLoss(props.room.id)
    } catch (e) {
      if (e instanceof ApiError && e.status === 404) return null
      throw e
    }
  },
  enabled: computed(() => asking.value === 'delete'),
})
watch(
  () => loss.isError.value,
  (failed) => {
    if (failed) toast.error('Could not load deletion summary.')
  },
)
const countsWithheld = computed(() => loss.isSuccess.value && loss.data.value === null)

const remove = useMutation({
  mutationFn: () => {
    // Before the request: the hub may announce the delete before the reply, and the page must know it was asked for.
    chat.beginSelfDelete('room', props.room.id)
    return deleteRoom(props.room.id)
  },
  onSuccess: () => {
    // Gone to everyone at once: leave it now rather than when the erase finishes (the hub's later event finds nothing to do).
    void chat.onRoomDeleted({ roomId: props.room.id, threadId: null })
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.root() })
    void queryClient.invalidateQueries({ queryKey: keys.rooms.all() })
    close()
    toast.success('Room deleted.')
  },
  onError: (e) => toast.error(message(e, 'The room was not deleted.')),
  onSettled: () => chat.endSelfDelete('room', props.room.id),
})

function archiveInstead() {
  archive.mutate(undefined, { onSuccess: close })
}

const notificationLabel = computed(() => {
  if (chat.isMuted(props.room)) return 'Muted'
  if (props.room.notificationLevel === 'MentionsOnly') return 'Mentions only'
  return 'All'
})

const mute = useMutation({
  mutationFn: (input: { level: NotificationLevel; durationMinutes?: number | null }) => setRoomMute(props.room.id, input),
  onSuccess: (_, input) => {
    const mutedUntil =
      input.level === 'Muted' && input.durationMinutes
        ? new Date(Date.now() + input.durationMinutes * 60_000).toISOString()
        : null
    chat.setRoomMuteState(props.room.id, input.level, mutedUntil)
  },
  onError: (e) => toast.error(message(e, 'Notification setting could not be updated.')),
})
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
  <RoomRetentionDialog v-model:open="retentionOpen" :room="room" />
</template>
