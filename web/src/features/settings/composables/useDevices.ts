import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import {
  createDevicePairCode,
  listMyDevices,
  renameDevice,
  revokeDevice,
  setDevicePaused,
  type PairCodeCreatedView,
  type UserDeviceView,
} from '../devicesApi'

export function useDevices() {
  const queryClient = useQueryClient()

  const query = useQuery({
    queryKey: keys.devices.mine(),
    queryFn: listMyDevices,
  })

  const allowPersonalDevices = computed(() => query.data.value?.allowPersonalDevices ?? true)
  const devices = computed<UserDeviceView[]>(() => query.data.value?.devices ?? [])
  const loadError = computed(() =>
    query.error.value
      ? query.error.value instanceof ApiError
        ? query.error.value.message
        : 'Could not load paired devices.'
      : null,
  )

  const suggestedName = shallowRef('')
  const lastRequestedName = shallowRef('')
  const pairError = shallowRef<string | null>(null)
  const activePairCode = shallowRef<PairCodeCreatedView | null>(null)
  const { copy, copied } = useClipboard({ copiedDuring: 2000, legacy: true })

  const pairDeepLink = computed<string | null>(() => {
    const pair = activePairCode.value
    if (!pair) return null
    const params = new URLSearchParams({
      server: pair.serverUrl,
      code: pair.code,
    })
    if (lastRequestedName.value) {
      params.set('name', lastRequestedName.value)
    }
    return `meshstead://pair?${params.toString()}`
  })

  const editingDevice = shallowRef<UserDeviceView | null>(null)
  const renameDraft = shallowRef('')
  const renameError = shallowRef<string | null>(null)

  const confirmingRevoke = shallowRef<UserDeviceView | null>(null)

  const generatePairCode = useMutation({
    mutationFn: () => {
      const requested = suggestedName.value.trim()
      return createDevicePairCode(suggestedName.value).then((created) => ({ created, requested }))
    },
    onMutate: () => {
      pairError.value = null
    },
    onSuccess: ({ created, requested }) => {
      activePairCode.value = created
      lastRequestedName.value = requested
      suggestedName.value = ''
      toast.success('Generated 5-minute pairing command.')
    },
    onError: (err) => {
      pairError.value = err instanceof ApiError ? err.message : 'Could not generate pairing code.'
    },
  })

  const saveRename = useMutation({
    mutationFn: ({ id, name }: { id: string; name: string }) => renameDevice(id, name),
    onMutate: () => {
      renameError.value = null
    },
    onSuccess: async (updated) => {
      editingDevice.value = null
      renameDraft.value = ''
      toast.success(`Renamed device to "${updated.name}".`)
      await queryClient.invalidateQueries({ queryKey: keys.devices.root() })
    },
    onError: (err) => {
      renameError.value = err instanceof ApiError ? err.message : 'Could not rename device.'
    },
  })

  const confirmRevoke = useMutation({
    mutationFn: (id: string) => revokeDevice(id),
    onSuccess: async () => {
      confirmingRevoke.value = null
      toast.success('Device revoked and disconnected.')
      await queryClient.invalidateQueries({ queryKey: keys.devices.root() })
    },
    onError: (err) => {
      toast.error(err instanceof ApiError ? err.message : 'Could not revoke device.')
    },
  })

  const togglePause = useMutation({
    mutationFn: ({ id, paused }: { id: string; paused: boolean }) => setDevicePaused(id, paused),
    onSuccess: async (res) => {
      toast.success(res.paused ? 'Device paused for local tools.' : 'Device resumed.')
      await queryClient.invalidateQueries({ queryKey: keys.devices.root() })
    },
    onError: (err) => {
      toast.error(err instanceof ApiError ? err.message : 'Could not update device pause state.')
    },
  })

  function startRename(device: UserDeviceView) {
    editingDevice.value = device
    renameDraft.value = device.name
    renameError.value = null
  }

  function submitRename() {
    if (!editingDevice.value) return
    const trimmed = renameDraft.value.trim()
    if (!trimmed) {
      renameError.value = 'Enter a name for this device.'
      return
    }
    saveRename.mutate({ id: editingDevice.value.id, name: trimmed })
  }

  async function copyCommand() {
    if (!activePairCode.value) return
    try {
      await copy(activePairCode.value.command)
      toast.success('Copied pairing command to clipboard.')
    } catch {
      toast.error('Could not copy command to clipboard.')
    }
  }

  return {
    query,
    allowPersonalDevices,
    devices,
    loadError,
    suggestedName,
    pairError,
    activePairCode,
    pairDeepLink,
    copied,
    editingDevice,
    renameDraft,
    renameError,
    confirmingRevoke,
    generatePairCode,
    saveRename,
    confirmRevoke,
    togglePause,
    startRename,
    submitRename,
    copyCommand,
  }
}
