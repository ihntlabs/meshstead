import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed } from 'vue'
import { toast } from 'vue-sonner'
import {
  createLanBridgePairCode,
  listLanBridges,
  renameLanBridge,
  revokeLanBridge,
  setLanBridgePaused,
  setLanBridgesSetting,
  updateLanBridgeScope,
  type LanBridgeScopeInput,
} from '@/features/admin/lanBridgesApi'
import { listRooms } from '@/features/chat/api'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'

function errorMessage(err: unknown, fallback: string) {
  return err instanceof ApiError ? err.message : fallback
}

export function useLanBridges() {
  const qc = useQueryClient()

  const query = useQuery({
    queryKey: keys.lanBridges.list(),
    queryFn: listLanBridges,
  })

  const roomsQuery = useQuery({
    queryKey: keys.rooms.all(),
    queryFn: listRooms,
  })

  const allowLanBridges = computed(() => query.data.value?.allowLanBridges ?? true)
  const bridges = computed(() => query.data.value?.bridges ?? [])
  const orgRooms = computed(() => (roomsQuery.data.value ?? []).filter((r) => !r.archivedAt && r.kind !== 'Private'))

  const killSwitchMutation = useMutation({
    mutationFn: (enabled: boolean) => setLanBridgesSetting(enabled),
    onSuccess: (res) => {
      qc.invalidateQueries({ queryKey: keys.lanBridges.root() })
      toast.success(res.allowLanBridges ? 'LAN bridges enabled for this organization.' : 'LAN bridges disabled and disconnected.')
    },
    onError: (err) => toast.error(errorMessage(err, 'Could not update LAN bridge setting.')),
  })

  const createPairCodeMutation = useMutation({
    mutationFn: (body: { name?: string | null; scope?: LanBridgeScopeInput }) => createLanBridgePairCode(body),
    onError: (err) => toast.error(errorMessage(err, 'Could not generate pairing code.')),
  })

  const updateScopeMutation = useMutation({
    mutationFn: ({ deviceId, scope }: { deviceId: string; scope: LanBridgeScopeInput }) =>
      updateLanBridgeScope(deviceId, scope),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: keys.lanBridges.root() })
      toast.success('Bridge scope updated.')
    },
    onError: (err) => toast.error(errorMessage(err, 'Could not update bridge scope.')),
  })

  const renameMutation = useMutation({
    mutationFn: ({ deviceId, name }: { deviceId: string; name: string }) => renameLanBridge(deviceId, name),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: keys.lanBridges.root() })
      toast.success('Bridge renamed.')
    },
    onError: (err) => toast.error(errorMessage(err, 'Could not rename bridge.')),
  })

  const pauseMutation = useMutation({
    mutationFn: ({ deviceId, paused }: { deviceId: string; paused: boolean }) => setLanBridgePaused(deviceId, paused),
    onSuccess: (res) => {
      qc.invalidateQueries({ queryKey: keys.lanBridges.root() })
      toast.success(res.paused ? 'Bridge paused.' : 'Bridge resumed.')
    },
    onError: (err) => toast.error(errorMessage(err, 'Could not update bridge pause state.')),
  })

  const revokeMutation = useMutation({
    mutationFn: (deviceId: string) => revokeLanBridge(deviceId),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: keys.lanBridges.root() })
      toast.success('Bridge revoked.')
    },
    onError: (err) => toast.error(errorMessage(err, 'Could not revoke bridge.')),
  })

  return {
    query,
    roomsQuery,
    allowLanBridges,
    bridges,
    orgRooms,
    killSwitchMutation,
    createPairCodeMutation,
    updateScopeMutation,
    renameMutation,
    pauseMutation,
    revokeMutation,
  }
}
