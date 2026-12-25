import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, toValue, type MaybeRefOrGetter } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { getRoomWorkspaceBinding, putRoomWorkspaceBinding } from '../api'
import type { PutRoomWorkspaceBindingInput, RoomWorkspaceBindingView } from '../types'

function toastForBinding(updated: RoomWorkspaceBindingView): string {
  if (updated.targetKind === 'ssh_host') {
    return `Switched to SSH · ${updated.sshTargetName ?? 'remote host'}.`
  }
  const prefix = updated.isSharedRoom ? 'Host' : 'WSL'
  if (updated.targetKind === 'node_clone') {
    return `Switched to Local Git Clone · ${updated.deviceName ?? (updated.isSharedRoom ? 'host' : 'device')}.`
  }
  if (updated.targetKind === 'node_worktree') {
    return `Switched to ${prefix} Worktree · ${updated.deviceName ?? (updated.isSharedRoom ? 'host' : 'device')}.`
  }
  if (updated.targetKind === 'node_direct') {
    return `Switched to ${prefix} Direct · ${updated.deviceName ?? (updated.isSharedRoom ? 'host' : 'device')} (unsandboxed).`
  }
  return 'Switched to Managed Sandbox.'
}

export function useRoomWorkspaceBinding(
  roomId: MaybeRefOrGetter<string | null>,
  isPrivateRoom: MaybeRefOrGetter<boolean>,
) {
  const queryClient = useQueryClient()
  const activeRoomId = computed(() => toValue(roomId))
  const enabled = computed(() => Boolean(activeRoomId.value))

  const query = useQuery({
    queryKey: computed(() => keys.rooms.workspaceBinding(activeRoomId.value ?? '__none__')),
    queryFn: () => getRoomWorkspaceBinding(activeRoomId.value!),
    enabled,
    staleTime: 30_000,
  })

  const binding = computed(() => query.data.value ?? null)

  const isVisible = computed(() => {
    const b = binding.value
    if (!enabled.value || !b) return false
    if (toValue(isPrivateRoom)) {
      return Boolean(
        b.allowPersonalDevices
        || (b.allowSshWorkspaces && b.allowPersonalSshWorkspaces)
        || (b.eligibleSshTargets?.length ?? 0) > 0
        || b.targetKind !== 'managed_sandbox',
      )
    }
    return Boolean(b.canManageBinding && (b.allowWorkspaceHosts || b.allowSshWorkspaces)) || b.targetKind !== 'managed_sandbox'
  })

  const hasAnyRoots = computed(() =>
    (binding.value?.eligibleDevices ?? []).some((d) => d.roots.length > 0),
  )

  const errorMessage = computed(() => {
    const err = query.error.value
    if (!err) return null
    return err instanceof ApiError ? err.message : 'Could not load workspace binding.'
  })

  const updateMutation = useMutation({
    mutationFn: async (input: PutRoomWorkspaceBindingInput) => {
      const id = activeRoomId.value
      if (!id) throw new Error('No active room selected.')
      const updated = await putRoomWorkspaceBinding(id, input)
      return { id, updated }
    },
    onSuccess: ({ id, updated }) => {
      queryClient.setQueryData(keys.rooms.workspaceBinding(id), updated)
      toast.success(toastForBinding(updated))
    },
    onError: (err) => {
      toast.error(err instanceof ApiError ? err.message : 'Could not switch workspace target.')
    },
  })

  return {
    query,
    binding,
    isVisible,
    hasAnyRoots,
    errorMessage,
    updateMutation,
  }
}
