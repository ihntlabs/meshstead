import { useMutation, useQueryClient } from '@tanstack/vue-query'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { archiveRoom, restoreRoom } from '../api'
import { useChat } from '../store'

/**
 * Archiving and restoring a room, which the menu, the delete dialog's "Archive instead" and the banner's Restore button
 * all do the same way: the answer is toasted, and the room list is read again so every pane shows the new state.
 */
export function useArchiveRestore(roomId: () => string) {
  const chat = useChat()
  const queryClient = useQueryClient()
  const refresh = () => {
    void queryClient.invalidateQueries({ queryKey: keys.lifecycle.root() })
    void queryClient.invalidateQueries({ queryKey: keys.rooms.all() })
    void chat.loadDirectory().catch(() => {}) // a failed read is corrected by the next event
  }
  const archive = useMutation({
    mutationFn: () => archiveRoom(roomId()),
    onSuccess: () => {
      refresh()
      toast.success('Room archived. It is under Archived.')
    },
    onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The room was not archived.'),
  })
  const restore = useMutation({
    mutationFn: () => restoreRoom(roomId()),
    onSuccess: () => {
      refresh()
      toast.success('Room restored.')
    },
    onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The room was not restored.'),
  })
  return { archive, restore }
}
