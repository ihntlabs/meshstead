import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed } from 'vue'
import { toast } from 'vue-sonner'
import {
  createWorkspaceHostPairCode,
  listWorkspaceHosts,
  renameWorkspaceHost,
  revokeWorkspaceHost,
  setWorkspaceHostPaused,
  setWorkspaceHostsSetting,
  updateWorkspaceHostScope,
  type WorkspaceHostScopeInput,
} from '@/features/admin/workspaceHostsApi'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'

function errorMessage(err: unknown, fallback: string) {
  return err instanceof ApiError ? err.message : fallback
}

export function useWorkspaceHosts() {
  const qc = useQueryClient()

  function invalidateRelated() {
    qc.invalidateQueries({ queryKey: keys.workspaceHosts.all() })
    qc.invalidateQueries({ queryKey: keys.agents.root() })
    qc.invalidateQueries({ queryKey: keys.rooms.root() })
  }

  const query = useQuery({
    queryKey: keys.workspaceHosts.all(),
    queryFn: listWorkspaceHosts,
  })

  const allowWorkspaceHosts = computed(() => query.data.value?.allowWorkspaceHosts ?? true)
  const hosts = computed(() => query.data.value?.hosts ?? [])

  const loadError = computed(() =>
    query.error.value ? errorMessage(query.error.value, 'Could not load workspace hosts.') : null,
  )

  const killSwitchMutation = useMutation({
    mutationFn: (enabled: boolean) => setWorkspaceHostsSetting(enabled),
    onSuccess: (res) => {
      invalidateRelated()
      toast.success(
        res.allowWorkspaceHosts
          ? 'Workspace hosts enabled for this organization.'
          : 'Workspace hosts disabled.',
      )
    },
    onError: (err) => toast.error(errorMessage(err, 'Could not update workspace hosts setting.')),
  })

  const createPairCodeMutation = useMutation({
    mutationFn: (body: { name?: string | null; scope?: WorkspaceHostScopeInput }) =>
      createWorkspaceHostPairCode(body),
    onError: (err) => toast.error(errorMessage(err, 'Could not generate pairing code.')),
  })

  const updateScopeMutation = useMutation({
    mutationFn: ({ deviceId, scope }: { deviceId: string; scope: WorkspaceHostScopeInput }) =>
      updateWorkspaceHostScope(deviceId, scope),
    onSuccess: () => {
      invalidateRelated()
      toast.success('Workspace host scope updated.')
    },
    onError: (err) => toast.error(errorMessage(err, 'Could not update workspace host scope.')),
  })

  const renameMutation = useMutation({
    mutationFn: ({ deviceId, name }: { deviceId: string; name: string }) =>
      renameWorkspaceHost(deviceId, name),
    onSuccess: () => {
      invalidateRelated()
      toast.success('Workspace host renamed.')
    },
    onError: (err) => toast.error(errorMessage(err, 'Could not rename workspace host.')),
  })

  const pauseMutation = useMutation({
    mutationFn: ({ deviceId, paused }: { deviceId: string; paused: boolean }) =>
      setWorkspaceHostPaused(deviceId, paused),
    onSuccess: (res) => {
      invalidateRelated()
      toast.success(res.paused ? 'Workspace host paused.' : 'Workspace host resumed.')
    },
    onError: (err) => toast.error(errorMessage(err, 'Could not update workspace host pause state.')),
  })

  const revokeMutation = useMutation({
    mutationFn: (deviceId: string) => revokeWorkspaceHost(deviceId),
    onSuccess: () => {
      invalidateRelated()
      toast.success('Workspace host revoked.')
    },
    onError: (err) => toast.error(errorMessage(err, 'Could not revoke workspace host.')),
  })

  return {
    query,
    allowWorkspaceHosts,
    hosts,
    loadError,
    killSwitchMutation,
    createPairCodeMutation,
    updateScopeMutation,
    renameMutation,
    pauseMutation,
    revokeMutation,
  }
}
