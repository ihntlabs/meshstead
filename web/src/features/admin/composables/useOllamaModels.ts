import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, type Ref, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import {
  cancelOllamaPull,
  deleteOllamaModel,
  type InstalledOllamaModel,
  isOllamaPullActive,
  listOllamaModels,
  listOllamaPulls,
  normalizeOllamaModelInput,
  ollamaModelsEquivalent,
  type OllamaModelPullStatus,
  startOllamaPull,
} from '../ollamaApi'

const STARTER_MODELS = ['llama3.2:3b', 'qwen2.5-coder:7b', 'nomic-embed-text'] as const
const PULL_POLL_MS = 1200
const PULL_ERROR_BACKOFF_MS = 2500

export function useOllamaModels(providerName: Ref<string>, open: Ref<boolean>) {
  const queryClient = useQueryClient()

  const modelInput = shallowRef('')
  const pullError = shallowRef<string | null>(null)
  const filterQuery = shallowRef('')
  const confirmRemoveTarget = shallowRef<InstalledOllamaModel | null>(null)
  const localHasActivePull = shallowRef(false)
  const awaitingPullId = shallowRef<string | null>(null)
  const cancellingIds = shallowRef<ReadonlySet<string>>(new Set())
  const seenStatuses = new Map<string, OllamaModelPullStatus>()

  const isEnabled = computed(() => open.value && Boolean(providerName.value))

  const ollamaModelsQuery = useQuery({
    queryKey: computed(() => keys.providers.ollamaModels(providerName.value)),
    queryFn: () => listOllamaModels(providerName.value),
    enabled: isEnabled,
    staleTime: 0,
    refetchOnMount: 'always',
    retry: false,
  })

  const ollamaPullsQuery = useQuery({
    queryKey: computed(() => keys.providers.ollamaPulls(providerName.value)),
    queryFn: () => listOllamaPulls(providerName.value),
    enabled: isEnabled,
    staleTime: 0,
    refetchOnMount: 'always',
    retry: false,
    refetchInterval: (query) => {
      if (!open.value || !providerName.value) return false
      if (query.state.status === 'error') {
        const shouldRecover =
          localHasActivePull.value
          || awaitingPullId.value !== null
          || query.state.data === undefined
        return shouldRecover ? PULL_ERROR_BACKOFF_MS : false
      }
      if (query.state.data?.some((p) => isOllamaPullActive(p.status))) {
        return PULL_POLL_MS
      }
      return localHasActivePull.value ? PULL_POLL_MS : false
    },
  })

  const catalog = computed(() => ollamaModelsQuery.data.value ?? null)
  const installedModels = computed(() => catalog.value?.models ?? [])
  const pulls = computed(() => ollamaPullsQuery.data.value ?? [])

  const suggestedModels = computed(() =>
    STARTER_MODELS.filter(
      (candidate) => !installedModels.value.some((installed) => ollamaModelsEquivalent(installed.model, candidate)),
    ),
  )

  const showFilter = computed(
    () => installedModels.value.length >= 5 || filterQuery.value.trim().length > 0,
  )

  const filteredModels = computed(() => {
    const q = filterQuery.value.trim().toLowerCase()
    if (!q) return installedModels.value
    return installedModels.value.filter((m) =>
      m.model.toLowerCase().includes(q)
      || (m.family?.toLowerCase().includes(q) ?? false)
      || (m.parameterSize?.toLowerCase().includes(q) ?? false)
      || (m.quantizationLevel?.toLowerCase().includes(q) ?? false),
    )
  })

  const activePullModels = computed(() =>
    pulls.value.filter((p) => isOllamaPullActive(p.status)).map((p) => p.model),
  )

  function isModelPulling(model: string): boolean {
    return activePullModels.value.some((active) => ollamaModelsEquivalent(active, model))
  }

  watch(
    () => ollamaPullsQuery.data.value,
    (list) => {
      if (!list) return
      const name = providerName.value
      for (const pull of list) {
        const previous = seenStatuses.get(pull.id)
        if (previous && isOllamaPullActive(previous) && pull.status === 'Succeeded') {
          void queryClient.invalidateQueries({ queryKey: keys.providers.ollamaModels(name) })
          void queryClient.invalidateQueries({ queryKey: keys.providers.models(name) })
          toast.success(`${pull.model} is ready on ${name}.`)
        }
        seenStatuses.set(pull.id, pull.status)
      }
      if (awaitingPullId.value && list.some((p) => p.id === awaitingPullId.value)) {
        awaitingPullId.value = null
      }
      localHasActivePull.value =
        list.some((p) => isOllamaPullActive(p.status)) || awaitingPullId.value !== null
    },
    { immediate: true },
  )

  const startPullMutation = useMutation({
    mutationFn: async (rawModel: string) => {
      const targetProvider = providerName.value
      const normalized = normalizeOllamaModelInput(rawModel)
      if (!normalized) throw new Error('Enter a model name to pull.')
      const accepted = await startOllamaPull(targetProvider, normalized)
      return { accepted, targetProvider }
    },
    onMutate: () => {
      pullError.value = null
    },
    onSuccess: ({ accepted, targetProvider }) => {
      const isActive = isOllamaPullActive(accepted.status)
      if (providerName.value === targetProvider) {
        modelInput.value = ''
        pullError.value = null
        seenStatuses.set(accepted.id, accepted.status)
        if (isActive) {
          awaitingPullId.value = accepted.id
          localHasActivePull.value = true
        } else {
          awaitingPullId.value = null
        }
      }
      if (accepted.status === 'Succeeded') {
        void queryClient.invalidateQueries({ queryKey: keys.providers.ollamaModels(targetProvider) })
        void queryClient.invalidateQueries({ queryKey: keys.providers.models(targetProvider) })
        toast.success(`${accepted.model} is ready on ${targetProvider}.`)
      }
      void queryClient.invalidateQueries({ queryKey: keys.providers.ollamaPulls(targetProvider) })
    },
    onError: (e) => {
      pullError.value = e instanceof ApiError || e instanceof Error
        ? e.message
        : 'Could not start the model pull.'
    },
  })

  function submitPull(overrideModel?: string) {
    const raw = overrideModel ?? modelInput.value
    const normalized = normalizeOllamaModelInput(raw)
    if (!normalized) {
      pullError.value = 'Enter a model name to pull.'
      return
    }
    startPullMutation.mutate(normalized)
  }

  function retryPull(model: string) {
    startPullMutation.mutate(model)
  }

  async function cancelPull(pullId: string) {
    if (cancellingIds.value.has(pullId)) return
    const targetProvider = providerName.value
    const next = new Set(cancellingIds.value)
    next.add(pullId)
    cancellingIds.value = next
    try {
      await cancelOllamaPull(targetProvider, pullId)
      void queryClient.invalidateQueries({ queryKey: keys.providers.ollamaPulls(targetProvider) })
    } catch (e) {
      toast.error(e instanceof ApiError ? e.message : 'Could not cancel the model pull.')
    } finally {
      if (providerName.value === targetProvider) {
        const updated = new Set(cancellingIds.value)
        updated.delete(pullId)
        cancellingIds.value = updated
      }
    }
  }

  const removeMutation = useMutation({
    mutationFn: async (model: string) => {
      const targetProvider = providerName.value
      await deleteOllamaModel(targetProvider, model)
      return { model, targetProvider }
    },
    onSuccess: ({ model, targetProvider }) => {
      if (providerName.value === targetProvider) {
        confirmRemoveTarget.value = null
      }
      void queryClient.invalidateQueries({ queryKey: keys.providers.ollamaModels(targetProvider) })
      void queryClient.invalidateQueries({ queryKey: keys.providers.models(targetProvider) })
      toast.success(`Removed ${model}.`)
    },
    onError: (e) => {
      toast.error(e instanceof ApiError ? e.message : 'Could not remove the model.')
    },
  })

  function requestRemove(model: InstalledOllamaModel) {
    confirmRemoveTarget.value = model
  }

  function confirmRemove() {
    const target = confirmRemoveTarget.value
    if (!target || removeMutation.isPending.value) return
    removeMutation.mutate(target.model)
  }

  function refreshAll() {
    const name = providerName.value
    void ollamaModelsQuery.refetch()
    void ollamaPullsQuery.refetch()
    void queryClient.invalidateQueries({ queryKey: keys.providers.models(name) })
  }

  watch(providerName, () => {
    modelInput.value = ''
    pullError.value = null
    filterQuery.value = ''
    confirmRemoveTarget.value = null
    localHasActivePull.value = false
    awaitingPullId.value = null
    cancellingIds.value = new Set()
    seenStatuses.clear()
    startPullMutation.reset()
    removeMutation.reset()
  })

  watch(open, (isOpen) => {
    if (!isOpen) {
      confirmRemoveTarget.value = null
      pullError.value = null
    }
  })

  return {
    catalog,
    installedModels,
    pulls,
    suggestedModels,
    showFilter,
    filteredModels,
    modelInput,
    pullError,
    filterQuery,
    confirmRemoveTarget,
    cancellingIds,
    isModelPulling,
    ollamaModelsQuery,
    ollamaPullsQuery,
    startPullMutation,
    submitPull,
    retryPull,
    cancelPull,
    requestRemove,
    confirmRemove,
    removeMutation,
    refreshAll,
  }
}
