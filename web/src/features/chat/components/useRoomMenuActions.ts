import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch, type ComputedRef } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import {
  deleteRoom,
  leaveRoom,
  renameRoom,
  resetRoomMachine,
  roomLoss,
  setRoomAgents,
  setRoomAllowMemberYolo,
  setRoomMute,
  setRoomOpenToOrg,
  setRoomPeople,
  transferRoom,
} from '../api'
import { useArchiveRestore } from '../lib/roomActions'
import { useChat } from '../store'
import type { NotificationLevel, Room } from '../types'

export type RoomMenuAsking = 'rename' | 'people' | 'agents' | 'hand' | 'reset' | 'leave' | 'delete' | null

export function useRoomMenuActions(room: ComputedRef<Room>) {
  const chat = useChat()
  const session = useSession()
  const queryClient = useQueryClient()

  const me = computed(() => session.me?.personId ?? null)
  const isMember = computed(() => me.value !== null && room.value.people.includes(me.value))
  const isOwner = computed(() => me.value !== null && room.value.owner === me.value)
  const archived = computed(() => room.value.archivedAt !== null)
  /** Who the room could be handed to: someone in it, other than the person asking and whoever already looks after it. */
  const candidates = computed(() =>
    chat.people.filter((p) => room.value.people.includes(p.id) && p.id !== me.value && p.id !== room.value.owner),
  )

  const message = (e: unknown, fallback: string) => (e instanceof ApiError ? e.message : fallback)
  /** The room, the directory, what the room menus read and the admin list of rooms are all read again after a change. */
  function refresh() {
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.root() })
    void queryClient.invalidateQueries({ queryKey: keys.rooms.all() })
    void chat.loadDirectory().catch(() => {}) // a failed read is corrected by the next event; it is not an error to show
  }

  const asking = ref<RoomMenuAsking>(null)
  const close = () => (asking.value = null)

  const { archive, restore } = useArchiveRestore(() => room.value.id)

  // --- rename -----------------------------------------------------------------------------------
  const name = ref('')
  watch(asking, (now) => {
    if (now === 'rename') name.value = room.value.name
  })
  const rename = useMutation({
    mutationFn: () => renameRoom(room.value.id, name.value.trim()),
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
    mutationFn: (people: string[]) => setRoomPeople(room.value.id, withMe(people)),
    onSuccess: () => {
      refresh()
      close()
      toast.success('People updated. Anyone removed can no longer see this room.')
    },
    onError: (e) => toast.error(message(e, 'The people were not updated.')),
  })

  const changeAgents = useMutation({
    mutationFn: (agents: string[]) => setRoomAgents(room.value.id, agents),
    onSuccess: () => {
      refresh()
      close()
      toast.success('Agents updated.')
    },
    onError: (e) => toast.error(message(e, 'The agents were not updated.')),
  })

  const toggleOpenToOrg = useMutation({
    mutationFn: (openToOrg: boolean) => setRoomOpenToOrg(room.value.id, openToOrg),
    onSuccess: (_data, openToOrg) => {
      refresh()
      toast.success(openToOrg ? 'Opened to everyone in the organization.' : 'Room is now invite-only.')
    },
    onError: (e) => toast.error(message(e, 'Could not update room visibility.')),
  })

  const toggleAllowMemberYolo = useMutation({
    mutationFn: (allowMemberYolo: boolean) => setRoomAllowMemberYolo(room.value.id, allowMemberYolo),
    onSuccess: (_data, allowMemberYolo) => {
      refresh()
      toast.success(allowMemberYolo ? 'Members can now use auto-approve in this room.' : 'Auto-approve is now disabled in this room.')
    },
    onError: (e) => toast.error(message(e, 'Could not update room auto-approve setting.')),
  })

  // --- workspace ----------------------------------------------------------------------------------
  const reset = useMutation({
    mutationFn: () => resetRoomMachine(room.value.id),
    onSuccess: () => {
      refresh()
      close()
      toast.success('Workspace reset.')
    },
    onError: (e) => toast.error(message(e, 'Could not reset workspace.')),
  })

  // --- transfer ownership & leave ----------------------------------------------------------------
  const handOver = useMutation({
    mutationFn: (personId: string) => transferRoom(room.value.id, personId),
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
    toast.success(`You left ${room.value.name}.`)
    void chat.onRoomLeft(room.value.id)
  }
  /** A member who is not the owner just leaves. */
  const leave = useMutation({
    mutationFn: () => {
      // Before the request: the hub's room change can take the room off this person's list before the reply.
      chat.beginSelfDelete('leave', room.value.id)
      return leaveRoom(room.value.id)
    },
    onSuccess: afterLeaving,
    onError: (e) => toast.error(message(e, 'Could not leave the room.')),
    onSettled: () => chat.endSelfDelete('leave', room.value.id),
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
      await transferRoom(room.value.id, personId)
      handedOn = true
      chat.beginSelfDelete('leave', room.value.id)
      await leaveRoom(room.value.id)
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
    onSettled: () => chat.endSelfDelete('leave', room.value.id),
  })
  function startLeaving() {
    if (isOwner.value) asking.value = 'leave'
    else leave.mutate()
  }

  // --- delete -----------------------------------------------------------------------------------
  // What deleting would lose is asked only once the question is open. A 404 is the server declining to count for someone who
  // looks after the room without being in it: that is no counts (null), not a failed read. Anything else is a failed read.
  const loss = useQuery({
    queryKey: computed(() => keys.lifecycle.roomLoss(room.value.id)),
    queryFn: async () => {
      try {
        return await roomLoss(room.value.id)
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
      chat.beginSelfDelete('room', room.value.id)
      return deleteRoom(room.value.id)
    },
    onSuccess: () => {
      // Gone to everyone at once: leave it now rather than when the erase finishes (the hub's later event finds nothing to do).
      void chat.onRoomDeleted({ roomId: room.value.id, threadId: null })
      void queryClient.invalidateQueries({ queryKey: keys.lifecycle.root() })
      void queryClient.invalidateQueries({ queryKey: keys.rooms.all() })
      close()
      toast.success('Room deleted.')
    },
    onError: (e) => toast.error(message(e, 'The room was not deleted.')),
    onSettled: () => chat.endSelfDelete('room', room.value.id),
  })

  function archiveInstead() {
    archive.mutate(undefined, { onSuccess: close })
  }

  const notificationLabel = computed(() => {
    if (chat.isMuted(room.value)) return 'Muted'
    if (room.value.notificationLevel === 'MentionsOnly') return 'Mentions only'
    return 'All'
  })

  const mute = useMutation({
    mutationFn: (input: { level: NotificationLevel; durationMinutes?: number | null }) => setRoomMute(room.value.id, input),
    onSuccess: (_, input) => {
      const mutedUntil =
        input.level === 'Muted' && input.durationMinutes
          ? new Date(Date.now() + input.durationMinutes * 60_000).toISOString()
          : null
      chat.setRoomMuteState(room.value.id, input.level, mutedUntil)
    },
    onError: (e) => toast.error(message(e, 'Notification setting could not be updated.')),
  })

  return {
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
  }
}
